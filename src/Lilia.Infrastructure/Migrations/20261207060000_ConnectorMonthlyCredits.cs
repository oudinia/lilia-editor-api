using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// Connector credits a month by plan (the owner, 7 Dec 2026, launch-bot #312): Free 10, Pro 75, every other plan -1
    /// (no monthly limit). Read only while <c>Connector:MonthlyCredits</c> is on; the daily <c>mcpActionsPerDay</c> stays
    /// for when it is off. Data only; the model is unchanged. Down removes the key, which the API reads as no limit.
    /// </summary>
    public partial class ConnectorMonthlyCredits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = jsonb_set(caps, '{mcpCreditsPerMonth}', '10'), updated_at = NOW() WHERE slug = 'free';
UPDATE plans SET caps = jsonb_set(caps, '{mcpCreditsPerMonth}', '75'), updated_at = NOW() WHERE slug = 'pro';
UPDATE plans SET caps = jsonb_set(caps, '{mcpCreditsPerMonth}', '-1'), updated_at = NOW() WHERE slug NOT IN ('free', 'pro');
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = caps - 'mcpCreditsPerMonth', updated_at = NOW();
");
        }
    }
}
