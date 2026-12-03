using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lilia.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddEpubConstructFindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "epub_construct_findings",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    construct_id = table.Column<Guid>(type: "uuid", nullable: true),
                    block_type = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    variant = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    version_slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    tool = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    message_id = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    severity = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    message = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    location = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    count = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false, defaultValue: "open"),
                    notes = table.Column<string>(type: "text", nullable: true),
                    first_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()"),
                    last_seen_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "NOW()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_epub_construct_findings", x => x.id);
                    table.CheckConstraint("ck_epub_construct_finding_status", "status IN ('open','avoid','accepted')");
                    table.CheckConstraint("ck_epub_construct_finding_tool", "tool IN ('epubcheck','ace')");
                    table.ForeignKey(
                        name: "FK_epub_construct_findings_epub_constructs_construct_id",
                        column: x => x.construct_id,
                        principalTable: "epub_constructs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_epub_construct_findings_epub_spec_versions_version_slug",
                        column: x => x.version_slug,
                        principalTable: "epub_spec_versions",
                        principalColumn: "slug",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_epub_construct_finding_version_status",
                table: "epub_construct_findings",
                columns: new[] { "version_slug", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_epub_construct_findings_construct_id",
                table: "epub_construct_findings",
                column: "construct_id");

            migrationBuilder.CreateIndex(
                name: "ux_epub_construct_finding_fingerprint",
                table: "epub_construct_findings",
                column: "fingerprint",
                unique: true);

            // EPUB v2 export, piece 2 (3 Dec 2026): data fixes in the EPUB catalog's own rows (UPDATE only, epub_*
            // tables only; the catalog is read by nothing but the EPUB v2 export, off in production, and the tests).
            migrationBuilder.Sql(CatalogFixes);
        }

        /// <summary>
        /// <list type="number">
        /// <item><c>biblioentry</c> and <c>endnote</c> are deprecated in EPUB 3.3 and 3.4 (SSV 1.1's change log of
        /// 25 Jun 2025: "to match their deprecation in DPUB-ARIA 1.1"; EPUBCheck 5.4.0 OPF-086b). The replacement the
        /// specification gives (DPUB-ARIA 1.1, doc-biblioentry) is a list item in the bibliography's list, which is what
        /// the writer then writes: a plain <c>li</c>.</item>
        /// <item><c>pageBreak</c> is dropped: Lilia's page break is a forced break in the PDF, not a print page number.
        /// The row keeps its span, epub:type and role, which the page list's markers (made from the label index) use.</item>
        /// <item>MathML's fallback is a picture (<c>altimg</c>): a formula KaTeX can't write, or any formula in EPUB 2,
        /// becomes an image with its LaTeX as alt text.</item>
        /// <item><c>embed</c> (raw LaTeX, TikZ) is rendered as a picture from the compile (<c>latex-picture</c>).</item>
        /// <item>Tables name where their notes and group headers go, figures their sub-figures (slots).</item>
        /// </list>
        /// </summary>
        private const string CatalogFixes = @"
UPDATE epub_construct_support s SET status = 'deprecated', notes = 'Deprecated in SSV 1.1 (25 Jun 2025) to match DPUB-ARIA 1.1; EPUBCheck 5.4.0 OPF-086b.'
FROM epub_constructs c
WHERE s.construct_id = c.id AND c.kind = 'structural-semantic' AND c.name IN ('biblioentry', 'endnote')
  AND s.version_slug IN ('epub-3.3', 'epub-3.4');
UPDATE epub_constructs SET notes = 'Deprecated in EPUB 3.3/3.4 (SSV 1.1, as doc-biblioentry in DPUB-ARIA 1.1). The replacement: an li in the bibliography''s list (the list and listitem roles), with no epub:type.', updated_at = NOW()
WHERE kind = 'structural-semantic' AND name = 'biblioentry';
UPDATE epub_constructs SET notes = 'Deprecated in EPUB 3.3/3.4 (SSV 1.1, as doc-endnote in DPUB-ARIA 1.1); endnotes on the container stays.', updated_at = NOW()
WHERE kind = 'structural-semantic' AND name = 'endnote';
UPDATE epub_block_mappings SET notes = 'Entries from the BibliographyEntries table; each is a plain li of the list (epub:type biblioentry is deprecated in 3.3/3.4, doc-biblioentry too).', updated_at = NOW()
WHERE block_type = 'bibliography' AND variant = '';

