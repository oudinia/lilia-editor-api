using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// Plans rebalanced (the owner, 9 Dec 2026: "Yes, 5× and 8×", "just a ×10 for points"). Data only; the model is unchanged.
    /// <list type="bullet">
    /// <item>Connector credits counted ten to one, so a credit buys what it did: every price in <c>creditPoints</c> ×10
    /// (not the import's block count, not -1 or 0), Free 10 → 100 a month, Pro 75 → 500, Pro Plus no limit → 800 with
    /// Pro's prices; the operation pack rows ×10 (what they hold keeps its value).</item>
    /// <item>Ask Lilia: Free 75 → 100 credits a month, Pro 500 (unchanged), Pro Plus 1500 → 800: 1×, 5×, 8×.</item>
    /// </list>
    /// </summary>
    public partial class CreditsTimesTen : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}', (
    SELECT COALESCE(jsonb_object_agg(e.key,
        CASE WHEN e.key = 'import.unitBlocks' OR jsonb_typeof(e.value) <> 'number' OR (e.value #>> '{}')::numeric <= 0
             THEN e.value ELSE to_jsonb(trim_scale((e.value #>> '{}')::numeric * 10)) END), '{}'::jsonb)
    FROM jsonb_each(caps->'creditPoints') AS e)), updated_at = NOW()
WHERE slug IN ('free', 'pro') AND jsonb_typeof(caps->'creditPoints') = 'object';

UPDATE plans SET caps = caps || '{""mcpCreditsPerMonth"": 100, ""aiCreditsPerMonth"": 100}'::jsonb, updated_at = NOW() WHERE slug = 'free';
UPDATE plans SET caps = caps || '{""mcpCreditsPerMonth"": 500}'::jsonb, updated_at = NOW() WHERE slug = 'pro';
UPDATE plans SET caps = caps || jsonb_build_object('mcpCreditsPerMonth', 800, 'aiCreditsPerMonth', 800)
    || COALESCE((SELECT jsonb_build_object('creditPoints', p.caps->'creditPoints') FROM plans p
                 WHERE p.slug = 'pro' AND jsonb_typeof(p.caps->'creditPoints') = 'object'), '{}'::jsonb),
    updated_at = NOW()
WHERE slug = 'pro_plus';

UPDATE operation_credits SET delta = delta * 10;
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE operation_credits SET delta = delta / 10;

UPDATE plans SET caps = (caps - 'creditPoints') || '{""mcpCreditsPerMonth"": -1, ""aiCreditsPerMonth"": 1500}'::jsonb, updated_at = NOW() WHERE slug = 'pro_plus';
UPDATE plans SET caps = caps || '{""mcpCreditsPerMonth"": 75}'::jsonb, updated_at = NOW() WHERE slug = 'pro';
UPDATE plans SET caps = caps || '{""mcpCreditsPerMonth"": 10, ""aiCreditsPerMonth"": 75}'::jsonb, updated_at = NOW() WHERE slug = 'free';

UPDATE plans SET caps = jsonb_set(caps, '{creditPoints}', (
    SELECT COALESCE(jsonb_object_agg(e.key,
        CASE WHEN e.key = 'import.unitBlocks' OR jsonb_typeof(e.value) <> 'number' OR (e.value #>> '{}')::numeric <= 0
             THEN e.value ELSE to_jsonb(trim_scale((e.value #>> '{}')::numeric / 10)) END), '{}'::jsonb)
    FROM jsonb_each(caps->'creditPoints') AS e)), updated_at = NOW()
WHERE slug IN ('free', 'pro') AND jsonb_typeof(caps->'creditPoints') = 'object';
");
        }
    }
}
