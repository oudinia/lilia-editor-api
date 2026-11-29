using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// The admin console's marks (29 Nov 2026): the operator's "real" or "test" on an account, over the rule that
    /// guesses from the address, and the admin action that records setting one. A new, empty table and a wider check
    /// constraint: no existing row changes.
    /// </summary>
    public partial class AddAccountMarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions");

            migrationBuilder.CreateTable(
                name: "account_marks",
                columns: table => new
                {
                    user_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    kind = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    admin_email = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_account_marks", x => x.user_id);
                    table.CheckConstraint("ck_account_mark_kind", "kind IN ('real','test')");
                    table.ForeignKey(
                        name: "FK_account_marks_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions",
                sql: "action IN ('grant_credits','set_plan','suspend','unsuspend','resend_verification','feedback_status','two_step_off','operation_weight','account_mark')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "account_marks");

            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions",
                sql: "action IN ('grant_credits','set_plan','suspend','unsuspend','resend_verification','feedback_status','two_step_off','operation_weight')");
        }
    }
}
