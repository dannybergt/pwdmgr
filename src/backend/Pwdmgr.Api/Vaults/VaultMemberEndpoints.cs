using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Crypto;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Domain.Vaults;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Api.Vaults;

public sealed record VaultMemberDto(Guid UserId, string Email, string DisplayName, string Role);

/// <summary><paramref name="WrappedVaultKey"/> is the vault key wrapped for the recipient's public key, produced client-side (ADR-0009); the server only validates its shape.</summary>
public sealed record AddMemberRequest(Guid UserId, string Role, string WrappedVaultKey);

public sealed record UpdateMemberRoleRequest(string Role);

/// <summary>
/// Membership management for shared vaults (ADR-0011). Every route resolves the caller's role
/// through <see cref="VaultAccess"/> first, so a non-member gets 404 and a member with too weak
/// a role gets 403 — never a different answer than the vault/secret routes would give.
/// </summary>
public static class VaultMemberEndpoints
{
    public static RouteGroupBuilder MapVaultMembers(this RouteGroupBuilder vaults)
    {
        var members = vaults.MapGroup("/{vaultId:guid}/members");
        members.MapGet("/", ListAsync);
        members.MapPost("/", AddAsync).RequireRateLimiting(Auth.WriteRateLimit.PolicyName);
        members.MapPatch("/{userId:guid}", UpdateRoleAsync).RequireRateLimiting(Auth.WriteRateLimit.PolicyName);
        members.MapDelete("/{userId:guid}", RemoveAsync).RequireRateLimiting(Auth.WriteRateLimit.PolicyName);
        return vaults;
    }

    /// <summary>Any member sees who else has access — collaboration needs it (open product question whether Viewers should see e-mails is noted in the PR, not decided here).</summary>
    private static async Task<IResult> ListAsync(Guid vaultId, ICurrentUser user, PwdmgrDbContext db, CancellationToken cancellationToken)
    {
        if (await VaultAccess.RoleOfAsync(db, user, vaultId, cancellationToken) is null)
        {
            return Results.NotFound();
        }

        var rows = await db.VaultMembers
            .Where(m => m.VaultId == vaultId)
            .Join(db.Users, m => m.UserId, u => u.Id, (m, u) => new { u.Id, u.Email, u.DisplayName, m.Role })
            .ToListAsync(cancellationToken);
        var dtos = rows
            .OrderBy(r => r.Email, StringComparer.Ordinal)
            .Select(r => new VaultMemberDto(r.Id, r.Email, r.DisplayName, r.Role.ToApiString()));
        return Results.Ok(dtos);
    }

    private static async Task<IResult> AddAsync(Guid vaultId, AddMemberRequest request, ICurrentUser user, ICurrentTenant tenant, PwdmgrDbContext db, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (!VaultAccess.TryParseRole(request.Role, out var role))
        {
            errors["role"] = ["one of 'owner', 'editor', 'viewer'"];
        }

        if (request.UserId == user.UserId)
        {
            errors["userId"] = ["cannot grant yourself membership"];
        }

        if (!Base64Field.TryDecode(request.WrappedVaultKey, 32 + 12 + 32 + 16, WrappedKey.CiphertextMaxLength, out var wrappedVaultKey))
        {
            errors["wrappedVaultKey"] = [$"base64 of 92..{WrappedKey.CiphertextMaxLength} bytes"];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var callerRole = await VaultAccess.RoleOfAsync(db, user, vaultId, cancellationToken);
        if (callerRole is null)
        {
            return Results.NotFound();
        }

        if (callerRole != VaultRole.Owner)
        {
            return VaultAccess.Forbidden("Owner role required to add a member");
        }

        var vault = await db.Vaults.SingleAsync(v => v.Id == vaultId, cancellationToken);
        if (vault.Type != VaultType.Shared)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "personal vaults cannot be shared");
        }

        var recipient = await db.Users.SingleOrDefaultAsync(u => u.Id == request.UserId && u.Status == UserStatus.Active, cancellationToken);
        if (recipient is null || !await db.UserKeyrings.AnyAsync(k => k.UserId == recipient.Id, cancellationToken))
        {
            // Same tenant, active, enrolled — anything else is indistinguishable from "no such user" (no probing surface beyond /users/lookup, which is rate-limited).
            return Results.NotFound();
        }

        if (await db.VaultMembers.AnyAsync(m => m.VaultId == vaultId && m.UserId == recipient.Id, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "already a member");
        }

