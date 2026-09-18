using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Pwdmgr.Api.Auth;
using Pwdmgr.Infrastructure.Tests;

namespace Pwdmgr.Api.Tests;

/// <summary>
/// The client address the login throttle and the audit log see, with more than one proxy hop
/// (OPERATIONS.md "Behind an outer reverse proxy"). Traefik appends its own peer to a trusted
/// X-Forwarded-For, so behind an outer proxy the header reads "client, outer-proxy" — the
/// walk must cross every known hop and stop at the first unknown address. Observed through the
/// audit line, which is what an operator reads to check the setup.
/// </summary>
public sealed class ForwardedHeadersTests(OuterProxyApiFactory factory) : IClassFixture<OuterProxyApiFactory>
{
    private static readonly Uri Login = new("/api/v1/auth/login", UriKind.Relative);

    private async Task<string> ClientSeenForAsync(string peer, string? forwardedFor)
    {
        using var client = factory.CreateApiClient();
        var slug = $"fwd-{Guid.NewGuid():N}";
        using var request = new HttpRequestMessage(HttpMethod.Post, Login) { Content = JsonContent.Create(new LoginRequest(slug, "nobody@example.test", "wrong")) };
        request.Headers.Add(FakeRemoteIpStartupFilter.HeaderName, peer);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            // Traefik sets a single X-Forwarded-Proto regardless of the number of X-Forwarded-For hops.
            request.Headers.Add("X-Forwarded-Proto", "https");
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request, TestContext.Current.CancellationToken)).StatusCode);
        var line = factory.Logs.Single(l => l.Category == "Pwdmgr.Audit.Auth" && l.Message.Contains($"tenantSlug={slug} ", StringComparison.Ordinal));
        return line.Message[(line.Message.IndexOf("client=", StringComparison.Ordinal) + "client=".Length)..].Trim();
    }

    [Fact]
    public async Task Two_known_hops_yield_the_real_client_not_the_outer_proxy()
    {
        PostgresDatabase.SkipUnlessConfigured();
        // Inner proxy 10.0.0.2 is the peer; it appended the outer proxy 192.0.2.10 behind the client.
        Assert.Equal("203.0.113.9", await ClientSeenForAsync("10.0.0.2", "203.0.113.9, 192.0.2.10"));
    }

    [Fact]
    public async Task A_spoofed_entry_left_of_the_real_client_is_never_reached()
    {
        PostgresDatabase.SkipUnlessConfigured();
        // The client sent its own X-Forwarded-For; the outer proxy appended the true source. The
        // walk stops at 203.0.113.9 because a client is not a known proxy.
        Assert.Equal("203.0.113.9", await ClientSeenForAsync("10.0.0.2", "198.51.100.7, 203.0.113.9, 192.0.2.10"));
    }

    [Fact]
    public async Task One_hop_still_works_without_an_outer_proxy()
    {
        PostgresDatabase.SkipUnlessConfigured();
        Assert.Equal("203.0.113.9", await ClientSeenForAsync("10.0.0.2", "203.0.113.9"));
    }

    [Fact]
    public async Task An_unknown_peer_cannot_set_the_client_address_at_all()
    {
        PostgresDatabase.SkipUnlessConfigured();
        Assert.Equal("203.0.113.50", await ClientSeenForAsync("203.0.113.50", "198.51.100.7"));
        Assert.Equal("203.0.113.50", await ClientSeenForAsync("203.0.113.50", null));
    }
}
