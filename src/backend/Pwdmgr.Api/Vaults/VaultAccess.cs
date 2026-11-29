using Microsoft.EntityFrameworkCore;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Crypto;
using Pwdmgr.Domain.Vaults;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Api.Vaults;

/// <summary>
/// A vault the current user is authorized on: the membership row that carries the role
/// (authorization), the vault, and the caller's own wrapped key for the vault's current key
/// version (capability). ADR-0011: both must exist; a member without a key is invisible, same
/// as a key without a member row would be — they are written together in one transaction.
/// </summary>
public static class VaultAccess
{
    /// <summary>
    /// The shared join, parameterized by an optional <paramref name="vaultId"/> so a
    /// single-vault lookup filters *before* the joins run rather than composing a further
    /// <c>Where</c> on top of the projected result — EF Core cannot always push a predicate
    /// through a multi-join projection's member access (verified against the running database,
    /// not just reading), so every caller that needs one vault goes through this parameter
    /// instead of filtering the returned <see cref="IQueryable{T}"/> itself.
    /// </summary>
    private static IQueryable<(VaultMember Member, Vault Vault, WrappedKey Wrapped)> Query(PwdmgrDbContext db, ICurrentUser user, VaultRole atLeast, Guid? vaultId) =>
        db.VaultMembers
            .Where(m => m.UserId == user.UserId && m.Role <= atLeast && (vaultId == null || m.VaultId == vaultId))
            .Join(db.Vaults.Where(v => v.Status == VaultStatus.Active), m => m.VaultId, v => v.Id, (m, v) => new { m, v })
            .Join(
                db.WrappedKeys.Where(w => w.ResourceType == WrappedKeyResourceType.Vault && w.RecipientType == WrappedKeyRecipientType.User && w.RecipientId == user.UserId),
                mv => new { VaultId = mv.v.Id, mv.v.KeyVersion },
                w => new { VaultId = w.ResourceId, w.KeyVersion },
                (mv, w) => new ValueTuple<VaultMember, Vault, WrappedKey>(mv.m, mv.v, w));

    /// <summary>
    /// Every vault <paramref name="user"/> holds a member row on with a role at least as strong
    /// as <paramref name="atLeast"/> (lower enum value = more rights, so "at least Editor" means
    /// <c>role &lt;= Editor</c>), joined to the vault (active only) and the caller's own wrapped
    /// key for its current key version. Ordering, if needed, is the caller's job after
    /// materializing — a user's own membership list is small, and EF cannot always translate an
    /// <c>OrderBy</c> composed on top of this projection either.
    /// </summary>
    public static IQueryable<(VaultMember Member, Vault Vault, WrappedKey Wrapped)> AccessibleVaults(PwdmgrDbContext db, ICurrentUser user, VaultRole atLeast) =>
        Query(db, user, atLeast, vaultId: null);

    /// <summary>The role <paramref name="user"/> holds on <paramref name="vaultId"/>, or <c>null</c> when they are not a member (→ 404) — independent of what that role permits (→ 403 is a separate check by the caller).</summary>
    public static Task<VaultRole?> RoleOfAsync(PwdmgrDbContext db, ICurrentUser user, Guid vaultId, CancellationToken cancellationToken) =>
        Query(db, user, VaultRole.Viewer, vaultId)
            .Select(r => (VaultRole?)r.Member.Role)
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>Exact lower-case wire form only ("owner"/"editor"/"viewer") — the same shape <see cref="ToApiString"/> produces, not the numeric or upper-case CLR names.</summary>
    public static bool TryParseRole(string? text, out VaultRole role)
    {
        switch (text)
        {
            case "owner":
                role = VaultRole.Owner;
                return true;
            case "editor":
                role = VaultRole.Editor;
                return true;
            case "viewer":
                role = VaultRole.Viewer;
                return true;
            default:
                role = default;
                return false;
        }
    }

    public static string ToApiString(this VaultRole role) => role.ToString().ToLowerInvariant();

    /// <summary>A member exists but their role does not reach the route's minimum — distinct from 404 (Constitution §2.5, no IDOR shortcut: existence is already known once someone is a member).</summary>
    public static IResult Forbidden(string detail) => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden", detail: detail);
}
