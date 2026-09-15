using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Infrastructure.Auth;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Api.Auth;

public sealed record LoginRequest(
    [property: Required, StringLength(64, MinimumLength = 1)] string TenantSlug,
    [property: Required, StringLength(320, MinimumLength = 3)] string Email,
    [property: Required, StringLength(1024, MinimumLength = 1)] string Password);

/// <summary><paramref name="NewPassword"/> is bounded 12..1024 server-side (ADR-0010); the client also runs its own strength check, but the server is the boundary that matters.</summary>
public sealed record ChangePasswordRequest(
    [property: Required, StringLength(1024, MinimumLength = 1)] string CurrentPassword,
    [property: Required, StringLength(1024, MinimumLength = PasswordPolicy.MinimumLength)] string NewPassword);

public sealed record MeResponse(Guid UserId, Guid TenantId, string TenantSlug, string Email, string DisplayName, string Role, bool MustChangePassword);

public static class AuthEndpoints
{
    public static RouteGroupBuilder MapAuth(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth");

        auth.MapPost("/login", LoginAsync).AllowAnonymous();

        // Idempotent: an expired or missing cookie still gets the cookie cleared and a 204.
        auth.MapPost("/logout", LogoutAsync).AllowAnonymous();

        // SessionOnly, not the default policy: both routes must stay reachable while a forced
        // password change is pending (ADR-0010) — otherwise a user could never learn why every
        // other route answers 403, let alone clear the flag.
        auth.MapGet("/me", MeAsync).RequireAuthorization(AuthPolicies.SessionOnly);
        auth.MapPost("/password", ChangePasswordAsync).RequireAuthorization(AuthPolicies.SessionOnly).RequireRateLimiting(WriteRateLimit.PolicyName);

        return api;
    }

