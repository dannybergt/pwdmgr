using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Pwdmgr.Api.Auth;

namespace Pwdmgr.Api.Tests;

/// <summary>
/// Enumerates every mapped <c>/api/v1</c> route through the real
/// <see cref="EndpointDataSource"/> and resolves its effective policy through
/// <see cref="IAuthorizationPolicyProvider"/> + <see cref="AuthorizationPolicy.CombineAsync"/> —
/// the same mechanism the authorization middleware itself uses, so a bare
/// <c>RequireAuthorization()</c> (empty policy name) resolves to the app's default policy instead
/// of being skipped. A new route that forgets to compose <see cref="NoPendingChangeRequirement"/>
/// (directly or via <see cref="AuthPolicies.TenantAdmin"/>) fails this test instead of shipping a
/// forced-change bypass (ADR-0010 K-1).
/// </summary>
public sealed class AuthorizationPolicyTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    /// <summary>The only routes allowed to carry no <see cref="NoPendingChangeRequirement"/>: two are fully anonymous, two use <see cref="AuthPolicies.SessionOnly"/> on purpose.</summary>
    private static readonly string[] ExpectedOptOuts =
    [
        "/api/v1/auth/login",
        "/api/v1/auth/logout",
        "/api/v1/auth/me",
        "/api/v1/auth/password",
        "/api/v1/platform/info"
    ];

    [Fact]
    public async Task Every_api_v1_route_carries_the_pending_change_requirement_except_the_documented_opt_outs()
    {
        // Touch the factory once so the host (and its EndpointDataSource) exists.
        using var warmup = factory.CreateApiClient();

        var dataSource = factory.Services.GetRequiredService<EndpointDataSource>();
        var policyProvider = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        var apiV1Endpoints = dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is { } text && text.StartsWith("/api/v1", StringComparison.Ordinal))
            .ToList();

        // A regression here (an empty list) would make every assertion below vacuously true.
        Assert.True(apiV1Endpoints.Count >= 10, $"expected at least 10 /api/v1 endpoints, found {apiV1Endpoints.Count}");

        var optedOut = new List<string>();
        foreach (var endpoint in apiV1Endpoints)
        {
            var authorizeData = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData);
            var carriesRequirement = policy?.Requirements.OfType<NoPendingChangeRequirement>().Any() ?? false;
            if (!carriesRequirement)
            {
                optedOut.Add(endpoint.RoutePattern.RawText!);
            }
        }

        var optedOutPaths = optedOut.Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(ExpectedOptOuts.OrderBy(x => x, StringComparer.Ordinal), optedOutPaths);
    }

    [Fact]
    public async Task SessionOnly_policy_has_no_pending_change_requirement_and_TenantAdmin_policy_has_both()
    {
        var provider = factory.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        var sessionOnly = await provider.GetPolicyAsync(AuthPolicies.SessionOnly);
        Assert.NotNull(sessionOnly);
        Assert.DoesNotContain(sessionOnly!.Requirements, r => r is NoPendingChangeRequirement);

        var tenantAdmin = await provider.GetPolicyAsync(AuthPolicies.TenantAdmin);
        Assert.NotNull(tenantAdmin);
        Assert.Contains(tenantAdmin!.Requirements, r => r is NoPendingChangeRequirement);
        Assert.Contains(tenantAdmin.Requirements, r => r is RolesAuthorizationRequirement req && req.AllowedRoles.Contains("TenantAdmin"));

        var defaultPolicy = await provider.GetDefaultPolicyAsync();
        Assert.Contains(defaultPolicy.Requirements, r => r is NoPendingChangeRequirement);
    }
}
