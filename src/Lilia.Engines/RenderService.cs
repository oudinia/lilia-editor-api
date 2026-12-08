using Microsoft.Extensions.Configuration;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Lilia.Core.Blocks;

namespace Lilia.Engines;

public partial class RenderService : IRenderService
{
    private readonly LiliaDbContext _context;
    private readonly ILogger<RenderService> _logger;
    private readonly IDocumentWatermark? _watermark;
    private const int BlocksPerPage = 15;

    // The watermark (8 Dec 2026, #312): a document over its owner's per-document caps compiles with one, whichever route
    // compiles it from here (the preview's LaTeX path, the auto-fit, the page images, the source views).
    public RenderService(LiliaDbContext context, ILogger<RenderService> logger, IDocumentWatermark? watermark = null)
    {
        _context = context;
        _logger = logger;
        _watermark = watermark;
    }

    public async Task<int> GetPageCountAsync(Guid documentId)
    {
        var blockCount = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .CountAsync();

        return Math.Max(1, (int)Math.Ceiling((double)blockCount / BlocksPerPage));
    }

    public async Task<List<SectionDto>> GetSectionsAsync(Guid documentId)
    {
        var allBlocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .OrderBy(b => b.SortOrder)
            .ToListAsync();

        var headings = allBlocks.Where(b => b.Type == "heading").ToList();

        return headings.Select(h =>
        {
            var blockIndex = allBlocks.FindIndex(b => b.Id == h.Id);
            var startPage = (blockIndex / BlocksPerPage) + 1;

            var title = "Untitled";
            var level = 1;

            try
            {
                if (h.Content.RootElement.TryGetProperty("text", out var textProp))
                {
                    title = textProp.GetString() ?? "Untitled";
                }
                if (h.Content.RootElement.TryGetProperty("level", out var levelProp))
                {
                    level = levelProp.GetInt32();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse heading content for block {BlockId}", h.Id);
            }

            return new SectionDto(
                h.Id.ToString(),
                title,
                level,
                startPage,
                startPage + 1
            );
        }).ToList();
    }

    public async Task<string> RenderPageAsync(Guid documentId, int page)
    {
        var blocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .OrderBy(b => b.SortOrder)
            .Skip((page - 1) * BlocksPerPage)
            .Take(BlocksPerPage)
            .ToListAsync();

        _logger.LogDebug("[Render] Page {Page} has {Count} blocks: [{Types}]",
            page, blocks.Count, string.Join(", ", blocks.Select(b => b.Type)));

        // Check if any block is a bibliography block - if so, fetch entries (case-insensitive)
        var hasBibliography = blocks.Any(b => string.Equals(b.Type, "bibliography", StringComparison.OrdinalIgnoreCase));
        IEnumerable<BibliographyEntry>? bibEntries = null;
        if (hasBibliography)
        {
            bibEntries = await _context.BibliographyEntries
                .Where(e => e.DocumentId == documentId)
                .OrderBy(e => e.CiteKey)
                .ToListAsync();
            _logger.LogDebug("[Render] Found {Count} bibliography entries for document {DocId}",
                bibEntries.Count(), documentId);
        }

        var html = new StringBuilder();
        html.Append($"<div class=\"lilia-page\" data-page=\"{page}\">");

        foreach (var block in blocks)
        {
            html.Append($"<div data-block-id=\"{block.Id}\" class=\"studio-block\" data-block-type=\"{block.Type}\">");
            if (string.Equals(block.Type, "bibliography", StringComparison.OrdinalIgnoreCase) && bibEntries != null)
            {
                _logger.LogDebug("[Render] Rendering bibliography block with {Count} entries", bibEntries.Count());
                html.Append(RenderBibliographyEntriesHtml(bibEntries));
            }
            else
            {
                html.Append(RenderBlockToHtml(block));
            }
            html.Append("</div>");
        }

        html.Append("</div>");
        return html.ToString();
    }

    public async Task<string> RenderToHtmlAsync(Guid documentId)
    {
        var doc = await _context.Documents.FindAsync(documentId);
        var blocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .OrderBy(b => b.SortOrder)
            .ToListAsync();

        // Check if any block is a bibliography block - if so, fetch entries (case-insensitive)
        var hasBibliography = blocks.Any(b => string.Equals(b.Type, "bibliography", StringComparison.OrdinalIgnoreCase));
        IEnumerable<BibliographyEntry>? bibEntries = null;
        if (hasBibliography)
        {
            bibEntries = await _context.BibliographyEntries
                .Where(e => e.DocumentId == documentId)
                .OrderBy(e => e.CiteKey)
                .ToListAsync();
        }

        var html = new StringBuilder();

        // Apply multi-column CSS if document has columns > 1
        if (doc != null && doc.Columns > 1)
        {
            html.Append($"<div class=\"lilia-preview\" style=\"column-count: {doc.Columns}; column-gap: {doc.ColumnGap}cm;");
            if (doc.ColumnSeparator == "rule")
            {
                html.Append(" column-rule: 1px solid #ccc;");
            }
            html.Append("\">");
        }
        else
        {
            html.Append("<div class=\"lilia-preview\">");
        }

        foreach (var block in blocks)
        {
            html.Append($"<div data-block-id=\"{block.Id}\" class=\"studio-block\" data-block-type=\"{block.Type}\">");
            if (string.Equals(block.Type, "bibliography", StringComparison.OrdinalIgnoreCase) && bibEntries != null)
            {
                html.Append(RenderBibliographyEntriesHtml(bibEntries));
            }
            else
            {
                html.Append(RenderBlockToHtml(block));
            }
            html.Append("</div>");
        }

        html.Append("</div>");
        return html.ToString();
    }

    public string RenderBlockToHtml(Block block)
    {
        try
        {
            var raw = block.Content.RootElement;
            // Per-type renderers all call `content.TryGetProperty(...)`
            // which throws InvalidOperationException unless the root
            // is an Object. Legacy auto-seeded paragraphs have content
            // as a JSON string ("") — the underlying REGRESSION-001
            // shape. Coerce to an empty object so the renderer can do
            // its lookups and return clean empty markup.
            var content = raw.ValueKind == System.Text.Json.JsonValueKind.Object
                ? raw
                : System.Text.Json.JsonDocument.Parse("{}").RootElement;

            return block.Type.ToLowerInvariant() switch
            {
                "heading" or "header" => RenderHeadingToHtml(content),
                "paragraph" => RenderParagraphToHtml(content),
                "equation" => RenderEquationToHtml(content),
                "figure" or "image" => RenderFigureToHtml(content),
                "table" => RenderTableToHtml(content),
                "code" => RenderCodeToHtml(content),
                "list" => RenderListToHtml(content),
                "blockquote" or "quote" => RenderBlockquoteToHtml(content),
                "theorem" => RenderTheoremToHtml(content),
                "abstract" => RenderAbstractToHtml(content),
                "title" => RenderTitleToHtml(content),
                "tableofcontents" => $"<div class=\"table-of-contents\"><h3>{WebUtility.HtmlEncode(TocTitle.Custom(content) ?? "Table of Contents")}</h3><p>Auto-generated from headings</p></div>",
                "bibliography" => RenderBibliographyToHtml(content),
                "columnbreak" => "<div class=\"column-break\"><span class=\"column-break-label\">Column Break</span></div>",
                "columnlayout" => RenderColumnLayoutToHtml(content),
                "pagebreak" or "divider" => "<div class=\"page-break\"><span class=\"page-break-label\">Page Break</span></div>",
                "embed" => RenderEmbedToHtml(content),
                "algorithm" => RenderAlgorithmToHtml(content),
                "callout" => RenderCalloutToHtml(content),
                "footnote" => RenderFootnoteToHtml(content),
                "personalinfo" => RenderPersonalInfoToHtml(content),
                "photo" => RenderPhotoToHtml(content),
                "cvsection" => RenderCvSectionToHtml(content),
                "cventry" => RenderCvEntryToHtml(content),
                _ => $"<div class=\"block block-{WebUtility.HtmlEncode(block.Type)}\"></div>"
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to render block {BlockId} of type {BlockType}", block.Id, block.Type);
            return $"<div class=\"block block-error\">Error rendering block</div>";
        }
    }

    private string RenderHeadingToHtml(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var level = content.TryGetProperty("level", out var l) ? l.GetInt32() : 1;
        level = Math.Clamp(level, 1, 6);
        // A heading's inline maths set as the body's is (4 Dec 2026, the tester's retest: "The $abc$ conjecture" kept its
        // dollars in the HTML export), by the title's rule (TitleMaths: "Costs $5" stays text).
        var html = string.Concat(TitleMaths.Split(text).Select(p =>
        {
            var encoded = WebUtility.HtmlEncode(p.Text);
            return p.IsMaths ? $"<span class=\"inline-math\" data-latex=\"{encoded}\">${encoded}$</span>" : encoded;
        }));
        return $"<h{level} class=\"heading\">{html}</h{level}>";
    }

    private string RenderParagraphToHtml(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var processed = ProcessInlineContent(text);
        var align = ParagraphAlign(content);
        var style = align is null ? "" : $" style=\"text-align:{align}\"";
        return $"<p class=\"paragraph\"{style}>{processed}</p>";
    }

    /// <summary>
    /// Determines whether an equation block renders in display mode.
    ///
    /// Two conventions coexist in stored block content:
    ///   - newer: <c>"equationMode": "inline" | "display"</c> (authoritative when present)
    ///   - legacy: <c>"displayMode": true | false</c> boolean
    ///
    /// Precedence: if <c>equationMode</c> is present it wins; otherwise fall
    /// back to the legacy boolean; default to display when neither is set.
    /// (Previously the legacy <c>displayMode:false</c> was silently ignored
    /// whenever <c>equationMode</c> was absent, forcing inline math to render
    /// as a numbered display equation.)
    /// </summary>
    private static bool ResolveDisplayMode(JsonElement content)
    {
        if (content.TryGetProperty("equationMode", out var em) && em.ValueKind == JsonValueKind.String)
            return !string.Equals(em.GetString(), "inline", StringComparison.OrdinalIgnoreCase);

        if (content.TryGetProperty("displayMode", out var d))
        {
            if (d.ValueKind == JsonValueKind.False) return false;
            if (d.ValueKind == JsonValueKind.True) return true;
        }

        return true; // default: display
    }

    private string RenderEquationToHtml(JsonElement content)
    {
        // ReadDisplaySource (8 Nov 2026): an align body keeps its environment; bare rows were a red KaTeX error.
        var latex = EquationContent.ReadDisplaySource(content);

        var displayMode = ResolveDisplayMode(content);

        // Strip MathLive placeholder artifacts
        latex = latex.Replace("\\placeholder{}", "").Replace("\\placeholder", "");

        var escaped = WebUtility.HtmlEncode(latex);

        // Auto-detect paragraph-level math environments
        var containsParagraphEnv = ParagraphMathEnvironments.Any(env =>
            latex.Contains($"\\begin{{{env}}}"));

        var needsHost = latex.Contains(@"\begin{split}", StringComparison.Ordinal);
        if (displayMode || containsParagraphEnv || needsHost)
        {
            return $"<div class=\"equation display-math\" data-latex=\"{escaped}\">$${escaped}$$</div>";
        }
        return $"<span class=\"inline-math\" data-latex=\"{escaped}\">${escaped}$</span>";
    }

    private string RenderFigureToHtml(JsonElement content)
    {
        var src = content.TryGetProperty("src", out var s) ? s.GetString() ?? "" : "";
        var alt = content.TryGetProperty("alt", out var a) ? a.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var c) ? c.GetString() ?? "" : "";
        var position = content.TryGetProperty("position", out var p) ? p.GetString() ?? "center" : "center";
        var placement = content.TryGetProperty("placement", out var pl) ? pl.GetString() ?? "auto" : "auto";

        var srcEscaped = WebUtility.HtmlEncode(src);
        var altEscaped = WebUtility.HtmlEncode(alt);
        var captionEscaped = WebUtility.HtmlEncode(caption);

        var widthPercent = (int)(FigureWidth.Fraction(content) * 100);
        var textAlign = position switch
        {
            "left" => "left",
            "right" => "right",
            _ => "center"
        };

        var html = new StringBuilder();

        // Check for subfigures
        if (content.TryGetProperty("subfigures", out var subfigures) && subfigures.ValueKind == JsonValueKind.Array && subfigures.GetArrayLength() > 0)
        {
            html.Append($"<figure class=\"figure figure-placement-{WebUtility.HtmlEncode(placement)}\" style=\"width: {widthPercent}%; text-align: {textAlign}\">");
            html.Append("<div class=\"subfigures\" style=\"display: flex; gap: 1em; justify-content: center;\">");
            foreach (var subfig in subfigures.EnumerateArray())
            {
                var subSrc = subfig.TryGetProperty("src", out var ss) ? ss.GetString() ?? "" : "";
                var subAlt = subfig.TryGetProperty("alt", out var sa) ? sa.GetString() ?? "" : "";
                var subCaption = subfig.TryGetProperty("caption", out var sc) ? sc.GetString() ?? "" : "";
                html.Append("<figure class=\"subfigure\" style=\"flex: 1;\">");
                html.Append($"<img src=\"{WebUtility.HtmlEncode(subSrc)}\" alt=\"{WebUtility.HtmlEncode(subAlt)}\" />");
                if (!string.IsNullOrEmpty(subCaption))
                    html.Append($"<figcaption>{WebUtility.HtmlEncode(subCaption)}</figcaption>");
                html.Append("</figure>");
            }
            html.Append("</div>");
            if (!string.IsNullOrEmpty(caption))
                html.Append($"<figcaption>{captionEscaped}</figcaption>");
            html.Append("</figure>");
        }
        else
        {
            html.Append($"<figure class=\"figure figure-placement-{WebUtility.HtmlEncode(placement)}\" style=\"width: {widthPercent}%; text-align: {textAlign}\">");
            html.Append($"<img src=\"{srcEscaped}\" alt=\"{altEscaped}\" />");
            if (!string.IsNullOrEmpty(caption))
            {
                html.Append($"<figcaption>{captionEscaped}</figcaption>");
            }
            html.Append("</figure>");
        }

        return html.ToString();
    }

    private string RenderTableToHtml(JsonElement content)
    {
        var html = new StringBuilder();
        html.Append("<div class=\"table-container\"><table class=\"table\">");

        // Table caption
        if (content.TryGetProperty("caption", out var captionProp) && captionProp.ValueKind == JsonValueKind.String)
        {
            var captionText = captionProp.GetString() ?? "";
            if (!string.IsNullOrEmpty(captionText))
                html.Append($"<caption>{WebUtility.HtmlEncode(captionText)}</caption>");
        }

        // Read column alignments
        string[] colAlignments = [];
        if (content.TryGetProperty("columnAlign", out var alignProp) && alignProp.ValueKind == JsonValueKind.Array)
        {
            colAlignments = alignProp.EnumerateArray()
                .Select(a => a.GetString()?.ToLowerInvariant() ?? "l")
                .ToArray();
        }

        // The editor stores column headings in their own "headers" array. Only
        // "rows" was read, and the first data row was promoted to <th> to stand
        // in for them — so a real table lost its headings AND had its first row
        // of data mislabelled as headings (2026-09-09). When "headers" is
        // present it is the header row and every row is data; without it, the
        // old first-row-is-header behaviour still applies, which is what
        // LaTeX-imported tables rely on.
        var explicitHeaders = content.TryGetProperty("headers", out var headersEl)
                              && headersEl.ValueKind == JsonValueKind.Array
                              && headersEl.GetArrayLength() > 0;

        if (explicitHeaders)
        {
            html.Append("<tr>");
            foreach (var header in headersEl.EnumerateArray())
            {
                html.Append($"<th>{WebUtility.HtmlEncode(GetCellText(header))}</th>");
            }
            html.Append("</tr>");
        }

        if (content.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            var isFirst = !explicitHeaders;
            foreach (var row in rows.EnumerateArray())
            {
                html.Append("<tr>");
                if (row.ValueKind == JsonValueKind.Array)
                {
                    var colIdx = 0;
                    foreach (var cell in row.EnumerateArray())
                    {
                        var cellText = GetCellText(cell);
                        var escaped = WebUtility.HtmlEncode(cellText);
                        var tag = isFirst ? "th" : "td";

                        var attrs = new StringBuilder();

                        // Column alignment
                        if (colIdx < colAlignments.Length)
                        {
                            var textAlign = colAlignments[colIdx] switch
                            {
                                "c" => "center",
                                "r" => "right",
                                _ => (string?)null
                            };
                            if (textAlign != null)
                                attrs.Append($" style=\"text-align: {textAlign}\"");
                        }

                        // Colspan
                        var colspan = GetCellIntProp(cell, "colspan", 1);
                        if (colspan > 1)
                            attrs.Append($" colspan=\"{colspan}\"");

                        // Rowspan
                        var rowspan = GetCellIntProp(cell, "rowspan", 1);
                        if (rowspan > 1)
                            attrs.Append($" rowspan=\"{rowspan}\"");

                        html.Append($"<{tag}{attrs}>{escaped}</{tag}>");
                        colIdx += Math.Max(colspan, 1);
                    }
                }
                html.Append("</tr>");
                isFirst = false;
            }
        }

        html.Append("</table></div>");
        return html.ToString();
    }

    private string RenderCodeToHtml(JsonElement content)
    {
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var language = content.TryGetProperty("language", out var l) ? l.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var cap) ? cap.GetString() ?? "" : "";
        var lineNumbers = content.TryGetProperty("lineNumbers", out var ln) && ln.ValueKind == JsonValueKind.True;
        var escaped = WebUtility.HtmlEncode(code);
        var langAttr = !string.IsNullOrEmpty(language) ? $" data-language=\"{WebUtility.HtmlEncode(language)}\"" : "";
        var lineNumClass = lineNumbers ? " line-numbers" : "";

        var html = new StringBuilder();
        html.Append($"<div class=\"code-block{lineNumClass}\"{langAttr}>");
        html.Append($"<code>{escaped}</code>");
        if (!string.IsNullOrEmpty(caption))
        {
            html.Append($"<figcaption>{WebUtility.HtmlEncode(caption)}</figcaption>");
        }
        html.Append("</div>");
        return html.ToString();
    }

    private string RenderListToHtml(JsonElement content)
    {
        // kind / listType / ordered, as every emitter reads them (ListKind).
        var isOrdered = ListKind.Of(content) == ListKind.Numbered;

        var tag = isOrdered ? "ol" : "ul";

        var html = new StringBuilder();

        // Build attributes for the list element
        var attrs = new StringBuilder();
        attrs.Append($" class=\"list\"");

        if (isOrdered)
        {
            // Label format → HTML type attribute
            if (content.TryGetProperty("labelFormat", out var lfProp))
            {
                var labelFormat = lfProp.GetString() ?? "number";
                var typeAttr = labelFormat switch
                {
                    "alpha" => "a",
                    "Alpha" => "A",
                    "roman" => "i",
                    "Roman" => "I",
                    _ => (string?)null // "number" is default
                };
                if (typeAttr != null)
                    attrs.Append($" type=\"{typeAttr}\"");
            }

            // Support start number for ordered lists
            if (content.TryGetProperty("start", out var startProp) && startProp.TryGetInt32(out var startNum) && startNum != 1)
            {
                attrs.Append($" start=\"{startNum}\"");
            }
        }

        html.Append($"<{tag}{attrs}>");

        if (content.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                RenderListItemToHtml(item, isOrdered, html);
            }
        }