        var member = new VaultMember { Id = Guid.NewGuid(), TenantId = tenant.TenantId, VaultId = vaultId, UserId = recipient.Id, Role = role, GrantedBy = user.UserId };
        var wrapped = new WrappedKey
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.TenantId,
            ResourceType = WrappedKeyResourceType.Vault,
            ResourceId = vaultId,
            RecipientType = WrappedKeyRecipientType.User,
            RecipientId = recipient.Id,
            KeyVersion = vault.KeyVersion,
            CryptoVersion = KeyringEndpoints.SupportedCryptoVersion,
            Ciphertext = wrappedVaultKey
        };
        db.VaultMembers.Add(member);
        db.WrappedKeys.Add(wrapped);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "already a member");
        }

        Auth.AuditLog.Membership(loggerFactory.CreateLogger("Pwdmgr.Audit.Vault"), "member_added", tenant.TenantId, user.UserId, vaultId, recipient.Id, role.ToApiString());
        return Results.Created($"/api/v1/vaults/{vaultId}/members/{recipient.Id}", new VaultMemberDto(recipient.Id, recipient.Email, recipient.DisplayName, role.ToApiString()));
    }

    private static async Task<IResult> UpdateRoleAsync(Guid vaultId, Guid userId, UpdateMemberRoleRequest request, ICurrentUser user, ICurrentTenant tenant, PwdmgrDbContext db, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        if (!VaultAccess.TryParseRole(request.Role, out var role))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["one of 'owner', 'editor', 'viewer'"] });
        }

        var callerRole = await VaultAccess.RoleOfAsync(db, user, vaultId, cancellationToken);
        if (callerRole is null)
        {
            return Results.NotFound();
        }

        if (callerRole != VaultRole.Owner)
        {
            return VaultAccess.Forbidden("Owner role required to change a member's role");
        }

        await using var tx = await LockVaultAsync(db, vaultId, cancellationToken);
        var row = await db.VaultMembers
            .Where(m => m.VaultId == vaultId && m.UserId == userId)
            .Join(db.Users, m => m.UserId, u => u.Id, (m, u) => new { Member = m, u.Email, u.DisplayName })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return Results.NotFound();
        }

        if (row.Member.Role == VaultRole.Owner && role != VaultRole.Owner && !await AnotherOwnerExistsAsync(db, vaultId, userId, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "cannot demote the last owner");
        }

        row.Member.Role = role;
        row.Member.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        Auth.AuditLog.Membership(loggerFactory.CreateLogger("Pwdmgr.Audit.Vault"), "member_role_changed", tenant.TenantId, user.UserId, vaultId, userId, role.ToApiString());
        return Results.Ok(new VaultMemberDto(userId, row.Email, row.DisplayName, role.ToApiString()));
    }

    /// <summary>Owner (removing anyone), or a member removing themselves — "leaving" a shared vault.</summary>
    private static async Task<IResult> RemoveAsync(Guid vaultId, Guid userId, ICurrentUser user, ICurrentTenant tenant, PwdmgrDbContext db, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var callerRole = await VaultAccess.RoleOfAsync(db, user, vaultId, cancellationToken);
        if (callerRole is null)
        {
            return Results.NotFound();
        }

        var isSelf = userId == user.UserId;
        if (!isSelf && callerRole != VaultRole.Owner)
        {
            return VaultAccess.Forbidden("Owner role required to remove another member");
        }

        await using var tx = await LockVaultAsync(db, vaultId, cancellationToken);
        var member = await db.VaultMembers.SingleOrDefaultAsync(m => m.VaultId == vaultId && m.UserId == userId, cancellationToken);
        if (member is null)
        {
            return Results.NotFound();
        }

        if (member.Role == VaultRole.Owner && !await AnotherOwnerExistsAsync(db, vaultId, userId, cancellationToken))
        {
            // A shared vault must never end up with nobody who can manage it (ADR-0011 §42).
            // A personal vault's sole Owner lands here on self-leave and gets 409 as well —
            // deliberate: there is no vault deletion yet, so leaving would orphan it.
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "cannot remove the last owner");
        }

        var wraps = await db.WrappedKeys
            .Where(w => w.ResourceType == WrappedKeyResourceType.Vault && w.ResourceId == vaultId && w.RecipientType == WrappedKeyRecipientType.User && w.RecipientId == userId)
            .ToListAsync(cancellationToken);
        db.VaultMembers.Remove(member);
        db.WrappedKeys.RemoveRange(wraps);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        // No key rotation here (Deckel, SECURITY.md residual): the removed member's wrapped keys
        // are gone, but anyone who cached the raw vault key before removal is not cut off by
        // this alone — lifting that needs Vault.KeyVersion rotation, a later slice.
        Auth.AuditLog.Membership(loggerFactory.CreateLogger("Pwdmgr.Audit.Vault"), isSelf ? "member_left" : "member_removed", tenant.TenantId, user.UserId, vaultId, userId, null);
        return Results.NoContent();
    }

    /// <summary>
    /// Check + mutation of the owner set run under a per-vault advisory lock in one transaction:
    /// two owners removing/demoting each other (or one owner leaving while demoting themselves)
    /// in parallel cannot both observe "another owner exists" — same pattern as the last-admin
    /// guard in <see cref="Admin.AdminUserEndpoints"/>. Adding a member cannot break the
    /// invariant and stays outside the lock (Deckel: once key rotation exists, AddAsync's read of
    /// <c>KeyVersion</c> belongs under it too). hashtext() takes text, not uuid.
    /// </summary>
    private static async Task<IDbContextTransaction> LockVaultAsync(PwdmgrDbContext db, Guid vaultId, CancellationToken cancellationToken)
    {
        var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({vaultId.ToString()}))", cancellationToken);
        return tx;
    }

    private static Task<bool> AnotherOwnerExistsAsync(PwdmgrDbContext db, Guid vaultId, Guid excludingUserId, CancellationToken cancellationToken) =>
        db.VaultMembers.AnyAsync(m => m.VaultId == vaultId && m.Role == VaultRole.Owner && m.UserId != excludingUserId, cancellationToken);
}
