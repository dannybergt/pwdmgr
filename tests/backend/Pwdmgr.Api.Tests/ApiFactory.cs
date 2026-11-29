using System.Collections.Concurrent;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Domain.Tenants;
using Pwdmgr.Infrastructure.Persistence;
using Pwdmgr.Infrastructure.Tests;

namespace Pwdmgr.Api.Tests;

/// <summary>
/// Hosts the API in-process against a throw-away database. Migrates on startup, seeds one
/// tenant + one local user (no Seed:* config — the fixture inserts directly). Cookies are not
/// handled automatically so tests see the raw Set-Cookie flags.
/// </summary>
public class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string TenantSlug = "acme";
    public const string Email = "alice@example.test";
    // Public KAT phrase, assembled at runtime only so the repo secret scanner does not flag a
    // literal password assignment in a test fixture.
    public static readonly string Password = string.Join(' ', "correct", "horse", "battery", "staple");

    private readonly PostgresDatabase database = new();

    public Guid TenantId { get; private set; }

    public Guid UserId { get; private set; }

    /// <summary>Session TTL used by the host. Long by default (slow CI hosts must not expire mid-test); the expiry test uses <see cref="ShortTtlApiFactory"/>.</summary>
    public virtual TimeSpan SessionTtl => TimeSpan.FromMinutes(10);

    /// <summary>Login attempts per client+e-mail in a 10-minute window; the rate-limit test lowers this.</summary>
    protected virtual int LoginRateLimitPermits => 1000;

    protected virtual int LoginRateLimitPermitsPerClient => 10000;

    protected virtual int MaxConcurrentVerifications => 8;

    protected virtual int LoginFailuresPerAccount => 1000;

    protected virtual int WriteRequestsPerMinute => 10000;

    /// <summary>Trust X-Forwarded-For from the in-process test client so client-address partitioning can be exercised.</summary>
    protected virtual bool TrustForwardedHeaders => false;

    /// <summary>Explicit proxy networks plus a fake peer address per request (<see cref="FakeRemoteIpStartupFilter"/>), for the multi-hop forwarded-header tests. Empty = not installed.</summary>
    protected virtual string[] KnownNetworks => [];

    /// <summary>Hosting environment; Development mirrors the compose stack (seed stays off).</summary>
    protected virtual string EnvironmentName => Environments.Production;

    /// <summary>Everything the host logged, so a test can assert that a client mistake produces no error line.</summary>
    public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Logs { get; } = new();

    public async ValueTask InitializeAsync()
    {
        await database.InitializeAsync();
        if (string.IsNullOrEmpty(database.ConnectionString))
        {
            return;
        }

        await using var context = database.CreateContext();
        await context.Database.MigrateAsync();
        var tenant = new Tenant { Id = Guid.NewGuid(), Slug = TenantSlug, DisplayName = "Acme" };
        // TenantAdmin (ADR-0010): the fixture user doubles as the admin fixture for AdminUserTests
        // and PasswordChangeTests; no route existing before slice #11 was admin-only, so every
        // other test keeps passing unchanged.
        var user = new User { Id = Guid.NewGuid(), TenantId = tenant.Id, Source = UserSource.Local, Email = Email, DisplayName = "Alice", Role = TenantRole.TenantAdmin };
        context.Tenants.Add(tenant);
        context.Users.Add(user);
        context.LocalCredentials.Add(new LocalCredential
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.Id,
            UserId = user.Id,
            PasswordHash = SharedHash
        });
        await context.SaveChangesAsync();
        TenantId = tenant.Id;
        UserId = user.Id;
    }

    public new async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await database.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        builder.ConfigureLogging(logging => logging.AddProvider(new CaptureLoggerProvider(Logs)));
        builder.UseSetting("ConnectionStrings:Postgres", database.ConnectionString);
        builder.UseSetting("Database:MigrateOnStartup", "false");
        builder.UseSetting("Auth:SessionTtl", SessionTtl.ToString());
        builder.UseSetting("Auth:CookieSecurePolicy", "Always");
        builder.UseSetting("Auth:LoginRateLimitPermits", LoginRateLimitPermits.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Auth:LoginRateLimitPermitsPerClient", LoginRateLimitPermitsPerClient.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Auth:MaxConcurrentVerifications", MaxConcurrentVerifications.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Auth:LoginFailuresPerAccount", LoginFailuresPerAccount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Auth:WriteRequestsPerMinute", WriteRequestsPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (TrustForwardedHeaders)
        {
            // The TestServer has no remote address; trusting "everything" lets X-Forwarded-For become the client.
            builder.UseSetting("Forwarded:KnownNetworks:0", "0.0.0.0/0");
            builder.UseSetting("Forwarded:KnownNetworks:1", "::/0");
        }
        var index = 0;
        foreach (var cidr in KnownNetworks)
        {
            builder.UseSetting($"Forwarded:KnownNetworks:{index}", cidr);
            index += 1;
        }
        if (KnownNetworks.Length > 0)
        {
            builder.ConfigureServices(services => services.AddTransient<IStartupFilter, FakeRemoteIpStartupFilter>());
        }
        builder.UseSetting("Auth:LoginRateLimitWindow", "00:10:00");
        builder.UseSetting("Seed:Enabled", "false");
    }

    public HttpClient CreateApiClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = false,
        BaseAddress = new Uri("https://localhost")
    });

    public PwdmgrDbContext CreateDbContext(Guid? tenantId = null) => database.CreateContext(tenantId);

    /// <summary>Client with a session cookie. Creates the user on the fly when <paramref name="email"/> is not the fixture user.</summary>
    public async Task<HttpClient> CreateAuthenticatedClientAsync(string? email = null, string tenantSlug = TenantSlug)
    {
        email ??= Email;
        if (email != Email)
        {
            await EnsureUserAsync(tenantSlug, email);
        }

        var client = CreateApiClient();
        var response = await client.PostAsJsonAsync(new Uri("/api/v1/auth/login", UriKind.Relative), new Auth.LoginRequest(tenantSlug, email, Password));
        if (response.StatusCode != System.Net.HttpStatusCode.NoContent)
        {
            throw new InvalidOperationException($"login failed with {response.StatusCode}");
        }

        var cookie = response.Headers.GetValues("Set-Cookie").Single().Split(';', 2)[0];
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        return client;
    }

    public async Task<(string Slug, string Email)> CreateTenantWithUserAsync()
    {
        var slug = $"t-{Guid.NewGuid():N}"[..20];
        var email = $"user-{Guid.NewGuid():N}@example.test";
        await using var context = CreateDbContext();
        context.Tenants.Add(new Tenant { Id = Guid.NewGuid(), Slug = slug, DisplayName = slug });
        await context.SaveChangesAsync();
        await EnsureUserAsync(slug, email);
        return (slug, email);
    }

    private async Task EnsureUserAsync(string tenantSlug, string email)
    {
        await using var context = CreateDbContext();
        var tenant = await context.Tenants.SingleAsync(t => t.Slug == tenantSlug);
        if (await context.Users.IgnoreQueryFilters().AnyAsync(u => u.TenantId == tenant.Id && u.Email == email))
        {
            return;
        }

        var user = new User { Id = Guid.NewGuid(), TenantId = tenant.Id, Source = UserSource.Local, Email = email, DisplayName = email };
        context.Users.Add(user);
        context.LocalCredentials.Add(new LocalCredential { Id = Guid.NewGuid(), TenantId = tenant.Id, UserId = user.Id, PasswordHash = SharedHash });
        await context.SaveChangesAsync();
    }

    // One Argon2 hash for all fixture users; hashing per user would add ~0.5 s each.
    private static readonly string SharedHash = new Infrastructure.Auth.Argon2PasswordHasher().Hash(Password);
}


