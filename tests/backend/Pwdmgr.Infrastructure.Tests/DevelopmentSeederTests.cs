using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Pwdmgr.Infrastructure.Auth;

namespace Pwdmgr.Infrastructure.Tests;

/// <summary>
/// <see cref="DevelopmentSeeder"/> promoting a pre-ADR-0010 seed user in place (see the comment
/// on <c>DevelopmentSeeder.SeedAsync</c>): a stack that only ever ran the dev seed had a user row
/// with <c>role = 1</c> (the default before the column existed) once <c>UserRoles</c> added the
/// column. Own throw-away database per test, like <see cref="BootstrapTests"/>, because the
/// precondition — "this exact tenant+e-mail exists with role 1" — must not depend on what else
/// ran first.
/// </summary>
public sealed class DevelopmentSeederTests
{
    private static string TestPassword(string suffix) => string.Join(' ', "correct", "horse", "battery", "staple", suffix);

    [Fact]
    public async Task Existing_seed_user_with_role_user_is_promoted_to_tenant_admin_second_run_is_a_no_op()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var db = new PostgresDatabase();
        await db.InitializeAsync();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var tenantSlug = $"seed-{Guid.NewGuid():N}"[..20];
        var adminEmail = $"{Guid.NewGuid():N}@dev.local";
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        // Pre-ADR-0010 shape: a seed user that predates the `role` column, now defaulted to 1
        // (User) by the migration — written directly, the way an old dev volume would already
        // have it, not through the provisioner (which always sets TenantAdmin for a new seed).
        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);

            await using var insertTenant = new NpgsqlCommand(
                "INSERT INTO tenants (id, slug, display_name, status, created_at) VALUES (@id, @slug, @name, 1, now())", connection);
            insertTenant.Parameters.AddWithValue("id", tenantId);
            insertTenant.Parameters.AddWithValue("slug", tenantSlug);
            insertTenant.Parameters.AddWithValue("name", "Development tenant");
            await insertTenant.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

            await using var insertUser = new NpgsqlCommand(
                "INSERT INTO users (id, tenant_id, source, external_id, email, display_name, status, role, created_at) VALUES (@id, @tenant, 1, NULL, @email, 'Dev Admin', 1, 1, now())", connection);
            insertUser.Parameters.AddWithValue("id", userId);
            insertUser.Parameters.AddWithValue("tenant", tenantId);
            insertUser.Parameters.AddWithValue("email", adminEmail);
            await insertUser.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

            await using var insertCredential = new NpgsqlCommand(
                "INSERT INTO local_credentials (id, tenant_id, user_id, password_hash, pepper_version, must_change_password, created_at) VALUES (@id, @tenant, @user, 'placeholder', 0, false, now())", connection);
            insertCredential.Parameters.AddWithValue("id", Guid.NewGuid());
            insertCredential.Parameters.AddWithValue("tenant", tenantId);
            insertCredential.Parameters.AddWithValue("user", userId);
            await insertCredential.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var options = Options.Create(new SeedOptions
        {
            Enabled = true,
            TenantSlug = tenantSlug,
            TenantDisplayName = "Development tenant",
            AdminEmail = adminEmail,
            AdminDisplayName = "Dev Admin", AdminPassword = TestPassword("seed")
        });

        var provisioner = new TenantProvisioner(context, new Argon2PasswordHasher());
        var logger = new ListLogger<DevelopmentSeeder>();
        var seeder = new DevelopmentSeeder(context, provisioner, options, logger);

        await seeder.SeedAsync(TestContext.Current.CancellationToken);

        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var selectRole = new NpgsqlCommand("SELECT role FROM users WHERE id = @id", connection);
            selectRole.Parameters.AddWithValue("id", userId);
            Assert.Equal(2, (int)(await selectRole.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        }

        Assert.Equal(1, await context.Tenants.IgnoreQueryFilters().CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await context.Users.IgnoreQueryFilters().CountAsync(TestContext.Current.CancellationToken));

        // Second run: tenant + user already exist and role is already TenantAdmin — no second tenant, no second user, no throw.
        await seeder.SeedAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, await context.Tenants.IgnoreQueryFilters().CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await context.Users.IgnoreQueryFilters().CountAsync(TestContext.Current.CancellationToken));

        await using (var connection = new NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var selectRole = new NpgsqlCommand("SELECT role FROM users WHERE id = @id", connection);
            selectRole.Parameters.AddWithValue("id", userId);
            Assert.Equal(2, (int)(await selectRole.ExecuteScalarAsync(TestContext.Current.CancellationToken))!);
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
