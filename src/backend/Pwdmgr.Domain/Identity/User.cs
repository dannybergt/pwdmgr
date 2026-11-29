using Pwdmgr.Domain.Common;

namespace Pwdmgr.Domain.Identity;

public sealed class User : TenantScopedEntity
{
    public const int EmailMaxLength = 320;
    public const int DisplayNameMaxLength = 200;
    public const int ExternalIdMaxLength = 512;

    public required UserSource Source { get; init; }

    /// <summary>Identifier in the source directory (LDAP DN, OIDC subject); null for local users.</summary>
    public string? ExternalId { get; init; }

    public required string Email { get; init; }

    public required string DisplayName { get; set; }

    public UserStatus Status { get; set; } = UserStatus.Active;

    /// <summary>Tenant-internal role (ADR-0010). Grants no vault access by itself — membership is
    /// still the wrapped key (ADR-0009); <see cref="TenantRole.TenantAdmin"/> only unlocks
    /// <c>/admin/users</c>.</summary>
    public TenantRole Role { get; set; } = TenantRole.User;
}

public enum UserSource
{
    Local = 1,
    Directory = 2,
    Federated = 3
}

public enum UserStatus
{
    Active = 1,
    Disabled = 2,
    Locked = 3,
    PendingDeletion = 4
}

public enum TenantRole
{
    User = 1,
    TenantAdmin = 2
}
