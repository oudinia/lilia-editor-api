using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Lilia.Core.Blocks;
using Lilia.Engines;

namespace Lilia.Api.Services;

public interface ITypstRenderService
{
    string RenderBlockToTypst(Block block);
    Task<string> RenderToTypstAsync(Guid documentId);
    Task<byte[]> CompileTypstToPdfAsync(string typstSource, int timeoutSeconds = 10);
    bool IsAvailable { get; }
}

public class TypstRenderService : ITypstRenderService
{
    private readonly LiliaDbContext _context;
    private readonly ILogger<TypstRenderService> _logger;
    private readonly Lazy<bool> _typstAvailable;

    public bool IsAvailable => _typstAvailable.Value;

    public TypstRenderService(LiliaDbContext context, ILogger<TypstRenderService> logger)
    {
        _context = context;
        _logger = logger;
        _typstAvailable = new Lazy<bool>(() => CheckTypstAvailable());
    }

    private static bool CheckTypstAvailable()
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "typst",
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };
            process.Start();
            process.WaitForExit(5000);
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> RenderToTypstAsync(Guid documentId)
    {
        var doc = await _context.Documents.FindAsync(documentId)
            ?? throw new InvalidOperationException($"Document {documentId} not found");

        var blocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .OrderBy(b => b.SortOrder)
            .ToListAsync();

        var sb = new StringBuilder();

        // Prefer Title block (title/author/date) over documents.title so this
        // path matches TypstExportService / LaTeX ResolveTitleMeta.
        var titleText = doc.Title ?? "Untitled";
        string? authorText = null;
        string? dateText = null;
        var titleBlock = blocks.FirstOrDefault(b =>
            string.Equals(b.Type, "title", StringComparison.OrdinalIgnoreCase));
        if (titleBlock?.Content != null)
        {
            try
            {
                var root = titleBlock.Content.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("title", out var t) &&
                        !string.IsNullOrWhiteSpace(t.GetString()))
                        titleText = t.GetString()!;
                    if (root.TryGetProperty("author", out var a) &&
                        !string.IsNullOrWhiteSpace(a.GetString()))
                        authorText = a.GetString();
                    if (root.TryGetProperty("date", out var d) &&
                        !string.IsNullOrWhiteSpace(d.GetString()))
                        dateText = d.GetString();
                }
            }
            catch { /* fall through */ }
        }

        AppendMetadata(sb, titleText, authorText);

        // Page setup
        sb.AppendLine("#set page(paper: \"a4\", margin: 2.5cm)");
        sb.AppendLine($"#set text(size: {TypstExportService.TypstFontSize(doc.FontSize)}pt)");   // the document's size, not 11pt for all
        sb.AppendLine("#set par(justify: true)");
        sb.AppendLine();

        AppendTitleBlock(sb, titleText, authorText, dateText);

        sb.Append(RenderBlockSequenceToTypst(blocks));
        return sb.ToString();
    }

    /// <summary>The <c>#set document(...)</c> metadata: title and a plain array of author names.</summary>
    internal static void AppendMetadata(StringBuilder sb, string titleText, string? authorText)
    {
        // Document metadata
        sb.AppendLine("#set document(");
        sb.AppendLine($"  title: \"{EscapeTypst(titleText)}\",");
        var gridAuthors = TypstTitleAuthors.ParseForGrid(authorText);
        if (gridAuthors.Count > 0)
            sb.AppendLine($"  author: ({TypstTitleAuthors.NameArray(gridAuthors, n => $"\"{EscapeTypst(n)}\"")}),");
        else if (!string.IsNullOrWhiteSpace(authorText))
            sb.AppendLine($"  author: (\"{EscapeTypst(TypstExportService.PlainTitleMetaForTypst(authorText))}\"),");
        sb.AppendLine(")");
        sb.AppendLine();
    }

    /// <summary>The visible centred title, author and date, then the author notes.</summary>
    internal static void AppendTitleBlock(StringBuilder sb, string titleText, string? authorText, string? dateText)
    {
        // Visible title + author + date (maketitle analogue)
        var gridAuthors = TypstTitleAuthors.ParseForGrid(authorText);
        sb.AppendLine("#align(center)[");
        // Inline maths in the title in Typst's maths syntax, a dollar in its words escaped (4 Dec 2026, after API #751).
        sb.AppendLine($"  #text(size: 1.6em, weight: \"bold\")[{TypstExportService.TitleMarkup(titleText, t => EscapeTypst(t).Replace("$", "\\$"), LatexToTypst.Convert)}]");
        if (gridAuthors.Count > 0)
        {
            sb.AppendLine("  #v(0.6em)");
            TypstTitleAuthors.AppendGrid(sb, gridAuthors);
        }
        else if (!string.IsNullOrWhiteSpace(authorText))
        {
            sb.AppendLine("  #v(0.6em)");
            sb.AppendLine($"  {EscapeTypst(TypstExportService.PlainTitleMetaForTypst(authorText))}");
        }
        if (!string.IsNullOrWhiteSpace(dateText) || !string.IsNullOrWhiteSpace(authorText))
        {
            var dateDisplay = !string.IsNullOrWhiteSpace(dateText)
                ? TypstExportService.PlainTitleMetaForTypst(dateText!)
                : DateTime.UtcNow.ToString("MMMM d, yyyy",
                    System.Globalization.CultureInfo.InvariantCulture);
            sb.AppendLine("  #v(0.4em)");
            sb.AppendLine($"  {EscapeTypst(dateDisplay)}");
        }
        sb.AppendLine("]");
        if (gridAuthors.Count > 0) TypstTitleAuthors.AppendNotes(sb, gridAuthors);
        sb.AppendLine("#v(1.2em)");
        sb.AppendLine();
    }

    public string RenderBlockToTypst(Block block)
    {
        try
        {
            var content = block.Content.RootElement;

            return block.Type.ToLowerInvariant() switch
            {
                "heading" or "header" => RenderHeadingToTypst(content),
                "paragraph" => RenderParagraphToTypst(content),
                "equation" => RenderEquationToTypst(content),
                "figure" or "image" => RenderFigureToTypst(content),
                "table" => RenderTableToTypst(content),
                "code" => RenderCodeToTypst(content),
                "list" => RenderListToTypst(content),
                "blockquote" or "quote" => RenderBlockquoteToTypst(content),
                "theorem" => RenderTheoremToTypst(content),
                "abstract" => RenderAbstractToTypst(content),
                // The block's own title when the author set one (TocTitle, 16 Nov 2026).
                "tableofcontents" => TocTitle.Custom(content) is { } tocTitle ? $"#outline(title: [{ProcessTypstText(tocTitle)}])" : "#outline()",
                "columnlayout" => RenderColumnLayoutToTypst(content),
                "columnbreak" => "#colbreak()",
                "pagebreak" or "divider" => "#pagebreak()",
                "bibliography" => "// Bibliography handled separately",
                "embed" => RenderEmbedToTypst(content),
                "algorithm" => RenderAlgorithmToTypst(content),
                "callout" => RenderCalloutToTypst(content),
                "footnote" => RenderFootnoteToTypst(content),
                "slide" => RenderSlideToTypst(content),
                "title" => "", // preamble metadata — handled in RenderToTypstAsync
                _ => UnknownBlockType(block),
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to render block {BlockId} to Typst", block.Id);
            return $"// Error rendering block: {block.Id}";
        }
    }

    /// <summary>
    /// The document body: every block in order, with column layouts resolved.
    ///
    /// <para><b>Pure on purpose.</b> It takes blocks and returns a string, so the
    /// column-pairing logic below can be tested without a database — the
    /// in-memory EF provider cannot map this model's <c>JsonDocument</c>
    /// properties, so anything reaching a DbSet is untestable in a unit test.</para>
    ///
    /// <para><b>Why the buffering.</b> <c>columnLayout</c> is a PAIR of markers,
    /// not a container: "start" opens and "end" closes, exactly like
    /// <c>\begin{multicols}</c>/<c>\end{multicols}</c>. Typst has no such pair —
    /// <c>#columns(n)[…]</c> takes a body — so the blocks between the markers are
    /// buffered and wrapped. That preserves multicols semantics: text flows in n
    /// columns, inline, with no page break. <c>#set page(columns: n)</c> would
    /// have produced columns too, but started a new page to do it.</para>
    /// </summary>
    internal string RenderBlockSequenceToTypst(IEnumerable<Block> blocks)
    {
        var body = new StringBuilder();
        StringBuilder? columnBuffer = null;
        var columnCount = 2;

        void Emit(string typst)
        {
            if (string.IsNullOrWhiteSpace(typst)) return;
            var target = columnBuffer ?? body;
            target.AppendLine(typst);
            target.AppendLine();
        }

        void CloseColumns()
        {
            if (columnBuffer is null) return;
            body.AppendLine($"#columns({columnCount})[");
            body.Append(columnBuffer);
            body.AppendLine("]");
            body.AppendLine();
            columnBuffer = null;
        }

        foreach (var block in blocks)
        {
            // Title is preamble-only; RenderToTypstAsync has already used it.
            if (string.Equals(block.Type, "title", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(block.Type, "columnLayout", StringComparison.OrdinalIgnoreCase))
            {
                var content = block.Content.RootElement;
                CloseColumns();                       // an end closes; a second start also closes
                if (!IsColumnLayoutEnd(content))
                {
                    columnCount = ColumnCountOf(content);
                    // One column is not a column layout; multicol refuses it too.
                    columnBuffer = columnCount >= 2 ? new StringBuilder() : null;
                }
                continue;
            }

            Emit(RenderBlockToTypst(block));
        }

        // An unclosed start is flushed rather than dropped: a missing "end"
        // marker is a malformed document, not a reason to lose the rest of it.
        CloseColumns();
        return body.ToString();
    }

    /// <summary>
    /// Column count a <c>columnLayout</c> block asks for, clamped exactly as the
    /// LaTeX and HTML emitters clamp it so the three cannot disagree.
    /// </summary>
    internal static int ColumnCountOf(JsonElement content) =>
        Math.Clamp(
            content.TryGetProperty("columns", out var c) && c.ValueKind == JsonValueKind.Number
                ? c.GetInt32()
                : 2,
            1, 3);

    internal static bool IsColumnLayoutEnd(JsonElement content) =>
        content.TryGetProperty("mode", out var m) &&
        string.Equals(m.GetString(), "end", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A <c>columnLayout</c> block rendered ON ITS OWN — a per-block preview, or
    /// any caller that is not assembling a whole document.
    ///
    /// <para>In a full document <see cref="RenderToTypstAsync"/> does something
    /// better: it buffers the blocks between the start and end markers and wraps
    /// them in <c>#columns(n)[…]</c>, which is what <c>multicols</c> actually
    /// means — text flowing in n columns, inline, no page break.</para>
    ///
    /// <para>That wrapping needs both markers and the blocks between them, which
    /// a single-block call does not have. So this falls back to
    /// <c>#set page(columns: n)</c>: the columns are real from here on, at the
    /// cost of starting a new page, which is the honest approximation. Before
    /// 2026-09-06 this arm did not exist at all and the block silently produced
    /// nothing.</para>
    /// </summary>
    private static string RenderColumnLayoutToTypst(JsonElement content) =>
        IsColumnLayoutEnd(content)
            ? "#set page(columns: 1)"
            : $"#set page(columns: {ColumnCountOf(content)})";

    /// <summary>
    /// A block type this renderer has no arm for. The Typst comment it returns
    /// is invisible in the PDF, so without the log line this drops the block's
    /// content with nothing recorded anywhere — and Typst is the DEFAULT PDF
    /// engine (pdfEngine = "auto"), so it is the path most documents take.
    ///
    /// Known live instance: <c>columnLayout</c>. LaTeX, HTML, Markdown and LML
    /// all emit it; this renderer does not, so a multi-column block exported on
    /// default settings simply does not have columns. See
    /// <c>EmitterCoverageMatrixTests.KnownGaps</c>, which is what surfaced it.
    /// </summary>
    private string UnknownBlockType(Block block)
    {
        _logger.LogWarning(
            "No Typst arm for block type {BlockType} (block {BlockId}) — its content "
            + "is omitted from the Typst output. LaTeX/HTML/Markdown/LML may still "
            + "render it, so this is a Typst coverage gap rather than a bad block.",
            block.Type, block.Id);
        return $"// Unknown block type: {block.Type}";
    }

    public async Task<byte[]> CompileTypstToPdfAsync(string typstSource, int timeoutSeconds = 10)
    {
        if (!IsAvailable)
            throw new InvalidOperationException("Typst binary is not available on this system");

        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-typst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var inputPath = Path.Combine(tmpDir, "input.typ");
            var outputPath = Path.Combine(tmpDir, "output.pdf");
            await File.WriteAllTextAsync(inputPath, typstSource);

            var (exitCode, _, stderr) = await RunProcessAsync(
                "typst",
                $"compile {inputPath} {outputPath}",
                tmpDir,
                timeoutSeconds);

            if (exitCode != 0)
                throw new InvalidOperationException($"Typst compilation failed: {(stderr.Length > 500 ? stderr[..500] : stderr)}");

            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Typst PDF was not generated");

            return await File.ReadAllBytesAsync(outputPath);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // --- Block rendering methods ---

    private static string RenderHeadingToTypst(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var level = content.TryGetProperty("level", out var l) ? l.GetInt32() : 1;

        var prefix = new string('=', Math.Clamp(level, 1, 6));
        return $"{prefix} {ProcessTypstText(text)}";
    }

    private static string RenderParagraphToTypst(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var body = ProcessTypstText(text);
        return Lilia.Engines.RenderService.ParagraphAlign(content) switch
        {
            "center" => $"#align(center)[{body}]",
            "right" => $"#align(right)[{body}]",
            "justify" => $"#par(justify: true)[{body}]",
            _ => body,
        };
    }

    private static string RenderEquationToTypst(JsonElement content)
    {
        var latex = EquationContent.ReadMathSource(content);
        var displayMode = content.TryGetProperty("displayMode", out var d) && d.GetBoolean();

        // Strip MathLive placeholder artifacts
        latex = latex.Replace("\\placeholder{}", "").Replace("\\placeholder", "");

        if (string.IsNullOrWhiteSpace(latex))
            return "// Empty equation";

        if (displayMode)
            return $"$ {latex} $";
        return $"${latex}$";
    }

    private static string RenderFigureToTypst(JsonElement content)
    {
        var src = content.TryGetProperty("src", out var s) ? s.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var c) ? c.GetString() ?? "" : "";

        var sb = new StringBuilder();
        sb.AppendLine("#figure(");
        sb.AppendLine($"  image(\"{EscapeTypst(src)}\"),");
        if (!string.IsNullOrEmpty(caption))
            sb.AppendLine($"  caption: [{ProcessTypstText(caption)}],");
        sb.Append(')');
        return sb.ToString();
    }

    private static string RenderTableToTypst(JsonElement content)
    {
        var sb = new StringBuilder();

        var hasHeaders = content.TryGetProperty("headers", out var headers)
            && headers.ValueKind == JsonValueKind.Array
            && headers.GetArrayLength() > 0;

        if (content.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            var rowList = rows.EnumerateArray().ToList();
            var colCount = hasHeaders
                ? headers.GetArrayLength()
                : rowList.Count > 0 && rowList[0].ValueKind == JsonValueKind.Array
                    ? rowList[0].GetArrayLength()
                    : 1;

            sb.AppendLine($"#table(");
            sb.AppendLine($"  columns: {colCount},");
            // The table's own row colours (rowColors): the first body row is "odd".
            if (TypstRowFill(content, hasHeaders) is { } fill) sb.AppendLine($"  fill: {fill},");

            // Header row
            if (hasHeaders)
            {
                foreach (var h in headers.EnumerateArray())
                {
                    var cellText = GetCellText(h);
                    sb.AppendLine($"  [*{EscapeTypst(cellText)}*],");
                }
            }

            // Data rows
            foreach (var row in rowList)
            {
                if (row.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cell in row.EnumerateArray())
                    {
                        var cellText = GetCellText(cell);
                        sb.AppendLine($"  [{EscapeTypst(cellText)}],");
                    }
                }
            }

            sb.Append(')');
        }
        else
        {
            sb.Append("#table(columns: 1, [Empty table])");
        }

        return sb.ToString();
    }

    /// <summary>A Typst fill function for a table's rowColors ({ odd, even }, hex); null without any.</summary>
    internal static string? TypstRowFill(JsonElement content, bool hasHeaders)
    {
        if (!content.TryGetProperty("rowColors", out var rc) || rc.ValueKind != JsonValueKind.Object) return null;
        static string Colour(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            && System.Text.RegularExpressions.Regex.Match(v.GetString()!.Trim(), "^#?([0-9a-fA-F]{6})$") is { Success: true } m
                ? $"rgb(\"#{m.Groups[1].Value}\")" : "none";
        var odd = Colour(rc, "odd");
        var even = Colour(rc, "even");
        if (odd == "none" && even == "none") return null;
        var first = hasHeaders ? 1 : 0;
        return $"(x, y) => if y < {first} {{ none }} else if calc.even(y - {first}) {{ {odd} }} else {{ {even} }}";
    }

    private static string RenderCodeToTypst(JsonElement content)
    {
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var language = content.TryGetProperty("language", out var l) ? l.GetString() ?? "" : "";

        var langAttr = !string.IsNullOrEmpty(language) ? language : "";
        return $"```{langAttr}\n{code}\n```";
    }

    private static string RenderListToTypst(JsonElement content)
    {
        var isOrdered = false;
        if (content.TryGetProperty("listType", out var lt))
            isOrdered = lt.GetString() == "ordered";
        else if (content.TryGetProperty("ordered", out var ord))
            isOrdered = ord.ValueKind == JsonValueKind.True;

        var marker = isOrdered ? "+" : "-";
        var sb = new StringBuilder();

        if (content.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                RenderListItemToTypst(item, marker, sb, 0);
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static void RenderListItemToTypst(JsonElement item, string marker, StringBuilder sb, int depth)
    {
        string itemText;

        if (item.ValueKind == JsonValueKind.String)
        {
            itemText = item.GetString() ?? "";
        }
        else if (item.ValueKind == JsonValueKind.Object)
        {
            if (item.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                itemText = textProp.GetString() ?? "";
            else
                itemText = "";
        }
        else
        {
            itemText = "";
        }

        var indent = new string(' ', depth * 2);
        sb.AppendLine($"{indent}{marker} {ProcessTypstText(itemText)}");

        // Nested children, with their own kind when the item says (API #483).
        if (ListItemKind.TryChildren(item, out var children))
        {
            var childMarker = ListItemKind.ChildrenOrdered(item, marker == "+") ? "+" : "-";
            foreach (var child in children.EnumerateArray())
            {
                RenderListItemToTypst(child, childMarker, sb, depth + 1);
            }
        }
    }

    private static string RenderBlockquoteToTypst(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        return $"#quote(block: true)[{ProcessTypstText(text)}]";
    }

    private static string RenderTheoremToTypst(JsonElement content)
    {
        var theoremType = content.TryGetProperty("theoremType", out var tt) ? tt.GetString() ?? "theorem" : "theorem";
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = content.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";

        var displayType = char.ToUpper(theoremType[0]) + theoremType[1..];
        var headerText = !string.IsNullOrEmpty(title)
            ? $"*{EscapeTypst(displayType)}* ({EscapeTypst(title)})"
            : $"*{EscapeTypst(displayType)}*";

        return $"#block(\n  width: 100%,\n  inset: 8pt,\n  stroke: 0.5pt + luma(180),\n  [\n    {headerText}. {ProcessTypstText(text)}\n  ]\n)";
    }

    private static string RenderAbstractToTypst(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        return $"#align(center)[#emph[Abstract]]\n\n{ProcessTypstText(text)}";
    }

    /// <summary>The note a raw-LaTeX block prints as in a Typst PDF (#113).</summary>
    internal const string RawLatexNote = "This block is raw LaTeX: it prints when the PDF is made with LaTeX.";

    /// <summary>
    /// A raw block. Typst can't print LaTeX: its code went into the Typst source as written, so a forced Typst preview
    /// printed a tblr table's source as text (the launch bot's #113, 15 Nov 2026). Automatic already sends a document
    /// with raw LaTeX to LaTeX (ContentRouting); with Typst chosen on the preview, the block is a short note instead.
    /// An embed that says it's Typst is still written as is.
    /// </summary>
    internal static string RenderEmbedToTypst(JsonElement content)
    {
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var engine = content.TryGetProperty("engine", out var e) ? e.GetString() ?? "" : "";
        if (engine.Equals("typst", StringComparison.OrdinalIgnoreCase)) return $"// Embed block\n{code}";
        if (string.IsNullOrWhiteSpace(code)) return "";
        return "#block(width: 100%, inset: 8pt, radius: 3pt, stroke: 0.5pt + luma(180), fill: luma(246))" +
               $"[#text(size: 9pt, fill: luma(80))[{EscapeTypst(RawLatexNote)}]]";
    }

    private static string RenderAlgorithmToTypst(JsonElement content)
    {
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var cap) ? cap.GetString() ?? "" : "";

        var displayCaption = !string.IsNullOrEmpty(caption) ? caption : title;
        var sb = new StringBuilder();
        sb.AppendLine("#figure(");
        sb.AppendLine("  kind: \"algorithm\",");
        if (!string.IsNullOrEmpty(displayCaption))
            sb.AppendLine($"  caption: [{EscapeTypst(displayCaption)}],");
        sb.AppendLine("  block(");
        sb.AppendLine("    width: 100%,");
        sb.AppendLine("    inset: 8pt,");
        sb.AppendLine("    stroke: 0.5pt + luma(180),");
        sb.AppendLine($"    [```\n{code}\n```]");
        sb.AppendLine("  )");
        sb.Append(')');
        return sb.ToString();
    }

    private static string RenderCalloutToTypst(JsonElement content)
    {
        var variant = content.TryGetProperty("variant", out var v) ? v.GetString() ?? "note" : "note";
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = content.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";

        var displayTitle = !string.IsNullOrEmpty(title) ? title : char.ToUpper(variant[0]) + variant[1..];

        return $"#block(\n  width: 100%,\n  inset: 8pt,\n  fill: luma(240),\n  stroke: 0.5pt + luma(180),\n  [\n    *{EscapeTypst(displayTitle)}*\n\n    {ProcessTypstText(text)}\n  ]\n)";
    }

    private static string RenderFootnoteToTypst(JsonElement content)
    {
        var text = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        return $"#footnote[{ProcessTypstText(text)}]";
    }

    private static string RenderSlideToTypst(JsonElement content)
    {
        // Typst doesn't have a built-in Beamer analogue but Polylux /
        // Touying are the common community packages. For v1 we emit a
        // pagebreak + styled heading + content, which renders as a
        // presentable slide in the Typst preview. Full Polylux output
        // is a follow-on (requires importing the package at doc-level).
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var body = content.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("#pagebreak(weak: true)");
        if (!string.IsNullOrWhiteSpace(title))
            sb.Append("= ").AppendLine(EscapeTypst(title));
        if (!string.IsNullOrWhiteSpace(body))
            sb.AppendLine(ProcessTypstText(body));
        return sb.ToString();
    }

    // --- Helpers ---

    private static string GetCellText(JsonElement cell)
    {
        if (cell.ValueKind == JsonValueKind.String)
            return cell.GetString() ?? "";
        if (cell.ValueKind == JsonValueKind.Object && cell.TryGetProperty("text", out var t))
            return t.GetString() ?? "";
        return "";
    }

    /// <summary>
    /// Process inline formatting in text for Typst output.
    /// Converts markdown-style formatting to Typst markup.
    /// </summary>
    private static string ProcessTypstText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        // Strip LaTeX artefacts BEFORE markdown processing — raw
        // `\section{X}` / `\rule[...]{...}{...}` / `%% comment` lines
        // leak into Typst as unbalanced delimiters and kill compilation.
        var result = StripLatexArtefacts(text);

        // Expand bare date/author tokens (Sample Report: "Date: \today")
        result = RenderService.ExpandBareLatexMetaTokensForDisplay(result);

        // Protect math regions first
        var mathRegions = new List<string>();
        result = Regex.Replace(result, @"\$\$(.+?)\$\$", m =>
        {
            mathRegions.Add($"$ {m.Groups[1].Value} $");
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        });
        result = Regex.Replace(result, @"(?<![\\$])\$(?!\$)(.+?)(?<![\\$])\$(?!\$)", m =>
        {
            mathRegions.Add($"${m.Groups[1].Value}$");
            return $"\x00MATH{mathRegions.Count - 1}\x00";
        });

        // Convert bold: **text** or __text__ to *text*
        result = Regex.Replace(result, @"\*\*(.+?)\*\*", "*$1*");
        result = Regex.Replace(result, @"__(.+?)__", "*$1*");

        // Convert italic: *text* or _text_ to _text_ (Typst uses _)
        // Be careful not to double-convert bold markers
        result = Regex.Replace(result, @"(?<!\*)\*(?!\*)(.+?)(?<!\*)\*(?!\*)", "_$1_");

        // TeX's quotes before inline code: ``goes down'' (or closed by a straight ") printed as code in the Typst PDF
        // (launch-bot #165, 18 Nov 2026). Maths is already set aside, so f'' stays a prime there.
        result = result.Replace("``", "\u201C").Replace("''", "\u201D");
        result = Regex.Replace(result, "\u201C([^\u201C\u201D\"\n]*)\"", "\u201C$1\u201D");

        // Convert inline code: `text` to #raw("text")
        result = Regex.Replace(result, @"`([^`]+)`", "```$1```");

        // Restore math regions
        for (var i = 0; i < mathRegions.Count; i++)
        {
            result = result.Replace($"\x00MATH{i}\x00", mathRegions[i]);
        }

        return result;
    }

    /// <summary>
    /// Remove / translate LaTeX residue that would otherwise leak into Typst
    /// source and break compilation. Documents imported from DOCX or LaTeX
    /// often carry raw commands the parser didn't translate (sectioning
    /// commands, \rule, %% comments, etc.). We handle the common cases and
    /// drop the rest so Typst at least gets valid syntax.
    /// </summary>
    internal static string StripLatexArtefacts(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // LaTeX comments at start of line — `%` (single) and `%%` — Typst uses `//`.
        text = Regex.Replace(text, @"(?m)^\s*%+[^\n]*", "");

        // Sectioning commands → Typst heading markers.
        text = Regex.Replace(text, @"\\section\*?\s*\{([^}]*)\}",       "= $1");
        text = Regex.Replace(text, @"\\subsection\*?\s*\{([^}]*)\}",    "== $1");
        text = Regex.Replace(text, @"\\subsubsection\*?\s*\{([^}]*)\}", "=== $1");
        text = Regex.Replace(text, @"\\paragraph\s*\{([^}]*)\}",        "==== $1");

        // Known inline text wrappers — keep the argument, drop the command.
        text = Regex.Replace(text, @"\\(?:textbf|textit|emph|texttt|textsc|textrm|textsf|underline)\{([^{}]*)\}", "$1");

        // Layout / spacing / rule macros we don't emulate — nuke the whole call.
        text = Regex.Replace(text, @"\\(?:rule|vspace|hspace|vskip|hskip|noindent|par|newline|newpage|clearpage|cleardoublepage|linebreak|pagebreak)\b(?:\[[^\]]*\])?(?:\{[^}]*\})*", "");

        // Generic `\cmd{arg}` fallback — strip command name, keep arg. This
        // runs last so the specific rules above can translate what they
        // understand first.
        var prev = "";
        var guard = 0;
        while (prev != text && guard++ < 8)
        {
            prev = text;
            text = Regex.Replace(text, @"\\[a-zA-Z]+\*?\s*(?:\[[^\]]*\])?\s*\{([^{}]*)\}", "$1");
        }

        // Bare LaTeX tokens with no argument (e.g. `\LaTeX`, `\TeX`, `\centering`).
        text = Regex.Replace(text, @"\\LaTeX\{?\}?", "LaTeX");
        text = Regex.Replace(text, @"\\TeX\{?\}?", "TeX");
        // Anything remaining like `\centering`, `\small`, etc. — drop silently.
        text = Regex.Replace(text, @"\\[a-zA-Z]+\*?\b", "");

        // Literal backslashes from `\\ ` line breaks or leftover escapes —
        // Typst will choke on them. Keep `\n` literal newlines.
        text = text.Replace("\\\\", "\n");
        text = text.Replace("\\", "");

        // Collapse blank runs introduced by deletions.
        text = Regex.Replace(text, @"[ \t]{2,}", " ");
        text = Regex.Replace(text, @"\n{3,}", "\n\n");

        return text;
    }

    /// <summary>
    /// Escape special Typst characters in plain text.
    /// </summary>
    internal static string EscapeTypst(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        // Typst special characters that need escaping with backslash
        return text
            .Replace("\\", "\\\\")
            .Replace("#", "\\#")
            .Replace("@", "\\@")
            .Replace("<", "\\<")
            .Replace(">", "\\>")
            .Replace("\"", "\\\"");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string command, string arguments, string workingDir, int timeoutSeconds)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = command,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        process.OutputDataReceived += (_, e) => { if (e.Data != null) stdoutBuilder.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) stderrBuilder.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(true);
            throw new TimeoutException($"Typst process timed out after {timeoutSeconds}s");
        }

        return (process.ExitCode, stdoutBuilder.ToString(), stderrBuilder.ToString());
    }
}
