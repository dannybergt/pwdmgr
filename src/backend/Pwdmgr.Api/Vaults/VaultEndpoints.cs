using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Crypto;
using Pwdmgr.Domain.Vaults;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Api.Vaults;

/// <summary><paramref name="Id"/> is chosen by the client so the vault-key AAD can bind it before the server sees the vault (ADR-0009). <paramref name="Type"/> is "personal" or "shared" (ADR-0011); a shared vault's further members come from <c>POST /vaults/{id}/members</c>.</summary>
public sealed record CreateVaultRequest(Guid Id, string Type, string NameCiphertext, string WrappedVaultKey);

public sealed record VaultDto(Guid Id, string Type, string NameCiphertext, int CryptoVersion, int KeyVersion, string WrappedVaultKey, string Role);

public static class VaultEndpoints
{
    public static RouteGroupBuilder MapVaults(this RouteGroupBuilder api)
    {
        var vaults = api.MapGroup("/vaults").RequireAuthorization();
        vaults.MapGet("/", ListAsync);
        vaults.MapPost("/", CreateAsync).RequireRateLimiting(Auth.WriteRateLimit.PolicyName);
        vaults.MapVaultMembers();
        api.MapUserLookup();
        return api;
    }

    /// <summary>Vaults the current user is a member of (any role); the caller's own wrapped key and role travel along so the client can unwrap and render permissions.</summary>
    private static async Task<IResult> ListAsync(ICurrentUser user, PwdmgrDbContext db, CancellationToken cancellationToken)
    {
        // Ordered after materializing, not via a composed OrderBy: a user's own membership list
        // is small, and EF Core cannot always translate an OrderBy on top of this join (see VaultAccess).
        var rows = await VaultAccess.AccessibleVaults(db, user, VaultRole.Viewer).ToListAsync(cancellationToken);
        return Results.Ok(rows.OrderBy(x => x.Vault.CreatedAt).Select(x => ToDto(x.Vault, x.Wrapped, x.Member.Role)));
    }

    private static async Task<IResult> CreateAsync(CreateVaultRequest request, ICurrentUser user, ICurrentTenant tenant, PwdmgrDbContext db, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        var vaultType = request.Type switch
        {
            "personal" => VaultType.Personal,
            "shared" => VaultType.Shared,
            _ => (VaultType?)null
        };
        if (vaultType is null)
        {
            errors["type"] = ["one of 'personal', 'shared'"];
        }

        if (request.Id == Guid.Empty)
        {
            errors["id"] = ["client-generated random UUID required"];
        }

        if (!Base64Field.TryDecode(request.NameCiphertext, 28, Vault.NameCiphertextMaxLength, out var nameCiphertext))
        {
            errors["nameCiphertext"] = [$"base64 of 28..{Vault.NameCiphertextMaxLength} bytes"];
        }

        if (!Base64Field.TryDecode(request.WrappedVaultKey, 32 + 12 + 32 + 16, WrappedKey.CiphertextMaxLength, out var wrappedVaultKey))
        {
            errors["wrappedVaultKey"] = [$"base64 of 92..{WrappedKey.CiphertextMaxLength} bytes"];
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!await db.UserKeyrings.AnyAsync(k => k.UserId == user.UserId, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Enrol a keyring before creating vaults");
        }

        var vault = new Vault
        {
            Id = request.Id,
            TenantId = tenant.TenantId,
            Type = vaultType!.Value,
            NameCiphertext = nameCiphertext,
            CryptoVersion = KeyringEndpoints.SupportedCryptoVersion
        };
        var wrapped = new WrappedKey
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.TenantId,
            ResourceType = WrappedKeyResourceType.Vault,
            ResourceId = vault.Id,
            RecipientType = WrappedKeyRecipientType.User,
            RecipientId = user.UserId,
            KeyVersion = vault.KeyVersion,
            CryptoVersion = KeyringEndpoints.SupportedCryptoVersion,
            Ciphertext = wrappedVaultKey
        };
        // The creator is the vault's first Owner (ADR-0011) — for a personal vault this is the
        // only member there will ever be; a shared vault grows further members via the /members API.
        var member = new VaultMember
        {
            Id = Guid.NewGuid(),
            TenantId = tenant.TenantId,
            VaultId = vault.Id,
            UserId = user.UserId,
            Role = VaultRole.Owner,
            GrantedBy = user.UserId
        };
        db.Vaults.Add(vault);
        db.WrappedKeys.Add(wrapped);
        db.VaultMembers.Add(member);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Vault id already exists");
        }

        Auth.AuditLog.Resource(loggerFactory.CreateLogger("Pwdmgr.Audit.Vault"), "vault_created", tenant.TenantId, user.UserId, vault.Id);
        return Results.Created($"/api/v1/vaults/{vault.Id}", ToDto(vault, wrapped, member.Role));
    }

    private static VaultDto ToDto(Vault v, WrappedKey w, VaultRole role) => new(
        v.Id,
        v.Type.ToString().ToLowerInvariant(),
        Convert.ToBase64String(v.NameCiphertext),
        v.CryptoVersion,
        v.KeyVersion,
        Convert.ToBase64String(w.Ciphertext),
        role.ToApiString());
}
