using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// Quarter-credit prices (the owner, 8 Dec 2026, "option B"): on the free and pro plans an equation costs 0.75, a table
    /// 0.5, a figure 0.25 and a compile or check 1; the old shared <c>figureOrTable</c> price is removed. Every other stored
    /// key stays as it is (set from the admin). Data only; the model is unchanged.
    /// </summary>
    public partial class QuarterCreditPrices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}',
  (COALESCE(caps->'creditPoints', '{}'::jsonb) - 'figureOrTable')
  || '{""equation"": 0.75, ""table"": 0.5, ""figure"": 0.25, ""check"": 1}'::jsonb), updated_at = NOW()
WHERE slug IN ('free', 'pro');
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}',
  (COALESCE(caps->'creditPoints', '{}'::jsonb) - 'figure' - 'table')
  || '{""equation"": 1, ""figureOrTable"": 2, ""check"": 2}'::jsonb), updated_at = NOW()
WHERE slug = 'free';
UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}',
  (COALESCE(caps->'creditPoints', '{}'::jsonb) - 'figure' - 'table')
  || '{""equation"": 1, ""figureOrTable"": 2, ""check"": 1}'::jsonb), updated_at = NOW()
WHERE slug = 'pro';
");
        }
    }
}
