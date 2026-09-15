using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pwdmgr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class VaultMembers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "vault_members",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    vault_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<int>(type: "integer", nullable: false),
                    granted_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vault_members", x => x.id);
                    table.CheckConstraint("ck_vault_members_role", "role IN (1,2,3)");
                    table.ForeignKey(
                        name: "fk_vault_members_tenants_tenant_id",
                        column: x => x.tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_vault_members_users_tenant_id_granted_by",
                        columns: x => new { x.tenant_id, x.granted_by },
                        principalTable: "users",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_vault_members_users_tenant_id_user_id",
                        columns: x => new { x.tenant_id, x.user_id },
                        principalTable: "users",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_vault_members_vaults_tenant_id_vault_id",
                        columns: x => new { x.tenant_id, x.vault_id },
                        principalTable: "vaults",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_vault_members_tenant_id_granted_by",
                table: "vault_members",
                columns: new[] { "tenant_id", "granted_by" });

            migrationBuilder.CreateIndex(
                name: "ix_vault_members_tenant_id_user_id",
                table: "vault_members",
                columns: new[] { "tenant_id", "user_id" });

            migrationBuilder.CreateIndex(
                name: "ux_vault_members_tenant_vault_user",
                table: "vault_members",
                columns: new[] { "tenant_id", "vault_id", "user_id" },
                unique: true);

            // Backfill (ADR-0011, expand + inline backfill): before this migration, "holds a
            // wrapped key for the vault's current key version" *was* membership. Every such
            // recipient becomes an Owner row — the only role that existed pre-#12 — so
            // AccessibleVaults (now member ⋈ vault ⋈ wrapped key) sees exactly the same vaults
            // it did before, plus a role. DISTINCT ON collapses a recipient who holds several
            // key versions to one row. ON CONFLICT makes the statement reusable as the
            // post-deploy catch-up for vaults an old instance created after the migration ran
            // (OPERATIONS.md); inside the migration itself the table is always empty.
            // Deckel (§9): one INSERT … SELECT over all of wrapped_keys, no batches — fine while
            // no production database exists (rows: dev seed only, ADR-0011 point 6); the day a
            // production wrapped_keys table exists, this moves to a batched, throttled script.
            migrationBuilder.Sql("""
                INSERT INTO vault_members (id, tenant_id, vault_id, user_id, role, granted_by, created_at, updated_at)
                SELECT DISTINCT ON (wk.tenant_id, wk.resource_id, wk.recipient_id)
                       gen_random_uuid(), wk.tenant_id, wk.resource_id, wk.recipient_id, 1, wk.recipient_id, now(), NULL
                FROM wrapped_keys wk
                WHERE wk.resource_type = 1 AND wk.recipient_type = 1
                ON CONFLICT (tenant_id, vault_id, user_id) DO NOTHING;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vault_members");
        }
    }
}
