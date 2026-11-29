namespace Pwdmgr.Domain.Vaults;

/// <summary>
/// Role a member holds on a vault (ADR-0011). Lower value = more rights; a route that needs
/// "at least Editor" checks <c>role &lt;= VaultRole.Editor</c> — Owner and Editor pass, Viewer
/// does not.
/// </summary>
public enum VaultRole
{
    Owner = 1,
    Editor = 2,
    Viewer = 3
}
