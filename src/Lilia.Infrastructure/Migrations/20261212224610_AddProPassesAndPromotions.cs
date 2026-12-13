using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddProPassesAndPromotions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The admin console's promotion windows are recorded in admin_actions (12 Dec 2026).
            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions",
                sql: "action IN ('grant_credits','set_plan','suspend','unsuspend','resend_verification','feedback_status','two_step_off','operation_weight','account_mark','watchlist_ok','plan_credits','promotion_add','promotion_change','promotion_end','promotion_remove')");

            migrationBuilder.AddColumn<int>(
                name: "ai_credits_per_month",
                table: "user_plans",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ai_credits_until",
                table: "user_plans",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "promotions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    starts_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ends_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    seats = table.Column<int>(type: "integer", nullable: false, defaultValue: 100),
                    ai_credits_per_month = table.Column<int>(type: "integer", nullable: false, defaultValue: 400),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()"),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_promotions", x => x.id);
                    table.CheckConstraint("ck_promotion_ai_credits", "ai_credits_per_month >= 0");
                    table.CheckConstraint("ck_promotion_seats", "seats >= 0");
                    table.CheckConstraint("ck_promotion_window", "ends_at > starts_at");
                });

            migrationBuilder.CreateTable(
                name: "pro_passes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    user_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    offer = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    promotion_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    stripe_session_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    reserved_until = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    amount_paid = table.Column<long>(type: "bigint", nullable: true),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    starts_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ends_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()"),
                    paid_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pro_passes", x => x.id);
                    table.CheckConstraint("ck_pro_pass_offer", "offer IN ('regular','promotion')");
                    table.CheckConstraint("ck_pro_pass_status", "status IN ('reserved','paid','released')");
                    table.ForeignKey(
                        name: "FK_pro_passes_promotions_promotion_id",
                        column: x => x.promotion_id,
                        principalTable: "promotions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_pro_passes_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_pro_passes_promotion_status",
                table: "pro_passes",
                columns: new[] { "promotion_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_pro_passes_user",
                table: "pro_passes",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ux_pro_passes_stripe_session",
                table: "pro_passes",
                column: "stripe_session_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_promotions_window",
                table: "promotions",
                columns: new[] { "starts_at", "ends_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Before rolling back: delete the admin_actions rows whose action is promotion_add, promotion_change,
            // promotion_end or promotion_remove, or the narrower check constraint below refuses to be added.
            migrationBuilder.DropCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_admin_action_action",
                table: "admin_actions",
                sql: "action IN ('grant_credits','set_plan','suspend','unsuspend','resend_verification','feedback_status','two_step_off','operation_weight','account_mark','watchlist_ok','plan_credits')");

            migrationBuilder.DropTable(
                name: "pro_passes");

            migrationBuilder.DropTable(
                name: "promotions");

            migrationBuilder.DropColumn(
                name: "ai_credits_per_month",
                table: "user_plans");

            migrationBuilder.DropColumn(
                name: "ai_credits_until",
                table: "user_plans");
        }
    }
}
