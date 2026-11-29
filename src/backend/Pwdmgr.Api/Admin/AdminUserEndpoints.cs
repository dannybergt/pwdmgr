using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Pwdmgr.Api.Auth;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Infrastructure.Auth;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Api.Admin;

public sealed record AdminUserDto(Guid Id, string Email, string DisplayName, string Role, string Status, DateTimeOffset CreatedAt, bool HasKeyring);

public sealed record CreateAdminUserRequest(
    [property: Required, EmailAddress, StringLength(User.EmailMaxLength, MinimumLength = 3)] string Email,
    [property: Required, StringLength(User.DisplayNameMaxLength, MinimumLength = 1)] string DisplayName,
    [property: Required] string Role);

/// <summary>The one-time password is returned exactly here, exactly once — never logged, never re-readable (ADR-0010).</summary>
public sealed record CreatedUserDto(Guid Id, string Email, string DisplayName, string Role, string InitialPassword);

public sealed record PatchAdminUserRequest(string? Status, string? Role);

public sealed record PasswordResetDto(Guid Id, string NewPassword);

/// <summary>
/// Tenant-internal user administration (ADR-0010): a <c>TenantAdmin</c> creates, lists, disables
/// and password-resets users of their own tenant. Every route filters to the caller's tenant
/// through the same EF global query filter every other endpoint relies on — a foreign tenant's
/// user id is indistinguishable from one that does not exist (404), matching the vault/secret
/// routes' "wrapped key or 404" pattern (<see cref="Vaults.VaultEndpoints.AccessibleVaults{T}"/>).
/// </summary>
public static class AdminUserEndpoints
{
    // 56 unambiguous characters (0,1,I,l,O,o excluded): 20 chars ≈ 116 bits of entropy.
    private const string PasswordAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz"; // gitleaks:allow — character set, not a credential
    private const int PasswordLength = 20;

    public static RouteGroupBuilder MapAdminUsers(this RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/admin/users").RequireAuthorization(AuthPolicies.TenantAdmin);
        admin.MapGet("/", ListAsync);
        admin.MapPost("/", CreateAsync).RequireRateLimiting(WriteRateLimit.PolicyName);
        admin.MapPatch("/{id:guid}", PatchAsync).RequireRateLimiting(WriteRateLimit.PolicyName);
        admin.MapPost("/{id:guid}/password-reset", PasswordResetAsync).RequireRateLimiting(WriteRateLimit.PolicyName);
        return api;
    }

    private static async Task<IResult> ListAsync(PwdmgrDbContext db, CancellationToken cancellationToken)
    {
        var rows = await db.Users
            .Select(u => new
            {
                u.Id,
                u.Email,
                u.DisplayName,
                u.Role,
                u.Status,
                u.CreatedAt,
                HasKeyring = db.UserKeyrings.Any(k => k.UserId == u.Id)
            })
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(cancellationToken);

        return Results.Ok(rows.Select(x => new AdminUserDto(x.Id, x.Email, x.DisplayName, RoleName(x.Role), StatusName(x.Status), x.CreatedAt, x.HasKeyring)));
    }

