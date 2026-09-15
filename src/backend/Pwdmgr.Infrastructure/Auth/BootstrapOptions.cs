namespace Pwdmgr.Infrastructure.Auth;

/// <summary>
/// First-run bootstrap (ADR-0010): creates the first tenant + <c>TenantAdmin</c> of a
/// deployment. Honoured in <b>any</b> environment, but only while the <c>tenants</c> table is
/// empty — there is no SMTP-based invitation flow yet, so this is the only way to reach a fresh
/// production database without psql.
/// </summary>
public sealed class BootstrapOptions
{
    public const string SectionName = "Bootstrap";

    public bool Enabled { get; set; }

    public string TenantSlug { get; set; } = string.Empty;

    public string TenantDisplayName { get; set; } = string.Empty;

    public string AdminEmail { get; set; } = string.Empty;

    public string AdminDisplayName { get; set; } = "Administrator";

    /// <summary>Must be supplied via configuration/env; there is no built-in default password.</summary>
    public string? AdminPassword { get; set; }
}
