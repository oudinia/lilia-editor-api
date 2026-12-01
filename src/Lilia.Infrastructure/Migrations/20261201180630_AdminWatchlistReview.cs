using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// The admin console's watchlist (1 Dec 2026): an operator's "Looks fine" on a flagged account is an admin action,
    /// <c>watchlist_ok</c>. A wider check constraint only: no table or row changes. Down needs the <c>watchlist_ok</c>
    /// rows gone first, or the narrower constraint refuses them.
    /// </summary>
    public partial class AdminWatchlistReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions",
                sql: "action IN ('grant_credits','set_plan','suspend','unsuspend','resend_verification','feedback_status','two_step_off','operation_weight','account_mark','watchlist_ok')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions",
                sql: "action IN ('grant_credits','set_plan','suspend','unsuspend','resend_verification','feedback_status','two_step_off','operation_weight','account_mark')");
        }
    }
}
