using Pwdmgr.Infrastructure.Auth;

namespace Pwdmgr.Api.Auth;

/// <summary>
/// Security audit events (Constitution §6.4): outcome, tenant, ids and client address — never
/// the e-mail, password, token or cookie. Category <c>Pwdmgr.Audit.Auth</c> so operators can
/// route them separately.
/// </summary>
public static class AuditLog
{
    public static readonly EventId LoginEvent = new(1001, "Login");
    public static readonly EventId LogoutEvent = new(1002, "Logout");
    public static readonly EventId ResourceEvent = new(1010, "Resource");
    public static readonly EventId MembershipEvent = new(1011, "Membership");

    /// <summary>Keyring/vault/secret lifecycle: ids only, never names or contents.</summary>
    public static void Resource(ILogger logger, string action, Guid tenantId, Guid userId, Guid resourceId)
    {
        logger.LogInformation(ResourceEvent, "Resource action={Action} tenant={TenantId} user={UserId} resource={ResourceId}", action, tenantId, userId, resourceId);
    }

    /// <summary>
    /// Vault access grants, role changes and revocations: who granted what to whom on which
    /// vault — ids and the role only, never e-mail or names. Kept separate from
    /// <see cref="Resource"/> because a removed membership row cannot be resolved afterwards.
    /// </summary>
    public static void Membership(ILogger logger, string action, Guid tenantId, Guid actorUserId, Guid vaultId, Guid subjectUserId, string? role)
    {
        logger.LogInformation(MembershipEvent, "Membership action={Action} tenant={TenantId} actor={ActorUserId} vault={VaultId} subject={SubjectUserId} role={Role}",
            action, tenantId, actorUserId, vaultId, subjectUserId, role);
    }

    public static void Login(ILogger logger, string outcome, string tenantSlug, LoginResult? result, string client)
    {
        if (result is null)
        {
            logger.LogWarning(LoginEvent, "Login outcome={Outcome} tenantSlug={TenantSlug} client={Client}", outcome, tenantSlug, client);
        }
        else
        {
            logger.LogInformation(LoginEvent, "Login outcome={Outcome} tenant={TenantId} user={UserId} session={SessionId} client={Client}",
                outcome, result.TenantId, result.UserId, result.SessionId, client);
        }
    }
}
