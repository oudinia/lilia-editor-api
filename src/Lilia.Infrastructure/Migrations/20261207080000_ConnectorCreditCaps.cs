using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// Per-document caps for monthly connector credits (the owner, 7 Dec 2026, launch-bot #312, second table): Free 30
    /// blocks, 5 equations, 3 figures and tables a document; every other plan -1 (none). Read only while
    /// <c>Connector:MonthlyCredits</c> is on; editable from the admin's Credits page. The points per action stay the
    /// API's defaults until the admin sets <c>creditPoints</c>. Data only; the model is unchanged.
    /// </summary>
    public partial class ConnectorCreditCaps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = caps || '{""maxBlocksPerDocument"": 30, ""maxEquationsPerDocument"": 5, ""maxFiguresTablesPerDocument"": 3}'::jsonb, updated_at = NOW() WHERE slug = 'free';
UPDATE plans SET caps = caps || '{""maxBlocksPerDocument"": -1, ""maxEquationsPerDocument"": -1, ""maxFiguresTablesPerDocument"": -1}'::jsonb, updated_at = NOW() WHERE slug <> 'free';
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = caps - 'maxBlocksPerDocument' - 'maxEquationsPerDocument' - 'maxFiguresTablesPerDocument', updated_at = NOW();
");
        }
    }
}
