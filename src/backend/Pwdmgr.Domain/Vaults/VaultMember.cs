using Pwdmgr.Domain.Common;

namespace Pwdmgr.Domain.Vaults;

/// <summary>
/// Authorization for a vault (ADR-0011): who may act on it and with which <see cref="VaultRole"/>.
/// The wrapped key for the same (vault, user) pair is the capability, not this row — see
/// <c>Pwdmgr.Api.Vaults.VaultAccess</c>. A member row is written together with its matching
/// <c>WrappedKey</c> in one transaction; a member without a key should never exist.
/// </summary>
public sealed class VaultMember : TenantScopedEntity
{
    public required Guid VaultId { get; init; }

    public required Guid UserId { get; init; }

    public required VaultRole Role { get; set; }

    /// <summary>User who granted this membership (the creator, for the initial Owner row).</summary>
    public required Guid GrantedBy { get; init; }
}
