namespace Pwdmgr.Application.Auth;

/// <summary>
/// The one server-side floor for any password a human chooses (ADR-0010): self-service
/// changes and the first-run bootstrap admin. One-time passwords are generated, not chosen,
/// and are longer anyway.
/// </summary>
public static class PasswordPolicy
{
    public const int MinimumLength = 12;
}
