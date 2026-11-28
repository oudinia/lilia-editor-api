using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <summary>
    /// The models by plan, as the owner decided on 29 Nov 2026: Pro (and Beta) answer on Claude Sonnet 5.5, Pro Plus
    /// on Claude Opus 5.5; Free stays on Haiku 5.5 (AI:Free:Model). Sonnet 5.5 becomes the catalog default (the same
    /// price as Sonnet 5: $2 / $10 per million tokens, 0.3333 / 1.6667 credits per 1,000 at $0.006 a credit). Opus 5.5
    /// ($4 / $20: 0.6667 / 3.3333) is gated to the "team" rank, which Pro Plus now maps to (Plan.ModelTier), so Pro
    /// can't pick it. Data only; the model is unchanged. Down restores Sonnet 5 as the default and removes both rows.
    /// </summary>
    public partial class PlanModelsSonnet55Opus55 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
INSERT INTO ai_models (id, provider, display_name, tier_label, min_membership, credit_in_per_ktok, credit_out_per_ktok, context_window, max_output, supports_attachments, supports_vision, prompt_cache, is_default, enabled, sort_order, created_at, updated_at) VALUES
('claude-sonnet-5-5','anthropic','Sonnet 5.5','default','free',0.3333,1.6667,200000,16384,true,true,true,false,true,2,now(),now()),
('claude-opus-5-5','anthropic','Opus 5.5','premium','team',0.6667,3.3333,200000,16384,true,true,true,false,true,3,now(),now())
ON CONFLICT (id) DO UPDATE SET credit_in_per_ktok=EXCLUDED.credit_in_per_ktok, credit_out_per_ktok=EXCLUDED.credit_out_per_ktok,
  min_membership=EXCLUDED.min_membership, enabled=EXCLUDED.enabled, updated_at=now();
UPDATE ai_models SET is_default = false, updated_at = now() WHERE is_default AND id <> 'claude-sonnet-5-5';
UPDATE ai_models SET is_default = true, updated_at = now() WHERE id = 'claude-sonnet-5-5';
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
UPDATE ai_models SET is_default = false, updated_at = now() WHERE id = 'claude-sonnet-5-5';
UPDATE ai_models SET is_default = true, updated_at = now() WHERE id = 'claude-sonnet-5';
DELETE FROM ai_models WHERE id IN ('claude-sonnet-5-5','claude-opus-5-5');
");
        }
    }
}