UPDATE epub_block_mappings SET disposition = 'drop', template_key = NULL, coverage_level = 'full',
  reason = 'Lilia''s page break is a forced break in the PDF, not a print page number: nothing is written. The page list comes from the PDF pages of labelled headings (the label index), with this row''s span, epub:type and role.',
  updated_at = NOW()
WHERE block_type = 'pageBreak' AND variant = '';

UPDATE epub_constructs SET fallback = 'altimg', updated_at = NOW()
WHERE (kind = 'xhtml-element' AND name = 'math') OR (kind = 'manifest-property' AND name = 'mathml');

UPDATE epub_block_mappings SET disposition = 'render', template_key = 'latex-picture', reason = NULL, coverage_level = 'partial',
  element_id = (SELECT id FROM epub_constructs WHERE kind = 'xhtml-element' AND name = 'figure'),
  inner_element_id = (SELECT id FROM epub_constructs WHERE kind = 'xhtml-element' AND name = 'img'),
  epub2_element_id = (SELECT id FROM epub_constructs WHERE kind = 'xhtml-element' AND name = 'div'),
  slots = '{""code"":""picture"",""caption"":""figcaption"",""label"":""id""}'::jsonb,
  notes = 'Raw LaTeX (TikZ, a custom environment) drawn as an SVG by the TikZ figures'' compile (standalone, sandbox, compile slots), with its caption and the source as alt text. A Typst embed, or one that doesn''t draw, is a visible placeholder.',
  updated_at = NOW()
WHERE block_type = 'embed' AND variant = '';

UPDATE epub_block_mappings SET slots = COALESCE(slots, '{}'::jsonb) || '{""headerGroups"":""tr.group-head"",""rowGroups"":""tbody"",""notes"":""div.table-notes"",""note"":""p.table-note"",""noteMark"":""sup.tnote""}'::jsonb, updated_at = NOW()
WHERE block_type = 'table' AND variant = '';
UPDATE epub_block_mappings SET slots = COALESCE(slots, '{}'::jsonb) || '{""subfigures"":""figure.subfigure"",""subcaption"":""figcaption""}'::jsonb, updated_at = NOW()
WHERE block_type IN ('figure', 'image') AND variant = '';
";

        private const string CatalogFixesUndo = @"
UPDATE epub_construct_support s SET status = 'supported', notes = NULL
FROM epub_constructs c
WHERE s.construct_id = c.id AND c.kind = 'structural-semantic' AND c.name IN ('biblioentry', 'endnote')
  AND s.version_slug IN ('epub-3.3', 'epub-3.4');
UPDATE epub_constructs SET notes = 'No paired role: doc-biblioentry is deprecated (EPUBCheck RSC-017).' WHERE kind = 'structural-semantic' AND name = 'biblioentry';
UPDATE epub_constructs SET notes = 'No paired role: doc-endnote is deprecated.' WHERE kind = 'structural-semantic' AND name = 'endnote';
UPDATE epub_block_mappings SET disposition = 'render', template_key = 'page-marker', reason = NULL, coverage_level = 'none' WHERE block_type = 'pageBreak' AND variant = '';
UPDATE epub_constructs SET fallback = 'alttext' WHERE (kind = 'xhtml-element' AND name = 'math') OR (kind = 'manifest-property' AND name = 'mathml');
UPDATE epub_block_mappings SET disposition = 'unsupported', template_key = NULL, element_id = NULL, inner_element_id = NULL, epub2_element_id = NULL, slots = NULL,
  coverage_level = 'unsupported',
  reason = 'Raw LaTeX (TikZ, custom environments) has no EPUB form yet; phase 3 chooses between a picture made from the compile and a visible placeholder.'
WHERE block_type = 'embed' AND variant = '';
UPDATE epub_block_mappings SET slots = slots - 'headerGroups' - 'rowGroups' - 'notes' - 'note' - 'noteMark' WHERE block_type = 'table' AND variant = '';
UPDATE epub_block_mappings SET slots = slots - 'subfigures' - 'subcaption' WHERE block_type IN ('figure', 'image') AND variant = '';
";

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CatalogFixesUndo);
            migrationBuilder.DropTable(
                name: "epub_construct_findings");
        }
    }
}
