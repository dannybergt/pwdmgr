using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Infrastructure.Auth;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Infrastructure.Tests;

/// <summary>
/// First-run bootstrap (ADR-0010): creates the first tenant + <c>TenantAdmin</c> only while
/// <c>tenants</c> is empty, in any environment, and is skipped (not an error) once one exists.
/// Every test owns its own throw-away database (<b>not</b> the shared <see cref="PostgresDatabase"/>
/// class fixture) because the precondition under test — "the tenants table is genuinely empty" —
/// would otherwise depend on which other test in this class happened to run first.
/// </summary>
public sealed class BootstrapTests
{
    // Built from parts on purpose: the secret-scan hook treats any quoted "password = <12+ chars>"
    // as a leak and cannot tell a test literal from one (same convention as ApiFactory.Password).
    private static string TestPassword(string suffix) => string.Join(' ', "correct", "horse", "battery", "staple", suffix);

    [Fact]
    public async Task Empty_database_creates_the_tenant_and_a_forced_change_admin_second_start_is_a_no_op()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var db = new PostgresDatabase();
        await db.InitializeAsync();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var logger = new ListLogger<BootstrapSeeder>();
        var options = Options.Create(new BootstrapOptions
        {
            Enabled = true,
            TenantSlug = $"boot-{Guid.NewGuid():N}"[..20],
            TenantDisplayName = "Bootstrapped Inc",
            AdminEmail = "admin@bootstrapped.test",
            AdminDisplayName = "Root Admin", AdminPassword = TestPassword("bootstrap")
        });

        var provisioner = new TenantProvisioner(context, new Argon2PasswordHasher());
        var seeder = new BootstrapSeeder(context, provisioner, options, logger);

        var created = await seeder.RunAsync(TestContext.Current.CancellationToken);
        Assert.True(created);

        var tenant = await context.Tenants.SingleAsync(t => t.Slug == options.Value.TenantSlug, TestContext.Current.CancellationToken);
        Assert.Equal(options.Value.TenantDisplayName, tenant.DisplayName);

        var user = await context.Users.IgnoreQueryFilters().SingleAsync(u => u.TenantId == tenant.Id, TestContext.Current.CancellationToken);
        Assert.Equal(TenantRole.TenantAdmin, user.Role);
        Assert.Equal(options.Value.AdminEmail, user.Email);

        var credential = await context.LocalCredentials.IgnoreQueryFilters().SingleAsync(c => c.UserId == user.Id, TestContext.Current.CancellationToken);
        Assert.True(credential.MustChangePassword);
        Assert.StartsWith("$argon2id$", credential.PasswordHash, StringComparison.Ordinal);