    private static async Task<IResult> LoginAsync(
        LoginRequest request,
        HttpContext http,
        SessionService sessions,
        LoginThrottle throttle,
        ICurrentUser currentUser,
        IOptions<AuthOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Pwdmgr.Audit.Auth");
        if (!MiniValidation.TryValidate(request, out var errors))
        {
            return Results.ValidationProblem(errors);
        }

        var client = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (!await throttle.TryAcquireAsync(client, request.TenantSlug, request.Email, cancellationToken))
        {
            AuditLog.Login(logger, "rate_limited", request.TenantSlug, null, client);
            http.Response.Headers.RetryAfter = ((int)throttle.Window.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many login attempts");
        }

        if (!throttle.IsAccountOpen(request.TenantSlug, request.Email))
        {
            AuditLog.Login(logger, "account_throttled", request.TenantSlug, null, client);
            http.Response.Headers.RetryAfter = ((int)throttle.FailureWindow.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many failed attempts for this account");
        }

        LoginResult? result;
        using (var slot = throttle.TryEnterVerifierGate())
        {
            if (slot is null)
            {
                AuditLog.Login(logger, "busy", request.TenantSlug, null, client);
                http.Response.Headers.RetryAfter = "2";
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Login temporarily unavailable, retry shortly");
            }

            result = await sessions.LoginAsync(request.TenantSlug, request.Email, request.Password, options.Value.SessionTtl, cancellationToken);
        }

        if (result is null)
        {
            await throttle.RecordFailureAsync(request.TenantSlug, request.Email, cancellationToken);
            AuditLog.Login(logger, "invalid_credentials", request.TenantSlug, null, client);
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid credentials");
        }

        // A login from a browser that still holds a valid session replaces it.
        if (currentUser.IsAuthenticated)
        {
            await sessions.RevokeAsync(currentUser.SessionId, cancellationToken);
        }

        AuditLog.Login(logger, "ok", request.TenantSlug, result, client);

        http.Response.Cookies.Append(AuthOptions.CookieName, result.Token, new CookieOptions
        {
            HttpOnly = true,
            Secure = options.Value.CookieSecurePolicy switch
            {
                CookieSecurePolicy.Always => true,
                CookieSecurePolicy.None => false,
                _ => http.Request.IsHttps
            },
            SameSite = SameSiteMode.Strict,
            Path = "/",
            // No Max-Age: a session cookie dies with the browser; the server-side TTL is the hard limit.
            IsEssential = true
        });
        return Results.NoContent();
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, ICurrentUser user, ICurrentTenant tenant, SessionService sessions, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        if (user.IsAuthenticated)
        {
            await sessions.RevokeAsync(user.SessionId, cancellationToken);
            loggerFactory.CreateLogger("Pwdmgr.Audit.Auth").LogInformation(
                AuditLog.LogoutEvent, "Logout tenant={TenantId} user={UserId} session={SessionId}", tenant.TenantId, user.UserId, user.SessionId);
        }

        http.Response.Cookies.Delete(AuthOptions.CookieName, new CookieOptions { Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(ICurrentUser user, PwdmgrDbContext db, CancellationToken cancellationToken)
    {
        // Role/MustChangePassword come from the session principal (already re-read from the
        // database for this request by SessionAuthenticationHandler) rather than a second query.
        // Same lower-camelCase role names as /admin/users, not the claim's PascalCase enum name.
        var role = user.Role == TenantRole.TenantAdmin ? "tenantAdmin" : "user";
        var me = await db.Users
            .Where(u => u.Id == user.UserId)
            .Join(db.Tenants, u => u.TenantId, t => t.Id, (u, t) => new MeResponse(u.Id, u.TenantId, t.Slug, u.Email, u.DisplayName, role, user.MustChangePassword))
            .SingleAsync(cancellationToken);
        return Results.Ok(me);
    }

    /// <summary>
    /// Self-service login password change (ADR-0010). A wrong current password is a 400
    /// validation problem, not a 401: the client's <c>onUnauthorized</c> treats every 401 outside
    /// <c>/auth/login</c> as "session gone" and logs out, which would be wrong here — the session
    /// is still perfectly valid, only the supplied password was wrong (K-2).
    /// </summary>
    private static async Task<IResult> ChangePasswordAsync(
        ChangePasswordRequest request,
        HttpContext http,
        ICurrentUser user,
        ICurrentTenant tenant,
        PwdmgrDbContext db,
        IPasswordHasher hasher,
        LoginThrottle throttle,
        ILoggerFactory loggerFactory,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Pwdmgr.Audit.Auth");
        if (!MiniValidation.TryValidate(request, out var errors))
        {
            return Results.ValidationProblem(errors);
        }

        if (string.Equals(request.CurrentPassword, request.NewPassword, StringComparison.Ordinal))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["newPassword"] = ["must differ from the current password"] });
        }

        // The session principal carries neither the tenant slug nor the e-mail; load them the
        // same way MeAsync does so the throttle can key on them (K-9).
        var identity = await db.Users
            .Where(u => u.Id == user.UserId)
            .Join(db.Tenants, u => u.TenantId, t => t.Id, (u, t) => new { u.Email, TenantSlug = t.Slug })
            .SingleAsync(cancellationToken);

        if (!throttle.IsAccountOpen(identity.TenantSlug, identity.Email))
        {
            AuditLog.Resource(logger, "password_change_throttled", tenant.TenantId, user.UserId, user.UserId);
            http.Response.Headers.RetryAfter = ((int)throttle.FailureWindow.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many failed attempts for this account");
        }

        var credential = await db.LocalCredentials.SingleAsync(c => c.UserId == user.UserId, cancellationToken);

        using (var slot = throttle.TryEnterVerifierGate())
        {
            if (slot is null)
            {
                http.Response.Headers.RetryAfter = "2";
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Temporarily unavailable, retry shortly");
            }

            // Same 64 MiB Argon2 guard as login (Constitution §6, remote-OOM lesson from slice #4).
            if (!hasher.Verify(credential.PasswordHash, request.CurrentPassword))
            {
                await throttle.RecordFailureAsync(identity.TenantSlug, identity.Email, cancellationToken);
                AuditLog.Resource(logger, "password_change_failed", tenant.TenantId, user.UserId, user.UserId);
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["currentPassword"] = ["incorrect"] });
            }

            credential.PasswordHash = hasher.Hash(request.NewPassword);
        }

        credential.MustChangePassword = false;

        // Self change: only the *other* sessions of this user are revoked, so the request that
        // just changed the password keeps working without a re-login (unlike an admin reset,
        // which revokes all of them because the admin is not the one sitting at the keyboard).
        // New hash and revocation commit together — a half-applied change would leave the old
        // sessions alive behind a password the user believes rotated.
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var now = clock.GetUtcNow();
        await db.Sessions
            .Where(s => s.UserId == user.UserId && s.Id != user.SessionId && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), cancellationToken);
        await tx.CommitAsync(cancellationToken);

        AuditLog.Resource(logger, "password_changed", tenant.TenantId, user.UserId, user.UserId);
        return Results.NoContent();
    }
}
