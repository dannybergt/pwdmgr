using Microsoft.AspNetCore.Authorization;
using Pwdmgr.Domain.Identity;

namespace Pwdmgr.Api.Auth;

/// <summary>
/// Composed authorization policies (ADR-0010). <see cref="SessionOnly"/> is authentication only;
/// the app's <b>default policy</b> — what a bare <c>RequireAuthorization()</c> resolves to, used
/// by every existing vault/keyring/secret route — adds <see cref="NoPendingChangeRequirement"/>;
/// <see cref="TenantAdmin"/> adds the role on top of that. Each named policy is built from
/// scratch (ASP.NET does not let a named policy "inherit" another) so the pending-change check
/// cannot be accidentally dropped by a route that only names <c>TenantAdmin</c>.
/// </summary>
public static class AuthPolicies
{
    /// <summary>Authenticated only, no pending-change check — <c>/auth/me</c> and <c>/auth/password</c> must stay reachable while a change is pending.</summary>
    public const string SessionOnly = "SessionOnly";

    /// <summary>Authenticated, no pending change, <see cref="TenantRole.TenantAdmin"/> role. Grants no vault access by itself.</summary>
    public const string TenantAdmin = "TenantAdmin";

    public static IServiceCollection AddPwdmgrAuthorization(this IServiceCollection services)
    {
        services.AddSingleton<IAuthorizationHandler, NoPendingChangeHandler>();
        services.AddAuthorizationBuilder()
            .AddPolicy(SessionOnly, policy => policy.RequireAuthenticatedUser())
            .AddPolicy(TenantAdmin, policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new NoPendingChangeRequirement())
                .RequireRole(nameof(TenantRole.TenantAdmin)))
            .SetDefaultPolicy(new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .AddRequirements(new NoPendingChangeRequirement())
                .Build());

        return services;
    }
}