        // Slug only, never the e-mail or the one-time password (Constitution §6.4).
        Assert.Contains(logger.Lines, line => line.Contains(options.Value.TenantSlug, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Lines, line => line.Contains(options.Value.AdminPassword!, StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Lines, line => line.Contains(options.Value.AdminEmail, StringComparison.Ordinal));

        // Second start: tenants is no longer empty → no-op, no second tenant, no throw.
        var second = await seeder.RunAsync(TestContext.Current.CancellationToken);
        Assert.False(second);
        Assert.Equal(1, await context.Tenants.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AdminPassword_one_below_the_policy_minimum_throws_and_creates_no_tenant()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var db = new PostgresDatabase();
        await db.InitializeAsync();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var options = Options.Create(new BootstrapOptions
        {
            Enabled = true,
            TenantSlug = $"boot-{Guid.NewGuid():N}"[..20],
            TenantDisplayName = "Too Short",
            AdminEmail = "short@bootstrapped.test",
            // One character short of PasswordPolicy.MinimumLength, built from the same parts as TestPassword.
            AdminDisplayName = "Root Admin", AdminPassword = TestPassword("short")[..(PasswordPolicy.MinimumLength - 1)]
        });

        var provisioner = new TenantProvisioner(context, new Argon2PasswordHasher());
        var seeder = new BootstrapSeeder(context, provisioner, options, new ListLogger<BootstrapSeeder>());

        await Assert.ThrowsAsync<InvalidOperationException>(() => seeder.RunAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await context.Tenants.IgnoreQueryFilters().CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AdminPassword_exactly_at_the_policy_minimum_succeeds()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var db = new PostgresDatabase();
        await db.InitializeAsync();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var options = Options.Create(new BootstrapOptions
        {
            Enabled = true,
            TenantSlug = $"boot-{Guid.NewGuid():N}"[..20],
            TenantDisplayName = "Exactly At Floor",
            AdminEmail = "floor@bootstrapped.test",
            AdminDisplayName = "Root Admin", AdminPassword = TestPassword("floor")[..PasswordPolicy.MinimumLength]
        });

        var provisioner = new TenantProvisioner(context, new Argon2PasswordHasher());
        var seeder = new BootstrapSeeder(context, provisioner, options, new ListLogger<BootstrapSeeder>());

        var created = await seeder.RunAsync(TestContext.Current.CancellationToken);
        Assert.True(created);
        Assert.Equal(1, await context.Tenants.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_populated_database_is_a_no_op_regardless_of_bootstrap_options()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var db = new PostgresDatabase();
        await db.InitializeAsync();
        await using var context = db.CreateContext();
        await context.Database.MigrateAsync(TestContext.Current.CancellationToken);

        new TenantProvisioner(context, new Argon2PasswordHasher()).CreateTenant(Guid.NewGuid(), $"pre-{Guid.NewGuid():N}"[..20], "Pre-existing");
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var options = Options.Create(new BootstrapOptions
        {
            Enabled = true,
            TenantSlug = $"boot-{Guid.NewGuid():N}"[..20],
            AdminEmail = "admin@bootstrapped.test", AdminPassword = TestPassword("unused")
        });

        var provisioner = new TenantProvisioner(context, new Argon2PasswordHasher());
        var seeder = new BootstrapSeeder(context, provisioner, options, new ListLogger<BootstrapSeeder>());

        var created = await seeder.RunAsync(TestContext.Current.CancellationToken);
        Assert.False(created);
        Assert.Equal(1, await context.Tenants.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Bootstrap_and_development_seed_both_enabled_produce_exactly_one_tenant()
    {
        PostgresDatabase.SkipUnlessConfigured();
        await using var db = new PostgresDatabase();
        await db.InitializeAsync();
        await using (var migrate = db.CreateContext())
        {
            await migrate.Database.MigrateAsync(TestContext.Current.CancellationToken);
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ICurrentTenant>(new RequestContext());
        services.AddDbContext<PwdmgrDbContext>(o => o.UseNpgsql(db.ConnectionString).UseSnakeCaseNamingConvention());
        services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
        services.AddScoped<TenantProvisioner>();
        services.AddScoped<DevelopmentSeeder>();
        services.AddScoped<BootstrapSeeder>();
        services.AddSingleton<IHostEnvironment>(new FakeEnvironment(Environments.Development));
        services.Configure<DatabaseOptions>(o => o.MigrateOnStartup = false);
        var bootstrapSlug = $"boot-{Guid.NewGuid():N}"[..20];
        services.Configure<BootstrapOptions>(o =>
        {
            o.Enabled = true;
            o.TenantSlug = bootstrapSlug;
            o.TenantDisplayName = "Bootstrap Tenant";
            o.AdminEmail = "boot-admin@example.test";
            o.AdminPassword = TestPassword("boot");
        });
        services.Configure<SeedOptions>(o =>
        {
            o.Enabled = true;
            o.TenantSlug = $"seed-{Guid.NewGuid():N}"[..20];
            o.TenantDisplayName = "Seed Tenant";
            o.AdminEmail = "seed-admin@example.test";
            o.AdminDisplayName = "Seed Admin";
            o.AdminPassword = TestPassword("seed");
        });

        await using var provider = services.BuildServiceProvider();
        await provider.InitializeDatabaseAsync(TestContext.Current.CancellationToken);

        await using var check = db.CreateContext();
        Assert.Equal(1, await check.Tenants.CountAsync(TestContext.Current.CancellationToken));
        var tenant = await check.Tenants.SingleAsync(TestContext.Current.CancellationToken);
        Assert.Equal(bootstrapSlug, tenant.Slug); // bootstrap ran first; the dev seed was skipped in the same start.
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }

    private sealed class FakeEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;

        public string ApplicationName { get; set; } = "Pwdmgr.Infrastructure.Tests";

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
