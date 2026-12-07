using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// Zero-credit exports (the owner, 7 Dec 2026, #312: nobody is left without their PDF): once the month's connector
    /// credits are used, 3 PDF exports a day stay free (<c>freePdfExportsPerDay</c>, free and pro), and a Markdown export
    /// costs 0 on Free. Both editable on the admin's Credits page. Data only; the model is unchanged.
    /// </summary>
    public partial class FreePdfAndMarkdown : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = jsonb_set(caps, '{freePdfExportsPerDay}', '3'), updated_at = NOW() WHERE slug IN ('free', 'pro');
UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}', COALESCE(caps->'creditPoints', '{}'::jsonb) || '{""export.md"": 0}'::jsonb), updated_at = NOW() WHERE slug = 'free';
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"UPDATE plans SET caps = caps - 'freePdfExportsPerDay', updated_at = NOW();");
        }
    }
}
