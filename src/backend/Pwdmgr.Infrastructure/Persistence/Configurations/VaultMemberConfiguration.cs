using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Pwdmgr.Domain.Identity;
using Pwdmgr.Domain.Tenants;
using Pwdmgr.Domain.Vaults;

namespace Pwdmgr.Infrastructure.Persistence.Configurations;

internal sealed class VaultMemberConfiguration : IEntityTypeConfiguration<VaultMember>
{
    public void Configure(EntityTypeBuilder<VaultMember> builder)
    {
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Role).HasConversion<int>();

        builder.HasOne<Tenant>().WithMany().HasForeignKey(m => m.TenantId).OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Vault>().WithMany()
            .HasForeignKey(m => new { m.TenantId, m.VaultId })
            .HasPrincipalKey(v => new { v.TenantId, v.Id })
            .OnDelete(DeleteBehavior.Cascade);

        // The member's own user: deleting the user removes their memberships, same as their
        // wrapped keys and sessions (ADR-0007 convention).
        builder.HasOne<User>().WithMany()
            .HasForeignKey(m => new { m.TenantId, m.UserId })
            .HasPrincipalKey(u => new { u.TenantId, u.Id })
            .OnDelete(DeleteBehavior.Cascade);

        // The granter: no cascade. Deleting the user who once granted access must not silently
        // remove *other* users' access to the vault (ADR-0011).
        builder.HasOne<User>().WithMany()
            .HasForeignKey(m => new { m.TenantId, m.GrantedBy })
            .HasPrincipalKey(u => new { u.TenantId, u.Id })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(m => new { m.TenantId, m.VaultId, m.UserId })
            .IsUnique()
            .HasDatabaseName("ux_vault_members_tenant_vault_user");

        builder.ToTable(t => t.HasCheckConstraint("ck_vault_members_role", "role IN (1,2,3)"));
    }
}
