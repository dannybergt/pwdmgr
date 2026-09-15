using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Pwdmgr.Application.Auth;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Infrastructure.Persistence;

namespace Pwdmgr.Api.Vaults;

public sealed record UserLookupDto(Guid UserId, string Email, string DisplayName, string PublicKey);

/// <summary>Finds a colleague to share a vault with (ADR-0011). The only read route that reveals another account, so it sits under the write rate-limit bucket to bound probing, not the unlimited read path the rest of the API uses.</summary>
public static class UserLookupEndpoints
{
    public static RouteGroupBuilder MapUserLookup(this RouteGroupBuilder api)
    {
        api.MapGet("/users/lookup", LookupAsync).RequireAuthorization().RequireRateLimiting(Auth.WriteRateLimit.PolicyName);
        return api;
    }

    /// <summary>Exact match only (citext — case-insensitive, not a prefix), same tenant (query filter), active users with a keyring only: an unenrolled or disabled account cannot receive a share, so it is not distinguishable from "no such user".</summary>
    private static async Task<IResult> LookupAsync(string? email, PwdmgrDbContext db, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > User.EmailMaxLength)
        {
            return Results.NotFound();
        }

        var row = await db.Users
            .Where(u => u.Email == email && u.Status == UserStatus.Active)
            .Join(db.UserKeyrings, u => u.Id, k => k.UserId, (u, k) => new { u.Id, u.Email, u.DisplayName, k.PublicKey })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null
            ? Results.NotFound()
            : Results.Ok(new UserLookupDto(row.Id, row.Email, row.DisplayName, Convert.ToBase64String(row.PublicKey)));
    }
}
