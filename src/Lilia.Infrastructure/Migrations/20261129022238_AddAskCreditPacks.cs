using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAskCreditPacks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_ai_credit_reason",
                table: "ai_credit_ledger");

            migrationBuilder.CreateTable(
                name: "ask_credit_packs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    user_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    pack = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    credits = table.Column<int>(type: "integer", nullable: false),
                    used = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    stripe_session_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()"),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ask_credit_packs", x => x.id);
                    table.CheckConstraint("ck_ask_credit_pack_kind", "pack IN ('small','large')");
                    table.CheckConstraint("ck_ask_credit_pack_used", "used >= 0 AND used <= credits");
                    table.ForeignKey(
                        name: "FK_ask_credit_packs_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_ai_credit_reason",
                table: "ai_credit_ledger",
                sql: "reason IN ('grant','spend','adjustment','refund','pack')");

            migrationBuilder.CreateIndex(
                name: "ix_ask_credit_packs_user_expiry",
                table: "ask_credit_packs",
                columns: new[] { "user_id", "expires_at" });

            migrationBuilder.CreateIndex(
                name: "ux_ask_credit_packs_stripe_session",
                table: "ask_credit_packs",
                column: "stripe_session_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ask_credit_packs");

            migrationBuilder.DropCheckConstraint(
                name: "ck_ai_credit_reason",
                table: "ai_credit_ledger");

            migrationBuilder.AddCheckConstraint(
                name: "ck_ai_credit_reason",
                table: "ai_credit_ledger",
                sql: "reason IN ('grant','spend','adjustment','refund')");
        }
    }
}
