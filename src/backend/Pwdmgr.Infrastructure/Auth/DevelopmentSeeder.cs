using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Infrastructure.Auth;

/// <summary>Creates the dev tenant and admin user once. Idempotent; never overwrites an existing password.</summary>
public sealed class DevelopmentSeeder(PwdmgrDbContext db, TenantProvisioner provisioner, IOptions<SeedOptions> options, ILogger<DevelopmentSeeder> logger)
{
    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        var seed = options.Value;
        if (string.IsNullOrEmpty(seed.AdminPassword))
        {
            throw new InvalidOperationException("Seed:Enabled is true but Seed:AdminPassword is not configured.");
        }

        var tenant = await db.Tenants.SingleOrDefaultAsync(t => t.Slug == seed.TenantSlug, cancellationToken);
        if (tenant is null)
        {
            tenant = provisioner.CreateTenant(Guid.NewGuid(), seed.TenantSlug, seed.TenantDisplayName);
        }

        var user = await db.Users.IgnoreQueryFilters()
            .SingleOrDefaultAsync(u => u.TenantId == tenant.Id && u.Email == seed.AdminEmail, cancellationToken);
        if (user is not null)
        {
            // ADR-0010 introduced roles after existing dev volumes already had this user; promote
            // it in place so a stack that only ever ran the seed still has one TenantAdmin.
            if (user.Role != TenantRole.TenantAdmin)
            {
                user.Role = TenantRole.TenantAdmin;
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Seed: promoted existing admin user in tenant {Slug} to TenantAdmin", seed.TenantSlug);
            }
            else
            {
                logger.LogInformation("Seed: tenant {Slug} and admin user already present", seed.TenantSlug);
            }

            return;
        }

        // No forced password change here on purpose: the e2e golden path and E2E_PASSWORD log
        // straight in with this account (unlike a bootstrap or admin-created user).
        provisioner.CreateLocalUser(tenant.Id, Guid.NewGuid(), seed.AdminEmail, seed.AdminDisplayName, TenantRole.TenantAdmin, seed.AdminPassword, mustChangePassword: false);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            // A second replica seeded first; the outcome is the same.
            logger.LogInformation("Seed: tenant {Slug} was created concurrently by another instance", seed.TenantSlug);
            return;
        }

        logger.LogInformation("Seed: created tenant {Slug} with one local admin user", seed.TenantSlug);
    }
}
