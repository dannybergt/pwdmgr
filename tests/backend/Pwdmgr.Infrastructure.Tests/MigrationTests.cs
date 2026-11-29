using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pwdmgr.Domain.Crypto;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Domain.Tenants;
using Pwdmgr.Domain.Vaults;

namespace Pwdmgr.Infrastructure.Tests;

public sealed class MigrationTests(PostgresDatabase db) : IClassFixture<PostgresDatabase>
{
    [Fact]
    public async Task Migrate_creates_identity_tables_and_is_idempotent()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var context = db.CreateContext();

        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
        var tables = await db.ListTablesAsync();

        Assert.Equal(["__EFMigrationsHistory", "local_credentials", "secret_versions", "secrets", "sessions", "tenants", "user_keyrings", "users", "vault_members", "vaults", "wrapped_keys"], tables);

        // Second run must be a no-op (Constitution §9 idempotence).
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(tables, await db.ListTablesAsync());
    }

    [Fact]
    public async Task Migration_rolls_back_to_empty_schema()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("0", TestContext.Current.CancellationToken);

        Assert.Equal(["__EFMigrationsHistory"], await db.ListTablesAsync());
        Assert.Empty(await context.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));

        // Forward again after rollback must succeed.
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
        Assert.Contains("users", await db.ListTablesAsync());
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>ADR-0011 backfill (A7): everyone who held a wrapped key for a vault — regardless of how many key versions — becomes exactly one Owner row; rolling back only drops the table, the wrapped keys that are the pre-#12 access rule stay untouched.</summary>
    [Fact]
    public async Task VaultMembers_migration_backfills_one_owner_row_per_recipient_and_down_leaves_wrapped_keys_intact()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var context = db.CreateContext();
        var migrator = context.GetService<IMigrator>();
        // One migration short of VaultMembers (UserRoles is its predecessor): the entities below
        // are inserted through EF, so the schema must already carry every column the model maps.
        await migrator.MigrateAsync("UserRoles", TestContext.Current.CancellationToken);

        var tenant = new Tenant { Id = Guid.NewGuid(), Slug = $"t-{Guid.NewGuid():N}", DisplayName = "t" };
        var user = new User { Id = Guid.NewGuid(), TenantId = tenant.Id, Source = UserSource.Local, Email = $"{Guid.NewGuid():N}@example.test", DisplayName = "u" };
        var vault = new Vault { Id = Guid.NewGuid(), TenantId = tenant.Id, Type = VaultType.Personal, NameCiphertext = Bytes(40), CryptoVersion = 1 };
        context.AddRange(tenant, user, vault);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // Two key versions for the same recipient: DISTINCT ON in the backfill must collapse them to one member row.
        context.WrappedKeys.AddRange(NewWrapped(tenant, vault, user, keyVersion: 1), NewWrapped(tenant, vault, user, keyVersion: 2));
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await migrator.MigrateAsync("VaultMembers", TestContext.Current.CancellationToken);

        var members = await context.VaultMembers.IgnoreQueryFilters().Where(m => m.VaultId == vault.Id).ToListAsync(TestContext.Current.CancellationToken);
        var member = Assert.Single(members);
        Assert.Equal(tenant.Id, member.TenantId);
        Assert.Equal(user.Id, member.UserId);
        Assert.Equal(VaultRole.Owner, member.Role);
        Assert.Equal(user.Id, member.GrantedBy);
        Assert.Null(member.UpdatedAt);

        await migrator.MigrateAsync("UserRoles", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("vault_members", await db.ListTablesAsync());
        Assert.Equal(2, await context.WrappedKeys.IgnoreQueryFilters().CountAsync(w => w.ResourceId == vault.Id, TestContext.Current.CancellationToken));

        // Forward again: the migration (and its backfill, tolerant of rows already present were any to remain) must still succeed.
        await migrator.MigrateAsync("VaultMembers", TestContext.Current.CancellationToken);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }

    private static byte[] Bytes(int n, byte fill = 1) => Enumerable.Repeat(fill, n).ToArray();

    private static WrappedKey NewWrapped(Tenant t, Vault v, User u, int keyVersion) => new()
    {
        Id = Guid.NewGuid(), TenantId = t.Id, ResourceType = WrappedKeyResourceType.Vault, ResourceId = v.Id,
        RecipientType = WrappedKeyRecipientType.User, RecipientId = u.Id, KeyVersion = keyVersion, CryptoVersion = 1, Ciphertext = Bytes(92)
    };
}
