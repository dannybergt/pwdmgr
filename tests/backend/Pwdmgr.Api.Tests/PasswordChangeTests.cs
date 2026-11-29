using System.Net;
using System.Net.Http.Json;
using Pwdmgr.Api.Admin;
using Pwdmgr.Api.Auth;
using Pwdmgr.Infrastructure.Tests;

namespace Pwdmgr.Api.Tests;

/// <summary>Self-service login password change and forced-change enforcement (ADR-0010).</summary>
public sealed class PasswordChangeTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly Uri Login = new("/api/v1/auth/login", UriKind.Relative);
    private static readonly Uri Me = new("/api/v1/auth/me", UriKind.Relative);
    private static readonly Uri Vaults = new("/api/v1/vaults", UriKind.Relative);
    private static readonly Uri Keyring = new("/api/v1/me/keyring", UriKind.Relative);
    private static readonly Uri AdminUsers = new("/api/v1/admin/users", UriKind.Relative);
    private static readonly Uri ChangePassword = new("/api/v1/auth/password", UriKind.Relative);

    [Fact]
    public async Task Forced_change_blocks_every_route_except_me_and_password_then_self_change_revokes_only_other_sessions()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var email = $"newbie-{Guid.NewGuid():N}@example.test";
        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email, "Newbie", "user"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken);
        Assert.NotNull(createdBody);
        Assert.Equal(20, createdBody!.InitialPassword.Length);
        // No 0,1,I,l,O,o — the unambiguous alphabet (ADR-0010).
        Assert.Equal(-1, createdBody.InitialPassword.IndexOfAny(['0', '1', 'I', 'l', 'O', 'o']));

        using var primary = await LoginAsync(email, createdBody.InitialPassword);
        var me = await primary.GetFromJsonAsync<MeResponse>(Me, TestContext.Current.CancellationToken);
        Assert.NotNull(me);
        Assert.True(me!.MustChangePassword);
        Assert.Equal("user", me.Role);

        Assert.Equal(HttpStatusCode.Forbidden, (await primary.GetAsync(Vaults, TestContext.Current.CancellationToken)).StatusCode);
        using var putKeyring = new HttpRequestMessage(HttpMethod.Put, Keyring) { Content = JsonContent.Create(new { }) };
        Assert.Equal(HttpStatusCode.Forbidden, (await primary.SendAsync(putKeyring, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await primary.GetAsync(AdminUsers, TestContext.Current.CancellationToken)).StatusCode);

        // A second, independent session of the same account (e.g. a second tab) is affected the same way.
        using var secondary = await LoginAsync(email, createdBody.InitialPassword);
        Assert.Equal(HttpStatusCode.OK, (await secondary.GetAsync(Me, TestContext.Current.CancellationToken)).StatusCode);

        // Wrong current password: 400, not 401 — the session must stay valid so onUnauthorized never fires (K-2).
        var wrong = await primary.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest("definitely-not-it-9", "brand-new-password-1"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await primary.GetAsync(Me, TestContext.Current.CancellationToken)).StatusCode);

        var changed = await primary.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest(createdBody.InitialPassword, "brand-new-password-1"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await primary.GetAsync(Vaults, TestContext.Current.CancellationToken)).StatusCode);

        // Self-service change revokes only the *other* session; the one that made the change keeps working.
        Assert.Equal(HttpStatusCode.Unauthorized, (await secondary.GetAsync(Me, TestContext.Current.CancellationToken)).StatusCode);

        using var stale = factory.CreateApiClient();
        var staleLogin = await stale.PostAsJsonAsync(Login, new LoginRequest(ApiFactory.TenantSlug, email, createdBody.InitialPassword), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, staleLogin.StatusCode);

        using var fresh = factory.CreateApiClient();
        var freshLogin = await fresh.PostAsJsonAsync(Login, new LoginRequest(ApiFactory.TenantSlug, email, "brand-new-password-1"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, freshLogin.StatusCode);
    }

    [Fact]
    public async Task New_password_must_differ_and_be_at_least_12_characters()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var client = await factory.CreateAuthenticatedClientAsync($"picky-{Guid.NewGuid():N}@example.test");

        var tooShort = await client.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest(ApiFactory.Password, "short1234567"[..11]), TestContext.Current.CancellationToken); // gitleaks:allow — length-boundary fixture
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);

        var same = await client.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest(ApiFactory.Password, ApiFactory.Password), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, same.StatusCode);
    }

    private async Task<HttpClient> LoginAsync(string email, string password)
    {
        var client = factory.CreateApiClient();
        var response = await client.PostAsJsonAsync(Login, new LoginRequest(ApiFactory.TenantSlug, email, password), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return client;
    }
}

/// <summary>Own fixture: the shared failure budget (5) must not be consumed by other tests.</summary>
public sealed class PasswordChangeThrottleTests(AccountLockApiFactory factory) : IClassFixture<AccountLockApiFactory>
{
    private static readonly Uri Login = new("/api/v1/auth/login", UriKind.Relative);
    private static readonly Uri ChangePassword = new("/api/v1/auth/password", UriKind.Relative);

    [Fact]
    public async Task Repeated_wrong_current_password_hits_the_budget_shared_with_login()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var email = $"locked-{Guid.NewGuid():N}@example.test";
        using var client = await factory.CreateAuthenticatedClientAsync(email);

        for (var i = 0; i < 5; i += 1)
        {
            var response = await client.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest("wrong-current-password", "brand-new-password-1"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var limited = await client.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest("wrong-current-password", "brand-new-password-1"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);

        // Residual (SECURITY.md): the budget is shared with login, so it now also locks a correct login for the same account.
        using var fresh = factory.CreateApiClient();
        var login = await fresh.PostAsJsonAsync(Login, new LoginRequest(ApiFactory.TenantSlug, email, ApiFactory.Password), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, login.StatusCode);
    }
}
