using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Pwdmgr.Api.Secrets;
using Pwdmgr.Api.Vaults;
using Pwdmgr.Domain.Crypto;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Domain.Vaults;
using Pwdmgr.Infrastructure.Tests;

namespace Pwdmgr.Api.Tests;

/// <summary>ADR-0011: membership rows carry the role, wrapped keys carry the capability. Every route resolves both through <see cref="VaultAccess"/>.</summary>
public sealed class SharingTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly Uri Keyring = new("/api/v1/me/keyring", UriKind.Relative);
    private static readonly Uri Vaults = new("/api/v1/vaults", UriKind.Relative);

    private static string B64(int length, byte fill = 0x42) => Convert.ToBase64String(Enumerable.Repeat(fill, length).ToArray());

    private static KeyringDto ValidKeyring(byte fill) => new(1, new KdfParamsDto("argon2id", 65536, 3, 4), B64(16, fill), B64(32, fill), B64(76, fill));

    private static Uri MembersUri(Guid vaultId) => new($"/api/v1/vaults/{vaultId}/members", UriKind.Relative);

    private static Uri MemberUri(Guid vaultId, Guid userId) => new($"/api/v1/vaults/{vaultId}/members/{userId}", UriKind.Relative);

    private static readonly Uri Lookup = new("/api/v1/users/lookup", UriKind.Relative);

    private static Task<HttpResponseMessage> LookupAsync(HttpClient client, string email) => client.PostAsJsonAsync(Lookup, new UserLookupRequest(email), TestContext.Current.CancellationToken);

    private static Uri SecretsUri(Guid vaultId) => new($"/api/v1/vaults/{vaultId}/secrets", UriKind.Relative);

    private static CreateSecretRequest NewSecret(byte fill) => new(Guid.NewGuid(), "password", B64(40, fill), B64(120, fill), B64(60, fill), B64(32, fill));

    /// <summary>A fresh, enrolled user of the fixture tenant; returns the client and their user id (looked up directly, mirroring how the other suites resolve the fixture's own <c>UserId</c>).</summary>
    private async Task<(HttpClient Client, Guid UserId)> NewMemberAsync(byte keyFill)
    {
        var email = $"user-{Guid.NewGuid():N}@example.test";
        var client = await factory.CreateAuthenticatedClientAsync(email);
        Assert.Equal(HttpStatusCode.Created, (await client.PutAsJsonAsync(Keyring, ValidKeyring(keyFill), TestContext.Current.CancellationToken)).StatusCode);
        await using var db = factory.CreateDbContext();
        var userId = await db.Users.IgnoreQueryFilters().Where(u => u.Email == email).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        return (client, userId);
    }

    private async Task<(HttpClient Client, Guid VaultId)> NewSharedVaultAsync()
    {
        var (owner, ownerId) = await NewMemberAsync(0x01);
        var created = await owner.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "shared", B64(40), B64(92)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var vault = await created.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken);
        return (owner, vault!.Id);
    }

    [Fact]
    public async Task Owner_shares_a_vault_and_roles_are_enforced_on_every_secret_route()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (alice, aliceId) = await NewMemberAsync(0x01);
        var createdVault = await alice.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "shared", B64(40), B64(92)), TestContext.Current.CancellationToken);
        var vault = (await createdVault.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken))!;

        var (bob, bobId) = await NewMemberAsync(0x02);
        var lookupResponse = await LookupAsync(alice, GetEmail(bobId));
        Assert.Equal(HttpStatusCode.OK, lookupResponse.StatusCode);
        var lookup = await lookupResponse.Content.ReadFromJsonAsync<UserLookupDto>(TestContext.Current.CancellationToken);
        Assert.Equal(bobId, lookup!.UserId);

        var addBob = await alice.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(bobId, "editor", B64(92, 0x0b)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, addBob.StatusCode);

        var bobsVaults = await bob.GetFromJsonAsync<List<VaultDto>>(Vaults, TestContext.Current.CancellationToken);
        var bobsCopy = Assert.Single(bobsVaults!, v => v.Id == vault.Id);
        Assert.Equal("editor", bobsCopy.Role);
        Assert.Equal(B64(92, 0x0b), bobsCopy.WrappedVaultKey);

        // Alice's own list is unaffected by bob joining.
        var alicesVaults = await alice.GetFromJsonAsync<List<VaultDto>>(Vaults, TestContext.Current.CancellationToken);
        Assert.Contains(alicesVaults!, v => v.Id == vault.Id && v.Role == "owner");

        // Editor can write.
        var bobsSecret = await bob.PostAsJsonAsync(SecretsUri(vault.Id), NewSecret(0x10), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, bobsSecret.StatusCode);

        // Carol joins as Viewer: reads work, writes are 403 (member, but role too weak).
        var (carol, carolId) = await NewMemberAsync(0x03);
        Assert.Equal(HttpStatusCode.Created, (await alice.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(carolId, "viewer", B64(92, 0x0c)), TestContext.Current.CancellationToken)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await carol.GetAsync(SecretsUri(vault.Id), TestContext.Current.CancellationToken)).StatusCode);
        var secretId = (await bobsSecret.Content.ReadFromJsonAsync<SecretVersionDto>(TestContext.Current.CancellationToken))!.SecretId;
        Assert.Equal(HttpStatusCode.OK, (await carol.GetAsync(new Uri($"/api/v1/secrets/{secretId}/versions/latest", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode);

        var viewerWrite = await carol.PostAsJsonAsync(SecretsUri(vault.Id), NewSecret(0x11), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, viewerWrite.StatusCode);
        var viewerNewVersion = await carol.PostAsJsonAsync(new Uri($"/api/v1/secrets/{secretId}/versions", UriKind.Relative), new NewVersionRequest(2, B64(130, 0x20), B64(60, 0x20), B64(32, 0x20)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, viewerNewVersion.StatusCode);
        var viewerDelete = await carol.DeleteAsync(new Uri($"/api/v1/secrets/{secretId}", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, viewerDelete.StatusCode);

        // Promote Carol to Editor: her write now succeeds.
        var promote = await alice.PatchAsJsonAsync(MemberUri(vault.Id, carolId), new UpdateMemberRoleRequest("editor"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        var promoted = await promote.Content.ReadFromJsonAsync<VaultMemberDto>(TestContext.Current.CancellationToken);
        Assert.Equal("editor", promoted!.Role);
        Assert.Equal(HttpStatusCode.Created, (await carol.PostAsJsonAsync(SecretsUri(vault.Id), NewSecret(0x12), TestContext.Current.CancellationToken)).StatusCode);

        // Any member can list who else has access.
        var members = await bob.GetFromJsonAsync<List<VaultMemberDto>>(MembersUri(vault.Id), TestContext.Current.CancellationToken);
        Assert.Equal(3, members!.Count);
        Assert.Contains(members, m => m.UserId == aliceId && m.Role == "owner");
        Assert.Contains(members, m => m.UserId == bobId && m.Role == "editor");
        Assert.Contains(members, m => m.UserId == carolId && m.Role == "editor");
    }

    [Fact]
    public async Task Non_member_gets_404_on_every_vault_member_and_secret_route()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (owner, ownerId) = await NewMemberAsync(0x21);
        var created = await owner.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "shared", B64(40), B64(92)), TestContext.Current.CancellationToken);
        var vault = (await created.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken))!;
        var ownerSecret = await owner.PostAsJsonAsync(SecretsUri(vault.Id), NewSecret(0x22), TestContext.Current.CancellationToken);
        var secretId = (await ownerSecret.Content.ReadFromJsonAsync<SecretVersionDto>(TestContext.Current.CancellationToken))!.SecretId;

        var (outsider, _) = await NewMemberAsync(0x23);

        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(SecretsUri(vault.Id), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsJsonAsync(SecretsUri(vault.Id), NewSecret(0x24), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(new Uri($"/api/v1/secrets/{secretId}/versions/latest", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.DeleteAsync(new Uri($"/api/v1/secrets/{secretId}", UriKind.Relative), TestContext.Current.CancellationToken)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(MembersUri(vault.Id), TestContext.Current.CancellationToken)).StatusCode);
        // A non-member can never add anyone (not even themselves as some other recipient) — use the owner's id so the "self as recipient" validation does not mask the membership check.
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(ownerId, "editor", B64(92)), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PatchAsJsonAsync(MemberUri(vault.Id, ownerId), new UpdateMemberRoleRequest("viewer"), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.DeleteAsync(MemberUri(vault.Id, ownerId), TestContext.Current.CancellationToken)).StatusCode);
    }

    /// <summary>
    /// P12-07: a <c>TenantAdmin</c> grants no vault access by itself (<see cref="VaultAccess"/>
    /// never special-cases the role) — the fixture's own user (Alice) is a <c>TenantAdmin</c>
    /// (see <see cref="ApiFactory"/>) and never joins bob's vault in this test, so she must get
    /// exactly the same 404 a plain non-member would on every membership and secret route.
    /// </summary>
    [Fact]
    public async Task Tenant_admin_without_membership_gets_404()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (bob, bobId) = await NewMemberAsync(0x25);
        var created = await bob.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "shared", B64(40), B64(92)), TestContext.Current.CancellationToken);
        var vault = (await created.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken))!;
        var bobsSecret = await bob.PostAsJsonAsync(SecretsUri(vault.Id), NewSecret(0x26), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, bobsSecret.StatusCode);

        using var tenantAdmin = await factory.CreateAuthenticatedClientAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await tenantAdmin.GetAsync(SecretsUri(vault.Id), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenantAdmin.PostAsJsonAsync(SecretsUri(vault.Id), NewSecret(0x27), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenantAdmin.GetAsync(MembersUri(vault.Id), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenantAdmin.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(bobId, "editor", B64(92)), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await tenantAdmin.DeleteAsync(MemberUri(vault.Id, bobId), TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Personal_vaults_cannot_be_shared()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (owner, _) = await NewMemberAsync(0x30);
        var created = await owner.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "personal", B64(40), B64(92)), TestContext.Current.CancellationToken);
        var vault = (await created.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken))!;

        var (_, bobId) = await NewMemberAsync(0x31);
        var response = await owner.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(bobId, "editor", B64(92)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Add_member_validation_covers_self_role_keyring_and_tenant()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (owner, vaultId) = await NewSharedVaultAsync();
        await using var ownerDb = factory.CreateDbContext();
        // The owner is whoever created the vault; NewSharedVaultAsync only hands back the client and vault id.
        var ownerId = await ownerDb.VaultMembers.IgnoreQueryFilters().Where(m => m.VaultId == vaultId).Select(m => m.UserId).SingleAsync(TestContext.Current.CancellationToken);

        // Self as recipient.
        var self = await owner.PostAsJsonAsync(MembersUri(vaultId), new AddMemberRequest(ownerId, "editor", B64(92)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);

        // Invalid role name.
        var (_, bobId) = await NewMemberAsync(0x41);
        var badRole = await owner.PostAsJsonAsync(MembersUri(vaultId), new AddMemberRequest(bobId, "admin", B64(92)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badRole.StatusCode);

        // Recipient without a keyring.
        var noKeyringEmail = $"user-{Guid.NewGuid():N}@example.test";
        await factory.CreateAuthenticatedClientAsync(noKeyringEmail);
        await using var db1 = factory.CreateDbContext();
        var noKeyringId = await db1.Users.IgnoreQueryFilters().Where(u => u.Email == noKeyringEmail).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(MembersUri(vaultId), new AddMemberRequest(noKeyringId, "editor", B64(92)), TestContext.Current.CancellationToken)).StatusCode);

        // Recipient in another tenant.
        var (_, foreignEmail) = await factory.CreateTenantWithUserAsync();
        await using var db2 = factory.CreateDbContext();
        var foreignId = await db2.Users.IgnoreQueryFilters().Where(u => u.Email == foreignEmail).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync(MembersUri(vaultId), new AddMemberRequest(foreignId, "editor", B64(92)), TestContext.Current.CancellationToken)).StatusCode);

        // Duplicate membership.
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(MembersUri(vaultId), new AddMemberRequest(bobId, "editor", B64(92)), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync(MembersUri(vaultId), new AddMemberRequest(bobId, "viewer", B64(92)), TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Lookup_is_an_exact_case_insensitive_match_only()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (owner, _) = await NewMemberAsync(0x50);
        var email = $"Ali-{Guid.NewGuid():N}@Example.Test";
        var client = await factory.CreateAuthenticatedClientAsync(email);
        Assert.Equal(HttpStatusCode.Created, (await client.PutAsJsonAsync(Keyring, ValidKeyring(0x51), TestContext.Current.CancellationToken)).StatusCode);

        var exactDifferentCase = await LookupAsync(owner, email.ToUpperInvariant());
        Assert.Equal(HttpStatusCode.OK, exactDifferentCase.StatusCode);

        var prefix = await LookupAsync(owner, email[..5]);
        Assert.Equal(HttpStatusCode.NotFound, prefix.StatusCode);

        var unknown = await LookupAsync(owner, $"nobody-{Guid.NewGuid():N}@example.test");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Member_can_leave_and_owner_can_remove_a_member_revoking_their_wrapped_key()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (owner, _) = await NewMemberAsync(0x60);
        var created = await owner.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "shared", B64(40), B64(92)), TestContext.Current.CancellationToken);
        var vault = (await created.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken))!;

        var (bob, bobId) = await NewMemberAsync(0x61);
        var (carol, carolId) = await NewMemberAsync(0x62);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(bobId, "editor", B64(92)), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(carolId, "viewer", B64(92)), TestContext.Current.CancellationToken)).StatusCode);

        // Bob leaves on his own.
        Assert.Equal(HttpStatusCode.NoContent, (await bob.DeleteAsync(MemberUri(vault.Id, bobId), TestContext.Current.CancellationToken)).StatusCode);
        var bobsVaults = await bob.GetFromJsonAsync<List<VaultDto>>(Vaults, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(bobsVaults!, v => v.Id == vault.Id);
        await using (var db = factory.CreateDbContext())
        {
            Assert.False(await db.WrappedKeys.IgnoreQueryFilters().AnyAsync(w => w.ResourceId == vault.Id && w.RecipientId == bobId, TestContext.Current.CancellationToken));
        }

        // Owner removes Carol.
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(MemberUri(vault.Id, carolId), TestContext.Current.CancellationToken)).StatusCode);
        var carolsVaults = await carol.GetFromJsonAsync<List<VaultDto>>(Vaults, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(carolsVaults!, v => v.Id == vault.Id);
        await using (var db = factory.CreateDbContext())
        {
            Assert.False(await db.WrappedKeys.IgnoreQueryFilters().AnyAsync(w => w.ResourceId == vault.Id && w.RecipientId == carolId, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task Last_owner_cannot_be_demoted_or_removed()
    {
        PostgresDatabase.SkipUnlessConfigured();
        var (owner, ownerId) = await NewMemberAsync(0x70);
        var created = await owner.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "shared", B64(40), B64(92)), TestContext.Current.CancellationToken);
        var vault = (await created.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken))!;

        var demoteSelf = await owner.PatchAsJsonAsync(MemberUri(vault.Id, ownerId), new UpdateMemberRoleRequest("editor"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, demoteSelf.StatusCode);
        var removeSelf = await owner.DeleteAsync(MemberUri(vault.Id, ownerId), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, removeSelf.StatusCode);

        // A second owner makes both possible.
        var (_, bobId) = await NewMemberAsync(0x71);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(bobId, "owner", B64(92)), TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PatchAsJsonAsync(MemberUri(vault.Id, ownerId), new UpdateMemberRoleRequest("editor"), TestContext.Current.CancellationToken)).StatusCode);
    }

    private string GetEmail(Guid userId)
    {
        using var db = factory.CreateDbContext();
        return db.Users.IgnoreQueryFilters().Single(u => u.Id == userId).Email;
    }
}

