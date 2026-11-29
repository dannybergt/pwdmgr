using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pwdmgr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// Expand only (ADR-0010, Constitution §9): existing rows default to <c>role = 1</c> (User)
    /// and <c>must_change_password = false</c>, so pre-existing users and the dev seed are
    /// unaffected until promoted. <c>Down()</c> drops both columns — role and pending-change data
    /// is lost, which is acceptable pre-release (no production database exists yet, STATE.md; post-MVP slice plan A7).
    /// </summary>
    public partial class UserRoles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "role",
                table: "users",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<bool>(
                name: "must_change_password",
                table: "local_credentials",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_role",
                table: "users",
                sql: "role IN (1,2)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_users_role",
                table: "users");

            migrationBuilder.DropColumn(
                name: "role",
                table: "users");

            migrationBuilder.DropColumn(
                name: "must_change_password",
                table: "local_credentials");
        }
    }
}