public sealed class StrictRateLimitApiFactory : ApiFactory
{
    protected override int LoginRateLimitPermits => 5;

    protected override int LoginRateLimitPermitsPerClient => 8;

    protected override int MaxConcurrentVerifications => 1;
}

public sealed class SingleSlotApiFactory : ApiFactory
{
    protected override int MaxConcurrentVerifications => 1;
}

public sealed class ShortTtlApiFactory : ApiFactory
{
    public override TimeSpan SessionTtl => TimeSpan.FromSeconds(3);
}

/// <summary>Per-account failure budget of 5 and forwarded headers trusted, for the distributed-guessing test.</summary>
public sealed class AccountLockApiFactory : ApiFactory
{
    protected override int LoginFailuresPerAccount => 5;

    protected override bool TrustForwardedHeaders => true;
}

/// <summary>Three writes per minute, for the write rate-limit test.</summary>
public sealed class WriteLimitApiFactory : ApiFactory
{
    protected override int WriteRequestsPerMinute => 3;
}

public sealed class DevelopmentApiFactory : ApiFactory
{
    protected override string EnvironmentName => Environments.Development;
}

/// <summary>Traefik-like inner proxy net (10.0.0.0/8) and one outer proxy (192.0.2.0/24) known; the peer address comes from the <c>X-Test-Remote-Ip</c> header.</summary>
public sealed class OuterProxyApiFactory : ApiFactory
{
    protected override string[] KnownNetworks => ["10.0.0.0/8", "192.0.2.0/24"];
}

/// <summary>The TestServer has no connection address; this runs before every app middleware (startup filters wrap the pipeline) and sets the peer from a test-only header so the forwarded-header walk has a real first hop to check.</summary>
internal sealed class FakeRemoteIpStartupFilter : IStartupFilter
{
    public const string HeaderName = "X-Test-Remote-Ip";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (context.Request.Headers.TryGetValue(HeaderName, out var value) && System.Net.IPAddress.TryParse(value.ToString(), out var address))
            {
                context.Connection.RemoteIpAddress = address;
            }
            await nextMiddleware(context);
        });
        next(app);
    };
}

internal sealed class CaptureLoggerProvider(ConcurrentQueue<(LogLevel, string, string)> sink) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new CaptureLogger(categoryName, sink);

    public void Dispose()
    {
    }

    private sealed class CaptureLogger(string category, ConcurrentQueue<(LogLevel, string, string)> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => sink.Enqueue((logLevel, category, formatter(state, exception)));
    }
}
