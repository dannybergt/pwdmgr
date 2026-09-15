using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Domain.Tenants;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Infrastructure.Auth;

/// <summary>
/// One place that creates a tenant and a local user with a login credential (ADR-0010); used by
/// <see cref="DevelopmentSeeder"/>, <see cref="BootstrapSeeder"/> and the admin user endpoints so
/// the shape of "a local user" is defined exactly once. Adds to the change tracker only — the
/// caller controls the transaction and calls <c>SaveChangesAsync</c> (seeders react to a unique
/// violation on tenant slug/e-mail; the admin endpoint maps it to 409).
/// </summary>
public sealed class TenantProvisioner(PwdmgrDbContext db, IPasswordHasher hasher)
{
    public Tenant CreateTenant(Guid id, string slug, string displayName)
    {
        // Slug and e-mail are looked up by exact (citext) match on login and in the throttle key;
        // stray whitespace or case in the slug would create a second, unreachable identity.
        var tenant = new Tenant { Id = id, Slug = slug.Trim().ToLowerInvariant(), DisplayName = displayName.Trim() };
        db.Tenants.Add(tenant);
        return tenant;
    }

    /// <summary>Hashes <paramref name="password"/> behind the caller's verifier gate expectation — Argon2id costs ~64 MiB/~0.5 s, so call this only while holding <c>LoginThrottle.TryEnterVerifierGate</c>.</summary>
    public User CreateLocalUser(Guid tenantId, Guid userId, string email, string displayName, TenantRole role, string password, bool mustChangePassword)
    {
        var user = new User
        {
            Id = userId,
            TenantId = tenantId,
            Source = UserSource.Local,
            Email = email.Trim(),
            DisplayName = displayName.Trim(),
            Role = role
        };
        db.Users.Add(user);
        var credential = new LocalCredential
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            UserId = userId,
            PasswordHash = hasher.Hash(password),
        };
        credential.MustChangePassword = mustChangePassword;
        db.LocalCredentials.Add(credential);
        return user;
    }
}
