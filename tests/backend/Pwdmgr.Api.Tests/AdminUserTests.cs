using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Pwdmgr.Api.Admin;
using Pwdmgr.Api.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Infrastructure.Tests;

namespace Pwdmgr.Api.Tests;

/// <summary><c>/admin/users</c>: create, list, patch (status/role), password reset (ADR-0010).</summary>
public sealed class AdminUserTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly Uri Login = new("/api/v1/auth/login", UriKind.Relative);
    private static readonly Uri AdminUsers = new("/api/v1/admin/users", UriKind.Relative);
    private static readonly Uri ChangePassword = new("/api/v1/auth/password", UriKind.Relative);

    [Fact]
    public async Task Admin_creates_a_user_duplicate_email_in_any_case_is_409()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var email = $"Carol-{Guid.NewGuid():N}@Example.test";

        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email, "Carol", "user"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken);
        Assert.NotNull(body);
        Assert.Equal(20, body!.InitialPassword.Length);
        Assert.Equal("user", body.Role);

        var duplicate = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email.ToLowerInvariant(), "Carol Again", "user"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var invalidRole = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest($"dave-{Guid.NewGuid():N}@example.test", "Dave", "superuser"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalidRole.StatusCode);
    }

    [Fact]
    public async Task List_shows_the_new_user_without_a_keyring()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var email = $"erin-{Guid.NewGuid():N}@example.test";
        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email, "Erin", "user"), TestContext.Current.CancellationToken);
        var createdBody = (await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken))!;

        var list = await admin.GetFromJsonAsync<List<AdminUserDto>>(AdminUsers, TestContext.Current.CancellationToken);
        Assert.NotNull(list);
        var row = list!.Single(u => u.Id == createdBody.Id);
        Assert.Equal(email, row.Email);
        Assert.Equal("user", row.Role);
        Assert.Equal("active", row.Status);
        Assert.False(row.HasKeyring);
    }

    [Fact]
    public async Task Non_admin_gets_403_on_admin_routes()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var user = await factory.CreateAuthenticatedClientAsync($"frank-{Guid.NewGuid():N}@example.test");
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(AdminUsers, TestContext.Current.CancellationToken)).StatusCode);
        var attempt = await user.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest($"x-{Guid.NewGuid():N}@example.test", "X", "user"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, attempt.StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_patch_their_own_account_through_this_endpoint()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var response = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{factory.UserId}", UriKind.Relative), new PatchAdminUserRequest("disabled", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Patch_rejects_status_values_that_are_not_admin_settable()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var email = $"gina-{Guid.NewGuid():N}@example.test";
        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email, "Gina", "user"), TestContext.Current.CancellationToken);
        var id = (await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken))!.Id;

        var locked = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{id}", UriKind.Relative), new PatchAdminUserRequest("locked", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);

        var badRole = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{id}", UriKind.Relative), new PatchAdminUserRequest(null, "root"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badRole.StatusCode);

        var empty = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{id}", UriKind.Relative), new PatchAdminUserRequest(null, null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task Disable_then_reactivate_a_user_and_a_foreign_tenant_id_is_404()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var email = $"hank-{Guid.NewGuid():N}@example.test";
        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email, "Hank", "user"), TestContext.Current.CancellationToken);
        var id = (await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken))!.Id;

        var disabled = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{id}", UriKind.Relative), new PatchAdminUserRequest("disabled", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        var disabledBody = await disabled.Content.ReadFromJsonAsync<AdminUserDto>(TestContext.Current.CancellationToken);
        Assert.Equal("disabled", disabledBody!.Status);

        var reactivated = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{id}", UriKind.Relative), new PatchAdminUserRequest("active", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, reactivated.StatusCode);

        // A different tenant's admin never sees this id: the tenant query filter makes it 404, not 403.
        var (otherSlug, otherEmail) = await factory.CreateTenantWithUserAsync();
        await using (var db = factory.CreateDbContext())
        {
            await db.Users.IgnoreQueryFilters().Where(u => u.Email == otherEmail).ExecuteUpdateAsync(u => u.SetProperty(x => x.Role, TenantRole.TenantAdmin), TestContext.Current.CancellationToken);
        }

        using var otherAdmin = await LoginAsync(otherSlug, otherEmail, ApiFactory.Password);
        var foreign = await otherAdmin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{id}", UriKind.Relative), new PatchAdminUserRequest("disabled", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);

        var foreignList = await otherAdmin.GetFromJsonAsync<List<AdminUserDto>>(AdminUsers, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(foreignList!, u => u.Id == id);
    }

    [Fact]
    public async Task Disabling_a_user_revokes_every_session_and_reactivating_does_not_restore_them()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var email = $"bob-two-sessions-{Guid.NewGuid():N}@example.test";
        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email, "Bob", "user"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = (await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken))!;

        using var session1 = await LoginAsync(ApiFactory.TenantSlug, email, createdBody.InitialPassword);
        using var session2 = await LoginAsync(ApiFactory.TenantSlug, email, createdBody.InitialPassword);
        var me = new Uri("/api/v1/auth/me", UriKind.Relative);
        Assert.Equal(HttpStatusCode.OK, (await session1.GetAsync(me, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await session2.GetAsync(me, TestContext.Current.CancellationToken)).StatusCode);

        var disable = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{createdBody.Id}", UriKind.Relative), new PatchAdminUserRequest("disabled", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await session1.GetAsync(me, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await session2.GetAsync(me, TestContext.Current.CancellationToken)).StatusCode);

        var reactivate = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{createdBody.Id}", UriKind.Relative), new PatchAdminUserRequest("active", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, reactivate.StatusCode);

        // Both sessions predate the reactivation: they must stay dead — revoked, not merely
        // blocked by status — or a re-enable would silently resurrect a session an admin
        // believed dead (ResolveAsync only checks Status; revocation is what makes this permanent).
        Assert.Equal(HttpStatusCode.Unauthorized, (await session1.GetAsync(me, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await session2.GetAsync(me, TestContext.Current.CancellationToken)).StatusCode);

        // A brand-new login after reactivation works normally.
        using var freshLogin = await LoginAsync(ApiFactory.TenantSlug, email, createdBody.InitialPassword);
        Assert.Equal(HttpStatusCode.OK, (await freshLogin.GetAsync(me, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Create_rejects_an_invalid_email_and_trims_surrounding_whitespace_from_a_valid_one()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();

        var invalid = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest("not-an-email", "Nope", "user"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var rawEmail = $"  trim-{Guid.NewGuid():N}@example.test  ";
        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(rawEmail, "Trimmed", "user"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = (await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken))!;
        Assert.Equal(rawEmail.Trim(), body.Email);

        using var login = factory.CreateApiClient();
        var loginResponse = await login.PostAsJsonAsync(Login, new LoginRequest(ApiFactory.TenantSlug, rawEmail.Trim(), body.InitialPassword), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, loginResponse.StatusCode);
    }

    [Fact]
    public async Task Password_reset_revokes_every_session_forces_a_change_and_cannot_target_self_or_a_disabled_user()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var admin = await factory.CreateAuthenticatedClientAsync();
        var email = $"ivy-{Guid.NewGuid():N}@example.test";
        var created = await admin.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(email, "Ivy", "user"), TestContext.Current.CancellationToken);
        var createdBody = (await created.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken))!;

        // Ivy clears the forced change so we can prove the *reset* re-imposes it, not leftover state.
        using var ivy = await LoginAsync(ApiFactory.TenantSlug, email, createdBody.InitialPassword);
        var cleared = await ivy.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest(createdBody.InitialPassword, "ivys-first-choice-pw"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ivy.GetAsync(new Uri("/api/v1/auth/me", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode);

        var selfReset = await admin.PostAsync(new Uri($"/api/v1/admin/users/{factory.UserId}/password-reset", UriKind.Relative), null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, selfReset.StatusCode);

        var reset = await admin.PostAsync(new Uri($"/api/v1/admin/users/{createdBody.Id}/password-reset", UriKind.Relative), null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        var resetBody = await reset.Content.ReadFromJsonAsync<PasswordResetDto>(TestContext.Current.CancellationToken);
        Assert.NotNull(resetBody);
        Assert.Equal(20, resetBody!.NewPassword.Length);

        // The live session is dead immediately, and so is the password it was using.
        Assert.Equal(HttpStatusCode.Unauthorized, (await ivy.GetAsync(new Uri("/api/v1/auth/me", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode);
        using var oldLogin = factory.CreateApiClient();
        var oldLoginResponse = await oldLogin.PostAsJsonAsync(Login, new LoginRequest(ApiFactory.TenantSlug, email, "ivys-first-choice-pw"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, oldLoginResponse.StatusCode);

        using var afterReset = await LoginAsync(ApiFactory.TenantSlug, email, resetBody.NewPassword);
        var meAfterReset = await afterReset.GetFromJsonAsync<MeResponse>(new Uri("/api/v1/auth/me", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.True(meAfterReset!.MustChangePassword);

        var disable = await admin.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{createdBody.Id}", UriKind.Relative), new PatchAdminUserRequest("disabled", null), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        var resetDisabled = await admin.PostAsync(new Uri($"/api/v1/admin/users/{createdBody.Id}/password-reset", UriKind.Relative), null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, resetDisabled.StatusCode);
    }

    private async Task<HttpClient> LoginAsync(string tenantSlug, string email, string password)
    {
        var client = factory.CreateApiClient();
        var response = await client.PostAsJsonAsync(Login, new LoginRequest(tenantSlug, email, password), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return client;
    }
}

/// <summary>
/// Own fixture: this test deliberately drives the fixture's admin (Alice) into a real demote
/// race, so its outcome (one demotion wins, one loses) must not leak into <see cref="AdminUserTests"/>,
/// which assumes Alice stays a <c>TenantAdmin</c> for the lifetime of its shared fixture.
/// </summary>
[Collection(RaceCollection.Name)]
public sealed class AdminUserRaceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly Uri Login = new("/api/v1/auth/login", UriKind.Relative);
    private static readonly Uri AdminUsers = new("/api/v1/admin/users", UriKind.Relative);
    private static readonly Uri ChangePassword = new("/api/v1/auth/password", UriKind.Relative);

    [Fact]
    public async Task Two_admins_demoting_each_other_concurrently_only_one_succeeds_and_one_admin_remains()
    {
        PostgresDatabase.SkipUnlessConfigured();
        using var alice = await factory.CreateAuthenticatedClientAsync();
        var bobEmail = $"bob-{Guid.NewGuid():N}@example.test";
        var createdBob = await alice.PostAsJsonAsync(AdminUsers, new CreateAdminUserRequest(bobEmail, "Bob", "tenantAdmin"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createdBob.StatusCode);
        var bobDto = (await createdBob.Content.ReadFromJsonAsync<CreatedUserDto>(TestContext.Current.CancellationToken))!;

        // Bob must clear his own forced change before the TenantAdmin policy lets him in.
        using var bob = await LoginAsync(ApiFactory.TenantSlug, bobEmail, bobDto.InitialPassword);
        var bobChanged = await bob.PostAsJsonAsync(ChangePassword, new ChangePasswordRequest(bobDto.InitialPassword, "bobs-brand-new-password"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, bobChanged.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync(AdminUsers, TestContext.Current.CancellationToken)).StatusCode);

        var aliceDemotesBob = alice.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{bobDto.Id}", UriKind.Relative), new PatchAdminUserRequest(null, "user"), TestContext.Current.CancellationToken);
        var bobDemotesAlice = bob.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{factory.UserId}", UriKind.Relative), new PatchAdminUserRequest(null, "user"), TestContext.Current.CancellationToken);
        await Task.WhenAll(aliceDemotesBob, bobDemotesAlice);

        var codes = new[] { aliceDemotesBob.Result.StatusCode, bobDemotesAlice.Result.StatusCode };
        // Exactly one write wins. The loser is refused either at the guard (409, both callers
        // still privileged when it ran) or earlier, because the winner's commit already
        // stripped the loser's role (403) or revoked its session (401, disable). Without the
        // advisory lock both would succeed — that is the red case.
        Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
        Assert.Contains(codes.Single(c => c != HttpStatusCode.OK), new[] { HttpStatusCode.Conflict, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });

        await using var db = factory.CreateDbContext(factory.TenantId);
        var admins = await db.Users.CountAsync(u => u.Role == TenantRole.TenantAdmin && u.Status == UserStatus.Active, TestContext.Current.CancellationToken);
        Assert.Equal(1, admins);
    }

    private async Task<HttpClient> LoginAsync(string tenantSlug, string email, string password)
    {
        var client = factory.CreateApiClient();
        var response = await client.PostAsJsonAsync(Login, new LoginRequest(tenantSlug, email, password), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return client;
    }
}

/// <summary>
/// Own fixture, isolated from <see cref="AdminUserRaceTests"/>: covers the mixed disable+demote
/// TOCTOU path the reviewer flagged for slice #11. A concurrent "promote the target mid-patch"
/// scenario is not reproducible deterministically from outside (the target's role would have to
/// change between the two racing requests' own read and write, which requires controlling
/// statement timing inside the request pipeline); the reachable, deterministic equivalent that
/// exercises the same guard is two distinct admins removing each other's admin status by two
/// different actions (disable vs. demote) in the same tenant, each racing the other's read of
/// "how many other active admins are there".
/// </summary>
[Collection(RaceCollection.Name)]
public sealed class AdminPatchDisableRaceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Two_admins_disabling_and_demoting_each_other_concurrently_never_reaches_zero_active_admins()
    {
        PostgresDatabase.SkipUnlessConfigured();
        for (var i = 0; i < 10; i += 1)
        {
            var (slug, emailA) = await factory.CreateTenantWithUserAsync();
            var emailB = $"admin-b-{Guid.NewGuid():N}@example.test";
            using var clientB = await factory.CreateAuthenticatedClientAsync(emailB, slug);
            using var clientA = await factory.CreateAuthenticatedClientAsync(emailA, slug);

            Guid idA;
            Guid idB;
            Guid tenantId;
            await using (var db = factory.CreateDbContext())
            {
                var users = await db.Users.IgnoreQueryFilters()
                    .Where(u => u.Email == emailA || u.Email == emailB)
                    .ToListAsync(TestContext.Current.CancellationToken);
                foreach (var u in users)
                {
                    u.Role = TenantRole.TenantAdmin;
                }

                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
                idA = users.Single(u => u.Email == emailA).Id;
                idB = users.Single(u => u.Email == emailB).Id;
                tenantId = users[0].TenantId;
            }

            // A disables B; B demotes A — two admins, two different actions, each targeting the
            // other, never self (the endpoint already blocks self-patch separately).
            var aDisablesB = clientA.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{idB}", UriKind.Relative), new PatchAdminUserRequest("disabled", null), TestContext.Current.CancellationToken);
            var bDemotesA = clientB.PatchAsJsonAsync(new Uri($"/api/v1/admin/users/{idA}", UriKind.Relative), new PatchAdminUserRequest(null, "user"), TestContext.Current.CancellationToken);
            await Task.WhenAll(aDisablesB, bDemotesA);

            var codes = new[] { aDisablesB.Result.StatusCode, bDemotesA.Result.StatusCode };
            // Exactly one write wins. The loser is refused either at the guard (409, both callers
            // still privileged when it ran) or earlier, because the winner's commit already
            // stripped the loser's role (403) or revoked its session (401, disable). Without the
            // advisory lock both would succeed — that is the red case.
            Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
            Assert.Contains(codes.Single(c => c != HttpStatusCode.OK), new[] { HttpStatusCode.Conflict, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });

            await using var check = factory.CreateDbContext(tenantId);
            var activeAdmins = await check.Users.CountAsync(u => u.Role == TenantRole.TenantAdmin && u.Status == UserStatus.Active, TestContext.Current.CancellationToken);
            Assert.True(activeAdmins >= 1, $"iteration {i}: {activeAdmins} active admins remained");
        }
    }
}