    private static async Task<IResult> CreateAsync(
        CreateAdminUserRequest request,
        ICurrentUser admin,
        ICurrentTenant tenant,
        TenantProvisioner provisioner,
        PwdmgrDbContext db,
        LoginThrottle throttle,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (!MiniValidation.TryValidate(request, out var errors))
        {
            return Results.ValidationProblem(errors);
        }

        if (!TryParseRole(request.Role, out var role))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["must be 'user' or 'tenantAdmin'"] });
        }

        var password = GenerateInitialPassword();
        User user;
        using (var slot = throttle.TryEnterVerifierGate())
        {
            if (slot is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Temporarily unavailable, retry shortly");
            }

            // Argon2 hashing happens inside CreateLocalUser, behind this same gate.
            user = provisioner.CreateLocalUser(tenant.TenantId, Guid.NewGuid(), request.Email, request.DisplayName, role, password, mustChangePassword: true);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "E-mail already in use");
        }

        AuditLog.Resource(loggerFactory.CreateLogger("Pwdmgr.Audit.Auth"), "user_created", tenant.TenantId, admin.UserId, user.Id);
        // No Location: there is no GET /admin/users/{id} (the list is the read model).
        return Results.Created((string?)null, new CreatedUserDto(user.Id, user.Email, user.DisplayName, RoleName(role), password));
    }

    private static async Task<IResult> PatchAsync(
        Guid id,
        PatchAdminUserRequest request,
        ICurrentUser admin,
        ICurrentTenant tenant,
        PwdmgrDbContext db,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (id == admin.UserId)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Cannot modify your own account through this endpoint");
        }

        UserStatus? newStatus = null;
        if (request.Status is not null)
        {
            newStatus = request.Status switch
            {
                "active" => UserStatus.Active,
                "disabled" => UserStatus.Disabled,
                _ => null
            };
            if (newStatus is null)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["must be 'active' or 'disabled'"] });
            }
        }

        TenantRole? newRole = null;
        if (request.Role is not null)
        {
            if (!TryParseRole(request.Role, out var parsedRole))
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["must be 'user' or 'tenantAdmin'"] });
            }

            newRole = parsedRole;
        }

        if (newStatus is null && newRole is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["status or role is required"] });
        }

        // Every patch runs under the per-tenant advisory lock, in one transaction, and reads
        // the target row only after taking the lock: two admins demoting/disabling each other
        // in parallel cannot both observe ">= 1 other admin", and a target promoted by a
        // concurrent request cannot slip past the count as a stale "plain user" (reviewer
        // finding on the unlocked path). Admin writes are rare, one lock per tenant is cheap.
        // hashtext() takes text, not uuid.
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({tenant.TenantId.ToString()}))", cancellationToken);

        // The tenant query filter makes a foreign id indistinguishable from a missing one.
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null)
        {
            return Results.NotFound();
        }

        var removesAnAdmin = user.Role == TenantRole.TenantAdmin && (newStatus == UserStatus.Disabled || newRole == TenantRole.User);
        if (removesAnAdmin)
        {
            var otherActiveAdmins = await db.Users.CountAsync(
                u => u.Id != id && u.Role == TenantRole.TenantAdmin && u.Status == UserStatus.Active, cancellationToken);
            if (otherActiveAdmins < 1)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "At least one active tenant admin must remain");
            }
        }

        ApplyPatch(user, newStatus, newRole);
        await db.SaveChangesAsync(cancellationToken);

        if (newStatus == UserStatus.Disabled)
        {
            // Disable is containment: a session the admin believes dead must not come back on
            // re-enable (ResolveAsync only blocks disabled users, it does not end their sessions).
            var now = clock.GetUtcNow();
            await db.Sessions
                .Where(s => s.UserId == id && s.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);

        var logger = loggerFactory.CreateLogger("Pwdmgr.Audit.Auth");
        if (newStatus is not null)
        {
            AuditLog.Resource(logger, "user_status_changed", tenant.TenantId, admin.UserId, id);
        }

        if (newRole is not null)
        {
            AuditLog.Resource(logger, "user_role_changed", tenant.TenantId, admin.UserId, id);
        }

        var hasKeyring = await db.UserKeyrings.AnyAsync(k => k.UserId == user.Id, cancellationToken);
        return Results.Ok(new AdminUserDto(user.Id, user.Email, user.DisplayName, RoleName(user.Role), StatusName(user.Status), user.CreatedAt, hasKeyring));
    }

    private static async Task<IResult> PasswordResetAsync(
        Guid id,
        ICurrentUser admin,
        ICurrentTenant tenant,
        PwdmgrDbContext db,
        IPasswordHasher hasher,
        LoginThrottle throttle,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (id == admin.UserId)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Cannot reset your own password through this endpoint");
        }

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (user is null)
        {
            return Results.NotFound();
        }

        if (user.Status != UserStatus.Active)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "User is not active; enable first");
        }

        var credential = await db.LocalCredentials.SingleAsync(c => c.UserId == id, cancellationToken);
        var password = GenerateInitialPassword();
        using (var slot = throttle.TryEnterVerifierGate())
        {
            if (slot is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Temporarily unavailable, retry shortly");
            }

            credential.PasswordHash = hasher.Hash(password);
        }

        credential.MustChangePassword = true;

        // Admin reset: every session of that user, unlike a self-service change (K-9). The
        // keyring stays untouched — the login password and the vault passphrase are independent
        // (A2), so the user's vaults still unlock with their existing keyring after this reset.
        // Revocation and the new hash commit together.
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = clock.GetUtcNow();
        await db.Sessions
            .Where(s => s.UserId == id && s.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        AuditLog.Resource(loggerFactory.CreateLogger("Pwdmgr.Audit.Auth"), "password_reset", tenant.TenantId, admin.UserId, id);
        return Results.Ok(new PasswordResetDto(id, password));
    }

    private static void ApplyPatch(User user, UserStatus? status, TenantRole? role)
    {
        if (status is not null)
        {
            user.Status = status.Value;
        }

        if (role is not null)
        {
            user.Role = role.Value;
        }
    }

    private static bool TryParseRole(string? value, out TenantRole role)
    {
        switch (value)
        {
            case "user":
                role = TenantRole.User;
                return true;
            case "tenantAdmin":
                role = TenantRole.TenantAdmin;
                return true;
            default:
                role = default;
                return false;
        }
    }

    private static string RoleName(TenantRole role) => role == TenantRole.TenantAdmin ? "tenantAdmin" : "user";

    private static string StatusName(UserStatus status) => status switch
    {
        UserStatus.Disabled => "disabled",
        UserStatus.Locked => "locked",
        UserStatus.PendingDeletion => "pendingDeletion",
        _ => "active"
    };

    /// <summary>Same generator for create and reset (ADR-0010): stdlib <see cref="RandomNumberGenerator"/>, no custom shuffling.</summary>
    private static string GenerateInitialPassword() => RandomNumberGenerator.GetString(PasswordAlphabet, PasswordLength);
}
