using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Pwdmgr.Application.Auth;
using Pwdmgr.Infrastructure.Auth;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddPwdmgrInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Connection string 'Postgres' is not configured.");

        services.Configure<DatabaseOptions>(configuration.GetSection(DatabaseOptions.SectionName));
        services.Configure<SeedOptions>(configuration.GetSection(SeedOptions.SectionName));
        services.Configure<BootstrapOptions>(configuration.GetSection(BootstrapOptions.SectionName));

        services.AddDbContext<PwdmgrDbContext>(options => options
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention());

        services.AddHealthChecks()
            .AddDbContextCheck<PwdmgrDbContext>("postgres", tags: [HealthTags.Ready]);

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
        services.AddScoped<SessionService>();
        services.AddScoped<TenantProvisioner>();
        services.AddScoped<DevelopmentSeeder>();
        services.AddScoped<BootstrapSeeder>();
        services.AddHostedService<SessionPurgeService>();

        return services;
    }

    /// <summary>Applies pending migrations when <see cref="DatabaseOptions.MigrateOnStartup"/> is set, then the first-run bootstrap, then the dev seed when enabled in Development. Idempotent.</summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var options = scope.ServiceProvider.GetRequiredService<IOptions<DatabaseOptions>>().Value;
        if (options.MigrateOnStartup)
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<PwdmgrDbContext>();
            await dbContext.Database.MigrateAsync(cancellationToken);
        }

        // ADR-0010: bootstrap before the dev seed, and skip the seed when the bootstrap created a
        // tenant in this very start — the bootstrapping start is deterministic (one tenant); a
        // later restart with the seed still enabled adds the seed tenant (OPERATIONS.md says to
        // set SEED_ENABLED=false when bootstrapping the compose stack).
        var bootstrapped = await scope.ServiceProvider.GetRequiredService<BootstrapSeeder>().RunAsync(cancellationToken);

        var seed = scope.ServiceProvider.GetRequiredService<IOptions<SeedOptions>>().Value;
        var environment = scope.ServiceProvider.GetRequiredService<IHostEnvironment>();
        if (!bootstrapped && seed.Enabled && environment.IsDevelopment())
        {
            await scope.ServiceProvider.GetRequiredService<DevelopmentSeeder>().SeedAsync(cancellationToken);
        }
    }
}