/// <summary>
/// Own fixture: repeatedly drives fresh shared vaults into a real last-owner race
/// (<see cref="VaultMemberEndpoints.LockVaultAsync"/>), so a crash or a leftover ownerless vault
/// from a failed iteration must not leak into <see cref="SharingTests"/>, which assumes every
/// vault it inspects stays exactly as the test that created it left it.
/// </summary>
[Collection(RaceCollection.Name)]
public sealed class VaultMemberRaceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private const int Iterations = 10;

    private static readonly Uri Keyring = new("/api/v1/me/keyring", UriKind.Relative);
    private static readonly Uri Vaults = new("/api/v1/vaults", UriKind.Relative);

    private static string B64(int length, byte fill = 0x42) => Convert.ToBase64String(Enumerable.Repeat(fill, length).ToArray());

    private static KeyringDto ValidKeyring(byte fill) => new(1, new KdfParamsDto("argon2id", 65536, 3, 4), B64(16, fill), B64(32, fill), B64(76, fill));

    private static Uri MembersUri(Guid vaultId) => new($"/api/v1/vaults/{vaultId}/members", UriKind.Relative);

    private static Uri MemberUri(Guid vaultId, Guid userId) => new($"/api/v1/vaults/{vaultId}/members/{userId}", UriKind.Relative);

    private async Task<(HttpClient Client, Guid UserId)> NewMemberAsync(byte keyFill)
    {
        var email = $"user-{Guid.NewGuid():N}@example.test";
        var client = await factory.CreateAuthenticatedClientAsync(email);
        Assert.Equal(HttpStatusCode.Created, (await client.PutAsJsonAsync(Keyring, ValidKeyring(keyFill), TestContext.Current.CancellationToken)).StatusCode);
        await using var db = factory.CreateDbContext();
        var userId = await db.Users.IgnoreQueryFilters().Where(u => u.Email == email).Select(u => u.Id).SingleAsync(TestContext.Current.CancellationToken);
        return (client, userId);
    }

    private async Task<(HttpClient Owner, Guid OwnerId, HttpClient Second, Guid SecondId, Guid VaultId)> TwoOwnerVaultAsync(byte fillA, byte fillB)
    {
        var (owner, ownerId) = await NewMemberAsync(fillA);
        var created = await owner.PostAsJsonAsync(Vaults, new CreateVaultRequest(Guid.NewGuid(), "shared", B64(40), B64(92)), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var vault = (await created.Content.ReadFromJsonAsync<VaultDto>(TestContext.Current.CancellationToken))!;
        var (second, secondId) = await NewMemberAsync(fillB);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync(MembersUri(vault.Id), new AddMemberRequest(secondId, "owner", B64(92)), TestContext.Current.CancellationToken)).StatusCode);
        return (owner, ownerId, second, secondId, vault.Id);
    }

    /// <summary>DELETE /members/{owner} by each of two owners against the other, at the same time: <see cref="VaultMemberEndpoints.LockVaultAsync"/> is the only thing serializing the "another owner exists" check against the concurrent removal — without it both requests can observe the pre-race owner count and both succeed.</summary>
    [Fact]
    public async Task Two_owners_removing_each_other_concurrently_never_leaves_the_vault_ownerless()
    {
        PostgresDatabase.SkipUnlessConfigured();
        for (var i = 0; i < Iterations; i += 1)
        {
            var (owner, ownerId, second, secondId, vaultId) = await TwoOwnerVaultAsync((byte)(0x01 + i), (byte)(0x41 + i));

            var ownerRemovesSecond = owner.DeleteAsync(MemberUri(vaultId, secondId), TestContext.Current.CancellationToken);
            var secondRemovesOwner = second.DeleteAsync(MemberUri(vaultId, ownerId), TestContext.Current.CancellationToken);
            await Task.WhenAll(ownerRemovesSecond, secondRemovesOwner);

            var codes = new[] { ownerRemovesSecond.Result.StatusCode, secondRemovesOwner.Result.StatusCode };
            // Exactly one write wins. The loser is refused either at the guard (409, both callers
            // still privileged when it ran) or earlier, because the winner's commit already
            // stripped the loser's role (403) or revoked its session (401, disable). Without the
            // advisory lock both would succeed — that is the red case.
            Assert.Equal(1, codes.Count(c => c == HttpStatusCode.NoContent));
            Assert.Contains(codes.Single(c => c != HttpStatusCode.NoContent), new[] { HttpStatusCode.Conflict, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });

            await using var db = factory.CreateDbContext();
            var owners = await db.VaultMembers.IgnoreQueryFilters().CountAsync(m => m.VaultId == vaultId && m.Role == VaultRole.Owner, TestContext.Current.CancellationToken);
            Assert.True(owners >= 1, $"iteration {i}: {owners} owners remained after concurrent removal");
        }
    }

    /// <summary>Same race, PATCH demotion instead of DELETE: two owners demoting each other to Editor at the same time must never both succeed.</summary>
    [Fact]
    public async Task Two_owners_demoting_each_other_concurrently_never_leaves_the_vault_without_an_owner()
    {
        PostgresDatabase.SkipUnlessConfigured();
        for (var i = 0; i < Iterations; i += 1)
        {
            var (owner, ownerId, second, secondId, vaultId) = await TwoOwnerVaultAsync((byte)(0x81 + i), (byte)(0xA1 + i));

            var ownerDemotesSecond = owner.PatchAsJsonAsync(MemberUri(vaultId, secondId), new UpdateMemberRoleRequest("editor"), TestContext.Current.CancellationToken);
            var secondDemotesOwner = second.PatchAsJsonAsync(MemberUri(vaultId, ownerId), new UpdateMemberRoleRequest("editor"), TestContext.Current.CancellationToken);
            await Task.WhenAll(ownerDemotesSecond, secondDemotesOwner);

            var codes = new[] { ownerDemotesSecond.Result.StatusCode, secondDemotesOwner.Result.StatusCode };
            // Exactly one write wins. The loser is refused either at the guard (409, both callers
            // still privileged when it ran) or earlier, because the winner's commit already
            // stripped the loser's role (403) or revoked its session (401, disable). Without the
            // advisory lock both would succeed — that is the red case.
            Assert.Equal(1, codes.Count(c => c == HttpStatusCode.OK));
            Assert.Contains(codes.Single(c => c != HttpStatusCode.OK), new[] { HttpStatusCode.Conflict, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });

            await using var db = factory.CreateDbContext();
            var owners = await db.VaultMembers.IgnoreQueryFilters().CountAsync(m => m.VaultId == vaultId && m.Role == VaultRole.Owner, TestContext.Current.CancellationToken);
            Assert.True(owners >= 1, $"iteration {i}: {owners} owners remained after concurrent demotion");
        }
    }
}
