using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Infrastructure.Auth;

/// <summary>
/// Creates the first tenant + <c>TenantAdmin</c> of a deployment from <c>Bootstrap:*</c>
/// configuration (ADR-0010). Runs in any environment, but only while <c>tenants</c> is empty, so
/// a populated database is a no-op by construction — setting <c>BOOTSTRAP_*</c> after the first
/// tenant exists cannot create a second one or touch existing users.
/// </summary>
public sealed class BootstrapSeeder(PwdmgrDbContext db, TenantProvisioner provisioner, IOptions<BootstrapOptions> options, ILogger<BootstrapSeeder> logger)
{
    /// <returns>True when this call created the tenant, so the caller can skip the Development seed in the same start (deterministic when both are enabled).</returns>
    public async Task<bool> RunAsync(CancellationToken cancellationToken)
    {
        var bootstrap = options.Value;
        if (!bootstrap.Enabled)
        {
            return false;
        }

        if (await db.Tenants.IgnoreQueryFilters().AnyAsync(cancellationToken))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(bootstrap.TenantSlug) || string.IsNullOrWhiteSpace(bootstrap.AdminEmail) || string.IsNullOrEmpty(bootstrap.AdminPassword))
        {
            throw new InvalidOperationException("Bootstrap:Enabled is true but TenantSlug/AdminEmail/AdminPassword are not fully configured.");
        }

        // The bootstrap password is the only human-chosen password that is valid before its
        // owner has ever signed in — the forced change protects nothing if a guessable value
        // is taken over first. Same floor as POST /auth/password.
        if (bootstrap.AdminPassword.Length < PasswordPolicy.MinimumLength)
        {
            throw new InvalidOperationException($"Bootstrap:AdminPassword must be at least {PasswordPolicy.MinimumLength} characters.");
        }

        var tenant = provisioner.CreateTenant(Guid.NewGuid(), bootstrap.TenantSlug, string.IsNullOrWhiteSpace(bootstrap.TenantDisplayName) ? bootstrap.TenantSlug : bootstrap.TenantDisplayName);
        provisioner.CreateLocalUser(tenant.Id, Guid.NewGuid(), bootstrap.AdminEmail, bootstrap.AdminDisplayName, TenantRole.TenantAdmin, bootstrap.AdminPassword, mustChangePassword: true);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            // A second replica bootstrapped first; the outcome (one tenant, one admin) is the same.
            logger.LogInformation("Bootstrap: tenant {Slug} was created concurrently by another instance", bootstrap.TenantSlug);
            return false;
        }

        // Slug only — never the admin e-mail or the one-time password (Constitution §6.4).
        logger.LogInformation("Bootstrap: created tenant {Slug} with one local admin user", bootstrap.TenantSlug);
        return true;
    }
}
