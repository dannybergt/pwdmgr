using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Pwdmgr.Infrastructure.Tests;

/// <summary>
/// Up/down through the <c>UserRoles</c> migration (ADR-0010) specifically — kept separate from
/// <see cref="MigrationTests"/> (which owns the full table list, shared with slice #12's
/// <c>VaultMembers</c> migration) because this migration adds columns, not tables, so the table
/// list there is unaffected and does not need editing here.
/// </summary>
public sealed class UserRolesMigrationTests(PostgresDatabase db) : IClassFixture<PostgresDatabase>
{
    [Fact]
    public async Task Existing_rows_default_to_role_user_and_no_pending_change()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var context = db.CreateContext();
        var migrator = context.GetService<IMigrator>();

        // One migration short of UserRoles: insert a user + credential the way pre-ADR-0010 code would, with no role/must_change_password columns yet.
        await migrator.MigrateAsync("IntegrityConstraints", TestContext.Current.CancellationToken);

        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            await using var insertTenant = new NpgsqlCommand(
                "INSERT INTO tenants (id, slug, display_name, status, created_at) VALUES (@id, @slug, 't', 1, now())", connection);
            insertTenant.Parameters.AddWithValue("id", tenantId);
            insertTenant.Parameters.AddWithValue("slug", $"t-{Guid.NewGuid():N}");
            await insertTenant.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

            await using var insertUser = new NpgsqlCommand(
                "INSERT INTO users (id, tenant_id, source, external_id, email, display_name, status, created_at) VALUES (@id, @tenant, 1, NULL, @email, 'pre-existing', 1, now())", connection);
            insertUser.Parameters.AddWithValue("id", userId);
            insertUser.Parameters.AddWithValue("tenant", tenantId);
            insertUser.Parameters.AddWithValue("email", $"{Guid.NewGuid():N}@example.test");
            await insertUser.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

            await using var insertCredential = new NpgsqlCommand(
                "INSERT INTO local_credentials (id, tenant_id, user_id, password_hash, pepper_version, created_at) VALUES (@id, @tenant, @user, 'placeholder', 0, now())", connection);
            insertCredential.Parameters.AddWithValue("id", Guid.NewGuid());
            insertCredential.Parameters.AddWithValue("tenant", tenantId);
            insertCredential.Parameters.AddWithValue("user", userId);
            await insertCredential.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await migrator.MigrateAsync("UserRoles", TestContext.Current.CancellationToken);
        Assert.DoesNotContain(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken), m => m.EndsWith("_UserRoles", StringComparison.Ordinal));

        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            await using var selectRole = new NpgsqlCommand("SELECT role FROM users WHERE id = @id", connection);
            selectRole.Parameters.AddWithValue("id", userId);
            Assert.Equal(1, (int)(await selectRole.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);

            await using var selectFlag = new NpgsqlCommand("SELECT must_change_password FROM local_credentials WHERE user_id = @id", connection);
            selectFlag.Parameters.AddWithValue("id", userId);
            Assert.False((bool)(await selectFlag.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        }

        // A row outside {1,2} is rejected by the check constraint — proves it exists, not just the column.
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var badRole = new NpgsqlCommand("UPDATE users SET role = 3 WHERE id = @id", connection);
            badRole.Parameters.AddWithValue("id", userId);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => badRole.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
            Assert.Equal("23514", ex.SqlState); // check_violation
        }
    }

    [Fact]
    public async Task Down_drops_both_columns_and_forward_again_succeeds()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var migrator = context.GetService<IMigrator>();
        await migrator.MigrateAsync("IntegrityConstraints", TestContext.Current.CancellationToken);

        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            await using var checkRole = new NpgsqlCommand(
                "SELECT count(*) FROM information_schema.columns WHERE table_name = 'users' AND column_name = 'role'", connection);
            Assert.Equal(0L, (long)(await checkRole.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);

            await using var checkFlag = new NpgsqlCommand(
                "SELECT count(*) FROM information_schema.columns WHERE table_name = 'local_credentials' AND column_name = 'must_change_password'", connection);
            Assert.Equal(0L, (long)(await checkFlag.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        }

        // Forward again after the rollback must succeed (Constitution §9).
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken));
    }
}