        html.Append($"</{tag}>");
        return html.ToString();
    }

    private void RenderListItemToHtml(JsonElement item, bool parentIsOrdered, StringBuilder html)
    {
        // Support both string items and object items with text/richText/children properties
        string itemText;
        JsonElement? children = null;

        if (item.ValueKind == JsonValueKind.String)
        {
            itemText = item.GetString() ?? "";
        }
        else if (item.ValueKind == JsonValueKind.Object)
        {
            // Handle object format: { text?: string, richText?: Array<{text: string}>, children?: [...] }
            if (item.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                itemText = textProp.GetString() ?? "";
            }
            else if (item.TryGetProperty("richText", out var richTextProp) && richTextProp.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var span in richTextProp.EnumerateArray())
                {
                    if (span.TryGetProperty("text", out var spanText) && spanText.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(spanText.GetString() ?? "");
                    }
                }
                itemText = sb.ToString();
            }
            else
            {
                itemText = "";
            }

            // Check for nested children
            if (item.TryGetProperty("children", out var childrenProp) && childrenProp.ValueKind == JsonValueKind.Array && childrenProp.GetArrayLength() > 0)
            {
                children = childrenProp;
            }
        }
        else
        {
            itemText = "";
        }

        var escaped = ProcessInlineContent(itemText);
        html.Append($"<li>{escaped}");

        // Render nested list if children present
        if (children.HasValue)
        {
            // The sub-list's own kind when the item says (API #483), else the parent's.
            var nestedOrdered = ListItemKind.ChildrenOrdered(item, parentIsOrdered);
            var nestedTag = nestedOrdered ? "ol" : "ul";
            html.Append($"<{nestedTag}>");
            foreach (var child in children.Value.EnumerateArray())
            {
                RenderListItemToHtml(child, nestedOrdered, html);
            }
            html.Append($"</{nestedTag}>");
        }

        html.Append("</li>");
    }

    private string RenderAbstractToHtml(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var processed = ProcessInlineContent(text);
        return $"<div class=\"abstract\"><h3>Abstract</h3><p>{processed}</p></div>";
    }

    private string RenderTitleToHtml(JsonElement content)
    {
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var author = content.TryGetProperty("author", out var a) ? a.GetString() ?? "" : "";
        var date = content.TryGetProperty("date", out var d) ? d.GetString() ?? "" : "";
        var sb = new StringBuilder("<div class=\"title-block\" style=\"text-align:center\">");
        if (!string.IsNullOrWhiteSpace(title))
            sb.Append($"<h1 class=\"doc-title\">{ProcessInlineContent(title)}</h1>");
        if (!string.IsNullOrWhiteSpace(author))
            sb.Append($"<p class=\"doc-author\">{ProcessInlineContent(author)}</p>");
        if (!string.IsNullOrWhiteSpace(date))
            sb.Append($"<p class=\"doc-date\">{ProcessInlineContent(date)}</p>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private string RenderBlockquoteToHtml(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var processed = ProcessInlineContent(text);
        return $"<blockquote class=\"blockquote\">{processed}</blockquote>";
    }

    private string RenderTheoremToHtml(JsonElement content)
    {
        var theoremType = content.TryGetProperty("theoremType", out var tt) ? tt.GetString() ?? "theorem" : "theorem";
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = content.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
        var numbered = !content.TryGetProperty("numbered", out var numProp) || numProp.ValueKind != JsonValueKind.False;
        var label = content.TryGetProperty("label", out var labelProp) ? labelProp.GetString() ?? "" : "";

        var typeEscaped = WebUtility.HtmlEncode(theoremType);
        var titleEscaped = WebUtility.HtmlEncode(title);
        var processed = ProcessInlineContent(text);

        var isProof = theoremType == "proof";
        var bodyClass = isProof ? "theorem-body" : "theorem-body italic";

        var html = new StringBuilder();
        var numberedClass = numbered ? "" : " unnumbered";
        html.Append($"<div class=\"theorem theorem-{typeEscaped}{numberedClass}\"");
        if (!string.IsNullOrEmpty(label))
        {
            html.Append($" id=\"{WebUtility.HtmlEncode(label)}\"");
        }
        html.Append(">");
        html.Append($"<div class=\"theorem-header\"><strong>{char.ToUpper(typeEscaped[0])}{typeEscaped[1..]}</strong>");
        if (!string.IsNullOrEmpty(title))
        {
            html.Append($" ({titleEscaped})");
        }
        html.Append(".</div>");
        html.Append($"<div class=\"{bodyClass}\">{processed}</div>");
        if (isProof)
        {
            html.Append("<div class=\"qed\">&#9633;</div>");
        }
        html.Append("</div>");
        return html.ToString();
    }

    private string RenderBibliographyToHtml(JsonElement content)
    {
        // This is called when we don't have entries - just return placeholder
        return "<div class=\"bibliography\"><h3>References</h3><div class=\"bibliography-entries\"></div></div>";
    }

    private string RenderEmbedToHtml(JsonElement content)
    {
        var engine = content.TryGetProperty("engine", out var e) ? e.GetString() ?? "latex" : "latex";
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var cap) ? cap.GetString() ?? "" : "";
        var escaped = WebUtility.HtmlEncode(code);
        var html = $"<div class=\"embed embed-{WebUtility.HtmlEncode(engine)}\">";
        html += $"<pre><code>{escaped}</code></pre>";
        if (!string.IsNullOrEmpty(caption))
            html += $"<p class=\"embed-caption\">{WebUtility.HtmlEncode(caption)}</p>";
        html += "</div>";
        return html;
    }

    private string RenderAlgorithmToHtml(JsonElement content)
    {
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var cap) ? cap.GetString() ?? "" : "";
        var html = "<div class=\"algorithm\">";
        if (!string.IsNullOrEmpty(title))
            html += $"<h4 class=\"algorithm-title\">{WebUtility.HtmlEncode(title)}</h4>";
        html += $"<pre class=\"algorithm-code\"><code>{WebUtility.HtmlEncode(code)}</code></pre>";
        if (!string.IsNullOrEmpty(caption))
            html += $"<p class=\"algorithm-caption\">{WebUtility.HtmlEncode(caption)}</p>";
        html += "</div>";
        return html;
    }

    private string RenderCalloutToHtml(JsonElement content)
    {
        var variant = content.TryGetProperty("variant", out var v) ? v.GetString() ?? "note" : "note";
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = content.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
        var html = $"<div class=\"callout callout-{WebUtility.HtmlEncode(variant)}\">";
        if (!string.IsNullOrEmpty(title))
            html += $"<p class=\"callout-title\">{WebUtility.HtmlEncode(title)}</p>";
        html += $"<p class=\"callout-text\">{ProcessInlineContent(text)}</p>";
        html += "</div>";
        return html;
    }

    private string RenderFootnoteToHtml(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        return $"<span class=\"footnote\">{ProcessInlineContent(text)}</span>";
    }

    // ── CV blocks (HTML preview) ─────────────────────────────────────

    private string RenderPersonalInfoToHtml(JsonElement content)
    {
        var name = JsonStr(content, "name");
        var headline = JsonStr(content, "headline");
        var email = JsonStr(content, "email");
        var homepage = JsonStr(content, "homepage");
        var location = JsonStr(content, "location");
        var sb = new StringBuilder("<div class=\"cv-personal-info\">");
        if (!string.IsNullOrEmpty(name))
            sb.Append($"<h1 class=\"cv-name\">{WebUtility.HtmlEncode(name)}</h1>");
        if (!string.IsNullOrEmpty(headline))
            sb.Append($"<p class=\"cv-headline\">{WebUtility.HtmlEncode(headline)}</p>");
        var bits = new List<string>();
        if (!string.IsNullOrEmpty(email)) bits.Add(WebUtility.HtmlEncode(email));
        if (content.TryGetProperty("phones", out var phonesEl) && phonesEl.ValueKind == JsonValueKind.Array)
            foreach (var p in phonesEl.EnumerateArray())
            {
                var num = p.TryGetProperty("number", out var n) ? n.GetString() : null;
                if (!string.IsNullOrEmpty(num)) bits.Add(WebUtility.HtmlEncode(num));
            }
        if (!string.IsNullOrEmpty(location)) bits.Add(WebUtility.HtmlEncode(location));
        if (!string.IsNullOrEmpty(homepage)) bits.Add($"<a href=\"{WebUtility.HtmlEncode(homepage)}\">{WebUtility.HtmlEncode(homepage)}</a>");
        if (bits.Count > 0)
            sb.Append($"<p class=\"cv-contact\">{string.Join(" · ", bits)}</p>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private string RenderPhotoToHtml(JsonElement content)
    {
        var src = JsonStr(content, "src");
        if (string.IsNullOrEmpty(src)) return "<div class=\"cv-photo cv-photo-placeholder\">[photo]</div>";
        var size = content.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt32() : 64;
        var position = JsonStr(content, "position");
        return $"<div class=\"cv-photo cv-photo-{WebUtility.HtmlEncode(position)}\"><img src=\"{WebUtility.HtmlEncode(src)}\" alt=\"\" style=\"height:{size}px;\" /></div>";
    }

    private string RenderCvSectionToHtml(JsonElement content)
    {
        var title = JsonStr(content, "title");
        return $"<h2 class=\"cv-section-title\">{WebUtility.HtmlEncode(title)}</h2>";
    }

    private string RenderCvEntryToHtml(JsonElement content)
    {
        var period = JsonStr(content, "period");
        var role = JsonStr(content, "role");
        var org = JsonStr(content, "org");
        var location = JsonStr(content, "location");
        var description = JsonStr(content, "description");
        var sb = new StringBuilder("<div class=\"cv-entry\">");
        sb.Append("<div class=\"cv-entry-head\">");
        sb.Append($"<span class=\"cv-entry-role\">{WebUtility.HtmlEncode(role)}</span>");
        if (!string.IsNullOrEmpty(org)) sb.Append($"<span class=\"cv-entry-org\">, {WebUtility.HtmlEncode(org)}</span>");
        if (!string.IsNullOrEmpty(location)) sb.Append($"<span class=\"cv-entry-location\"> — {WebUtility.HtmlEncode(location)}</span>");
        if (!string.IsNullOrEmpty(period)) sb.Append($"<span class=\"cv-entry-period\">{WebUtility.HtmlEncode(period)}</span>");
        sb.Append("</div>");
        var highlight = JsonStr(content, "highlight");
        if (!string.IsNullOrEmpty(highlight))
            sb.Append($"<p class=\"cv-entry-highlight\"><em>{ProcessInlineContent(highlight)}</em></p>");
        if (!string.IsNullOrEmpty(description))
            sb.Append($"<p class=\"cv-entry-description\">{ProcessInlineContent(description)}</p>");
        var tech = CvTech(content);
        if (tech.Count > 0)
            sb.Append($"<p class=\"cv-entry-tech\"><small>{WebUtility.HtmlEncode(string.Join(", ", tech))}</small></p>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private string RenderBibliographyEntriesHtml(IEnumerable<BibliographyEntry> entries)
    {
        var html = new StringBuilder();
        html.Append("<div class=\"bibliography\">");
        html.Append("<h3>References</h3>");
        html.Append("<div class=\"bibliography-entries\">");

        foreach (var entry in entries)
        {
            html.Append($"<div class=\"bib-entry\" data-cite-key=\"{WebUtility.HtmlEncode(entry.CiteKey)}\">");
            html.Append($"<span class=\"bib-key\">[{WebUtility.HtmlEncode(entry.CiteKey)}]</span> ");

            // Build citation from entry data
            try
            {
                var data = entry.Data?.RootElement;
                if (data.HasValue)
                {
                    var parts = new List<string>();

                    if (data.Value.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.String)
                    {
                        var authorStr = author.GetString();
                        if (!string.IsNullOrEmpty(authorStr))
                            parts.Add(WebUtility.HtmlEncode(authorStr));
                    }

                    if (data.Value.TryGetProperty("year", out var year) && year.ValueKind == JsonValueKind.String)
                    {
                        var yearStr = year.GetString();
                        if (!string.IsNullOrEmpty(yearStr))
                            parts.Add($"({WebUtility.HtmlEncode(yearStr)})");
                    }

                    if (data.Value.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                    {
                        var titleStr = title.GetString();
                        if (!string.IsNullOrEmpty(titleStr))
                            parts.Add($"<em>{WebUtility.HtmlEncode(titleStr)}</em>");
                    }

                    if (data.Value.TryGetProperty("journal", out var journal) && journal.ValueKind == JsonValueKind.String)
                    {
                        var journalStr = journal.GetString();
                        if (!string.IsNullOrEmpty(journalStr))
                            parts.Add(WebUtility.HtmlEncode(journalStr));
                    }

                    if (data.Value.TryGetProperty("publisher", out var publisher) && publisher.ValueKind == JsonValueKind.String)
                    {
                        var publisherStr = publisher.GetString();
                        if (!string.IsNullOrEmpty(publisherStr))
                            parts.Add(WebUtility.HtmlEncode(publisherStr));
                    }

                    html.Append(string.Join(". ", parts));
                    if (parts.Count > 0) html.Append(".");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse bibliography entry {CiteKey}", entry.CiteKey);
                html.Append(WebUtility.HtmlEncode(entry.CiteKey));
            }

            html.Append("</div>");
        }

        html.Append("</div></div>");
        return html.ToString();
    }

    /// <summary>
    /// Paired marker block: `mode = "start" | "end"` with `columns = 1|2|3`.
    /// Start opens a multicol region; end closes it. LaTeX export emits
    /// `\begin{multicols}{N}` / `\end{multicols}`. HTML emits a column-count
    /// wrapper open/close.
    /// </summary>
    private static string RenderColumnLayoutToLatex(JsonElement content)
    {
        var mode = content.TryGetProperty("mode", out var m) ? m.GetString() ?? "start" : "start";
        if (string.Equals(mode, "end", StringComparison.OrdinalIgnoreCase))
            return @"\end{multicols}";
        var columns = content.TryGetProperty("columns", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 2;
        columns = Math.Clamp(columns, 1, 3);
        // \begin{multicols}{1} is illegal — multicol requires >= 2. For columns=1
        // emit \onecolumn which is the LaTeX idiom for single-column mid-document.
        return columns >= 2
            ? $@"\begin{{multicols}}{{{columns}}}"
            : @"\onecolumn";
    }

    private static string RenderColumnLayoutToHtml(JsonElement content)
    {
        var mode = content.TryGetProperty("mode", out var m) ? m.GetString() ?? "start" : "start";
        if (string.Equals(mode, "end", StringComparison.OrdinalIgnoreCase))
            return "</div><!-- /column-layout -->";
        var columns = content.TryGetProperty("columns", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 2;
        columns = Math.Clamp(columns, 1, 3);
        return $"<div class=\"column-layout\" style=\"column-count: {columns}; column-gap: 1.5cm;\">";
    }

    private string ProcessInlineContent(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        // Expand brace-less LaTeX date/author tokens BEFORE HtmlEncode —
        // HTML preview has no TeX engine, so \today must become a real date
        // (Sample Report: "Date: \today").
        text = ExpandBareLatexMetaTokensForDisplay(text);

        // First escape HTML
        var result = WebUtility.HtmlEncode(text);

        // Display math: $$...$$
        result = Regex.Replace(result, @"\$\$(.+?)\$\$",
            m => $"<div class=\"display-math\" data-latex=\"{m.Groups[1].Value}\">$${m.Groups[1].Value}$$</div>");

        // Inline math: $...$ (but not $$...$$)
        result = Regex.Replace(result, @"(?<![\\$])\$(?!\$)(.+?)(?<![\\$])\$(?!\$)",
            m => $"<span class=\"inline-math\" data-latex=\"{m.Groups[1].Value}\">${m.Groups[1].Value}$</span>");

        // Bold: **...**
        result = Regex.Replace(result, @"\*\*(.+?)\*\*",
            m => $"<strong>{m.Groups[1].Value}</strong>");

        // Italic: *...*
        result = Regex.Replace(result, @"\*(.+?)\*",
            m => $"<em>{m.Groups[1].Value}</em>");

        // Underline: __...__
        result = Regex.Replace(result, @"__(.+?)__",
            m => $"<u>{m.Groups[1].Value}</u>");

        // Strikethrough: ~~...~~
        result = Regex.Replace(result, @"~~(.+?)~~",
            m => $"<del>{m.Groups[1].Value}</del>");

        // Inline code: `...`. Not TeX's opening quote ``…'' (launch-bot #141, 17 Nov 2026).
        result = Regex.Replace(result, @"(?<!`)`(?!`)([^`\n]+?)`(?!`)",
            m => $"<code>{m.Groups[1].Value}</code>");

        // Citations: \cite{{...}}
        result = Regex.Replace(result, @"\\cite\{(.+?)\}",
            m => $"<cite data-cite=\"{m.Groups[1].Value}\">[{m.Groups[1].Value}]</cite>");

        // References: \ref{{...}}, \cref{{...}}
        result = Regex.Replace(result, @"\\(?:c?ref|Cref|eqref)\{(.+?)\}",
            m => $"<a class=\"ref\" data-ref=\"{m.Groups[1].Value}\">{m.Groups[1].Value}</a>");

        // URLs: \url{{...}}
        // A link's \# and \% (escaped for LaTeX, #64) are # and % in the page.
        static string Url(string u) => u.Replace(@"\#", "#").Replace(@"\%", "%");
        result = Regex.Replace(result, @"\\url\{(.+?)\}",
            m => $"<a href=\"{Url(m.Groups[1].Value)}\" class=\"url\" target=\"_blank\" rel=\"noopener\">{Url(m.Groups[1].Value)}</a>");

        // Hyperlinks: \href{{url}}{{text}}
        result = Regex.Replace(result, @"\\href\{(.+?)\}\{(.+?)\}",
            m => $"<a href=\"{Url(m.Groups[1].Value)}\" target=\"_blank\" rel=\"noopener\">{m.Groups[2].Value}</a>");

        return result;
    }

    // Set of package names already loaded by the default preamble — used
    // by BuildImportedPackageLinesFromDoc to avoid double-loading them
    // when the imported preamble had them. Class directive / option
    // logic moved to LaTeXPreambleBuilder under LILIA-120.
    private static readonly HashSet<string> DefaultPreamblePackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "inputenc", "fontenc", "textcomp", "lmodern",
        "amsmath", "amssymb", "amsfonts", "amsthm", "mathtools", "mathrsfs", "cancel", "siunitx",
        "microtype", "setspace", "parskip",
        "graphicx", "float", "caption", "subcaption", "xcolor",
        "booktabs", "multirow", "tabularx", "longtable", "array", "threeparttable", "threeparttablex",
        "enumitem", "listings",
        "algorithm", "algorithmic",
        "tcolorbox", "hyperref", "cleveref", "csquotes",
        "geometry", "babel",
        // Typeface / math-font / symbol packages that conflict with amsmath.
        "newtxtext", "newtxmath", "mathptmx", "txfonts", "pxfonts",
        "mathpazo", "fourier", "libertine", "palatino", "utopia",
        "charter", "cmbright", "kpfonts", "eulervm",
        "wasysym", "mathabx", "stix", "stix2", "times",
        // MnSymbol (Mathpix's LaTeX preamble loads it) redefines amssymb's symbols: "Command \centerdot already
        // defined" stopped a bulk-imported PDF's compile (21 Nov 2026).
        "MnSymbol",
        "fontspec", "unicode-math", "polyglossia",
        // newspaper (Overleaf template) depends on yfonts.sty which isn't on
        // default texlive. Shimmed via LaTeXPreamble.NewspaperShims.
        "newspaper", "yfonts"
    };

    /// <summary>
    /// Class directive builder — thin wrapper over
    /// <see cref="LaTeXPreambleBuilder.BuildClassDirective"/>. The
    /// duplicate logic that used to live here was consolidated under
    /// LILIA-120 so export and live-render emit identical preambles.
    /// </summary>
    private static string BuildDocumentClassDirectiveFromDoc(Document doc) =>
        LaTeXPreambleBuilder.BuildClassDirective(doc);

    private static string BuildImportedPackageLinesFromDoc(Document doc)
    {
        if (string.IsNullOrWhiteSpace(doc.LatexPackages)) return string.Empty;
        try
        {
            using var json = JsonDocument.Parse(doc.LatexPackages);
            if (json.RootElement.ValueKind != JsonValueKind.Array) return string.Empty;
            // LILIA-130: build the body first, then prepend the comment
            // only when at least one package actually emitted. Previously
            // we wrote the comment unconditionally, so a doc whose
            // LatexPackages array contained only DefaultPreamblePackages
            // (or was empty after filtering) ended up with a "Packages
            // preserved from imported preamble" header followed by
            // nothing — confusing on new (non-imported) docs.
            var body = new StringBuilder();
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pkg in json.RootElement.EnumerateArray())
            {
                var name = pkg.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (DefaultPreamblePackages.Contains(name)) continue;
                // The citation package is the export's to choose (natbib, or biblatex as an option): an
                // imported biblatex beside it stopped the compile ("\bibhang already defined"; 26 Oct 2026).
                if (LaTeXPreamble.IsCitationPackage(name)) continue;
                // algorithm2e / algpseudocode clash with the algorithm + algorithmic pair Lilia loads for its algorithm
                // blocks: left out, as from the custom preamble (launch-bot #138, 17 Nov 2026: "\listofalgorithms already defined").
                if (LaTeXPreamble.ClashesWithAlgorithmPackages(name)) continue;
                if (!emitted.Add(name)) continue;
                var o = pkg.TryGetProperty("options", out var opel) ? opel.GetString() : null;
                var load = string.IsNullOrWhiteSpace(o)
                    ? $"\\usepackage{{{name}}}"
                    : $"\\usepackage[{o}]{{{name}}}";
                body.AppendLine($"\\IfFileExists{{{name}.sty}}{{{load}}}{{}}");
            }
            if (body.Length == 0) return string.Empty;
            // xcolor's options first: a source package that loads xcolor itself (todonotes, tikz) came before Lilia's own
            // \usepackage[dvipsnames,svgnames,table]{xcolor} and stopped the compile with "Option clash for package
            // xcolor" (launch-bot #204, 18 Nov 2026).
            return "% Packages preserved from imported preamble (IfFileExists-wrapped)"
                 + Environment.NewLine
                 + @"\PassOptionsToPackage{dvipsnames,svgnames,table}{xcolor}"
                 + Environment.NewLine
                 + body.ToString();
        }
        catch { return string.Empty; }
    }

    /// <summary>
    /// Builds the document's real preamble (everything that precedes
    /// <c>\begin{document}</c> in <see cref="RenderToLatexAsync"/>, MINUS
    /// <c>\title</c>/<c>\maketitle</c>/body/bibliography) for CONTEXTUAL
    /// per-block validation: documentclass(+options) + imported packages +
    /// standard packages + engine addendum + journal/CV/beamer/newspaper/
    /// calendar shims + layout preamble + theorem envs + CustomPreamble.
    ///
    /// DRIFT RISK: this is composed from the SAME sub-builders as the preamble
    /// section of <see cref="RenderToLatexAsync"/> (BuildDocumentClassDirectiveFromDoc,
    /// BuildImportedPackageLinesFromDoc, LaTeXPreamble.Packages, EngineAddendum,
    /// the *Shims, BuildLayoutPreamble, TheoremEnvironments, CustomPreamble) but
    /// is a SEPARATE method, not a shared extraction — so the two can drift.
    /// Both now emit <c>CustomPreamble</c> in the same position (after theorem
    /// envs, before \begin{document}); the only difference is that the full-doc
    /// path then adds \title/\maketitle/body/bibliography while this one adds
    /// counter-priming + the single fragment. If you change the preamble
    /// ordering/contents in RenderToLatexAsync, mirror it here (a future cleanup
    /// could extract the shared preamble now that they align). The exporter's
    /// own preamble lives in LaTeXExportService.
    /// </summary>
    public static string BuildPreambleForValidation(Document doc, LatexEngine engine)
    {
        var latex = new StringBuilder();

        latex.AppendLine(BuildDocumentClassDirectiveFromDoc(doc));

        var importedPkgs = BuildImportedPackageLinesFromDoc(doc);
        if (!string.IsNullOrEmpty(importedPkgs))
        {
            latex.AppendLine(importedPkgs);
        }

        // Same natbib rule as the full-document path above; here the body is
        // a fragment supplied by the caller, so the document's own blocks are
        // what we have to go on.
        latex.Append(LaTeXPreamble.MhchemLine(
            (doc.Blocks ?? new List<Block>()).Select(b => b.Content.RootElement.ToString()), importedPkgs, doc.CustomPreamble, doc.LatexPackages));
        if (LaTeXPreamble.UsesNatbib(
                (doc.Blocks ?? new List<Block>()).Select(b => b.Content.RootElement.ToString())))
        {
            latex.AppendLine(LaTeXPreamble.Natbib);
        }
        var language = DocumentLanguage.PlanFor(doc, importedPkgs, engine, CjkText.Contains(doc.Title)
            || (doc.Blocks ?? new List<Block>()).Any(b => CjkText.Contains(b.Content.RootElement)));
        latex.Append(language.Preamble);
        latex.AppendLine(LaTeXPreamble.ForClass(LaTeXPreamble.PackagesFor(language.Engine), LaTeXPreambleBuilder.ResolveClassName(doc)));
        // TikZ / pgfplots / tikz-cd, only when the document has TikZ figures (TikzFigure).
        latex.Append(TikzFigure.PackageLines(
            (doc.Blocks ?? new List<Block>()).Select(b => (b.Type, b.Content.RootElement)),
            doc.LatexPackages, doc.CustomPreamble));

        var engineAddendum = LaTeXPreamble.EngineAddendum(language.Engine, language.Cjk);
        if (!string.IsNullOrEmpty(engineAddendum))
        {
            latex.AppendLine(engineAddendum);
        }
        latex.Append(language.Fonts);

        latex.AppendLine(LaTeXPreamble.JournalShimsFor(LaTeXPreambleBuilder.ResolveClassName(doc)));
        latex.AppendLine(MathMacros.PreambleShortcuts);
        latex.AppendLine(LaTeXPreamble.CvShims);
        latex.AppendLine(LaTeXPreamble.BeamerShims);
        latex.AppendLine(LaTeXPreamble.NewspaperShims);
        latex.AppendLine(LaTeXPreamble.CalendarShims);

        var layout = LaTeXPreambleBuilder.BuildLayoutPreamble(doc);
        if (!string.IsNullOrWhiteSpace(layout))
        {
            latex.AppendLine(layout);
        }

        latex.AppendLine();

        latex.AppendLine(LaTeXPreamble.TheoremEnvironmentsFor(LaTeXPreambleBuilder.ResolveClassName(doc), DocumentLanguage.TheoremNames(language.Spec), doc.CustomPreamble));

        // The document theme, as the full-document path writes it. Left out (not failed) when this
        // server cannot compile it: validation should not mark every block for a font problem.
        var validationTheme = LaTeXPreambleBuilder.BuildThemeLine(
            doc, doc.Blocks?.OrderBy(b => b.SortOrder), use: LaTeXPreambleBuilder.ThemeUse.Validation);
        if (!string.IsNullOrEmpty(validationTheme))
        {
            latex.Append(validationTheme);
        }

        // User-authored macros/environments — emitted after the standard
        // packages (so they can build on them) and before \begin{document},
        // mirroring the exporter. RenderToLatexAsync omits this today; per-block
        // validation needs it so blocks using custom macros don't false-error.
        if (!string.IsNullOrWhiteSpace(doc.CustomPreamble))
        {
            latex.AppendLine(LaTeXPreamble.CustomPreambleForEmit(doc.CustomPreamble));
        }

        return latex.ToString();
    }

    // LaTeX rendering
    /// <summary>
    /// Whether <c>longtable</c> can be used in this document at all.
    ///
    /// <para>It cannot in multi-column layouts, and the failure is a <b>hard
    /// error</b> rather than a warning — <c>"Package longtable Error: longtable
    /// not in 1-column mode"</c>, verified with pdflatex. So converting an
    /// overflowing table in a two-column document would turn a table that
    /// merely ran off the page into a document that does not compile at all:
    /// strictly worse than the problem being fixed.</para>
    ///
    /// <para>Covers both routes to multi-column — the <c>twocolumn</c> class
    /// option that <see cref="LaTeXPreambleBuilder"/> derives from
    /// <c>Columns</c>, and the <c>multicol</c> wrapper used for balanced
    /// columns.</para>
    /// </summary>
    public static bool SupportsLongtable(Document doc) =>
        doc.Columns < 2 && !LaTeXPreambleBuilder.UsesMulticols(doc);

    public async Task<string> RenderToLatexAsync(Guid documentId) =>
        await RenderToLatexAsync(documentId, longtableBlocks: null);

    /// <summary>
    /// <paramref name="longtableBlocks"/> names the table blocks to emit as
    /// <c>longtable</c> — the second pass of the generate-and-test loop, after
    /// a first compile reported which ones overflowed.
    /// </summary>
    public async Task<string> RenderToLatexAsync(Guid documentId, IReadOnlySet<Guid>? longtableBlocks)
    {
        using var timed = Lilia.Core.Diagnostics.Timing.Measure("render.latex");
        var doc = await _context.Documents
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == documentId);

        if (doc == null)
        {
            throw new ArgumentException("Document not found");
        }

        var latex = RenderToLatex(doc, longtableBlocks);
        return _watermark is null ? latex : LatexWatermark.Apply(latex, await _watermark.TextForAsync(documentId));
    }

    /// <summary>
    /// The full document LaTeX (preview, validation context) for a document already loaded with
    /// its blocks in order and its bibliography entries. <see cref="RenderToLatexAsync(Guid, IReadOnlySet{Guid}?)"/>
    /// loads the document and calls this; the theme compile tests call it directly.
    /// </summary>
    /// <summary>Marks the author's own preamble lines in the preview's .tex (the editor's Preamble tab).</summary>
    public const string YourPreambleStart = "% lilia:your-preamble";
    public const string YourPreambleEnd = "% lilia:end-your-preamble";

    public string RenderToLatex(Document doc, IReadOnlySet<Guid>? longtableBlocks = null)
    {
        // Pre-render blocks so the engine detector can scan their LaTeX
        // before we build the preamble. Detector also looks at imported
        // packages (\usepackage{fontspec} etc.) and the explicit
        // Document.LatexEngine override. Result drives the engine-specific
        // preamble addendum below (fontspec for lua/xelatex).
        // A table becomes a longtable when the caller names it (the overflow loop) or when it
        // is long by itself (TableLayout: over 40 body rows, or marked longTable) — and only
        // when the document's column layout permits it at all — see SupportsLongtable.
        var canUseLongtable = SupportsLongtable(doc);
        // In the author's order, whoever loaded the document. The validate route loads it with
        // its blocks unordered first (EF orders an Include by key, a random Guid), and the ordered
        // Include in RenderToLatexAsync then finds that collection already filled on the same
        // context and leaves it as it is: the deck compiled with its slides shuffled, and a frame
        // that didn't fit was named by a number from the shuffled deck (7 Oct 2026).
        var blocks = (doc.Blocks ?? new List<Block>()).OrderBy(b => b.SortOrder).ToList();
        // Each block sees its document (its class, its own preamble's theorem environments), as the export's do.
        foreach (var b in blocks) b.Document ??= doc;
        var renderedBlocks = blocks
            .Select(b => RenderBlockToLatex(b, canUseLongtable
                && ((longtableBlocks?.Contains(b.Id) ?? false) || IsLongTable(b))))
            .ToList();
        // A deck's footnote blocks go inside the slide before them (SlideLatex.AttachFootnotes).
        if (LaTeXPreamble.IsBeamer(LaTeXPreambleBuilder.ResolveClassName(doc)))
            SlideLatex.AttachFootnotes(blocks.Select(b => b.Type).ToList(), renderedBlocks);
        var importedPkgs = BuildImportedPackageLinesFromDoc(doc);
        var hasCjk = CjkText.Contains(doc.Title) || renderedBlocks.Any(CjkText.Contains);
        var detectedEngine = EngineDetector.DetectDocument(renderedBlocks, importedPkgs);
        if (hasCjk && detectedEngine < LatexEngine.Xelatex) detectedEngine = LatexEngine.Xelatex;
        var explicitEngine = (doc.LatexEngine ?? "pdflatex").ParseEngine();
        var engine = detectedEngine > explicitEngine ? detectedEngine : explicitEngine;
        // The document's language (DocumentLanguage): its babel lines, and the engine its script needs.
        var language = DocumentLanguage.PlanFor(doc, importedPkgs, engine, hasCjk);
        engine = language.Engine;
        hasCjk = language.Cjk;

        var latex = new StringBuilder();

        // Preamble — honour imported class / options / packages so PDFs compile
        // against mnras/pnas/frontiers templates instead of bare article.
        latex.AppendLine(BuildDocumentClassDirectiveFromDoc(doc));
        // Imported packages first so journal-class dependencies load before our defaults.
        if (!string.IsNullOrEmpty(importedPkgs))
        {
            latex.AppendLine(importedPkgs);
        }
        // natbib, when the rendered body uses \citep/\citet. Kept in step
        // with LaTeXExportService via the shared LaTeXPreamble.UsesNatbib —
        // when these two disagreed, validation failed documents that export
        // compiled fine. Before Packages, so it precedes hyperref.
        latex.Append(LaTeXPreamble.MhchemLine(renderedBlocks, importedPkgs, doc.CustomPreamble, doc.LatexPackages));
        var usesNatbib = LaTeXPreamble.UsesNatbib(renderedBlocks);
        if (usesNatbib)
        {
            latex.AppendLine(LaTeXPreamble.Natbib);
        }
        latex.Append(language.Preamble);
        latex.AppendLine(LaTeXPreamble.ForClass(LaTeXPreamble.PackagesFor(engine), LaTeXPreambleBuilder.ResolveClassName(doc)));
        // TikZ / pgfplots / tikz-cd, only when the document has TikZ figures (TikzFigure).
        latex.Append(TikzFigure.PackageLines(
            (doc.Blocks ?? new List<Block>()).Select(b => (b.Type, b.Content.RootElement)),
            doc.LatexPackages, doc.CustomPreamble));
        // Engine-specific addendum — fontspec for lua/xelatex. Pdflatex
        // gets nothing extra (existing inputenc/fontenc/lmodern stack).
        var engineAddendum = LaTeXPreamble.EngineAddendum(engine, hasCjk);
        if (!string.IsNullOrEmpty(engineAddendum))
        {
            latex.AppendLine(engineAddendum);
        }
        latex.Append(language.Fonts);
        // Journal-class shims — safe no-ops when commands already exist
        latex.AppendLine(LaTeXPreamble.JournalShimsFor(LaTeXPreambleBuilder.ResolveClassName(doc)));
        latex.AppendLine(MathMacros.PreambleShortcuts);
        latex.AppendLine(LaTeXPreamble.CvShims);
        latex.AppendLine(LaTeXPreamble.BeamerShims);
        latex.AppendLine(LaTeXPreamble.NewspaperShims);
        latex.AppendLine(LaTeXPreamble.CalendarShims);

        // Layout settings (margins, line spacing, paragraph indent, page
        // numbering, header/footer, font family, columns) — owned by
        // LaTeXPreambleBuilder so this path emits the same preamble as
        // the export ZIP. The builder loads \usepackage{multicol} only
        // when BalancedColumns is on (matched by the body wrapper below).
        // Unbalanced multi-column docs are handled by the `twocolumn`
        // class option upstream — no multicol package needed there.
        var layout = LaTeXPreambleBuilder.BuildLayoutPreamble(doc);
        if (!string.IsNullOrWhiteSpace(layout))
        {
            latex.AppendLine(layout);
        }

        latex.AppendLine();

        // Theorem environments, named in the document's language
        latex.AppendLine(LaTeXPreamble.TheoremEnvironmentsFor(LaTeXPreambleBuilder.ResolveClassName(doc), DocumentLanguage.TheoremNames(language.Spec), doc.CustomPreamble));

        // The document theme (Document settings → Look): one managed line, just before the custom
        // preamble so the author's settings win. Empty for Classic and for classes that set their
        // own look; throws ThemeUnavailableException when this server lacks the theme's fonts.
        var themeLine = LaTeXPreambleBuilder.BuildThemeLine(doc, blocks);
        if (!string.IsNullOrEmpty(themeLine))
        {
            latex.Append(themeLine);
        }

        // User-authored macros/environments — emitted after the standard
        // packages (so they can build on them) and before \begin{document},
        // matching LaTeXExportService and BuildPreambleForValidation. Without
        // this, a block using a custom macro passes per-block validation +
        // export yet fails the full-doc preview compile.
        if (!string.IsNullOrWhiteSpace(doc.CustomPreamble))
        {
            // The markers let the editor's LaTeX view tell the author's lines from Lilia's
            // (Preamble tab, DESIGN-14). Comments: they change nothing in the PDF.
            latex.AppendLine(YourPreambleStart);
            latex.AppendLine(LaTeXPreamble.CustomPreambleForEmit(doc.CustomPreamble));
            latex.AppendLine(YourPreambleEnd);
        }

        // Title metadata — sourced from a Title block if the document has one
        // (its title doubles as the document name), else the document title.
        // FormatTitleMetaLatex preserves \and / \thanks{…} / \today tokens
        // that bare EscapeLatex would mangle into \textbackslash{}.
        var (titleText, authorText, dateText) = ResolveTitleMeta(doc);
        // The PDF's own properties: its title and language, which screen readers and search read (launch-bot #158,
        // 17 Nov 2026: both were empty). After hyperref has loaded, whichever class loaded it.
        latex.AppendLine(PdfProperties(doc, titleText));
        IReadOnlyList<Block> bodyBlocks = blocks;
        IReadOnlyList<string> bodyRendered = renderedBlocks;
        // A publisher class: its own front matter (acmart wants the abstract before \maketitle, elsarticle
        // a frontmatter environment…), so the first abstract leaves the body for it (25 Oct 2026).
        if (Publishers.PublisherClasses.Canonical(LaTeXPreambleBuilder.ResolveClassName(doc)) is { } publisher)
        {
            var lead = blocks.FindIndex(b => string.Equals(b.Type, "abstract", StringComparison.OrdinalIgnoreCase));
            // acmart's teaser goes before \maketitle, so it leaves the body too (Publishers.TeaserFigure).
            var teaser = Publishers.TeaserFigure.For(publisher, blocks) is { } t ? blocks.IndexOf(t) : -1;
            if (lead >= 0 || teaser >= 0)
            {
                bodyBlocks = blocks.Where((_, i) => i != lead && i != teaser).ToList();
                bodyRendered = renderedBlocks.Where((_, i) => i != lead && i != teaser).ToList();
            }
            var (frontPre, frontBody) = Publishers.PublisherClasses.FrontMatter(publisher, titleText, authorText,
                lead >= 0 ? renderedBlocks[lead] : null, TitleKeywords(doc), FormatTitleMetaLatex,
                FormatTitleMetaLatex(TitleWithoutAnd(titleText)), TitleText(doc, "acmCcs"), TitleText(doc, "acmRights"),
                TitleText(doc, "titleRunning"), TitleText(doc, "authorRunning"),
                TitleText(doc, "frontExtra"), TitleText(doc, "dateMode") == "none" ? null : dateText);
            if (teaser >= 0) frontBody = Publishers.TeaserFigure.BeforeMaketitle(frontBody, Publishers.TeaserFigure.AsTeaser(renderedBlocks[teaser]));
            latex.Append(frontPre);
            latex.Append(frontBody);
            latex.AppendLine();
            return AppendBodyAndBibliography(doc, latex, blocks, bodyBlocks, bodyRendered, usesNatbib, language.Spec is { Rtl: true });
        }
        latex.AppendLine($@"\title{{{FormatTitleMetaLatex(TitleWithoutAnd(titleText))}}}");
        // Always written, empty when there is none — as the export does.
        // Leaving it out made pdflatex warn "No \author given" on every
        // document without one, so validation never came back clean and the
        // rail's Validate dot lit for a warning the author never caused.
        latex.AppendLine($@"\author{{{AuthorLatex.For(authorText, FormatTitleMetaLatex)}}}");
        // Empty date → LaTeX default (\today). Explicit value is formatted
        // so a user-typed \today still works. dateMode "none" (an imported \date{}) prints no date
        // (launch-bot #143, 17 Nov 2026).
        if (TitleText(doc, "dateMode") == "none")
            latex.AppendLine(@"\date{}");
        else if (!string.IsNullOrWhiteSpace(dateText))
            latex.AppendLine($@"\date{{{FormatTitleMetaLatex(dateText)}}}");
        else
            latex.AppendLine(@"\date{\today}");
        latex.AppendLine(@"\begin{document}");
        // A CV's header is its Personal information block (CvHeader): no name-and-date title above it.
        if (!CvHeader.ReplacesTitle(blocks)) latex.AppendLine(@"\maketitle");
        latex.AppendLine();

        return AppendBodyAndBibliography(doc, latex, blocks, blocks, renderedBlocks, usesNatbib, language.Spec is { Rtl: true });
    }

    /// <summary>
    /// The body after the front matter, the bibliography and <c>\end{document}</c>. <paramref name="blocks"/>
    /// are all of them (bibliography sources); <paramref name="bodyBlocks"/> and
    /// <paramref name="bodyRendered"/> what the body prints (a publisher class takes the abstract out).
    /// </summary>
    private string AppendBodyAndBibliography(Document doc, StringBuilder latex, List<Block> blocks,
        IReadOnlyList<Block> bodyBlocks, IReadOnlyList<string> bodyRendered, bool usesNatbib, bool rtl = false)
    {

        // Multi-column wrapper. Only emitted for balanced multicol docs;
        // unbalanced two-column is handled by the `twocolumn` class option
        // upstream (set by LaTeXPreambleBuilder). Wrapping the body in
        // \begin{multicols} when twocolumn is also active produces a
        // contradictory layout AND fails to compile because we only load
        // \usepackage{multicol} when BalancedColumns is on. (Bug found
        // 2026-05-07 — LILIA-129.)
        var bodyOpener = LaTeXPreambleBuilder.BuildBodyOpener(doc);
        if (!string.IsNullOrEmpty(bodyOpener))
        {
            latex.AppendLine(bodyOpener);
            latex.AppendLine();
        }

        // Blocks — reuse the pre-rendered LaTeX from above so we don't
        // run the (potentially expensive) per-block rendering twice.
        latex.Append(ComposeBody(doc, bodyBlocks, bodyRendered, pageMap: true));

        // Close multi-column wrapper (paired with the opener above).
        // Same rule: only when BalancedColumns is on. See opener comment.
        var bodyCloser = LaTeXPreambleBuilder.BuildBodyCloser(doc);
        if (!string.IsNullOrEmpty(bodyCloser))
        {
            latex.AppendLine();
            latex.AppendLine(bodyCloser);
        }

        // Bibliography: the document's entries, and the references written as text inside its
        // bibliography blocks (MCP-04) that the table doesn't already hold.
        // BibTeX written in a bibliography block counts as the document's own entries (MCP-81).
        var tableEntries = doc.BibliographyEntries?.ToList() ?? new List<BibliographyEntry>();
        var known = tableEntries.Select(e => e.CiteKey).ToHashSet(StringComparer.Ordinal);
        tableEntries.AddRange(BibliographyBlocks.BibTeX(blocks).Where(e => known.Add(e.CiteKey)));
        var textEntries = BibliographyBlocks.Text(blocks).Where(e => !known.Contains(e.Key)).ToList();
        // Only what the text cites, as BibTeX prints it from the export's .bib (MCP-90); \nocite{*} lists all.
        var cited = CitedKeys(latex.ToString());
        if (!cited.Contains("*"))
        {
            tableEntries = tableEntries.Where(e => cited.Contains(e.CiteKey) || cited.Contains(LabelKey.Safe(e.CiteKey))).ToList();
            textEntries = textEntries.Where(e => cited.Contains(e.Key) || cited.Contains(LabelKey.Safe(e.Key))).ToList();
        }
        // In the order the PDF prints them: the export lets BibTeX sort by author unless the style keeps
        // citation order (MCP-119: Zygmund was [1] here and [2] in the PDF).
        var bibStyle = Lilia.Engines.Publishers.PublisherProfiles.BibliographyStyleFor(doc.PublisherProfile, LaTeXPreambleBuilder.ResolveClassName(doc));
        if (!BibliographyOrder.KeepsCitationOrder(bibStyle)) tableEntries = BibliographyOrder.Sorted(tableEntries);
        if (tableEntries.Count > 0 || textEntries.Count > 0)
        {
            latex.AppendLine();
            // In an Arabic or Hebrew document, the Latin-script references are set left to right (18 Nov 2026, launch-bot #154).
            if (rtl)
                latex.Append(DocumentLanguage.LatinReferencesLine(
                    textEntries.Select(t => (LabelKey.Safe(t.Key), t.Text))
                        .Concat(tableEntries.Select(e => (e.CiteKey, DocumentLanguage.ReferenceText(e))))));
            latex.AppendLine(RenderBibliographyToLatex(tableEntries, usesNatbib, textEntries));
        }

        latex.AppendLine(@"\end{document}");
        // Defensive: a stray \documentclass / \documentstyle in block content (a
        // raw-LaTeX paste or an imported fragment) would join the preamble's own and
        // fail the compile with "Two \documentclass commands". Keep the first
        // (the assembled preamble's), comment out the rest.
        var emitted = DedupeDocumentClass(latex.ToString());
        var cls = LaTeXPreambleBuilder.ResolveClassName(doc);
        return Publishers.PublisherClasses.Is(cls) ? Publishers.PublisherClasses.Finish(emitted, cls) : emitted;
    }

    /// <summary>A text field of the Title block (ACM's CCS concepts, its rights block), or null.</summary>
    public static string? TitleText(Document doc, string field)
    {
        var title = doc.Blocks?.FirstOrDefault(b => string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase));
        return title?.Content is { } c && c.RootElement.ValueKind == JsonValueKind.Object
            && c.RootElement.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>The Title block's keywords: an array, or one string split at commas or semicolons.</summary>
    public static IReadOnlyList<string> TitleKeywords(Document doc)
    {
        var title = doc.Blocks?.FirstOrDefault(b => string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase));
        return title?.Content is null ? [] : TitleKeywordsOf(title.Content.RootElement);
    }

    /// <summary>A title block's keywords, from its content (an array, or one comma-separated string).</summary>
    public static IReadOnlyList<string> TitleKeywordsOf(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object || !content.TryGetProperty("keywords", out var k)) return [];
        return k.ValueKind switch
        {
            JsonValueKind.Array => k.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!.Trim()).Where(x => x.Length > 0).ToList(),
            JsonValueKind.String => (k.GetString() ?? "").Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            _ => [],
        };
    }

    private static readonly Regex CiteCommand = new(
        @"\\(?:no)?cite[a-zA-Z]*\*?(?:\[[^\]]*\]){0,2}\{(?<keys>[^}]*)\}", RegexOptions.Compiled);

    /// <summary>The keys the emitted LaTeX cites (\cite, \citep, \citet, \nocite…).</summary>
    internal static HashSet<string> CitedKeys(string latex) =>
        CiteCommand.Matches(latex)
            .SelectMany(m => m.Groups["keys"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);

    private static readonly Regex DuplicateDocClassRe =
        new(@"\\document(?:class|style)\s*(?:\[[^\]]*\])?\s*\{[^}]*\}", RegexOptions.Compiled);

    private static readonly Regex VerbatimBody = new(
        @"\\begin\{(verbatim\*?|Verbatim\*?|lstlisting|minted|alltt)\}[\s\S]*?\\end\{\1\}|\\verb\*?([^a-zA-Z\s*]).*?\2",
        RegexOptions.Compiled);

    /// <summary>
    /// A second \documentclass commented out, so a stray one in a block can't fail the compile. One shown in a verbatim
    /// or listing block, or a \verb, is text and stays: the connector's LaTeX view replaced ACM's documented
    /// \documentclass lines with the note (launch-bot #222 retest, 19 Nov 2026).
    /// </summary>
    public static string DedupeDocumentClass(string source)
    {
        if (string.IsNullOrEmpty(source)) return source;
        var verbatim = VerbatimBody.Matches(source).Select(v => (v.Index, End: v.Index + v.Length)).ToList();
        var first = true;
        return DuplicateDocClassRe.Replace(source, m =>
        {
            if (verbatim.Any(v => m.Index >= v.Index && m.Index < v.End)) return m.Value;
            if (first) { first = false; return m.Value; }
            return "% [lilia] removed duplicate \\documentclass";
        });
    }

    /// <summary>
    /// One block's LaTeX. A long table (<see cref="TableLayout.IsLong"/>) is a longtable here too,
    /// unless the block's document is loaded and is multi-column.
    /// </summary>
    public string RenderBlockToLatex(Block block) =>
        RenderBlockToLatex(block, IsLongTable(block) && (block.Document is null || SupportsLongtable(block.Document)));

    /// <summary>A table block long enough to break across pages by itself (TableLayout).</summary>
    public static bool IsLongTable(Block block)
    {
        if (!string.Equals(block.Type, "table", StringComparison.OrdinalIgnoreCase) || block.Content is null) return false;
        try { return TableLayout.IsLongTable(block.Content.RootElement); }
        catch { return false; }
    }

    /// <summary>
    /// <paramref name="useLongtable"/> applies only to table blocks, and only
    /// when the caller has established the document is single-column — see
    /// <see cref="SupportsLongtable"/>.
    ///
    /// <para>Threaded per block rather than set document-wide because the
    /// generate-and-test loop converts <b>only</b> the tables that actually
    /// overflowed. Converting the rest would restyle tables whose layout was
    /// already correct, and lose their float placement for nothing.</para>
    /// </summary>
    public string RenderBlockToLatex(Block block, bool useLongtable)
    {
        try
        {
            var content = block.Content.RootElement;

            return block.Type.ToLowerInvariant() switch
            {
                "heading" or "header" => RenderHeadingToLatex(content, block.Document?.LatexDocumentClass),
                "paragraph" => RenderParagraphToLatex(content),
                "equation" => RenderEquationToLatex(content),
                "figure" or "image" => RenderFigureToLatex(content, block.Document?.LatexDocumentClass),
                "table" => RenderTableToLatex(content, useLongtable, block.Document?.CustomPreamble),
                "code" => RenderCodeToLatex(content),
                "list" => RenderListToLatex(content),
                "blockquote" or "quote" => RenderBlockquoteToLatex(content),
                "theorem" => RenderTheoremToLatex(content, block.Document?.CustomPreamble),
                "abstract" => RenderAbstractToLatex(content),
                // Title is preamble metadata (\title/\author/\date) consumed into
                // the preamble + \maketitle; it renders nothing in the body.
                "title" => "",
                "tableofcontents" => RenderTableOfContentsToLatex(content),
                "columnbreak" => @"\liliaColumnBreak",
                // ePub block types: their text prints rather than vanishing (MCP-42, MCP-83).
                "verse" or "aside" or "annotation" => RenderEpubTextToLatex(block.Type.ToLowerInvariant(), content),
                "columnlayout" => RenderColumnLayoutToLatex(content),
                "pagebreak" or "divider" => @"\newpage",
                "bibliography" => "", // handled separately via BibliographyEntries
                "embed" => RenderEmbedToLatex(content),
                "algorithm" => RenderAlgorithmToLatex(content),
                "callout" => RenderCalloutToLatex(content),
                "footnote" => RenderFootnoteToLatex(content),
                "slide" => RenderSlideToLatex(content),
                "personalinfo" => RenderPersonalInfoToLatex(content),
                "photo" => RenderPhotoToLatex(content),
                "cvsection" => RenderCvSectionToLatex(content),
                "cventry" => RenderCvEntryToLatex(content),
                // The Appendix back-matter block starts the appendices: chapters or sections
                // after it are lettered A, B… (and Index restarts its colours there).
                "backmatter" when Lilia.Engines.Themes.ThemeSections.IsAppendixBlock(block) => RenderAppendixStartToLatex(content, block.Document?.LatexDocumentClass),
                // MCP-41: front and back matter text reached nowhere ("% Unknown block type").
                "frontmatter" or "backmatter" => RenderMatterToLatex(content, block.Document?.LatexDocumentClass),
                _ => $"% Unknown block type: {block.Type}"
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to render block {BlockId} to LaTeX", block.Id);
            return $"% Error rendering block: {block.Id}";
        }
    }

    private string RenderHeadingToLatex(JsonElement content, string? documentClass)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var level = content.TryGetProperty("level", out var l) ? l.GetInt32() : 1;

        // In a class with \chapter, level 1 is a chapter (see HeadingCommands).
        var command = Lilia.Core.Models.HeadingCommands.For(level, documentClass);

        // numbered=false → starred form (\section*{}). Suppresses
        // numbering AND the TOC entry. Default true preserves
        // pre-attr behavior.
        var numbered = !content.TryGetProperty("numbered", out var nEl)
            || nEl.ValueKind != JsonValueKind.False;
        var star = numbered ? "" : "*";

        // shortTitle → \section[short]{long} for TOC. Skip on starred
        // (no TOC entry exists for those).
        var shortTitle = content.TryGetProperty("shortTitle", out var stEl) && stEl.ValueKind == JsonValueKind.String
            ? stEl.GetString() ?? ""
            : "";
        var shortPart = numbered && !string.IsNullOrEmpty(shortTitle)
            ? $"[{ProcessLatexText(shortTitle).TrimEnd()}]"
            : "";

        // Headings go through ProcessLatexText (not the bare EscapeLatex)
        // so inline markers — comment `[%…%]` → `\iffalse…\fi`, smart
        // quotes, sup/sub/smallcaps, bold/italic — are translated before
        // any % or [ escape pass would mangle them. TrimEnd strips the
        // trailing whitespace ProcessLatexText adds via the paragraph-
        // break pass — single-line headings don't need it.
        // The heading's label (or its LML id) is what \ref{sec:intro} points at.
        // The exporter has always written it; this emitter, which is what the
        // preview, the PDF compile and Ask Lilia's get_lilia_latex use, dropped
        // it, so every reference to a section printed "??".
        (text, var label) = HeadingAnchor.Read(content, text);
        text = HeadingAnchor.WithoutTypedNumber(text);
        // A heading is one line: a source line break inside it is a space. The text pipeline made it a blank line, a
        // paragraph break inside \section{…}, and REVTeX's sample stopped with "Runaway argument" (launch-bot #145, 19 Nov 2026).
        text = Regex.Replace(text, @"[ \t]*\r?\n[ \t]*", " ");
        var labelPart = string.IsNullOrWhiteSpace(label) ? "" : $@"\label{{{LabelKey.Safe(label)}}}";

        return $@"\{command}{star}{shortPart}{{{ProcessLatexText(text).TrimEnd()}}}{labelPart}";
    }

    /// <summary>
    /// The PDF's title and language in its properties (pdftitle, pdflang), set once hyperref has loaded, whichever class
    /// loaded it: both were empty, and screen readers and search read them (launch-bot #158, 17 Nov 2026). The render
    /// and the export (LaTeXExportService) both write it.
    /// </summary>
    public static string PdfProperties(Document doc, string? titleText)
    {
        // The language goes in the catalog directly (/Lang), each engine its own way: hyperref's pdflang after it loaded
        // warned "Option pdflang has already been used" on every check and wrote no /Lang (launch-bot #158 retest,
        // 18 Nov 2026). Not with \DocumentMetadata (the accessible PDF), which writes its own.
        var lang = DocumentLanguage.For(doc).Code;
        return @"\providecommand\LiliaPdfLang[1]{\ifdefined\pdfcatalog\pdfcatalog{/Lang (#1)}\else\ifdefined\pdfextension\pdfextension catalog{/Lang (#1)}\else\special{pdf:put @catalog <</Lang (#1)>>}\fi\fi}" + "\n"
            + $@"\AtBeginDocument{{\ifdefined\hypersetup\hypersetup{{pdftitle={{{LatexText.Escape(LatexText.Plain(TitleWithoutAnd(titleText ?? "")))}}}}}\fi"
            + $@"\ifdefined\IfDocumentMetadataTF\IfDocumentMetadataTF{{}}{{\LiliaPdfLang{{{lang}}}}}\else\LiliaPdfLang{{{lang}}}\fi}}";
    }

    private string RenderParagraphToLatex(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var body = ProcessLatexText(text);
        // Alignment from the editor (Block menu): LaTeX justifies by default, so only centre and
        // right need an environment; justify is already what the class does.
        return ParagraphAlign(content) switch
        {
            "center" => $"\\begin{{center}}\n{body}\n\\end{{center}}\n",
            "right" => $"\\begin{{flushright}}\n{body}\n\\end{{flushright}}\n",
            _ => body + "\n",
        };
    }

    /// <summary>
    /// A paragraph's <c>align</c> (center, right, justify), as the editor saves it; null when
    /// absent or anything else, which is the class's own setting.
    /// </summary>
    public static string? ParagraphAlign(JsonElement content) =>
        content.ValueKind == JsonValueKind.Object && content.TryGetProperty("align", out var a)
            && a.ValueKind == JsonValueKind.String && a.GetString() is "center" or "right" or "justify"
            ? a.GetString()
            : null;

    /// <summary>
    /// The contents, under the block's own title when the author set one (<see cref="TocTitle"/>). Both names are set:
    /// most classes print \contentsname, revtex4-2 (APS, AIP) prints \tocname (the document sweep's chunk 5, 16 Nov
    /// 2026). \def, not \renewcommand: a class may lack either (beamer without babel has no \contentsname).
    /// </summary>
    private string RenderTableOfContentsToLatex(JsonElement content)
    {
        if (TocTitle.Custom(content) is not { } title) return @"\tableofcontents";
        var heading = ProcessLatexText(title);
        return $@"\def\contentsname{{{heading}}}\def\tocname{{{heading}}}" + "\n" + @"\tableofcontents";
    }

    private string RenderAbstractToLatex(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        return $@"\begin{{abstract}}
{ProcessLatexText(text)}
\end{{abstract}}";
    }

    /// <summary>
    /// Resolve \title/\author/\date from a Title block if present (its title is
    /// the single source of truth = the document name), else fall back to the
    /// document title. Author/date are null when absent.
    /// </summary>
    private static (string title, string? author, string? date) ResolveTitleMeta(Document doc)
    {
        var titleBlock = doc.Blocks?.FirstOrDefault(b =>
            string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase));
        if (titleBlock?.Content != null)
        {
            var root = titleBlock.Content.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var t = root.TryGetProperty("title", out var tp) ? tp.GetString() : null;
                var a = root.TryGetProperty("author", out var ap) ? ap.GetString() : null;
                var d = root.TryGetProperty("date", out var dp) ? dp.GetString() : null;
                return (string.IsNullOrWhiteSpace(t) ? (doc.Title ?? "") : t!,
                        string.IsNullOrWhiteSpace(a) ? null : a,
                        string.IsNullOrWhiteSpace(d) ? null : d);
            }
        }
        return (doc.Title ?? "", null, null);
    }

    /// <summary>
    /// Escape free text in \title/\author/\date while preserving common
    /// LaTeX title-meta tokens: <c>\and</c>, <c>\\</c>, <c>\today</c>,
    /// <c>\thanks{…}</c>. Bare <see cref="EscapeLatex"/> turns those into
    /// visible backslash text in the PDF.
    /// </summary>
    /// <summary>
    /// <c>\and</c> separates authors; in the title it broke the compile ("Misplaced \crcr",
    /// MCP-51), so there it is the word. Shared with the exporter.
    /// </summary>
    public static string TitleWithoutAnd(string? title) =>
        Regex.Replace(title ?? "", @"\s*\\and\b\s*", " and ");

    internal static string FormatTitleMetaLatex(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var placeholders = new List<string>();
        string Ph(string s)
        {
            placeholders.Add(s);
            return $"\x00TM{placeholders.Count - 1}\x00";
        }

        var result = text;
        // Protect multi-author / affiliation tokens before the escape pass.
        // A note may hold a citation (\thanks{… published in~\cite{key}.}, launch-bot #249): one level of braces, and its
        // citations, references, maths and line breaks kept.
        result = Regex.Replace(result, @"\\thanks\{((?:[^{}]|\{[^{}]*\})*)\}",
            m => Ph($@"\thanks{{{Lilia.Engines.LatexText.EscapeNote(m.Groups[1].Value)}}}"));
        result = Regex.Replace(result, @"\\and\b", _ => Ph(@"\and"));
        result = Regex.Replace(result, @"\\today\b", _ => Ph(@"\today"));
        // A citation, reference or link (an author's note: "published in~\cite{key}", launch-bot #249 retest) stays one.
        result = Regex.Replace(result, @"\\(?:no)?cite[a-zA-Z]*\*?(?:\[[^\]]*\])*\{[^{}]*\}|\\(?:ref|eqref|cref|Cref|autoref|url)\{[^{}]*\}|\\href\{[^{}]*\}\{[^{}]*\}",
            m => Ph(m.Value));
        // IEEE's subtitle mark, \textsuperscript{*}: escaped, it printed as typed (launch-bot #226, 19 Nov 2026).
        // A note in a title, \footnote{…} as REVTeX and article write it: escaped, it printed as typed (launch-bot #246).
        result = Regex.Replace(result, @"\\footnote\{([^{}]*)\}",
            m => Ph($@"\footnote{{{EscapeLatexStatic(m.Groups[1].Value)}}}"));
        result = Regex.Replace(result, @"\\textsuperscript\{([^{}]*)\}",
            m => Ph($@"\textsuperscript{{{EscapeLatexStatic(m.Groups[1].Value)}}}"));
        // Author line breaks: \\ (not a single backslash).
        result = Regex.Replace(result, @"\\\\", _ => Ph(@"\\"));
        // A character already escaped for LaTeX (an Overleaf title "Notes \#221", launch-bot #221, 22 Nov 2026) stays as it
        // is: escaped again, it printed "\#221".
        result = Regex.Replace(result, @"\\[#$%&_{}]", m => Ph(m.Value));
        // Inline maths in a title stays maths (3 Dec 2026: an amsart note's "A note on $abc$ triples" printed the dollar
        // signs, escaped to \$). After the escaped characters above, so a \$ price is not an opening dollar.
        result = Regex.Replace(result, TitleMaths.Pattern, m => Ph(m.Value));

        result = EscapeLatexStatic(result);
        result = Regex.Replace(result, @"\x00TM(\d+)\x00",
            m => placeholders[int.Parse(m.Groups[1].Value)]);
        return result;
    }

    private static string EscapeLatexStatic(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return LatexText.Escape(text);
    }

    private string RenderEmbedToLatex(JsonElement content)
    {
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        // {"latex": …} is what an app writes for raw LaTeX; it printed nothing (MCP-84).
        if (string.IsNullOrEmpty(code) && content.TryGetProperty("latex", out var lx) && lx.ValueKind == JsonValueKind.String) code = lx.GetString() ?? "";
        // Embed blocks are raw code escape hatches — output the code directly, an image whose file is missing as a
        // placeholder rather than a stopped PDF (FigureFile.GuardRawIncludes, 4 Dec 2026).
        var engine = content.TryGetProperty("engine", out var en) && en.ValueKind == JsonValueKind.String ? en.GetString() : null;
        return string.IsNullOrEmpty(engine) || engine.Equals("latex", StringComparison.OrdinalIgnoreCase) ? FigureFile.GuardRawIncludes(code) : code;
    }

    private string RenderAlgorithmToLatex(JsonElement content)
    {
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var cap) ? cap.GetString() ?? "" : "";
        var label = content.TryGetProperty("label", out var lbl) ? lbl.GetString() ?? "" : "";
        var lineNumbers = content.TryGetProperty("lineNumbers", out var lnProp) && lnProp.ValueKind == JsonValueKind.True;

        var sb = new StringBuilder();
        sb.AppendLine(@"\begin{algorithm}[H]");
        var displayCaption = !string.IsNullOrEmpty(caption) ? caption : title;
        if (!string.IsNullOrEmpty(displayCaption))
            sb.AppendLine($@"\caption{{{InlineArgument(displayCaption)}}}");
        if (!string.IsNullOrEmpty(label))
            sb.AppendLine($@"\label{{{label}}}");
        sb.AppendLine(lineNumbers ? @"\begin{algorithmic}[1]" : @"\begin{algorithmic}");

        // Prefer structured lines[] if present — the typed shape lets us emit
        // correct algorithmic commands without parsing backslashes. Fall back
        // to the legacy flat `code` blob for backwards compat.
        var renderedFromLines = false;
        if (content.TryGetProperty("lines", out var linesEl) && linesEl.ValueKind == JsonValueKind.Array && linesEl.GetArrayLength() > 0
            && AlgorithmLatex.IsEditorShape(linesEl))
        {
            // The editor's shape (#64, 11 Nov 2026): its keywords and indentation make the structure.
            foreach (var l in AlgorithmLatex.FromEditorLines(linesEl)) sb.AppendLine(l);
            renderedFromLines = true;
        }
        else if (content.TryGetProperty("lines", out linesEl) && linesEl.ValueKind == JsonValueKind.Array && linesEl.GetArrayLength() > 0)
        {
            foreach (var line in linesEl.EnumerateArray())
            {
                var kind = (line.TryGetProperty("kind", out var kEl) ? kEl.GetString() : null) ?? "statement";
                var text = (line.TryGetProperty("text", out var txEl) ? txEl.GetString() : null) ?? "";
                sb.AppendLine(EmitAlgorithmicLine(kind, text));
            }
            renderedFromLines = true;
        }

        if (!renderedFromLines)
        {
            var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
            foreach (var line in code.Split('\n'))
            {
                var trimmed = line.TrimStart();
                if (string.IsNullOrWhiteSpace(trimmed)) { sb.AppendLine(); continue; }
                // A \COMMENT on its own line is a statement: right after \IF{…} it failed the compile
                // ("perhaps a missing \item", MCP-107), as it did on the structured path (MCP-22).
                if (trimmed.StartsWith(@"\COMMENT", StringComparison.Ordinal))
                    sb.AppendLine($@"\STATE {trimmed}");
                else if (Regex.IsMatch(trimmed, @"^\\(STATE|IF|ELSE|ELSIF|ELSEIF|ENDIF|FOR|FORALL|ENDFOR|WHILE|ENDWHILE|REPEAT|UNTIL|LOOP|ENDLOOP|RETURN|REQUIRE|ENSURE|PRINT)\b") || trimmed.StartsWith("%"))
                    sb.AppendLine(line);
                else
                    sb.AppendLine($@"\STATE {trimmed}");
            }
        }

        sb.AppendLine(@"\end{algorithmic}");
        sb.AppendLine(@"\end{algorithm}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Emit the algorithmic LaTeX for a single typed pseudocode line. Kind
    /// values mirror the parser (see ParseAlgorithmicLines).
    /// </summary>
    private static string EmitAlgorithmicLine(string kind, string text)
    {
        // Openers that wrap the payload in braces.
        static string Brace(string s) => "{" + s + "}";
        return kind.ToLowerInvariant() switch
        {
            "require"   => $@"\REQUIRE {text}",
            "ensure"    => $@"\ENSURE {text}",
            "statement" => string.IsNullOrWhiteSpace(text) ? @"\STATE" : $@"\STATE {text}",
            "return"    => string.IsNullOrWhiteSpace(text) ? @"\RETURN" : $@"\RETURN {text}",
            "print"     => $@"\PRINT {text}",
            // On a line of its own: right after \IF{…} a bare \COMMENT broke the compile (MCP-22).
            "comment"   => $@"\STATE \COMMENT{Brace(text)}",
            "if"        => $@"\IF{Brace(text)}",
            "elsif"     => $@"\ELSIF{Brace(text)}",
            "else"      => @"\ELSE",
            "endif"     => @"\ENDIF",
            "for"       => $@"\FOR{Brace(text)}",
            "endfor"    => @"\ENDFOR",
            "while"     => $@"\WHILE{Brace(text)}",
            "endwhile"  => @"\ENDWHILE",
            "repeat"    => @"\REPEAT",
            "until"     => $@"\UNTIL{Brace(text)}",
            "loop"      => @"\LOOP",
            "endloop"   => @"\ENDLOOP",
            // Unknown kind — emit as a STATE so compilation doesn't break.
            _ => string.IsNullOrWhiteSpace(text) ? @"\STATE" : $@"\STATE {text}"
        };
    }

    private string RenderCalloutToLatex(JsonElement content)
    {
        var variant = content.TryGetProperty("variant", out var v) ? v.GetString() ?? "note" : "note";
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = content.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
        // PR 4 — free-form color override. When `color` is empty we
        // emit the plain `\begin{tcolorbox}[title=...]` form so the
        // theme defaults apply; when set we add colback/colframe so
        // the box paints in the user's chosen color (xcolor name —
        // red/blue/ForestGreen/etc. — pre-validated client-side).
        var color = content.TryGetProperty("color", out var c) ? c.GetString() ?? "" : "";
        var displayTitle = !string.IsNullOrEmpty(title) ? title : char.ToUpper(variant[0]) + variant[1..];
        var titlePart = $"title={{{EscapeLatex(displayTitle)}}}";
        var colorPart = !string.IsNullOrEmpty(color)
            ? $", colback={color}!10!white, colframe={color}!75!black, coltitle=white"
            : "";
        return $@"\begin{{tcolorbox}}[{titlePart}{colorPart}]
{ProcessLatexText(text)}
\end{{tcolorbox}}";
    }

    /// <summary>A float across both columns: span "page", or wide / fullWidth true (MCP-63).</summary>
    public static bool IsFullWidth(JsonElement content) =>
        content.ValueKind == JsonValueKind.Object
        && ((content.TryGetProperty("span", out var sp) && sp.ValueKind == JsonValueKind.String && string.Equals(sp.GetString(), "page", StringComparison.OrdinalIgnoreCase))
            || (content.TryGetProperty("wide", out var w) && w.ValueKind == JsonValueKind.True)
            || (content.TryGetProperty("fullWidth", out var f) && f.ValueKind == JsonValueKind.True));

    private string RenderFootnoteToLatex(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        return $@"\footnote{{{ProcessLatexText(text)}}}";
    }

    // ── CV blocks ────────────────────────────────────────────────────
    // Class-agnostic rendering: textbf / hfill formatting works under
    // article, report, book — no moderncv dependency, no preamble
    // changes required. Mirrors LaTeXExportService.RenderPersonalInfo
    // / RenderCvEntry / RenderCvSection / RenderPhoto so the live
    // preview matches the exported PDF.

    private string RenderPersonalInfoToLatex(JsonElement content)
    {
        var name = JsonStr(content, "name");
        var headline = JsonStr(content, "headline");
        var email = JsonStr(content, "email");
        var homepage = JsonStr(content, "homepage");
        var location = JsonStr(content, "location");
        var extra = JsonStr(content, "extra");

        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(name))
            sb.AppendLine(@$"\noindent\textbf{{\LARGE {EscapeLatex(name)}}}\par\smallskip");
        if (!string.IsNullOrEmpty(headline))
            sb.AppendLine($@"\textit{{{EscapeLatex(headline)}}}\par");
        var line = new List<string>();
        if (!string.IsNullOrEmpty(email)) line.Add(@$"\texttt{{{EscapeLatex(email)}}}");
        if (content.TryGetProperty("phones", out var phonesEl) && phonesEl.ValueKind == JsonValueKind.Array)
            foreach (var p in phonesEl.EnumerateArray())
            {
                var num = p.TryGetProperty("number", out var n) ? n.GetString() : null;
                if (!string.IsNullOrEmpty(num)) line.Add(EscapeLatex(num));
            }
        if (!string.IsNullOrEmpty(location)) line.Add(EscapeLatex(location));
        if (!string.IsNullOrEmpty(homepage)) line.Add($@"\url{{{homepage}}}");
        if (line.Count > 0) sb.AppendLine(string.Join(@" \ $\cdot$\ ", line) + @"\par");
        if (content.TryGetProperty("socials", out var socialsEl) && socialsEl.ValueKind == JsonValueKind.Array)
            foreach (var s in socialsEl.EnumerateArray())
            {
                var network = s.TryGetProperty("network", out var nEl) ? nEl.GetString() : "";
                var handle = s.TryGetProperty("handle", out var hEl) ? hEl.GetString() : "";
                // A link is clickable, like the homepage (the launch bot's #119: SixtySecondsCV's GitHub and Overleaf links
                // printed as plain text); a handle (@sparrow) stays text.
                if (!string.IsNullOrEmpty(handle))
                    sb.AppendLine(@$"\small\textbf{{{EscapeLatex(network ?? "")}:}} {(IsWebLink(handle) ? $@"\url{{{handle}}}" : EscapeLatex(handle))}\par");
            }
        if (!string.IsNullOrEmpty(extra))
            sb.AppendLine($@"\smallskip\textit{{{EscapeLatex(extra)}}}\par");
        return sb.ToString().TrimEnd();
    }

    private static bool IsWebLink(string value) =>
        Regex.IsMatch(value, @"^https?://[^\s{}\\%#]+$", RegexOptions.IgnoreCase);

    private string RenderPhotoToLatex(JsonElement content)
    {
        var src = JsonStr(content, "src");
        if (string.IsNullOrEmpty(src)) return "";
        var size = content.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt32() : 64;
        var position = JsonStr(content, "position");
        var align = position switch { "left" => "flushleft", "right" => "flushright", _ => "center" };
        // The name the export writes the photo's file under (FigureFile.Sources collects photos with the figures,
        // #114): its own last segment never matched FigureFile.Name, so the photo printed as a "[photo]" frame.
        var filename = FigureFile.Name(src);
        return $@"\begin{{{align}}}
\IfFileExists{{figures/{filename}}}{{\includegraphics[height={size}pt]{{figures/{filename}}}}}{{\fbox{{\parbox{{{size}pt}}{{\centering\small [photo]}}}}}}
\end{{{align}}}";
    }

    private string RenderCvSectionToLatex(JsonElement content)
    {
        var title = JsonStr(content, "title");
        return @$"\par\medskip\noindent\textbf{{\Large {EscapeLatex(title)}}}\par\smallskip";
    }

    private string RenderCvEntryToLatex(JsonElement content)
    {
        var period = JsonStr(content, "period");
        var role = JsonStr(content, "role");
        var org = JsonStr(content, "org");
        var location = JsonStr(content, "location");
        var description = JsonStr(content, "description");
        var sb = new StringBuilder();
        sb.Append(@$"\noindent\textbf{{{EscapeLatex(role)}}}");
        if (!string.IsNullOrEmpty(org)) sb.Append(@$", \textbf{{{EscapeLatex(org)}}}");
        if (!string.IsNullOrEmpty(location)) sb.Append(@$" — {EscapeLatex(location)}");
        if (!string.IsNullOrEmpty(period)) sb.Append(@$" \hfill {EscapeLatex(period)}");
        sb.AppendLine(@"\par");
        // highlight and tech were stored and never printed (MCP-58).
        var highlight = JsonStr(content, "highlight");
        if (!string.IsNullOrEmpty(highlight))
            sb.AppendLine(@$"\textit{{{ProcessLatexText(highlight)}}}\par");
        if (!string.IsNullOrEmpty(description))
            sb.AppendLine(ProcessLatexText(description) + @"\par");
        var tech = CvTech(content);
        if (tech.Count > 0)
            sb.AppendLine(@$"{{\small {string.Join(", ", tech.Select(EscapeLatex))}}}\par");
        return sb.ToString().TrimEnd();
    }

    /// <summary>A cvEntry's tech list: an array of strings, or one comma-separated string.</summary>
    /// <summary>A CV entry's technologies, from an array or a comma-separated string. Shared with the Word export.</summary>
    public static List<string> CvTech(JsonElement content)
    {
        if (!content.TryGetProperty("tech", out var t)) return [];
        var items = t.ValueKind switch
        {
            JsonValueKind.Array => t.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? ""),
            JsonValueKind.String => (t.GetString() ?? "").Split(',', ';'),
            _ => [],
        };
        return items.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
    }

    private static string JsonStr(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private string RenderSlideToLatex(JsonElement content) =>
        // Emits a Beamer frame. Only valid when the document class is beamer; shared with the
        // .tex/.zip and PDF export (LaTeXExportService), which used to drop slides as unsupported.
        SlideLatex.Frame(content, EscapeLatex, ProcessLatexText);

    private static readonly string[] ParagraphMathEnvironments = [
        "align", "align*", "gather", "gather*", "multline", "multline*",
        "flalign", "flalign*", "alignat", "alignat*",
    ];
    // split is not one of them: it needs a host equation, and printed bare it stopped the
    // compile ("\begin{split} won't work here", MCP-23).

    // One renderer for both emitters (EquationLatex).
    private static string RenderEquationToLatex(JsonElement content) => EquationLatex.Render(content);

    private string RenderFigureToLatex(JsonElement content, string? documentClass = null)
    {
        // ACM's TAPS needs a \Description in every figure (accessibility): the figure's alt text. A file
        // name is not a description (an upload's default alt): none is written, and the check says so.
        var alt = content.TryGetProperty("alt", out var altEl) && altEl.ValueKind == JsonValueKind.String ? altEl.GetString() ?? "" : "";
        var describe = Publishers.PublisherClasses.Canonical(documentClass) == "acmart" && Publishers.PublisherCompliance.IsDescription(alt);
        var src = content.TryGetProperty("src", out var s) ? s.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var c) ? c.GetString() ?? "" : "";
        var label = content.TryGetProperty("label", out var l) ? l.GetString() ?? "" : "";
        var position = content.TryGetProperty("position", out var p) ? p.GetString() ?? "center" : "center";
        // Shared with the table path so the two mappings cannot drift — tables
        // used to ignore `placement` altogether. See BlockBreakAttributes.
        var floatSpec = BlockBreakAttributes.FloatSpecifier(content);
        // Across both columns when asked (span page, wide, fullWidth), as the export prints it.
        var figureEnv = IsFullWidth(content) ? "figure*" : "figure";

        // A TikZ figure: its source goes out byte for byte (TikzFigure).
        if (TikzFigure.IsTikz(content))
        {
            var tikzSpan = content.TryGetProperty("span", out var ts) && ts.ValueKind == JsonValueKind.String ? ts.GetString() : null;
            return TikzFigure.ToLatex(content, string.IsNullOrEmpty(caption) ? "" : InlineArgument(caption), label,
                string.Equals(tikzSpan, "page", StringComparison.OrdinalIgnoreCase) ? "figure*" : "figure",
                describe ? EscapeLatex(alt.Trim()) : null) + "\n";
        }



        var alignCommand = position switch
        {
            "left" => @"\raggedright",
            "right" => @"\raggedleft",
            _ => @"\centering"
        };

        var sb = new StringBuilder();

        // Check for subfigures
        if (content.TryGetProperty("subfigures", out var subfigures) && subfigures.ValueKind == JsonValueKind.Array && subfigures.GetArrayLength() > 0)
        {
            sb.AppendLine($@"\begin{{{figureEnv}}}{floatSpec}");
            sb.AppendLine(alignCommand);

            var subfigCount = subfigures.GetArrayLength();
            var subfigWidth = subfigCount > 0 ? (1.0 / subfigCount) - 0.02 : 0.45;
            var subfigWidthStr = subfigWidth.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

            foreach (var subfig in subfigures.EnumerateArray())
            {
                var subSrc = subfig.TryGetProperty("src", out var ss) ? ss.GetString() ?? "" : "";
                var subCaption = subfig.TryGetProperty("caption", out var sc) ? sc.GetString() ?? "" : "";
                var subLabel = subfig.TryGetProperty("label", out var sl) ? sl.GetString() ?? "" : "";
                sb.AppendLine($@"\begin{{subfigure}}{{{subfigWidthStr}\textwidth}}");
                sb.AppendLine(@"\centering");
                if (!string.IsNullOrEmpty(subSrc))
                    sb.AppendLine(FigureFile.Include(FigureFile.Name(subSrc), @"\textwidth", @"\textwidth", FigureFile.WrittenName(subSrc)));
                else
                    sb.AppendLine(@"% [subfigure placeholder — no image uploaded]");
                if (!string.IsNullOrEmpty(subCaption))
                    sb.AppendLine($@"\caption{{{InlineArgument(subCaption)}}}");
                if (!string.IsNullOrEmpty(subLabel))
                    sb.AppendLine($@"\label{{{LabelKey.Effective("figure", subLabel)}}}");
                sb.AppendLine(@"\end{subfigure}");
                sb.AppendLine(@"\hfill");
            }

            if (!string.IsNullOrEmpty(caption))
                sb.AppendLine($@"\caption{{{InlineArgument(caption)}}}");
            if (!string.IsNullOrEmpty(label))
                sb.AppendLine($@"\label{{{LabelKey.Effective("figure", label)}}}");
            if (describe) sb.AppendLine($@"\Description{{{EscapeLatex(alt.Trim())}}}");
            sb.AppendLine($@"\end{{{figureEnv}}}");
        }
        else
        {
            sb.AppendLine($@"\begin{{{figureEnv}}}{floatSpec}");
            sb.AppendLine(alignCommand);
            // The export's file and placeholder (FigureFile): a missing image is a frame, not a fatal
            // error, and the label is the key references use (MCP-111).
            if (!string.IsNullOrEmpty(src))
                sb.AppendLine(FigureFile.Include(FigureFile.Name(src), FigureWidth.Latex(content), shownAs: FigureFile.WrittenName(src)));
            else
                sb.AppendLine(@"% [figure placeholder — no image uploaded]");
            if (!string.IsNullOrEmpty(caption))
            {
                sb.AppendLine($@"\caption{{{InlineArgument(caption)}}}");
            }
            if (!string.IsNullOrEmpty(label))
            {
                sb.AppendLine($@"\label{{{LabelKey.Effective("figure", label)}}}");
            }
            if (describe) sb.AppendLine($@"\Description{{{EscapeLatex(alt.Trim())}}}");
            sb.AppendLine($@"\end{{{figureEnv}}}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// A table, as a float-wrapped <c>tabular</c> or — when
    /// <paramref name="useLongtable"/> — as a page-breaking <c>longtable</c>.
    ///
    /// <para>The two are not variants of one environment. <c>longtable</c> is
    /// <b>not a float</b>, which is exactly why it can break across pages, so
    /// the whole <c>\begin{table}</c> wrapper goes away rather than gaining an
    /// option — and <c>\centering</c>, <c>placement</c> and <c>\FloatBarrier</c>
    /// have nothing to apply to.</para>
    ///
    /// <para>Callers must not request it in two-column documents: longtable
    /// fails there with a hard error, not a warning
    /// (<c>"Package longtable Error: longtable not in 1-column mode"</c> —
    /// verified with pdflatex). <see cref="RenderService.SupportsLongtable"/>
    /// is the guard.</para>
    /// </summary>
    /// <summary>
    /// How many columns a row occupies — cells, with each colspan counted as the
    /// columns it covers rather than as one cell.
    /// </summary>
    private static int ExtentOf(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Array) return 0;
        var n = 0;
        foreach (var cell in row.EnumerateArray())
            n += Math.Max(1, GetCellIntProp(cell, "colspan", 1));
        return n;
    }

    /// <summary>
    /// The lines before a table's tabular that a document theme reads (lilia-theme.sty): the
    /// fallbacks that keep \liliaHeadRow and \liliaTableHead harmless without a theme, and
    /// \liliaFewRows on a table with fewer than four body rows, which a Banded paper leaves
    /// unstriped. They depend only on the table, so its LaTeX is the same under every paper.
    /// Without headers the first row is printed as the header (followed by \midrule).
    /// </summary>
    private static void AppendThemeMarkers(StringBuilder sb, bool hasHeaders, List<JsonElement> rowList, bool firstRowIsHead)
    {
        if (hasHeaders)
        {
            sb.AppendLine(LatexText.HeadRowFallback);
            sb.AppendLine(LatexText.TableHeadFallback);
        }
        var bodyRows = rowList.Count(r => r.ValueKind == JsonValueKind.Array) - (firstRowIsHead ? 1 : 0);
        if (bodyRows < LatexText.BandMinBodyRows) sb.AppendLine(LatexText.FewRows);
    }

    /// <summary>
    /// A table's own alternating row colours (<c>rowColors: { odd, even }</c>, hex; 21 Oct 2026): the
    /// first body row is "odd". Written inside the table's group, after the theme markers, with
    /// \liliaFewRows so a Banded paper doesn't paint its own stripes over them. The header row is
    /// row 1, so the colours start at row 2, where the even slot falls on the first body row. Null
    /// when the table has no valid colour.
    /// </summary>
    public static string? RowColoursLatex(JsonElement content)
    {
        if (!content.TryGetProperty("rowColors", out var rc) || rc.ValueKind != JsonValueKind.Object) return null;
        var odd = Hex(rc, "odd");
        var even = Hex(rc, "even");
        if (odd is null && even is null) return null;
        var sb = new StringBuilder(LatexText.FewRows).AppendLine();
        if (odd is not null) sb.Append($@"\definecolor{{liliaRowOdd}}{{HTML}}{{{odd}}}");
        if (even is not null) sb.Append($@"\definecolor{{liliaRowEven}}{{HTML}}{{{even}}}");
        sb.Append($@"\rowcolors{{2}}{{{(even is null ? "" : "liliaRowEven")}}}{{{(odd is null ? "" : "liliaRowOdd")}}}");
        return sb.ToString();

        static string? Hex(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && System.Text.RegularExpressions.Regex.Match(v.GetString()!.Trim(), "^#?([0-9a-fA-F]{6})$") is { Success: true } m
                ? m.Groups[1].Value.ToUpperInvariant() : null;
    }

    private string RenderTableToLatex(JsonElement content, bool useLongtable = false, string? customPreamble = null)
    {
        var sb = new StringBuilder();
        // The document's own commands stay LaTeX in a cell, as in a paragraph (TeX SE 770375, 5 Dec 2026).
        var own = LatexText.CommandsDefinedIn(customPreamble);

        var caption = content.TryGetProperty("caption", out var cap) ? cap.GetString() ?? "" : "";
        var label = content.TryGetProperty("label", out var lbl) ? lbl.GetString() ?? "" : "";
        var hasHeaders = content.TryGetProperty("headers", out var headers) && headers.ValueKind == JsonValueKind.Array && headers.GetArrayLength() > 0;
        // A header row whose cells are all empty (headers: ["", ""]) printed as a blank row between two rules (3 Dec 2026,
        // the tester's table; the editor already hides it). It is dropped: no head row and no head rule, the top rule
        // kept, and the rows are all data (the first one is not promoted to a header either). A row with some empty
        // cells, a unit for its column or group headers above it is still a header.
        var noHead = hasHeaders && IsEmptyHeaderRow(content, headers);
        if (noHead) hasHeaders = false;

        if (content.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            var rowList = rows.EnumerateArray().ToList();

            // The table is as wide as its WIDEST row, not as wide as its header.
            //
            // This used to take the header's length (or row 0's) and then break
            // out of every row that exceeded it — so a four-cell row against a
            // two-column header rendered as `1 & 2 \\` and the other two cells
            // were gone. Silently: the LaTeX compiled, the verdict was green,
            // and the author's data had been discarded to make it so.
            //
            // Taking the maximum means nothing is dropped. A row that is too
            // short is padded with empty cells, which is visible and fixable;
            // tableProblems reports both cases so the author is told rather than
            // quietly corrected.
            var colCount = Math.Max(
                hasHeaders ? ExtentOf(headers) : 0,
                rowList.Where(r => r.ValueKind == JsonValueKind.Array).Select(ExtentOf).DefaultIfEmpty(0).Max());
            if (colCount < 1) colCount = 1;

            // 1.3 — Column alignment from content JSON, default to 'l'.
            // Now also honors p/m/b paragraph specifiers when a parallel
            // columnWidth array provides the cell width.
            var colAlignments = Enumerable.Repeat("l", colCount).ToArray();
            if (content.TryGetProperty("columnAlign", out var alignProp) && alignProp.ValueKind == JsonValueKind.Array)
            {
                var alignList = alignProp.EnumerateArray().ToList();
                for (var i = 0; i < Math.Min(alignList.Count, colCount); i++)
                {
                    var val = alignList[i].GetString()?.ToLowerInvariant() switch
                    {
                        // The dialog's explicit choices, in words (#71).
                        "left" => "l",
                        "center" or "centre" => "c",
                        "right" => "r",
                        var v => v,
                    };
                    if (val is "l" or "c" or "r" or "p" or "m" or "b")
                        colAlignments[i] = val;
                }
            }
            string[] colWidths = Array.Empty<string>();
            if (content.TryGetProperty("columnWidth", out var widProp) && widProp.ValueKind == JsonValueKind.Array)
            {
                colWidths = widProp.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : "")
                    .ToArray();
            }
            // Compose the spec — paragraph cells need {width}; bare l/c/r
            // pass through. Missing widths fall back to 'l' rather than
            // emitting a malformed `p{}` that crashes pdflatex.
            var colLetters = new string[colCount];
            for (var i = 0; i < colCount; i++)
            {
                var a = colAlignments[i];
                if (a is "p" or "m" or "b")
                {
                    var w = i < colWidths.Length ? colWidths[i] : "";
                    colLetters[i] = string.IsNullOrWhiteSpace(w) ? "l" : $"{a}{{{w}}}";
                }
                else
                {
                    colLetters[i] = a;
                }
            }
            // The table's own meaning (2g): decimal alignment as an siunitx S column, the unit
            // in the header, the best value in bold. See TableColumnFormat.
            var plan = TableColumnFormat.Plan(content, colCount, hasHeaders);
            var colSpec = plan.ApplyToSpec(colLetters);

            // Build a rowspan tracker: coveredCells[row][col] = true if covered by a previous multirow
            var totalRows = (hasHeaders ? 1 : 0) + rowList.Count;
            var coveredCells = new bool[totalRows, colCount];

            // shortCaption → \caption[short]{long} so the List of Tables uses
            // the compact form. Skip the bracketed arg when none was provided.
            var shortCaption = content.TryGetProperty("shortCaption", out var sc) && sc.ValueKind == JsonValueKind.String
                ? sc.GetString() ?? ""
                : "";
            var captionCommand = !string.IsNullOrEmpty(shortCaption)
                ? $@"\caption[{OptionalArgument(InlineArgument(shortCaption))}]{{{InlineArgument(caption)}}}"
                : $@"\caption{{{InlineArgument(caption)}}}";

            // The rest of the table's meaning (2g): group headers, notes, row groups, and
            // whether it is long. See TableLayout.
            var layout = TableLayout.Read(content, colCount, hasHeaders);
            var currentRowIndex = 0;

            // Header row (bold), kept as text: a longtable writes it twice.
            var headRows = "";
            if (hasHeaders)
            {
                var headerCells = new List<string>();
                var colIdx = 0;
                var stored = 0;
                foreach (var h in headers.EnumerateArray())
                {
                    var hi = stored++;
                    if (colIdx >= colCount) break;
                    if (coveredCells[currentRowIndex, colIdx]) { colIdx++; headerCells.Add(""); continue; }

                    var cellText = plan.HeaderText(colIdx, GetCellText(h));
                    var colspan = GetCellIntProp(h, "colspan", 1);
                    var rowspan = GetCellIntProp(h, "rowspan", 1);
                    // Bold once. A cell the author already bolded arrives as
                    // "\textbf{Ours}", and wrapping it again gives
                    // \textbf{\textbf{Ours}} — which compiles and renders the
                    // same, but is not what anyone wrote, and it is the first
                    // thing they see when they read the source.
                    // Bold once, and never around maths — \textbf does not reach
                    // inside $…$, so wrapping it changes nothing and leaves a
                    // no-op in source the author reads.
                    var rendered = layout.WithNote(-1, hi, LatexText.HeaderCell(cellText, own));

                    // \liliaTableHead inside any \multicolumn, which must come first in its cell.
                    rendered = WrapLatexSpans(LatexText.TableHead(rendered), colspan, rowspan, colAlignments[colIdx], currentRowIndex, colIdx, colCount, coveredCells);
                    // An S column reads its header as a number unless it is braced.
                    headerCells.Add(plan.Protect(colIdx, rendered));
                    colIdx += Math.Max(colspan, 1);
                }
                // Same padding as the body: a header shorter than the widest
                // row would shift every column heading left of its data.
                while (colIdx < colCount)
                {
                    headerCells.Add("");
                    colIdx++;
                }
                // A group header row above it, with a trimmed rule under each group.
                var groupLines = layout.GroupHeaderLines(colCount, l => LatexText.TableHead(LatexText.HeaderCell(l, own)));
                // \liliaHeadRow lets a document theme style the header row (lilia-theme.sty).
                // The cells keep their \textbf, so without a theme the table is as before.
                headRows = (groupLines is null ? "" : groupLines + "\n")
                    + LatexText.HeadRow + string.Join(" & ", headerCells) + @" \\";
                currentRowIndex++;
            }

            if (useLongtable)
            {
                // longtable is NOT a float — it cannot live inside \begin{table},
                // which is the whole reason it can break across pages. So this
                // replaces the float wrapper rather than adding an option to it,
                // and \centering / placement have nothing to apply to.
                //
                // Caption and label go INSIDE the environment, terminated by \\,
                // because there is no float to attach them to.
                // \arraystretch goes OUTSIDE: inside longtable it would sit in
                // the alignment body, where a declaration is not a row.
                sb.AppendLine(@"{\renewcommand{\arraystretch}{1.3}");
                AppendThemeMarkers(sb, hasHeaders, rowList, firstRowIsHead: !hasHeaders && !noHead);
                if (RowColoursLatex(content) is { } rowColours) sb.AppendLine(rowColours);
                // Notes under a longtable: threeparttablex collects them first and prints
                // them in the last foot.
                if (layout.HasNotes)
                {
                    sb.AppendLine(@"\begin{ThreePartTable}");
                    sb.AppendLine(layout.LongNotesList());
                }
                sb.AppendLine($@"\begin{{longtable}}{{{colSpec}}}");

                // Caption and label must share ONE row, terminated by a single
                // \\. Emitting \label on its own line starts a second row, and
                // the \toprule that follows is a \noalign — which lands inside
                // that row and fails with "Misplaced \noalign". Found by
                // compiling the emitter's real output; every unit test passed
                // while the document did not build.
                var captionRow = "";
                if (!string.IsNullOrEmpty(caption) || !string.IsNullOrEmpty(label))
                {
                    captionRow = (string.IsNullOrEmpty(caption) ? "" : captionCommand)
                                   + (string.IsNullOrEmpty(label) ? "" : $@"\label{{{label}}}") + @"\\";
                }
                // The header repeats on every page, under "(continued)".
                sb.AppendLine(TableLayout.LongTableHead(captionRow, !string.IsNullOrEmpty(caption), headRows));
                if (layout.HasNotes)
                {
                    sb.AppendLine(@"\bottomrule");
                    sb.AppendLine(@"\insertTableNotes");
                    sb.AppendLine(@"\endlastfoot");
                }
            }
            else
            {
                // Tables hard-coded [htbp] and ignored `placement` entirely, so
                // setting "here" on a table did nothing and reported nothing —
                // while the same attribute worked on figures. Shared with the figure
                // path via BlockBreakAttributes so the two cannot drift again.
                // Full width in two columns: span=page (or wide / fullWidth) is table* (MCP-63).
                sb.AppendLine($"\\begin{{{(IsFullWidth(content) ? "table*" : "table")}}}{BlockBreakAttributes.FloatSpecifier(content)}");
                sb.AppendLine(@"\centering");
                sb.AppendLine(@"\renewcommand{\arraystretch}{1.3}");
                if (!string.IsNullOrEmpty(caption)) sb.AppendLine(captionCommand);
                if (!string.IsNullOrEmpty(label)) sb.AppendLine($@"\label{{{label}}}");
                // Never wider than its column (2 Nov, the owner's screenshot: a four-column table in a
                // two-column paper printed over the listing beside it). A tabular doesn't shrink on its
                // own; this scales it down to the line only when it is wider, and leaves a table that
                // fits as it is. To have it span both columns instead, the author sets Full width (table*).
                // Opened before the theme's markers, which must stay right before the tabular.
                sb.AppendLine(FitToLine.Open);
                AppendThemeMarkers(sb, hasHeaders, rowList, firstRowIsHead: !hasHeaders && !noHead);
                if (RowColoursLatex(content) is { } rowColours) sb.AppendLine(rowColours);
                // Notes print under the table, not at the page foot: threeparttable.
                if (layout.HasNotes) sb.AppendLine(@"\begin{threeparttable}");
                sb.AppendLine($@"\begin{{tabular}}{{{colSpec}}}");
                sb.AppendLine(@"\toprule");
                if (headRows.Length > 0)
                {
                    sb.AppendLine(headRows);
                    sb.AppendLine(@"\midrule");
                }
            }

            // Data rows
            var isFirst = true;
            var bodyIndex = 0;
            foreach (var row in rowList)
            {
                if (row.ValueKind == JsonValueKind.Array)
                {
                    var ri = bodyIndex++;
                    // A row group starts here: a rule before it, and a Banded paper restarts
                    // its stripes after the rule (lilia-theme.sty). Not under a first row that
                    // stands as the header, which has its rule already.
                    if (layout.StartsGroup(ri) && (hasHeaders || ri > (noHead ? 0 : 1))) sb.AppendLine(@"\midrule");
                    var cells = new List<string>();
                    var colIdx = 0;
                    var stored = 0;
                    foreach (var cell in row.EnumerateArray())
                    {
                        var ci = stored++;
                        if (colIdx >= colCount) break;
                        // Skip cells covered by a previous multirow
                        while (colIdx < colCount && coveredCells[currentRowIndex, colIdx])
                        {
                            cells.Add("");
                            colIdx++;
                        }
                        if (colIdx >= colCount) break;

                        var cellText = plan.BodyText(colIdx, GetCellText(cell));
                        var colspan = GetCellIntProp(cell, "colspan", 1);
                        var rowspan = GetCellIntProp(cell, "rowspan", 1);
                        var spanned = colspan > 1 || rowspan > 1;
                        var number = spanned ? null : plan.DecimalNumber(colIdx, cellText);
                        var rendered = number is not null
                            ? layout.NumberWithNote(ri, ci, number)
                            : layout.WithNote(ri, ci, plan.BoldBest(colIdx, cellText, LatexText.EscapeCell(cellText, own)));

                        rendered = WrapLatexSpans(rendered, colspan, rowspan, colAlignments[colIdx], currentRowIndex, colIdx, colCount, coveredCells);
                        if (number is null) rendered = plan.Protect(colIdx, rendered);
                        // Guard: a cell starting with '[' immediately after a row break (\\)
                        // or a booktabs rule (\midrule/\toprule) is misparsed as an optional
                        // length argument (\\[..], \midrule[..]) → "Missing number". Lead with
                        // an empty group so the bracket is plain text.
                        if (rendered.StartsWith("[", StringComparison.Ordinal)) rendered = "{}" + rendered;
                        cells.Add(rendered);
                        colIdx += Math.Max(colspan, 1);
                    }

                    // Pad a short row out to the table's width. Without this a
                    // row with fewer cells than the column spec emits too few
                    // `&` and LaTeX silently shifts the remaining columns left,
                    // so the numbers end up under the wrong headings — a wrong
                    // table that compiles, which is the worst kind.
                    while (colIdx < colCount)
                    {
                        cells.Add("");
                        colIdx++;
                    }

                    sb.AppendLine(string.Join(" & ", cells) + @" \\");

                    // If no explicit headers, treat first row as header (not when an empty header row was dropped)
                    if (isFirst && !hasHeaders && !noHead)
                    {
                        sb.AppendLine(@"\midrule");
                        isFirst = false;
                    }
                }
                currentRowIndex++;
            }

            if (useLongtable)
            {
                // With notes the bottom rule is in the last foot, above them.
                if (!layout.HasNotes) sb.AppendLine(@"\bottomrule");
                sb.AppendLine(@"\end{longtable}");
                if (layout.HasNotes) sb.AppendLine(@"\end{ThreePartTable}");
                sb.AppendLine("}"); // closes the \arraystretch group
            }
            else
            {
                sb.AppendLine(@"\bottomrule");
                sb.AppendLine(@"\end{tabular}");
                if (layout.HasNotes)
                {
                    sb.AppendLine(layout.NotesList());
                    sb.AppendLine(@"\end{threeparttable}");
                }
                sb.AppendLine(FitToLine.Close);
                sb.AppendLine(IsFullWidth(content) ? @"\end{table*}" : @"\end{table}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Extract text from a cell that may be a plain string or an object with a "text" property.
    /// </summary>
    /// <summary>
    /// A string starting with '[' placed right after a command/environment that
    /// takes an optional argument (`\item`, `\begin{theorem}`, `\\`, booktabs
    /// rules) is misread by LaTeX as that optional argument. The architect emits
    /// bracketed placeholders ("[Introduce the problem…]"), so guard with a
    /// leading empty group — invisible, but it terminates the optional-arg scan.
    /// </summary>
    private static string GuardLeadingBracket(string s)
        => s.TrimStart().StartsWith("[", StringComparison.Ordinal) ? "{}" + s : s;

    /// <summary>
    /// Whether a table's stored header row prints nothing: every cell's text blank, no note on one, no column unit
    /// (which the header would carry) and no group headers above it (3 Dec 2026).
    /// </summary>
    public static bool IsEmptyHeaderRow(JsonElement content, JsonElement headers)
    {
        static bool Filled(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array && v.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String ? !string.IsNullOrWhiteSpace(x.GetString()) : x.ValueKind == JsonValueKind.Object);
        if (Filled(content, "columnUnit") || Filled(content, "headerGroups")) return false;
        return headers.EnumerateArray().All(h => string.IsNullOrWhiteSpace(GetCellText(h))
            && !(h.ValueKind == JsonValueKind.Object && h.TryGetProperty("note", out var n) && n.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(n.GetString())));
    }

    private static string GetCellText(JsonElement cell)
    {
        if (cell.ValueKind == JsonValueKind.String)
            return cell.GetString() ?? "";
        // The table tool writes {content}; imports wrote {text}. Reading only `text`
        // printed every cell the tool had saved as empty.
        if (cell.ValueKind == JsonValueKind.Object)
            return TableColumnFormat.CellText(cell);
        return "";
    }

    /// <summary>
    /// Extract an integer property from a cell object, defaulting if the cell is a plain string.
    /// </summary>
    private static int GetCellIntProp(JsonElement cell, string propName, int defaultValue)
    {
        if (cell.ValueKind == JsonValueKind.Object && cell.TryGetProperty(propName, out var prop) && prop.TryGetInt32(out var val))
            return val;
        return defaultValue;
    }


    /// <summary>
    /// The document body as both emitters write it: each block's LaTeX in order, with a book's
    /// \frontmatter / \mainmatter / \backmatter, the blocks' break attributes, and floats held in
    /// place inside multicols. The export used to join its blocks without any of this, and with its
    /// own block renderers — the run-2 finding (MCP-76): what the check printed, the export lost.
    /// <paramref name="pageMap"/> adds the per-block markers and page-map labels the compile reads;
    /// an exported .tex goes without them.
    /// </summary>
    public string ComposeBody(Document doc, IReadOnlyList<Block> blocks, IReadOnlyList<string> rendered, bool pageMap)
    {
        rendered = AttachFootnotes(blocks, rendered);
        if (string.Equals(LaTeXPreambleBuilder.ResolveClassName(doc), "beamer", StringComparison.OrdinalIgnoreCase))
            return CrossRefSyntax.ResolveBareReferences(ComposeBeamerBody(blocks, rendered, pageMap));
        var latex = new StringBuilder();
        var blocksList = blocks;
        var bookDivisions = UsesBookDivisions(doc, blocksList);
        var division = 0; // 0 none yet, 1 front, 2 main, 3 back
        for (int i = 0; i < blocksList.Count; i++)
        {
            if (pageMap) latex.AppendLine($"% block:{blocksList[i].Id}");

            // Per-block \label so LaTeX records which page the block landed on.
            // It writes one \newlabel line per label into the .aux on every run,
            // which AuxPageMap reads back — the page map costs one parse of a
            // file we already produce, with no PDF inspection and no heuristics.
            //
            // Placed BEFORE the content, so the recorded page is where the block
            // starts. The honest caveat: a block that itself forces a page break
            // (a pagebreak block, or a chapter heading under a class that opens
            // one) records the page *preceding* the break, because the label
            // ships out before the break does. That is why the map is advisory —
            // good enough to draw markers and spot bad breaks, not a layout
            // oracle.
            if (pageMap) latex.AppendLine($"\\label{{{AuxPageMap.LabelFor(blocksList[i].Id)}}}");

            // Break intent, expressed as attributes rather than as a positional
            // @pagebreak block. Applied here — around the whole block — because
            // that is the unit the intent is about: "keep THIS heading with what
            // follows", "do not split THIS table".
            // MCP-41: a book's divisions — \frontmatter before its front matter, \mainmatter when
            // the body starts, \backmatter before back matter that isn't an appendix.
            if (bookDivisions)
            {
                var type = blocksList[i].Type ?? "";
                // A book's abstract is front matter (MCP-91): it opened \mainmatter, so it printed on
                // arabic page 1 before the preface, and the export put it before \frontmatter.
                var isFront = string.Equals(type, "frontMatter", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "abstract", StringComparison.OrdinalIgnoreCase);
                var isBack = string.Equals(type, "backMatter", StringComparison.OrdinalIgnoreCase)
                    && !Lilia.Engines.Themes.ThemeSections.IsAppendixBlock(blocksList[i]);
                var isNeutral = type.Equals("title", StringComparison.OrdinalIgnoreCase)
                    || type.Equals("tableofcontents", StringComparison.OrdinalIgnoreCase);
                if (isFront && division == 0) { latex.AppendLine(@"\frontmatter"); division = 1; }
                else if (!isFront && !isBack && !isNeutral && division == 1) { latex.AppendLine(@"\mainmatter"); division = 2; }
                else if (isBack && division < 3) { if (division == 1) latex.AppendLine(@"\mainmatter"); latex.AppendLine(@"\backmatter"); division = 3; }
            }

            var breaks = BlockBreakAttributes.For(blocksList[i].Content.RootElement);
            if (breaks.Before.Length > 0) latex.AppendLine(breaks.Before);
            // MCP-40: inside balanced multicols LaTeX drops floats outright ("Floats and marginpars
            // not allowed inside multicols"): the table and its label vanished, check clean. There
            // they are placed exactly where they are written ([H], float package).
            latex.AppendLine(LaTeXPreambleBuilder.UsesMulticols(doc) ? InMulticols(rendered[i]) : rendered[i]);
            if (breaks.After.Length > 0) latex.AppendLine(breaks.After);
        }
        // \eqref{loss} to an equation labelled "loss" (written eq:loss) resolves (MCP-106).
        return CrossRefSyntax.ResolveBareReferences(latex.ToString());
    }

    /// <summary>
    /// A slide deck's body in frames. Its blocks were written outside any frame: a heading was a \section, which beamer
    /// only puts in the navigation, so an imported deck's frame titles (imported as headings) printed nowhere and the
    /// rest sat on unframed pages (the launch bot's #117, 16 Nov 2026; Oussama: "fix them"). Now a heading followed by
    /// content opens a frame titled with it: a numbered heading keeps its \section for the navigation (and the theme's
    /// section page), an unnumbered one (an imported \frametitle) is only the frame's title. Content before any heading
    /// gets an untitled frame. A slide block is its own frame; a page break ends a frame. A frame holding code or
    /// verbatim text is [fragile], as beamer needs.
    /// </summary>
    private static readonly Regex FrameLevel = new(
        @"^\s*\\(?:begin\{frame\}|appendix\b|AtBeginSection|AtBeginSubsection|againframe|setbeamertemplate|usebackgroundtemplate|part\b|mode\s*<)",
        RegexOptions.Compiled);

    private static string ComposeBeamerBody(IReadOnlyList<Block> blocks, IReadOnlyList<string> rendered, bool pageMap)
    {
        var latex = new StringBuilder();
        StringBuilder? frame = null;
        string? frameTitle = null;

        void Close()
        {
            if (frame is null) return;
            var body = frame.ToString();
            if (body.Trim().Length > 0)
            {
                // And a definition with a parameter (#1) in the body: a frame reads its body as an argument, where # is
                // illegal unless the frame is fragile (launch-bot #247, 19 Nov 2026).
                var fragile = Regex.IsMatch(body, @"\\begin\{(?:lstlisting|verbatim|Verbatim|minted)\}|\\lstinline|\\verb\W|\\(?:(?:provide|new|renew)command\*?|def|gdef|edef)\b[^\n]*#\d");
                latex.Append(@"\begin{frame}").Append(fragile ? "[fragile]" : "");
                if (!string.IsNullOrWhiteSpace(frameTitle)) latex.Append(@"\frametitle{").Append(frameTitle).Append('}');
                latex.AppendLine();
                latex.Append(body);
                latex.AppendLine(@"\end{frame}");
            }
            frame = null;
            frameTitle = null;
        }

        for (var i = 0; i < blocks.Count; i++)
        {
            var type = blocks[i].Type ?? "";
            var text = i < rendered.Count ? rendered[i] : "";
            var marker = pageMap ? $"% block:{blocks[i].Id}\n\\label{{{AuxPageMap.LabelFor(blocks[i].Id)}}}\n" : "";

            if (type.Equals("heading", StringComparison.OrdinalIgnoreCase) || type.Equals("header", StringComparison.OrdinalIgnoreCase))
            {
                Close();
                var m = Regex.Match(text, @"\\(?:sub)*section(\*?)\s*(?:\[[^\]]*\])?\s*\{(.*)\}", RegexOptions.Singleline);
                var numbered = m.Success && m.Groups[1].Value.Length == 0;
                // The navigation entry (and the theme's section page) for a numbered heading.
                if (numbered || !m.Success) latex.Append(marker).AppendLine(text);
                // Content follows before the next heading, slide or page break: a frame under this title.
                var hasContent = false;
                for (var j = i + 1; j < blocks.Count; j++)
                {
                    var t = blocks[j].Type ?? "";
                    if (t.Equals("heading", StringComparison.OrdinalIgnoreCase) || t.Equals("header", StringComparison.OrdinalIgnoreCase)
                        || t.Equals("slide", StringComparison.OrdinalIgnoreCase) || t.Equals("pageBreak", StringComparison.OrdinalIgnoreCase)) break;
                    if (j < rendered.Count && rendered[j].Trim().Length > 0) { hasContent = true; break; }
                }
                if (hasContent && m.Success)
                {
                    frame = new StringBuilder();
                    frameTitle = Regex.Replace(m.Groups[2].Value, @"\\label\{[^{}]*\}", "").Trim();
                    if (!numbered) frame.Append(marker);
                }
                // An unnumbered heading with no content of its own (a slide or another heading follows) divides the deck: its
                // \section* ends the section before it, so a theme colouring by section (Index) shows none current. Lost
                // since API #586; the nightly run's deck tests (19 Nov 2026).
                else if (!numbered && m.Success) latex.Append(marker).AppendLine(text);
                continue;
            }
            // A slide, and raw LaTeX that is a frame or a frame-level command itself (an embed holding
            // \begin{frame}…\end{frame}, \appendix, \AtBeginSection…): its own, outside any frame. An embedded frame was
            // wrapped in a second one, "\begin{frame} \begin{frame}{Blocks}", and the deck stopped compiling (the nightly
            // run since API #586; 19 Nov 2026).
            if (type.Equals("slide", StringComparison.OrdinalIgnoreCase) || FrameLevel.IsMatch(text))
            {
                Close();
                latex.Append(marker).AppendLine(text);
                continue;
            }
            if (type.Equals("pageBreak", StringComparison.OrdinalIgnoreCase) || type.Equals("pagebreak", StringComparison.OrdinalIgnoreCase))
            {
                Close();
                continue;
            }
            if (text.Trim().Length == 0) { latex.Append(marker); continue; }
            frame ??= new StringBuilder();
            frame.Append(marker).AppendLine(text);
        }
        Close();
        return latex.ToString();
    }

    /// <summary>A book with front or back matter blocks: its body is split by \frontmatter,
    /// \mainmatter and \backmatter (MCP-41), and its abstract stays in the front matter (MCP-91).</summary>
    public static bool UsesBookDivisions(Document doc, IEnumerable<Block> blocks) =>
        LaTeXPreambleBuilder.ResolveClassName(doc).ToLowerInvariant() is "book" or "memoir" or "scrbook"
        && blocks.Any(b => string.Equals(b.Type, "frontMatter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(b.Type, "backMatter", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// A footnote block's \footnote goes at the end of the paragraph before it. Printed on its own
    /// line, its mark stood at the start of an empty paragraph, attached to nothing (MCP-35).
    /// </summary>
    private static IReadOnlyList<string> AttachFootnotes(IReadOnlyList<Block> blocks, IReadOnlyList<string> rendered)
    {
        List<string>? copy = null;
        for (var i = 1; i < blocks.Count && i < rendered.Count; i++)
        {
            if (!string.Equals(blocks[i].Type, "footnote", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(rendered[i])) continue;
            var j = i - 1;
            while (j >= 0 && string.IsNullOrWhiteSpace((copy ?? rendered)[j])) j--;
            if (j < 0) continue;
            var host = (copy ?? rendered)[j];
            var footnote = (copy ?? rendered)[i].Trim();
            var merged = string.Equals(blocks[j].Type, "paragraph", StringComparison.OrdinalIgnoreCase)
                ? host.TrimEnd() + footnote + "\n"
                : FootnoteInto(host, footnote);
            if (merged is null) continue;
            copy ??= rendered.ToList();
            copy[j] = merged;
            copy[i] = "";
        }
        return copy ?? rendered;
    }

    private static readonly Regex TrailingEnd = new(@"\\end\{(?<env>[A-Za-z]+\*?)\}\s*$", RegexOptions.Compiled);
    private static readonly HashSet<string> DisplayMath = new(StringComparer.Ordinal)
        { "equation", "align", "gather", "multline", "flalign", "alignat", "equation*", "align*", "gather*", "multline*", "flalign*", "alignat*" };
    private static readonly HashSet<string> Floats = new(StringComparer.Ordinal)
        { "figure", "figure*", "table", "table*", "algorithm" };
    private static readonly HashSet<string> Verbatim = new(StringComparer.Ordinal)
        { "verbatim", "verbatim*", "lstlisting", "algorithmic", "tabular", "tabularx", "longtable", "tikzpicture", "comment" };

    /// <summary>
    /// A footnote after a block that isn't a paragraph (MCP-35, run 3: after an equation or an
    /// algorithm it stayed free-standing). In a display, a mark and the text after it; in a theorem,
    /// list or quote, the footnote before its \end; in a captioned float, a mark on the caption.
    /// Null when there is no place for it (verbatim, a float without caption): it stays where it is.
    /// </summary>
    internal static string? FootnoteInto(string host, string footnote)
    {
        if (!footnote.StartsWith(@"\footnote{", StringComparison.Ordinal)) return null;
        var text = @"\footnotetext{" + footnote[@"\footnote{".Length..];
        var trimmed = host.TrimEnd();
        var end = TrailingEnd.Match(trimmed);
        if (!end.Success) return null;
        var env = end.Groups["env"].Value;
        var before = trimmed[..end.Index].TrimEnd();
        if (DisplayMath.Contains(env))
        {
            if (before.EndsWith(@"\\", StringComparison.Ordinal)) before = before[..^2].TrimEnd();
            return $"{before}\\text{{\\footnotemark}}\n{end.Value}\n{text}\n";
        }
        if (Floats.Contains(env))
        {
            var at = trimmed.IndexOf(@"\caption{", StringComparison.Ordinal);
            if (at < 0) return null;
            var close = MatchingBrace(trimmed, at + @"\caption".Length);
            return close < 0 ? null : $"{trimmed[..close]}\\protect\\footnotemark{trimmed[close..]}\n{text}\n";
        }
        if (Verbatim.Contains(env)) return null;
        return $"{before}{footnote}\n{end.Value}\n";
    }

    /// <summary>The index of the brace closing the one at <paramref name="open"/>, or -1.</summary>
    private static int MatchingBrace(string s, int open)
    {
        var depth = 0;
        for (var k = open; k < s.Length; k++)
        {
            if (s[k] == '\\') { k++; continue; }
            if (s[k] == '{') depth++;
            else if (s[k] == '}' && --depth == 0) return k;
        }
        return -1;
    }

    /// <summary>
    /// Wrap rendered text in \multicolumn / \multirow as needed, and mark covered cells.
    /// </summary>
    private static string WrapLatexSpans(string rendered, int colspan, int rowspan, string alignment, int currentRow, int colIdx, int colCount, bool[,] coveredCells)
    {
        // Mark cells covered by rowspan
        if (rowspan > 1)
        {
            for (var r = 1; r < rowspan; r++)
            {
                for (var c = 0; c < Math.Max(colspan, 1); c++)
                {
                    var targetRow = currentRow + r;
                    var targetCol = colIdx + c;
                    if (targetRow < coveredCells.GetLength(0) && targetCol < coveredCells.GetLength(1))
                        coveredCells[targetRow, targetCol] = true;
                }
            }
            rendered = $@"\multirow{{{rowspan}}}{{*}}{{{rendered}}}";
        }

        if (colspan > 1)
        {
            rendered = $@"\multicolumn{{{colspan}}}{{{alignment}}}{{{rendered}}}";
        }

        return rendered;
    }

    private string RenderCodeToLatex(JsonElement content)
    {
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        // Normalize to a listings-supported language (or "" → plain) so an
        // unknown `language=` can't fail "Couldn't load requested language".
        var language = LaTeXPreamble.NormalizeListingsLanguage(
            content.TryGetProperty("language", out var l) ? l.GetString() : null);
        var caption = content.TryGetProperty("caption", out var cap) ? cap.GetString() ?? "" : "";
        var lineNumbers = content.TryGetProperty("lineNumbers", out var ln) && ln.ValueKind == JsonValueKind.True;
        var highlightLines = new List<int>();
        if (content.TryGetProperty("highlightLines", out var hl) && hl.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in hl.EnumerateArray())
            {
                if (line.TryGetInt32(out var lineNum))
                    highlightLines.Add(lineNum);
            }
        }

        var options = new List<string>();
        if (!string.IsNullOrEmpty(language))
            options.Add($"language={language}");
        (code, var escapeOption) = ListingText.Escape(code);
        if (escapeOption is not null)
            options.Add(escapeOption);
        if (!string.IsNullOrEmpty(caption))
            options.Add($"caption={{{InlineArgument(caption)}}}");
        // MCP-19: the label, so \ref to a listing resolves (it was dropped).
        var codeLabel = LabelKey.Effective("code",
            content.TryGetProperty("label", out var cl) && cl.ValueKind == JsonValueKind.String ? cl.GetString() : null);
        if (codeLabel.Length > 0)
            options.Add($"label={{{codeLabel}}}");
        if (lineNumbers)
            options.Add("numbers=left");
        if (highlightLines.Count > 0)
            options.Add($"emphstyle=\\color{{yellow}},emph={{{string.Join(",", highlightLines)}}}");

        var optionStr = options.Count > 0 ? $"[{string.Join(", ", options)}]" : "";
        return $@"\begin{{lstlisting}}{optionStr}
{code}
\end{{lstlisting}}";
    }

    private string RenderListToLatex(JsonElement content)
    {
        // kind / listType / ordered, read as every emitter reads them (ListKind).
        var kind = ListKind.Of(content);
        var isOrdered = kind == ListKind.Numbered;
        var env = kind == ListKind.Description ? "description" : (isOrdered ? "enumerate" : "itemize");

        var sb = new StringBuilder();

        // Build enumitem options. labelFormat + start are
        // ordered-only; `spacing` applies to all three envs
        // (itemize/enumerate/description) via enumitem.
        var enumOptions = new List<string>();
        if (content.TryGetProperty("spacing", out var spProp) && spProp.ValueKind == JsonValueKind.String)
        {
            var spacingOption = spProp.GetString() switch
            {
                "tight" => "noitemsep",
                "compact" => "nosep",
                _ => null,
            };
            if (spacingOption != null) enumOptions.Add(spacingOption);
        }
        if (isOrdered)
        {
            // Label format support
            if (content.TryGetProperty("labelFormat", out var lfProp))
            {
                var labelFormat = lfProp.GetString() ?? "number";
                var labelOption = labelFormat switch
                {
                    "alpha" => @"label=(\alph*)",
                    "Alpha" => @"label=(\Alph*)",
                    "roman" => @"label=(\roman*)",
                    "Roman" => @"label=(\Roman*)",
                    _ => (string?)null // "number" is default, no option needed
                };
                if (labelOption != null)
                    enumOptions.Add(labelOption);
            }

            // Start number support
            if (content.TryGetProperty("start", out var startProp) && startProp.TryGetInt32(out var startNum) && startNum != 1)
            {
                enumOptions.Add($"start={startNum}");
            }
        }

        if (enumOptions.Count > 0)
        {
            sb.AppendLine($@"\begin{{{env}}}[{string.Join(", ", enumOptions)}]");
        }
        else
        {
            sb.AppendLine($@"\begin{{{env}}}");
        }

        if (content.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                RenderListItemToLatex(item, env, sb);
            }
        }

        sb.AppendLine($@"\end{{{env}}}");
        return sb.ToString();
    }

    private void RenderListItemToLatex(JsonElement item, string parentEnv, StringBuilder sb, int depth = 1)
    {
        var isDescription = parentEnv == "description";
        // Support both string items and object items with text/richText/children properties
        string itemText;
        JsonElement? children = null;

        if (item.ValueKind == JsonValueKind.String)
        {
            itemText = item.GetString() ?? "";
        }
        else if (item.ValueKind == JsonValueKind.Object)
        {
            if (item.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            {
                itemText = textProp.GetString() ?? "";
            }
            else if (item.TryGetProperty("richText", out var richTextProp) && richTextProp.ValueKind == JsonValueKind.Array)
            {
                var textSb = new StringBuilder();
                foreach (var span in richTextProp.EnumerateArray())
                {
                    if (span.TryGetProperty("text", out var spanText) && spanText.ValueKind == JsonValueKind.String)
                    {
                        textSb.Append(spanText.GetString() ?? "");
                    }
                }
                itemText = textSb.ToString();
            }
            else
            {
                itemText = "";
            }

            // Check for nested children
            if (item.TryGetProperty("children", out var childrenProp) && childrenProp.ValueKind == JsonValueKind.Array && childrenProp.GetArrayLength() > 0)
            {
                children = childrenProp;
            }
        }
        else
        {
            itemText = "";
        }

        if (isDescription)
        {
            // Description list: `\item[<term>] <description>`. The term
            // goes inside square brackets; LaTeX renders it bold by
            // default. ProcessLatexText is used for both so inline
            // markdown ([%c%], **bold**, etc.) survives in both fields.
            string descriptionText = "";
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("description", out var descProp)
                && descProp.ValueKind == JsonValueKind.String)
            {
                descriptionText = descProp.GetString() ?? "";
            }
            // Braced when it holds a ], so the term can't end the label early (MCP-33).
            sb.AppendLine($@"\item[{OptionalArgument(ProcessLatexText(itemText).Trim())}] {ProcessLatexText(descriptionText, singleNewlines: true)}");
        }
        else
        {
            // An item's own label (\item[$\blacksquare$], imported from a Beamer deck, 4 Dec 2026), braced like a term.
            var ownLabel = item.ValueKind == JsonValueKind.Object && item.TryGetProperty("label", out var labelProp)
                && labelProp.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(labelProp.GetString())
                ? ProcessLatexText(labelProp.GetString()!).Trim() : null;
            sb.AppendLine(ownLabel is null
                ? $@"\item {GuardLeadingBracket(ProcessLatexText(itemText, singleNewlines: true))}"
                : $@"\item[{OptionalArgument(ownLabel)}] {ProcessLatexText(itemText, singleNewlines: true)}");
        }

        // Render nested list if children present. A nested list is of the
        // parent's env unless the item carries childrenOrdered, its own kind
        // (a bullet list under a numbered point, API #483, 11 Nov).
        if (children.HasValue)
        {
            // LaTeX nests lists four deep; a fifth level failed the compile ("Too deeply nested",
            // MCP-33). Deeper items stay at the fourth level, after their parent.
            if (depth >= 4)
            {
                foreach (var child in children.Value.EnumerateArray())
                    RenderListItemToLatex(child, parentEnv, sb, depth);
            }
            else
            {
                var nestedEnv = ListItemKind.ChildrenOrderedOrNull(item) is { } ordered
                    ? (ordered ? "enumerate" : "itemize")
                    : parentEnv;
                sb.AppendLine($@"\begin{{{nestedEnv}}}");
                foreach (var child in children.Value.EnumerateArray())
                {
                    RenderListItemToLatex(child, nestedEnv, sb, depth + 1);
                }
                sb.AppendLine($@"\end{{{nestedEnv}}}");
            }
        }
    }

    private string RenderBlockquoteToLatex(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var variant = content.TryGetProperty("variant", out var v) ? v.GetString() ?? "simple" : "simple";
        var attribution = content.TryGetProperty("attribution", out var a) ? a.GetString() ?? "" : "";

        // Variant routing (user direction 2026-05-14):
        //   epigraph → \epigraph{text}{source} from the `epigraph` package
        //              (loaded in LaTeXPreamble.Packages — kept always so
        //               existing imports compile without preamble edits).
        //   verse    → \begin{verse}…\end{verse} with `\\` between lines
        //              so LaTeX preserves the line breaks the user typed.
        //   simple   → \begin{quote}…\end{quote} (existing default).
        switch (variant)
        {
            case "epigraph":
                return $@"\epigraph{{{ProcessLatexText(text).TrimEnd()}}}{{{ProcessLatexText(attribution).TrimEnd()}}}";
            case "verse":
            {
                // Preserve user line breaks by joining with `\\` so LaTeX's
                // verse environment shows them as separate lines. Empty
                // input still emits a valid (if empty) env.
                var lines = text.Split('\n');
                var body = string.Join(" \\\\\n", lines.Select(l => ProcessLatexText(l).TrimEnd()));
                return $@"\begin{{verse}}
{body}{AttributionLine(ProcessLatexText(attribution).TrimEnd())}
\end{{verse}}";
            }
            default:
                return $@"\begin{{quote}}
{ProcessLatexText(text)}{AttributionLine(ProcessLatexText(attribution).TrimEnd())}
\end{{quote}}";
        }
    }

    /// <summary>
    /// A quote's source, right-aligned under it (MCP-21: only the epigraph printed it). Shared
    /// with the exporter.
    /// </summary>
    public static string AttributionLine(string formatted) =>
        string.IsNullOrWhiteSpace(formatted) ? "" : "\n\\par\\nopagebreak\\raggedleft--- " + formatted;

    /// <summary>
    /// The Appendix block starts the appendices, and prints its own title and text as the first of
    /// them: the title and text were dropped, leaving a bare \appendix (run 2, MCP-41, LTX-83).
    /// </summary>
    private string RenderAppendixStartToLatex(JsonElement content, string? documentClass)
    {
        string? Str(string n) => content.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
        var title = Str("title");
        var text = Str("text");
        if (title is null && text is null) return @"\appendix";
        var command = Lilia.Core.Models.HeadingCommands.For(1, documentClass);
        return @"\appendix" + "\n" + $@"\{command}{{{InlineArgument(title ?? "Appendix")}}}" + (text is null ? "" : "\n" + ProcessLatexText(text));
    }

    /// <summary>
    /// A verse, an aside or an annotation — block types that came with ePub — in LaTeX: a verse with
    /// its lines, an aside as a small quotation, an annotation as a small italic note. They printed
    /// nothing, with a clean check (run 2, MCP-42 / MCP-83).
    /// </summary>
    private string RenderEpubTextToLatex(string type, JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(text)) return "";
        return type switch
        {
            "verse" => "\\begin{verse}\n" + string.Join(" \\\\\n", text.Split('\n').Select(l => ProcessLatexText(l).TrimEnd())) + "\n\\end{verse}",
            "aside" => "\\begin{quote}\\small\n" + ProcessLatexText(text).TrimEnd() + "\n\\end{quote}",
            _ => "\\par\\noindent{\\footnotesize\\itshape " + ProcessLatexText(text).Trim() + "}\\par",
        };
    }

    private string RenderTheoremToLatex(JsonElement content, string? customPreamble = null)
    {
        // Normalize to a preamble-declared env ("Theorem" → "theorem"); raw
        // capitalized types yield \begin{Theorem} → "Environment Theorem undefined".
        var theoremType = LaTeXPreamble.NormalizeTheoremEnv(
            content.TryGetProperty("theoremType", out var tt) ? tt.GetString() : null);
        // The source's own environment (prop, rem, df) while the document's preamble still declares it: its counter, shared
        // counters and style are the source's (launch-bot #230, 19 Nov 2026). Unnumbered, or no longer declared: Lilia's.
        if (content.TryGetProperty("environment", out var envProp) && envProp.GetString() is { Length: > 0 } own
            && LaTeXPreamble.DeclaresTheorem(customPreamble, own)
            && (content.TryGetProperty("numbered", out var ownNumbered) ? ownNumbered.ValueKind != JsonValueKind.False : true))
            theoremType = own;
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = content.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
        var numbered = !content.TryGetProperty("numbered", out var numProp) || numProp.ValueKind != JsonValueKind.False;
        var label = content.TryGetProperty("label", out var labelProp) ? labelProp.GetString() ?? "" : "";

        // `proof` is amsthm's built-in environment — always unnumbered, with NO
        // starred form (`proof*` is undefined → compile error). Everything else
        // uses the starred variant when unnumbered.
        var envName = theoremType == "proof"
            ? "proof"
            : (numbered ? theoremType : $"{theoremType}*");
        var titleOption = !string.IsNullOrEmpty(title) ? $"[{OptionalArgument(InlineArgument(title))}]" : "";

        var sb = new StringBuilder();
        sb.AppendLine($@"\begin{{{envName}}}{titleOption}");
        if (!string.IsNullOrEmpty(label))
        {
            sb.AppendLine($@"\label{{{label}}}");
        }
        sb.AppendLine(GuardLeadingBracket(ProcessLatexText(text, singleNewlines: true)));
        sb.Append($@"\end{{{envName}}}");
        return sb.ToString();
    }

    /// <summary>
    /// The inline bibliography.
    ///
    /// <para><paramref name="usesNatbib"/> decides the <c>\bibitem</c> form, and
    /// it is not cosmetic. natbib in author-year mode rejects a bare
    /// <c>\bibitem{key}</c> outright:</para>
    ///
    /// <code>! Package natbib Error: Bibliography not compatible with author-year citations.</code>
    ///
    /// <para>So a document using <c>\citep</c> needs the optional
    /// <c>[Author(Year)]</c> label on every entry — one unlabelled entry is a
    /// fatal error for the whole document. Where the entry has no author or no
    /// year we substitute the cite key and <c>n.d.</c> rather than emit the bare
    /// form, because a slightly wrong label prints and a missing one does not
    /// compile. The exporter reaches the same place by a different road: it
    /// writes references.bib and lets BibTeX build the labels from
    /// <c>\bibliographystyle{plainnat}</c>.</para>
    /// </summary>
    /// <summary>
    /// A front- or back-matter block (preface, foreword, acknowledgements, dedication, afterword…):
    /// an unnumbered heading that still appears in the contents, then its text. A dedication is
    /// centred, without a heading.
    /// </summary>
    private string RenderMatterToLatex(JsonElement content, string? documentClass)
    {
        string? Str(string key) => content.ValueKind == JsonValueKind.Object && content.TryGetProperty(key, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var subType = (Str("subType") ?? Str("kind") ?? "").Trim();
        var text = Str("text") ?? Str("content") ?? "";
        if (string.Equals(subType, "dedication", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(text) ? "" : $"\\begin{{center}}\\itshape\n{ProcessLatexText(text)}\n\\end{{center}}";
        var title = Str("title") ?? (subType.ToLowerInvariant() switch
        {
            "" => "",
            "acknowledgments" or "acknowledgements" => "Acknowledgements",
            _ => char.ToUpperInvariant(subType[0]) + subType[1..],
        });
        var chapterClass = (documentClass ?? "").ToLowerInvariant() is "book" or "report" or "memoir" or "scrbook" or "scrreprt";
        var sb = new StringBuilder();
        if (title.Length > 0)
        {
            var escaped = EscapeLatex(title);
            sb.AppendLine(chapterClass ? $"\\chapter*{{{escaped}}}" : $"\\section*{{{escaped}}}");
            sb.AppendLine($"\\addcontentsline{{toc}}{{{(chapterClass ? "chapter" : "section")}}}{{{escaped}}}");
        }
        if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine(ProcessLatexText(text));
        return sb.ToString().TrimEnd();
    }

    private static readonly Regex FloatBegin = new(
        @"\\begin\{(?<env>table|figure)\*?\}(?:\[[^\]]*\])?", RegexOptions.Compiled);
    private static readonly Regex FloatEnd = new(@"\\end\{(?<env>table|figure)\*\}", RegexOptions.Compiled);

    /// <summary>A block's floats made non-floating ([H]; a starred float becomes the plain one).</summary>
    internal static string InMulticols(string blockLatex) =>
        string.IsNullOrEmpty(blockLatex) || blockLatex.IndexOf(@"\begin{", StringComparison.Ordinal) < 0
            ? blockLatex
            : FloatEnd.Replace(FloatBegin.Replace(blockLatex, m => $@"\begin{{{m.Groups["env"].Value}}}[H]"), m => $@"\end{{{m.Groups["env"].Value}}}");

    /// <summary>
    /// One entry of Lilia's inline bibliography, as text. Field values are LaTeX, as BibTeX copies them (MCP-90). Since
    /// 22 Nov 2026 (launch-bot #221 retest: get_latex's bibliography had no volume, pages or DOI while the compile from
    /// references.bib printed them) it names the volume and number, the pages, the publisher and the DOI too.
    /// </summary>
    internal static string BibItemText(JsonElement data)
    {
        string Field(string name) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : ""
            : "";
        var author = Field("author");
        var title = Field("title");
        var year = Field("year");
        var journal = Field("journal");
        var volume = Field("volume");
        var number = Field("number");
        var pages = Field("pages");
        var publisher = Field("publisher");
        var doi = Field("doi");

        var citation = new List<string>();
        if (author.Length > 0) citation.Add(BibTeXField.ToLatex(author));
        if (title.Length > 0) citation.Add($"\\textit{{{BibTeXField.ToLatex(title)}}}");
        if (journal.Length > 0)
            citation.Add(BibTeXField.ToLatex(journal) + (volume.Length > 0 ? " " + BibTeXField.ToLatex(volume) + (number.Length > 0 ? $"({BibTeXField.ToLatex(number)})" : "") : ""));
        // An arXiv preprint names its number where a journal would be (launch-bot #127, 17 Nov 2026).
        else if (ArxivOf(data) is { } arxiv) citation.Add(arxiv);
        // A conference paper or a chapter names its book (#131).
        else if (Field("booktitle") is { Length: > 0 } booktitle) citation.Add("In " + BibTeXField.ToLatex(booktitle));
        if (pages.Length > 0) citation.Add((pages.Contains('-') ? "pp.~" : "p.~") + BibTeXField.ToLatex(System.Text.RegularExpressions.Regex.Replace(pages, "-+", "--")));
        if (publisher.Length > 0 && journal.Length == 0) citation.Add(BibTeXField.ToLatex(publisher));
        if (year.Length > 0) citation.Add($"({year})");
        var text = string.Join(", ", citation) + ".";
        // The DOI as plain text: no package is needed for it, and an underscore in it can't break the compile.
        if (doi.Length > 0) text += " doi:" + LatexText.Escape(doi) + ".";
        return text;
    }

    private string RenderBibliographyToLatex(
        IEnumerable<BibliographyEntry> entries,
        bool usesNatbib = false,
        IReadOnlyList<BibliographyText.Entry>? textEntries = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(@"\begin{thebibliography}{99}");

        // References written as text in a bibliography block (MCP-04): the text as written. The
        // natbib label follows NatbibLabel's fallback (key, n.d.): unlabelled is fatal there.
        foreach (var t in textEntries ?? Array.Empty<BibliographyText.Entry>())
        {
            var key = LabelKey.Safe(t.Key);
            sb.AppendLine(usesNatbib ? $@"\bibitem[{EscapeLatex(t.Key)}(n.d.)]{{{key}}}" : $@"\bibitem{{{key}}}");
            sb.AppendLine(ProcessLatexText(t.Text));
        }

        foreach (var entry in entries)
        {
            sb.AppendLine(usesNatbib
                ? $@"\bibitem[{NatbibLabel(entry)}]{{{entry.CiteKey}}}"
                : $@"\bibitem{{{entry.CiteKey}}}");

            // Try to build a citation string from the data
            try
            {
                if (entry.Data?.RootElement is { } data) sb.AppendLine(BibItemText(data));
            }
            catch
            {
                sb.AppendLine($"{entry.CiteKey}.");
            }
        }

        sb.AppendLine(@"\end{thebibliography}");
        return sb.ToString();
    }

    /// <summary>"arXiv:1612.01514 [cs.DC]" for an entry from arXiv (eprint with archivePrefix arXiv, or an older
    /// entry's arxivid), or null.</summary>
    internal static string? ArxivOf(JsonElement data)
    {
        string Field(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var prefix = Field("archiveprefix") is { Length: > 0 } ap ? ap : Field("eprinttype");
        var id = prefix.Equals("arxiv", StringComparison.OrdinalIgnoreCase) ? Field("eprint") : "";
        if (id.Length == 0) id = Field("arxivid");
        if (string.IsNullOrWhiteSpace(id)) return null;
        var cls = Field("primaryclass");
        return BibTeXField.ToLatex($"arXiv:{id.Trim()}" + (cls.Length > 0 ? $" [{cls.Trim()}]" : ""));
    }

    /// <summary>
    /// natbib's <c>Author(Year)</c> label. Falls back to the cite key and
    /// <c>n.d.</c> so the label is always well-formed — see
    /// RenderBibliographyToLatex for why an empty one is fatal rather than ugly.
    /// </summary>
    private string NatbibLabel(BibliographyEntry entry)
    {
        var author = "";
        var year = "";
        try
        {
            var data = entry.Data?.RootElement;
            if (data.HasValue)
            {
                if (data.Value.TryGetProperty("author", out var a)) author = a.GetString() ?? "";
                if (data.Value.TryGetProperty("year", out var y)) year = y.GetString() ?? "";
            }
        }
        catch
        {
            // Malformed entry data — the fallbacks below still produce a label.
        }

        if (string.IsNullOrWhiteSpace(year)) year = "n.d.";
        // "Knuth(1984)", "Hardy and Wright(1938)", "Fejér et al.(1900)", as plainnat labels them.
        var shortAuthors = BibTeXField.ShortAuthors(author);
        return string.IsNullOrWhiteSpace(shortAuthors)
            ? $"{EscapeLatex(entry.CiteKey)}({EscapeLatex(year)})"
            : $"{BibTeXField.ToLatex(shortAuthors)}({EscapeLatex(year)})";
    }

    private string EscapeLatex(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        // Escape special LaTeX characters
        return LatexText.Escape(text);
    }

    /// <summary>
    /// Expand bare LaTeX meta tokens for non-TeX surfaces (HTML preview, Typst).
    /// Body <c>\date{…}</c> (preamble cmd misused mid-paragraph) and
    /// <c>\today</c> → calendar date; <c>\and</c> → comma separator.
    /// </summary>
    public static string ExpandBareLatexMetaTokensForDisplay(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var today = DateTime.UtcNow.ToString("MMMM d, yyyy",
            System.Globalization.CultureInfo.InvariantCulture);
        // \date{\today} / \date{X} first — body misuse of the preamble command.
        var result = Regex.Replace(text, @"\\date\{\\today\}", today);
        result = Regex.Replace(result, @"\\date\{([^}]*)\}", m =>
        {
            var inner = (m.Groups[1].Value ?? "").Trim();
            if (string.IsNullOrEmpty(inner) || inner == @"\today") return today;
            return inner;
        });
        result = Regex.Replace(result, @"\\today\b", today);
        result = Regex.Replace(result, @"\s*\\and\s*", ", ");
        return result;
    }

    /// <summary>
    /// Text in a command's argument — a caption, a theorem title: maths and inline marks as in a
    /// paragraph, kept on one line. They were plain-escaped, so $x^2$ printed as text (MCP-14/60).
    /// An optional argument goes through <see cref="OptionalArgument"/>, so a ] can't end it early.
    /// </summary>
    private string InlineArgument(string? text) =>
        ProcessLatexText(Regex.Replace(text ?? "", @"\s*\r?\n\s*", " ")).Trim();

    /// <summary>An optional argument's text, braced when it holds a ] that would end it early (MCP-60).</summary>
    public static string OptionalArgument(string latex) => latex.Contains(']') ? "{" + latex + "}" : latex;

    private static readonly Regex DisplayMathEnvironment = new(
        @"\\begin\{(equation|align|alignat|gather|multline|flalign|eqnarray|displaymath)(\*?)\}.*?\\end\{\1\2\}",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <param name="singleNewlines">
    /// Keep a single line break as one (a space to LaTeX) instead of doubling it into a paragraph break: theorem
    /// bodies and list items (launch-bot #145, 17 Nov 2026). A blank line the text holds stays a paragraph break.
    /// Paragraph blocks keep the doubling.
    /// </param>
    private string ProcessLatexText(string text) => ProcessLatexText(text, singleNewlines: false);

    private string ProcessLatexText(string text, bool singleNewlines)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var result = text;

        var commandRegions = new List<string>();
        // A footnote's argument is text like the paragraph's: processed the same way, so "check_document" in it prints
        // (launch-bot #132, 17 Nov 2026: the footnote went out as typed and its _ stopped the PDF, "Missing $ inserted").
        var footnotes = new List<string>();
        result = FootnoteArgument.Replace(result, m =>
        {
            footnotes.Add($@"\footnote{m.Groups["opt"].Value}{{{ProcessLatexText(m.Groups["body"].Value).Trim()}}}");
            return $"\x00FOOT{footnotes.Count - 1}\x00";
        });

        // Step 0: inline code first, after footnotes (a footnote's own text is processed on its own), before maths and the protected commands: `\cite{key}` (a \verb the
        // importer kept as code) became \texttt{\cite{key}} and printed [?] (launch-bot #222, 19 Nov 2026).
        // Extract inline code `…` BEFORE smart-quote / escape
        // passes. Code content is verbatim from the user — smart quotes,
        // markdown markers, and the % / & / # escape pass should NOT
        // touch it. Convert directly to `\texttt{escaped}` and store as
        // a command placeholder so later steps see only the placeholder.
        // (User reported `\texttt{test''}` — smart-quote-in-code bug,
        // 2026-05-14.)
        // Two backticks are TeX's opening quote, not a code span: ``a'' and ``b'' became \texttt{`a'' and }`b''
        // (launch-bot #141, 17 Nov 2026). A mark next to another backtick is not a code mark.
        result = Regex.Replace(result, @"(?<!`)`(?!`)([^`\n]+?)`(?!`)", m =>
        {
            // Escape LaTeX special chars inside the code content — texttt
            // is not verbatim (unlike \verb), so `_`, `%`, etc. still
            // need to be escaped to render correctly.
            var inner = LatexText.Escape(m.Groups[1].Value);
            commandRegions.Add($"\\texttt{{{inner}}}");
            return $"\x00CMD{commandRegions.Count - 1}\x00";
        });

        // Step 1: Extract and protect math regions and LaTeX commands from escaping.
        // Replace $...$ and $$...$$ with placeholders to avoid mangling them.
        var mathRegions = new List<string>();
        // MCP-16: a price ($5, $10) is not the start of a formula.
        result = CurrencyDollar.Protect(result, sign => {
            mathRegions.Add(sign);
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        });
        // MCP-11: \[…\] and \(…\) are maths too. Unprotected, the inline marks and the escape pass
        // ran inside them: \(e^{i\pi}+1=0\) … \(a^2\) became one "superscript" (Missing $), and
        // \[ a_1 \] printed a\_1.
        result = Regex.Replace(result, @"\\\[(.+?)\\\]", m => {
            mathRegions.Add(m.Value);
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        }, RegexOptions.Singleline);
        result = Regex.Replace(result, @"\\\((.+?)\\\)", m => {
            mathRegions.Add(m.Value);
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        }, RegexOptions.Singleline);
        // A display environment inside a block's text (an equation in a theorem, as Overleaf papers write
        // them; 26 Oct 2026): maths too. Unprotected, ^ and _ became \textsuperscript and \_ and its line
        // breaks paragraphs ("Missing $ inserted").
        result = DisplayMathEnvironment.Replace(result, m => {
            mathRegions.Add(m.Value);
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        });
        // An escaped \$ in a formula is a dollar sign, not a delimiter: $\$$1000 … $x=1$ paired the wrong signs and the
        // PDF stopped, "Missing $ inserted" (launch-bot #144, 17 Nov 2026). Neither $$ may be one, and $…$ reads \$ inside.
        // Across lines too: a theorem's or proof's display written over several lines ("$$\n a=b,\n $$") was escaped to
        // \$\$ … \$\$ text and the PDF stopped, "Missing $ inserted" (launch-bot #180, 19 Nov 2026).
        result = Regex.Replace(result, @"(?<!(?<!\\)(?:\\\\)*\\)\$\$(.+?)(?<!(?<!\\)(?:\\\\)*\\)\$\$", m => {
            mathRegions.Add(m.Value);
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        }, RegexOptions.Singleline);
        // One line break may fall inside it ("then $f$ is $E\cup⏎F$-regular", launch-bot #243): it was escaped to text and
        // the PDF stopped, "Missing $ inserted". Not a blank line, which ends the paragraph.
        result = Regex.Replace(result, @"(?<![\\$])\$(?!\$)((?:\\.|[^\\$\n]|\n(?![ \t]*\n))+?)\$(?!\$)", m => {
            mathRegions.Add(m.Value);
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        });

        // Protect inline LaTeX commands from the escape pass below. Without this, an
        // underscore inside e.g. \ce{H_2O} or \cite{smith_2020} would get escaped to \_
        // and break the chemistry / citation rendering on the LaTeX side.
        //
        // The regex matches \name[opts]?{arg1}{arg2}? for the command names we care
        // about. Listed explicitly (rather than catch-all) so we don't accidentally
        // protect markdown-converted commands the next step is about to produce.
        // Order in the alternation list — citations, refs, hyperref, chem, siunitx, misc.
        // Lilia's own shorthands first: Kind~(label), @ref{label}, @cite{key} (CrossRefSyntax).
        result = CrossRefSyntax.Resolve(result, piece =>
        {
            commandRegions.Add(piece);
            return $"\x00CMD{commandRegions.Count - 1}\x00";
        });
        // MCP-67: a ~ between two characters is a tie (Theorem~\ref{…}); only a lone ~ is printed.
        // Here, before \ref and the rest become placeholders (TieSyntax explains why).
        result = TieSyntax.Protect(result, piece =>
        {
            commandRegions.Add(piece);
            return $"\x00CMD{commandRegions.Count - 1}\x00";
        });
        // \end{document} typed in text would end the PDF there (MCP-52): print it instead.
        result = DocumentFence.Neutralize(result, piece =>
        {
            commandRegions.Add(piece);
            return $"\x00CMD{commandRegions.Count - 1}\x00";
        });
        const string protectedCommands =
            // Citations (natbib + biblatex flavors)
            "cite|citep|citet|citealp|citealt|parencite|textcite|footcite|autocite|nocite|" +
            // Cross-references
            "ref|eqref|cref|Cref|autoref|pageref|nameref|" +
            // Hyperref / links
            "url|href|hyperref|hypertarget|" +
            // Labels (must survive intact so cleveref can find them)
            "label|" +
            // mhchem (chemistry inline formulas)
            "ce|cee|cf|ch|" +
            // chemfig (chemistry structures)
            "chemfig|" +
            // siunitx (scientific units)
            "SI|si|num|unit|qty|" +
            // Footnotes (rare in paragraph text but can appear)
            "footnote";
        result = Regex.Replace(
            result,
            @"\\(?:" + protectedCommands + @")\*?(?:\[[^\]]*\])?\{[^{}]*\}(?:\{[^{}]*\})?",
            m =>
            {
                commandRegions.Add(m.Value);
                return $"\x00CMD{commandRegions.Count - 1}\x00";
            });

        // Body date tokens. `\date{…}` is a preamble-only command; mid-body
        // it is a no-op (and often AI-generated). Rewrite to printable form:
        // \date{\today} → \today, \date{X} → X (escaped later if plain text).
        result = Regex.Replace(result, @"\\date\{\\today\}", m =>
        {
            commandRegions.Add(@"\today");
            return $"\x00CMD{commandRegions.Count - 1}\x00";
        });
        result = Regex.Replace(result, @"\\date\{([^}]*)\}", m =>
        {
            var inner = (m.Groups[1].Value ?? "").Trim();
            if (string.IsNullOrEmpty(inner) || inner == @"\today")
            {
                commandRegions.Add(@"\today");
                return $"\x00CMD{commandRegions.Count - 1}\x00";
            }
            // Leave plain text for the escape pass below (prints the date).
            return inner;
        });
        // Bare (brace-less) date/author tokens — Sample Report stores
        // "Date: \today" as paragraph text. Without this, EscapeLatex turns
        // it into \textbackslash{}today and the PDF shows the literal token.
        result = Regex.Replace(result, @"\\today\b", m =>
        {
            commandRegions.Add(m.Value);
            return $"\x00CMD{commandRegions.Count - 1}\x00";
        });
        result = Regex.Replace(result, @"\\and\b", m =>
        {
            commandRegions.Add(m.Value);
            return $"\x00CMD{commandRegions.Count - 1}\x00";
        });

        // Step 1.5: Convert markers whose delimiters contain LaTeX-escapable
        // chars (%, ^, ~). These MUST run before Step 2 escape, otherwise
        // e.g. `%%sub%%` becomes `\%\%sub\%\%` and the regex no longer matches.
        //
        // Comment `[%…%]` — picks the right LaTeX idiom by shape:
        //   • multi-line content → \begin{comment}…\end{comment}
        //     (cleanest for "comment out this whole block" — needs the
        //     `comment` package, which we load in the preamble).
        //   • single-line content → \iffalse … \fi
        //     (TeX primitive, works mid-paragraph where \begin{comment}
        //     would break).
        // A bare `%` line-comment isn't safe here: our marker is always
        // inline, and `% foo` would eat the rest of the LaTeX source line.
        // `\iffalse … \fi` works for both inline AND multi-line cases.
        // Tried branching to `\begin{comment}` for multi-line but the
        // `comment` package errors when `\begin{comment}` appears mid-
        // paragraph (it expects start-of-line) — observed via the
        // smoke-features.mjs "comment marker multi-line" recipe.
        // Sticking with the TeX primitive for safety.
        result = Regex.Replace(result, @"\[%([\s\S]+?)%\]",
            m => $"\\iffalse {m.Groups[1].Value}\\fi{{}}");
        // Vertical-skip commands (\smallskip / \medskip / \bigskip / \vfill
        // and \vspace{…}) — wrap with `\par` so the skip actually
        // produces visible vertical space. Without this, a mid-paragraph
        // skip is queued for the next paragraph break and may be
        // absorbed silently by adjacent text on the same line (user
        // report 2026-05-14: "vspace shows wrong"). The `{}` after the
        // skip name terminates the command lookup if the serialiser
        // didn't already add one.
        result = Regex.Replace(result, @"\\(smallskip|medskip|bigskip|vfill)\b(?:\{\})?",
            m => $"\\par\\{m.Groups[1].Value}\\par ");
        result = Regex.Replace(result, @"\\vspace\*?\{([^}]+)\}",
            m => $"\\par\\vspace{{{m.Groups[1].Value}}}\\par ");
        // Smallcaps `^^…^^` — must precede `^…^` superscript below.
        result = Regex.Replace(result, @"\^\^(.+?)\^\^", @"\textsc{$1}");
        // Superscript `^…^` — single carets.
        result = Regex.Replace(result, @"(?<![\^\\])\^([^^\s\\]+)\^(?!\^)", @"\textsuperscript{$1}");   // not an accent \^ (#169)
        // Subscript `%%…%%`.
        result = Regex.Replace(result, @"%%(.+?)%%", @"\textsubscript{$1}");
        // Strikethrough `~~…~~` — soul package's \st (was Step 3 but broken
        // by the ~ escape below, moved here so the marker survives).
        result = Regex.Replace(result, @"~~(.+?)~~", @"\st{$1}");
        // Smart quotes — curly Unicode first (from the TipTap input rule),
        // then any leftover straight pairs (e.g. pasted from elsewhere).
        result = result.Replace("“", "``").Replace("”", "''");
        result = result.Replace("‘", "`").Replace("’", "'");
        // A straight " after an opening `` closes that quote: ``goes down") and ``goes up") had their two " paired with
        // each other, so the first became a second opening quote, "goes down" printed with two opening marks
        // (18 Nov 2026, launch-bot #163). Only when no '' or `` comes between them.
        result = Regex.Replace(result, "(?<!`)``((?:\\\\\"|(?!''|``)[^\"\\n])*?)(?<!\\\\)\"", "``$1''");
        // A `\"` is an umlaut (M\"obius), not a quote: neither mark of a pair may follow a backslash.
        result = Regex.Replace(result, "(?<!\\\\)\"((?:\\\\\"|[^\"\\n])+?)(?<!\\\\)\"", "``$1''");
        // 'single' quotes too: the opening mark was a closing one (MCP-32). Only a pair that starts
        // after a space or bracket and ends before one, so apostrophes (don't, the dogs') are left.
        result = Regex.Replace(result, @"(?<=^|[\s(\[])'([^'\n]+?)'(?=$|[\s.,;:!?)\]])", "`$1'");

        // Step 2: Escape special LaTeX chars in the remaining text.
        // After Step 1 all math regions are replaced with placeholders so
        // the replacements below cannot accidentally touch math content.
        result = Regex.Replace(result, @"(?<!\\)([&%#])", @"\$1");
        // Escape underscores NOT part of __underline__ markers, nor already escaped: "WHAM\_v2" in a caption became
        // "WHAM\\_v2", a line break and a bare _, and the compile stopped ("Missing $ inserted": launch-bot #178, 18 Nov 2026).
        result = Regex.Replace(result, @"(?<![_\\])_(?!_)", @"\_");
        // ^ is only valid in math mode — escape to \textasciicircum{} in text
        // Not the accent commands \^{z} and \~{e} (an imported accent pdflatex can't print as a character): they became
        // \\textasciicircum{}{z} (18 Nov 2026, launch-bot #169).
        result = Regex.Replace(result, @"(?<!\\)\^", @"\textasciicircum{}");
        // ~ produces a non-breaking space in LaTeX — escape to \textasciitilde{}
        result = Regex.Replace(result, @"(?<!\\)~", @"\textasciitilde{}");
        // Escape any remaining literal $ that were not part of a $...$ math pair
        // (e.g. currency "$100"). These arrive here as plain $ because the math
        // protection in Step 1 only replaced matched pairs.
        // A dollar the author already escaped (\$5) is left as it is: escaping it again made \\$, a line break followed
        // by a $ that opened maths ("Missing $ inserted"; the document sweep, chunk 2, after API #565, 16 Nov 2026).
        result = Regex.Replace(result, @"(?<!\\)\$", @"\$");

        // Step 3: Convert inline formatting markers whose delimiters are
        // safe across the escape pass (`*`, `_`, `` ` ``, `=` are NOT in
        // the escape set above so the markers survive intact).
        // Bold: **text** → \textbf{text}
        result = Regex.Replace(result, @"\*\*(.+?)\*\*", @"\textbf{$1}");
        // Italic: *text* → \textit{text}
        // (Was \emph; user direction 2026-05-13 — keep \emph banned per
        //  feedback_emph.md, use \textit/\textbf/\underline as the three
        //  distinct emphasis forms.)
        result = Regex.Replace(result, @"\*(.+?)\*", @"\textit{$1}");
        // Underline: __text__ → \underline{text}
        result = Regex.Replace(result, @"__(.+?)__", @"\underline{$1}");
        // Inline code already converted in Step 1.4 (before smart quotes
        // + escape pass) so the content stays verbatim — see comment there.
        // Yellow highlight: ==text== → \hl{text} (soul package)
        result = Regex.Replace(result, @"==(.+?)==", @"\hl{$1}");

        // Step 4: Convert newlines to paragraph breaks. Not in a theorem or a list item: there a single line break
        // split the item in two, and a TikZ picture's options on two lines stopped the PDF ("Paragraph ended before
        // \tikz@picture was complete"; launch-bot #145, 17 Nov 2026). Their blank lines stay paragraph breaks.
        result = singleNewlines
            ? Regex.Replace(result, @"\r\n", "\n")
            : Regex.Replace(result, @"\r?\n", "\n\n");

        // Step 5: Restore protected regions. Newest first: a region can hold an earlier one —
        // a tie protected before \parencite[p.~12]{…} was, sits inside it.
        for (int i = commandRegions.Count - 1; i >= 0; i--)
            result = result.Replace($"\x00CMD{i}\x00", commandRegions[i]);
        // Newest first here too: a price protected before the maths can sit inside a formula's region.
        for (int i = mathRegions.Count - 1; i >= 0; i--)
            result = result.Replace($"\x00MATH{i}\x00", mathRegions[i]);
        for (int i = footnotes.Count - 1; i >= 0; i--)
            result = result.Replace($"\x00FOOT{i}\x00", footnotes[i]);

        return result;
    }

    /// <summary>\footnote[opt]{text}, its text holding at most one level of braces.</summary>
    private static readonly Regex FootnoteArgument = new(@"\\footnote(?<opt>\[[^\]]*\])?\{(?<body>(?:[^{}]|\{[^{}]*\})*)\}", RegexOptions.Compiled);
}
