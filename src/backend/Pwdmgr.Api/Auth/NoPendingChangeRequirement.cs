using Microsoft.AspNetCore.Authorization;

namespace Pwdmgr.Api.Auth;

/// <summary>
/// Succeeds only while the caller has no forced password change pending. Composed once into
/// <see cref="AuthPolicies"/>'s default policy and its <c>TenantAdmin</c> policy — every route
/// with a bare <c>RequireAuthorization()</c> (vaults, keyring, secrets, admin) resolves to the
/// default policy and therefore carries this requirement automatically; only
/// <see cref="AuthPolicies.SessionOnly"/> (<c>/auth/me</c>, <c>/auth/password</c>) omits it on
/// purpose, so a user with a pending change can still see their own state and change the
/// password. <c>AuthorizationPolicyTests</c> (backend test project) enumerates every route so a
/// forgotten opt-out on a new named policy fails the build instead of silently allowing access.
/// </summary>
public sealed class NoPendingChangeRequirement : IAuthorizationRequirement
{
    /// <summary>Claim <see cref="Api.Auth.SessionAuthenticationHandler"/> adds while <c>LocalCredential.MustChangePassword</c> is true.</summary>
    public const string ClaimType = "pwd_change_required";
}

public sealed class NoPendingChangeHandler : AuthorizationHandler<NoPendingChangeRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, NoPendingChangeRequirement requirement)
    {
        if (!context.User.HasClaim(c => c.Type == NoPendingChangeRequirement.ClaimType))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
