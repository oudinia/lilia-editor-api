using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Lilia.Core.Blocks;
using Lilia.Engines;

namespace Lilia.Api.Services;

public interface ILaTeXRenderService
{
    Task<byte[]> RenderToPdfAsync(string latex, int timeout = 30);
    Task<byte[]> RenderToPdfAsync(string latex, string engine, int timeout = 30);
    /// <summary>
    /// Tolerant render — body errors yield a partial PDF rather than nothing.
    /// <paramref name="engine"/> takes the same values as
    /// <see cref="RenderToPdfAsync"/>: it had none, so every caller compiled
    /// with pdflatex whatever the document said.
    /// </summary>
    Task<byte[]> RenderToPdfTolerantAsync(
        string latex, int timeout = 60, string engine = "pdflatex",
        Func<string, Task>? materialiseAssets = null);

    /// <summary>
    /// As <see cref="RenderToPdfTolerantAsync"/>, and also the .aux the same
    /// compile wrote. The PDF preview compiles every document the author looks
    /// at; its .aux holds the number of every label exactly as that PDF prints
    /// it. It used to be thrown away.
    /// </summary>
    Task<(byte[] Pdf, string? Aux)> RenderToPdfTolerantWithAuxAsync(
        string latex, int timeout = 60, string engine = "pdflatex",
        Func<string, Task>? materialiseAssets = null);

    /// <summary>
    /// As <see cref="RenderToPdfTolerantWithAuxAsync"/>, and the errors LaTeX went past to make it (the log's lines,
    /// with the source line each names): a PDF made in spite of errors may be missing text, and said nothing (the
    /// launch bot's #103, 14 Nov 2026: a broken preamble line printed as stray text). Empty when it compiled clean.
    /// </summary>
    async Task<(byte[] Pdf, string? Aux, IReadOnlyList<string> Problems)> RenderToPdfTolerantWithProblemsAsync(
        string latex, int timeout = 60, string engine = "pdflatex", Func<string, Task>? materialiseAssets = null)
    {
        var (pdf, aux) = await RenderToPdfTolerantWithAuxAsync(latex, timeout, engine, materialiseAssets);
        return (pdf, aux, []);
    }

    /// <summary>
    /// Compile and return the PDF alongside the block → page map read from the
    /// .aux. One compile, two outputs — the map is a by-product of a render that
    /// had to happen anyway.
    /// </summary>
    Task<(byte[] Pdf, IReadOnlyDictionary<Guid, int> PageMap)> RenderToPdfWithPageMapAsync(
        string latex, string engine = "pdflatex", int timeout = 60);

    /// <summary>
    /// Compile and return the raw .aux, for callers that want what LaTeX
    /// resolved rather than the PDF — every label's number and page.
    ///
    /// <para>Separate from the page map rather than folded into it: that method
    /// returns a block → page dictionary, and a caller after the author's own
    /// labels needs the file, not a projection of it. The compile is the same
    /// one, run tolerantly, so a document with errors still yields the labels
    /// that did resolve.</para>
    /// </summary>
    Task<string?> RenderToAuxAsync(string latex, string engine = "pdflatex", int timeout = 60);

    Task<byte[]> RenderToPngAsync(string latex, int dpi = 150, int timeout = 30);
    Task<byte[]> RenderBlockToPngAsync(string latexFragment, string? preamble = null, int dpi = 150);
    Task<string> RenderToSvgAsync(string latexFragment, bool displayMode = true);

    /// <summary>
    /// Many formulas in one compile (EPUB v2 export, 3 Dec 2026: a picture each cost a compile of about 1.5 s, so a
    /// book's 20 formulas KaTeX refuses took 30 s). Each entry is maths-mode source as written to the page
    /// (<c>$x$</c>, <c>$\displaystyle x$</c>); <paramref name="preamble"/> holds the macros they use. One SVG per
    /// formula, in order. Throws when the compile fails (one bad formula fails the run: the caller splits the list).
    /// </summary>
    Task<string[]> RenderFormulasToSvgAsync(IReadOnlyList<string> formulas, string? preamble = null);

    /// <summary>The same as <see cref="RenderFormulasToSvgAsync"/>, as PNGs at <paramref name="dpi"/> (pdflatex, then pdftoppm).</summary>
    Task<byte[][]> RenderFormulasToPngAsync(IReadOnlyList<string> formulas, string? preamble = null, int dpi = 200);

    /// <summary>
    /// Many pictures in one compile, one page each (EPUB v2 export, 4 Dec 2026: a book's 188 raw-LaTeX blocks were 188
    /// compiles, and a formula batch with one bad formula was halved again and again). <paramref name="head"/> is the
    /// document up to <c>\begin{document}</c>, its class <c>standalone</c> with <c>multi=liliapage</c>
    /// (<see cref="TexPages.Environment"/>). The compile runs once without stopping at the first error, so the result
    /// names every item TeX refused (from the log's <c>l.N</c> lines) instead of failing the whole batch: the caller
    /// drops those and draws the rest again. Never throws for a TeX error; throws
    /// <see cref="Lilia.Engines.TexSafety.UnsafeLatexException"/> when the guard refuses.
    /// </summary>
    Task<TexPagesResult> RenderPagesAsync(string head, IReadOnlyList<string> items, TexPageOutput output, string engine = "pdflatex",
        int dpi = 200, CancellationToken ct = default);

    Task<LatexValidationResult> ValidateAsync(string latex);
    Task<LatexValidationResult> ValidateAsync(string latex, string engine);

    /// <summary>
    /// Compile a multi-file LaTeX project (pdflatex pass 1 → BibTeX) just far
    /// enough to produce the bibliography, and return the resulting
    /// <c>{mainStem}.bbl</c> content (or null if BibTeX produced none). Used by
    /// the arXiv-ready export to bundle a precompiled .bbl so the submission
    /// compiles with pdflatex alone. <paramref name="files"/> are (relative
    /// path, text content): main.tex, references.bib, preamble/chapters, etc.
    /// </summary>
    Task<string?> GenerateBblAsync(
        IReadOnlyList<(string Path, string Content)> files,
        string mainStem = "main", int timeoutSeconds = 60);

    /// <summary>
    /// Compile a standalone document once and convert its first page to SVG (pdftocairo):
    /// a TikZ figure's drawing. The same safety as every compile (the source guard, no shell
    /// escape, a scrubbed environment, the shared concurrency bound, a timeout). Never throws
    /// for a compile error: the result carries the log. Throws
    /// <see cref="Lilia.Engines.TexSafety.UnsafeLatexException"/> when the guard refuses.
    /// </summary>
    /// <remarks>
    /// <paramref name="formatPath"/> (pdflatex only): a precompiled format built by
    /// <see cref="BuildFormatAsync"/> from the part of <paramref name="latex"/> before its
    /// <c>\csname endofdump\endcsname</c> line, which TeX then skips. When the engine rejects the
    /// format (missing, corrupt, written by another TeX) the compile runs again without it and the
    /// result says <see cref="StandaloneSvgResult.FormatRejected"/>. <paramref name="ct"/> kills
    /// the TeX process.
    /// </remarks>
    Task<StandaloneSvgResult> CompileStandaloneSvgAsync(
        string latex, string engine = "pdflatex", int timeoutSeconds = 20, CancellationToken ct = default, string? formatPath = null);

    /// <summary>
    /// Build a precompiled format (<c>pdflatex -ini</c> with mylatexformat) from a preamble, through
    /// the same safety path as a compile, and write it to <c><paramref name="formatPath"/>.fmt</c>.
    /// False when it could not be built (another engine than pdflatex, mylatexformat missing, an
    /// error): the caller compiles the normal way.
    /// </summary>
    Task<bool> BuildFormatAsync(string preamble, string engine, string formatPath, int timeoutSeconds = 60, CancellationToken ct = default);
}

/// <summary>
/// An SVG, or why there is none: the TeX log, or a timeout. <c>UsedFormat</c>: drawn with the
/// precompiled format; <c>FormatRejected</c>: the engine refused the format, and the result is the
/// compile without it.
/// </summary>
public sealed record StandaloneSvgResult(byte[]? Svg, string Log, bool TimedOut, bool UsedFormat = false, bool FormatRejected = false);

/// <summary>How the pages of <see cref="ILaTeXRenderService.RenderPagesAsync"/> are turned into pictures.</summary>
public enum TexPageOutput
{
    /// <summary><c>latex</c>, then dvisvgm (<c>--zoom=1.4</c>, as the formula pictures always were).</summary>
    DviSvg,
    /// <summary><c>pdflatex</c>, then pdftoppm at the given dpi.</summary>
    PdfPng,
    /// <summary>The document's engine, then pdftocairo per page (as the TikZ figures are drawn).</summary>
    PdfSvg,
}

/// <summary>
/// One error of a page batch: the item it is in (-1: outside every item, the preamble or the end), the line of the
/// whole source TeX named (0: none), the message, and the log from the error on (for the caller's own wording).
/// </summary>
public sealed record TexPageError(int Item, int Line, string Message, string Log);

/// <summary>
/// The pages of a batch, one per item in order; or, when TeX refused something (<see cref="Pages"/> null), the errors
/// and where each item starts in the source (<see cref="ItemStartLines"/>, for a line within an item).
/// </summary>
public sealed record TexPagesResult(IReadOnlyList<byte[]>? Pages, IReadOnlyList<TexPageError> Errors, bool TimedOut, string Log,
    IReadOnlyList<int> ItemStartLines)
{
    public bool Ok => Pages is not null;
}

/// <summary>The page batch's source and log reading (<see cref="ILaTeXRenderService.RenderPagesAsync"/>).</summary>
public static class TexPages
{
    /// <summary>The environment each item is wrapped in: the class must say <c>multi=liliapage</c>.</summary>
    public const string Environment = "liliapage";
    private const string Marker = "lilia-page:";
    private static readonly System.Text.RegularExpressions.Regex LineRef = new(@"^l\.(\d+)[ ]?", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex IgnoredAfter = new(@"ignored after line (\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex PageMark = new(@"lilia-page:(\d+):(\d+)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The whole source: the head, the wrapper environment, then each item between <c>\begin{liliapage}</c> and
    /// <c>\end{liliapage}</c> on lines of their own, followed by a log line saying how many pages are out
    /// (<c>lilia-page:i:n</c>), so a page is matched to its item even when an item makes none or two. The pages are
    /// counted at each shipout (standalone's <c>preview</c> mode doesn't step LaTeX's page counter).
    /// </summary>
    public static string Source(string head, IReadOnlyList<string> items)
    {
        var sb = new StringBuilder(head.Replace("\r\n", "\n").TrimEnd()).Append('\n');
        sb.Append(@"\newenvironment{").Append(Environment).Append("}{}{}\n");
        sb.Append(@"\newcount\liliashipped").Append('\n');
        sb.Append(@"\AddToHook{shipout/before}{\global\advance\liliashipped 1 }").Append('\n');
        sb.Append(@"\begin{document}").Append('\n');
        for (var i = 0; i < items.Count; i++)
        {
            sb.Append(@"\begin{").Append(Environment).Append("}\n");
            sb.Append(items[i].Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd()).Append('\n');
            sb.Append(@"\end{").Append(Environment).Append(@"}\typeout{").Append(Marker).Append(i).Append(@":\the\liliashipped}").Append('\n');
        }
        sb.Append(@"\end{document}").Append('\n');
        return sb.ToString();
    }

    /// <summary>For each item, the lines it spans in <paramref name="source"/> (1-based, its wrapper lines included).</summary>
    public static List<(int Start, int End)> ItemLines(string source)
    {
        var lines = source.Split('\n');
        var spans = new List<(int, int)>();
        var start = -1;
        var begin = @"\begin{" + Environment + "}";
        var end = @"\end{" + Environment + @"}\typeout{" + Marker;
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i] == begin) start = i + 1;
            else if (start > 0 && lines[i].StartsWith(end, StringComparison.Ordinal))
            {
                spans.Add((start, i + 1));
                start = -1;
            }
        }
        return spans;
    }

    /// <summary>
    /// Every error in the log, each with the item it is in. TeX names the line it was reading (<c>l.N</c>); an
    /// <c>\iffalse</c> left open is named by the line it started on ("all text was ignored after line N").
    /// </summary>
    public static List<TexPageError> Errors(string log, IReadOnlyList<(int Start, int End)> spans)
    {
        var lines = log.Replace("\r\n", "\n").Split('\n');
        var errors = new List<TexPageError>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].StartsWith("! ", StringComparison.Ordinal)) continue;
            var message = lines[i][2..].Trim();
            var line = 0;
            if (IgnoredAfter.Match(message) is { Success: true } ig) line = int.Parse(ig.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            else
                for (var k = i + 1; k < lines.Length && k < i + 40; k++)
                {
                    if (lines[k].StartsWith("! ", StringComparison.Ordinal)) break;
                    if (LineRef.Match(lines[k]) is { Success: true } m)
                    {
                        line = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                        break;
                    }
                }
            var item = -1;
            for (var s = 0; s < spans.Count && line > 0; s++)
                if (line >= spans[s].Start && line <= spans[s].End) { item = s; break; }
            errors.Add(new TexPageError(item, line, message, string.Join('\n', lines.Skip(i).Take(40))));
        }
        return errors;
    }

    /// <summary>How many pages each item made, from the log's <c>lilia-page:i:n</c> lines (-1: the item was never reached).</summary>
    public static int[] PagesPerItem(string log, int count)
    {
        var after = new int[count];
        Array.Fill(after, -1);
        foreach (System.Text.RegularExpressions.Match m in PageMark.Matches(log))
        {
            var i = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (i >= 0 && i < count) after[i] = int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        var pages = new int[count];
        var before = 0;
        for (var i = 0; i < count; i++)
        {
            if (after[i] < 0) { pages[i] = -1; continue; }
            pages[i] = after[i] - before;
            before = after[i];
        }
        return pages;
    }
}

/// <summary>
/// Full result of a LaTeX validation run — includes the parsed error for persistence/telemetry.
/// </summary>
public record LatexValidationResult(
    bool Valid,
    string? Error,
    string[] Warnings,
    LaTeXErrorParser.ParsedLatexError? ParsedError,
    int DurationMs,
    // Compile metadata for the full-page validation view (§7). Captured during
    // the validate compile and previously dropped before the response.
    string Engine = "",
    string Log = ""
);

/// <summary>
/// LaTeX stopped on an error in the document and made no usable PDF (its log's "! …" lines are the message): about the
/// document, not a server failure. The PDF export answers it 422 with the lines; it was a 500 (TeX SE 770380, 5 Dec 2026:
/// an unclosed \textit, "File ended while scanning use of \textit"). Still an InvalidOperationException for the callers
/// that catch that.
/// </summary>
public sealed class LatexCompileException(string message) : InvalidOperationException(message);

public class LaTeXRenderService : ILaTeXRenderService
{
    private readonly ILogger<LaTeXRenderService> _logger;
    // Every compile here waits for one of the machine's compile slots (Lilia.Engines.CompileSlots),
    // shared with Typst and the compilation queue: one number bounds how many engines run at once.

    private const string PrecompiledFormatPath = "/tmp/lilia-latex-preamble/lilia-preamble";
    private static bool? _formatFileExists;

    private const string MinimalPreamble = @"\documentclass[preview,border=2pt]{standalone}
\usepackage[utf8]{inputenc}
\usepackage[T1]{fontenc}
\usepackage{amsmath,amssymb,amsfonts}
\usepackage{mathtools}
\usepackage{bm}
\usepackage{graphicx}
\usepackage{xcolor}
\usepackage{booktabs}
\usepackage{listings}
\usepackage{hyperref}
";

    /// <summary>
    /// In-memory cache for validation results, keyed by SHA-256 hash of the LaTeX content.
    /// Avoids re-running pdflatex when the same content is validated again.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (bool Valid, string? Error, string[] Warnings, string Engine, string Log, int DurationMs, DateTime CachedAt)> _validationCache = new();
    private const int MaxValidationCacheEntries = 1000;

    public LaTeXRenderService(ILogger<LaTeXRenderService> logger)
    {
        _logger = logger;
    }

    /// <summary>With the Unicode catalog (the app's wiring): the PDFs fill the shared preamble's gaps from it.</summary>
    public LaTeXRenderService(ILogger<LaTeXRenderService> logger, IUnicodeShimService unicodeCatalog) : this(logger)
    {
        _unicodeCatalog = unicodeCatalog;
    }

    private readonly IUnicodeShimService? _unicodeCatalog;

    /// <summary>The codepoints the shared preamble's static list maps (<see cref="LaTeXPreamble.UnicodeShims"/>).</summary>
    private static readonly HashSet<int> StaticallyMapped = System.Text.RegularExpressions.Regex
        .Matches(Lilia.Engines.LaTeXPreamble.UnicodeShims, @"\\newunicodechar\{(.+?)\}\{")
        .Select(m => m.Groups[1].Value)
        .Where(c => c.Length > 0)
        .Select(c => char.ConvertToUtf32(c, 0))
        .ToHashSet();

    /// <summary>
    /// The catalog's mappings for characters in the source that the static list doesn't map, injected before
    /// \begin{document}. The document check used the catalog (161 rows) and the PDFs only the static list, so ∮ ⊗ ℝ passed
    /// the check and stopped the PDF (the document sweep, E-015, 16 Nov 2026). Characters the static list maps keep
    /// its replacement, so nothing that printed before prints differently.
    /// </summary>
    internal string WithCatalogGaps(string latex)
    {
        if (_unicodeCatalog is null) return latex;
        try
        {
            var shimmed = _unicodeCatalog.Classify(latex).Shimmed.Where(kv => !StaticallyMapped.Contains(kv.Key)).ToList();
            if (shimmed.Count == 0) return latex;
            var sb = new StringBuilder("% [lilia] Unicode from the catalog, beyond the shared list\n\\usepackage{newunicodechar}\n");
            foreach (var (cp, repl) in shimmed)
                sb.Append(@"\newunicodechar{").Append(char.ConvertFromUtf32(cp)).Append("}{").Append(repl).Append("}\n");
            return _unicodeCatalog.Inject(latex, sb.ToString());
        }
        catch (Exception ex)
        {
            // A catalog hiccup never stops a compile: the PDF is made with the static list alone.
            _logger.LogWarning(ex, "[Compile] Unicode catalog not applied");
            return latex;
        }
    }

    /// <summary>
    /// Checks whether the precompiled .fmt file exists (cached after first check).
    /// </summary>
    private static bool HasPrecompiledFormat()
    {
        _formatFileExists ??= File.Exists(PrecompiledFormatPath + ".fmt");
        return _formatFileExists.Value;
    }

    /// <summary>
    /// Returns the pdflatex arguments, using the precompiled format if available.
    /// </summary>
    private static string BuildPdflatexArgs(string texPath, string outputDir, bool usePrecompiled = false, bool tolerant = false)
    {
        // Only use precompiled format for fragment validation (standalone class)
        // Full documents already have \documentclass — using -fmt would cause "Two \documentclass" error
        var fmtArg = usePrecompiled && HasPrecompiledFormat()
            ? $"-fmt={PrecompiledFormatPath} "
            : "";
        // tolerant=true drops -halt-on-error so pdflatex skips past recoverable
        // body errors (unbalanced \text commands, stray chars, etc.) and still
        // produces a PDF. Used for document export where a partial PDF is
        // strictly better than none. Validation paths keep strict mode.
        var haltArg = tolerant ? "" : "-halt-on-error ";
        return $"-interaction=nonstopmode {haltArg}--no-shell-escape {fmtArg}-output-directory {outputDir} {texPath}";
    }

    public async Task<byte[]> RenderToPdfAsync(string latex, int timeout = 30)
    {
        return await RenderToPdfAsync(latex, "pdflatex", timeout);
    }

    /// <summary>
    /// Engine-aware render. engine: "pdflatex" | "xelatex" | "lualatex".
    /// Falls back to pdflatex for any unrecognised value. Callers reading
    /// Document.LatexEngine pass it straight through.
    /// </summary>
    public async Task<byte[]> RenderToPdfAsync(string latex, string engine, int timeout = 30)
    {
        var (pdf, _, _) = await CompileLatexAsync(latex, timeout, engine: ResolveEngine(engine));
        return pdf;
    }

    /// <summary>
    /// Document-export variant: runs pdflatex without -halt-on-error so minor
    /// body errors produce a partial PDF rather than aborting with zero output.
    /// </summary>
    public async Task<byte[]> RenderToPdfTolerantAsync(
        string latex, int timeout = 60, string engine = "pdflatex",
        Func<string, Task>? materialiseAssets = null)
    {
        var (pdf, _) = await RenderToPdfTolerantWithAuxAsync(latex, timeout, engine, materialiseAssets);
        return pdf;
    }

    /// <inheritdoc />
    public async Task<(byte[] Pdf, string? Aux, IReadOnlyList<string> Problems)> RenderToPdfTolerantWithProblemsAsync(
        string latex, int timeout = 60, string engine = "pdflatex", Func<string, Task>? materialiseAssets = null)
    {
        var (pdf, log, aux) = await CompileLatexAsync(
            latex, timeout, tolerant: true, engine: engine, materialiseAssets: materialiseAssets);
        return (pdf, aux, ProblemsIn(log, latex));
    }

    /// <summary>
    /// The errors a tolerant compile went past (only when the log has a real one, a "!" line), and text LaTeX cut off
    /// the page without an error.
    /// </summary>
    internal static IReadOnlyList<string> ProblemsIn(string? log, string? source = null)
    {
        if (string.IsNullOrEmpty(log)) return [];
        var problems = log.Split('\n').Any(l => l.StartsWith('!')) ? CompileErrorLines(log, source) : [];
        if (CutOffPoints(log) is > 0 and var pt)
            problems.Add($"{TextCutOffProblem} (LaTeX: \"Overfull \\vbox ({pt:0}pt too high) has occurred while \\output is active\")");
        return problems;
    }

    /// <summary>
    /// The problem line for text LaTeX pushed past the bottom of a page. A block that can't break across pages and is
    /// taller than one (30 headings in a row with no text between them, each kept with the next) is shipped as one page
    /// and the rest is cut off, with no error: 300 headings printed 31 (the document sweep, E-033, 15 Nov 2026).
    /// It starts with "!" so the preview counts it and says some text may be missing.
    /// </summary>
    internal const string TextCutOffProblem =
        "! Some text didn't fit on its page and is cut off: a block taller than a page (for example many headings in a row with no text between them)";

    private static readonly System.Text.RegularExpressions.Regex OverfullOutput = new(
        @"Overfull \\vbox \((\d+(?:\.\d+)?)pt too high\) has occurred while \\output is active",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The largest page overflow in points, when over 20pt (a slightly tall figure overflows by a few points
    /// and loses nothing visible); 0 otherwise.</summary>
    internal static double CutOffPoints(string log)
    {
        var worst = 0.0;
        foreach (System.Text.RegularExpressions.Match m in OverfullOutput.Matches(log))
            if (double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pt))
                worst = Math.Max(worst, pt);
        return worst > 20 ? worst : 0;
    }

    /// <inheritdoc />
    public async Task<(byte[] Pdf, string? Aux)> RenderToPdfTolerantWithAuxAsync(
        string latex, int timeout = 60, string engine = "pdflatex",
        Func<string, Task>? materialiseAssets = null)
    {
        var (pdf, _, aux) = await CompileLatexAsync(
            latex, timeout, tolerant: true, engine: engine, materialiseAssets: materialiseAssets);
        return (pdf, aux);
    }

    /// <summary>
    /// Compile and return both the PDF and the block → page map read from the
    /// .aux.
    ///
    /// <para>One compile, two outputs, on purpose. The map is a by-product of a
    /// render that had to happen anyway — asking for it separately would mean
    /// compiling the document twice to learn something the first compile
    /// already wrote down.</para>
    ///
    /// <para>An empty map is a normal result, not a failure: a document whose
    /// blocks carry no labels (anything rendered before this shipped) simply has
    /// nothing to report.</para>
    /// </summary>
    public async Task<(byte[] Pdf, IReadOnlyDictionary<Guid, int> PageMap)> RenderToPdfWithPageMapAsync(
        string latex, string engine = "pdflatex", int timeout = 60)
    {
        var (pdf, _, aux) = await CompileLatexAsync(
            latex, timeout, tolerant: true, engine: ResolveEngine(engine));
        return (pdf, AuxPageMap.Parse(aux));
    }

    /// <inheritdoc />
    public async Task<string?> RenderToAuxAsync(
        string latex, string engine = "pdflatex", int timeout = 60)
    {
        var (_, _, aux) = await CompileLatexAsync(
            latex, timeout, tolerant: true, engine: ResolveEngine(engine));
        return aux;
    }

    public async Task<byte[]> RenderToPngAsync(string latex, int dpi = 150, int timeout = 30)
    {
        var (pdf, _, _) = await CompileLatexAsync(latex, timeout);
        return await PdfToPngAsync(pdf, dpi);
    }

    public async Task<byte[]> RenderBlockToPngAsync(string latexFragment, string? preamble = null, int dpi = 150)
    {
        var fullSource = MinimalPreamble;
        if (!string.IsNullOrEmpty(preamble))
            fullSource += preamble + "\n";
        fullSource += "\\begin{document}\n" + latexFragment + "\n\\end{document}\n";

        return await RenderToPngAsync(fullSource, dpi, 15);
    }

    /// <summary>One page per formula: standalone's <c>multi</c> makes each <c>liliaformula</c> a page cropped to it.</summary>
    internal static string FormulasSource(IReadOnlyList<string> formulas, string? preamble)
    {
        var sb = new StringBuilder(MinimalPreamble.Replace("[preview,border=2pt]", "[preview,border=2pt,multi=liliaformula]"));
        if (!string.IsNullOrEmpty(preamble)) sb.Append(preamble).Append('\n');
        sb.Append("\\newenvironment{liliaformula}{}{}\n\\begin{document}\n");
        foreach (var f in formulas) sb.Append("\\begin{liliaformula}").Append(f).Append("\\end{liliaformula}\n");
        sb.Append("\\end{document}\n");
        return sb.ToString();
    }

    public async Task<string[]> RenderFormulasToSvgAsync(IReadOnlyList<string> formulas, string? preamble = null)
    {
        if (formulas.Count == 0) return Array.Empty<string>();
        using var slot = await Lilia.Engines.CompileSlots.EnterAsync();
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-svgs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var fullSource = FormulasSource(formulas, preamble);
            Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(fullSource);
            var texPath = Path.Combine(tmpDir, "formulas.tex");
            var dviPath = Path.Combine(tmpDir, "formulas.dvi");
            await File.WriteAllTextAsync(texPath, fullSource);
            var timeout = Math.Clamp(10 + formulas.Count / 10, 10, 60);
            var (exitCode, _, stderr) = await RunProcessAsync("latex",
                $"-interaction=nonstopmode -halt-on-error --no-shell-escape -output-directory {tmpDir} {texPath}", tmpDir, timeout);
            if (exitCode != 0 || !File.Exists(dviPath))
                throw new InvalidOperationException($"LaTeX compilation failed: {(stderr.Length > 300 ? stderr[..300] : stderr)}");
            var (svgExit, _, svgStderr) = await RunProcessAsync("dvisvgm",
                $"--no-fonts --exact-bbox --zoom=1.4 --page=1- -o {Path.Combine(tmpDir, "f-%p.svg")} {dviPath}", tmpDir, timeout);
            var files = Directory.GetFiles(tmpDir, "f-*.svg")
                .Select(f => (Page: int.Parse(Path.GetFileNameWithoutExtension(f)[2..], System.Globalization.CultureInfo.InvariantCulture), Path: f))
                .OrderBy(f => f.Page).ToList();
            if (svgExit != 0 || files.Count != formulas.Count || files.Select(f => f.Page).SequenceEqual(Enumerable.Range(1, formulas.Count)) is false)
                throw new InvalidOperationException($"SVG conversion gave {files.Count} pages for {formulas.Count} formulas: {(svgStderr.Length > 300 ? svgStderr[..300] : svgStderr)}");
            var result = new string[files.Count];
            for (var i = 0; i < files.Count; i++)
            {
                var svg = await File.ReadAllTextAsync(files[i].Path);
                if (svg.StartsWith("<?xml") && svg.IndexOf("?>", StringComparison.Ordinal) is var idx and > 0) svg = svg[(idx + 2)..].TrimStart();
                result[i] = svg;
            }
            return result;
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    public async Task<byte[][]> RenderFormulasToPngAsync(IReadOnlyList<string> formulas, string? preamble = null, int dpi = 200)
    {
        if (formulas.Count == 0) return Array.Empty<byte[]>();
        var (pdf, _, _) = await CompileLatexAsync(FormulasSource(formulas, preamble), Math.Clamp(15 + formulas.Count / 10, 15, 60));
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-pngs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var pdfPath = Path.Combine(tmpDir, "input.pdf");
            await File.WriteAllBytesAsync(pdfPath, pdf);
            await RunProcessAsync("pdftoppm", $"-png -r {dpi} {pdfPath} {Path.Combine(tmpDir, "p")}", tmpDir, Math.Clamp(10 + formulas.Count / 10, 10, 60));
            // pdftoppm pads the page number to the page count's digits: p-1.png, or p-01.png …
            var files = Directory.GetFiles(tmpDir, "p-*.png")
                .Select(f => (Page: int.Parse(Path.GetFileNameWithoutExtension(f)[2..], System.Globalization.CultureInfo.InvariantCulture), Path: f))
                .OrderBy(f => f.Page).ToList();
            if (files.Count != formulas.Count)
                throw new InvalidOperationException($"PNG conversion gave {files.Count} pages for {formulas.Count} formulas");
            var result = new byte[files.Count][];
            for (var i = 0; i < files.Count; i++) result[i] = await File.ReadAllBytesAsync(files[i].Path);
            return result;
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    /// <summary>
    /// The formula pictures' head for <see cref="RenderPagesAsync"/>: the single formula's preamble (preview, cropped to
    /// each formula) without what a formula never uses (hyperref, listings, booktabs: 0.45 s of each compile; a link
    /// command prints its text), Lilia's Unicode list so <c>×</c>, <c>·</c>, <c>±</c> print in maths as in the PDF (4 Dec
    /// 2026: the tester's book writes them), then the macros the formulas use.
    /// </summary>
    public static string FormulaPagesHead(string? definitions) =>
        MinimalPreamble.Replace("[preview,border=2pt]", "[preview,border=2pt,multi=" + TexPages.Environment + "]")
            .Replace("\\usepackage{booktabs}\n", "").Replace("\\usepackage{listings}\n", "").Replace("\\usepackage{hyperref}\n", "")
        + "\\providecommand{\\href}[2]{#2}\n\\providecommand{\\url}[1]{\\texttt{#1}}\n"
        + Lilia.Engines.LaTeXPreamble.UnicodeShims.Trim() + "\n" + (definitions ?? "");

    public async Task<TexPagesResult> RenderPagesAsync(string head, IReadOnlyList<string> items, TexPageOutput output, string engine = "pdflatex",
        int dpi = 200, CancellationToken ct = default)
    {
        if (items.Count == 0) return new TexPagesResult(Array.Empty<byte[]>(), Array.Empty<TexPageError>(), false, "", Array.Empty<int>());
        // As the documents are compiled: accents composed, emoji drawn, the catalog's Unicode beyond the shared list.
        var source = WithCatalogGaps(Lilia.Engines.EmojiLatex.Apply(ComposeAccents(TexPages.Source(head, items)), Lilia.Engines.EmojiLatex.Installed, StaticallyMapped));
        Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(source);
        var spans = TexPages.ItemLines(source);
        var starts = spans.Select(s => s.Start).ToList();
        var program = output switch
        {
            TexPageOutput.DviSvg => "latex",
            TexPageOutput.PdfPng => "pdflatex",
            _ => ResolveEngine(engine),
        };
        var timeout = Math.Clamp(15 + items.Count / 4, 15, 90);

        using var slot = await Lilia.Engines.CompileSlots.EnterAsync(ct);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-pages-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var texPath = Path.Combine(tmpDir, "pages.tex");
            var logPath = Path.Combine(tmpDir, "pages.log");
            var outPath = Path.Combine(tmpDir, output == TexPageOutput.DviSvg ? "pages.dvi" : "pages.pdf");
            await File.WriteAllTextAsync(texPath, source, ct);
            // No -halt-on-error: TeX goes on past an item it refuses, so one compile names every bad item.
            int exit;
            try
            {
                (exit, _, _) = await RunProcessAsync(program, $"-interaction=nonstopmode --no-shell-escape -output-directory {tmpDir} {texPath}", tmpDir, timeout, ct);
            }
            catch (TimeoutException)
            {
                return new TexPagesResult(null, Array.Empty<TexPageError>(), true, "", starts);
            }
            var log = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath, ct) : "";
            var errors = TexPages.Errors(log, spans);
            var pages = TexPages.PagesPerItem(log, items.Count);
            if (errors.Count == 0)
                for (var i = 0; i < items.Count; i++)
                    if (pages[i] != 1)
                        errors.Add(new TexPageError(i, spans.Count > i ? spans[i].Start : 0,
                            pages[i] < 0 ? "TeX stopped before this picture" : $"the picture made {pages[i]} pages", ""));
            if (errors.Count > 0 || exit != 0 || !File.Exists(outPath))
            {
                if (errors.Count == 0) errors.Add(new TexPageError(-1, 0, "TeX stopped without drawing the pictures", log.Length > 2000 ? log[^2000..] : log));
                return new TexPagesResult(null, errors, false, log, starts);
            }

            var result = new byte[items.Count][];
            try
            {
                switch (output)
                {
                    case TexPageOutput.DviSvg:
                        await RunProcessAsync("dvisvgm", $"--no-fonts --exact-bbox --zoom=1.4 --page=1- -o {Path.Combine(tmpDir, "f-%p.svg")} {outPath}", tmpDir, timeout, ct);
                        await ReadPagesAsync(tmpDir, "f-*.svg", result, ct);
                        break;
                    case TexPageOutput.PdfPng:
                        await RunProcessAsync("pdftoppm", $"-png -r {dpi} {outPath} {Path.Combine(tmpDir, "p")}", tmpDir, timeout, ct);
                        await ReadPagesAsync(tmpDir, "p-*.png", result, ct);
                        break;
                    default:
                        // pdftocairo writes one page per SVG (about 60 ms each): three at a time, inside this compile's slot.
                        using (var converters = new SemaphoreSlim(3, 3))
                        {
                            await Task.WhenAll(Enumerable.Range(1, items.Count).Select(async p =>
                            {
                                await converters.WaitAsync(ct);
                                try { await RunProcessAsync("pdftocairo", $"-svg -f {p} -l {p} {outPath} {Path.Combine(tmpDir, $"s-{p}.svg")}", tmpDir, 15, ct); }
                                finally { converters.Release(); }
                            }));
                        }
                        await ReadPagesAsync(tmpDir, "s-*.svg", result, ct);
                        break;
                }
            }
            catch (TimeoutException)
            {
                return new TexPagesResult(null, Array.Empty<TexPageError>(), true, log, starts);
            }
            return new TexPagesResult(result, Array.Empty<TexPageError>(), false, log, starts);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    /// <summary>The converter's files (<c>x-1.svg</c>, or <c>x-01.png</c> padded to the page count) into <paramref name="result"/>, in page order.</summary>
    private static async Task ReadPagesAsync(string dir, string pattern, byte[][] result, CancellationToken ct)
    {
        var files = Directory.GetFiles(dir, pattern)
            .Select(f => (Page: int.Parse(Path.GetFileNameWithoutExtension(f)[2..], System.Globalization.CultureInfo.InvariantCulture), Path: f))
            .OrderBy(f => f.Page).ToList();
        if (files.Count != result.Length || !files.Select(f => f.Page).SequenceEqual(Enumerable.Range(1, result.Length)))
            throw new InvalidOperationException($"the conversion gave {files.Count} pages for {result.Length} pictures");
        for (var i = 0; i < files.Count; i++) result[i] = await File.ReadAllBytesAsync(files[i].Path, ct);
    }

    public async Task<string> RenderToSvgAsync(string latexFragment, bool displayMode = true)
    {
        var slot = await Lilia.Engines.CompileSlots.EnterAsync();
        try
        {
            var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-svg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);

            try
            {
                // Build a standalone document for the formula
                var math = displayMode
                    ? $"\\[{latexFragment}\\]"
                    : $"${latexFragment}$";

                var fullSource = MinimalPreamble + "\\begin{document}\n" + math + "\n\\end{document}\n";

                var texPath = Path.Combine(tmpDir, "formula.tex");
                var dviPath = Path.Combine(tmpDir, "formula.dvi");
                var svgPath = Path.Combine(tmpDir, "formula.svg");
                Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(fullSource);
                await File.WriteAllTextAsync(texPath, fullSource);

                // Step 1: latex -> DVI (faster than pdflatex for single formulas)
                var (exitCode, _, stderr) = await RunProcessAsync(
                    "latex",
                    $"-interaction=nonstopmode -halt-on-error --no-shell-escape -output-directory {tmpDir} {texPath}",
                    tmpDir,
                    10
                );

                if (exitCode != 0)
                    throw new InvalidOperationException($"LaTeX compilation failed: {(stderr.Length > 300 ? stderr[..300] : stderr)}");

                if (!File.Exists(dviPath))
                    throw new InvalidOperationException("DVI was not generated");

                // Step 2: DVI -> SVG via dvisvgm
                var (svgExit, _, svgStderr) = await RunProcessAsync(
                    "dvisvgm",
                    $"--no-fonts --exact-bbox --zoom=1.4 -o {svgPath} {dviPath}",
                    tmpDir,
                    10
                );

                if (svgExit != 0 || !File.Exists(svgPath))
                    throw new InvalidOperationException($"SVG conversion failed: {(svgStderr.Length > 300 ? svgStderr[..300] : svgStderr)}");

                var svg = await File.ReadAllTextAsync(svgPath);

                // Clean up XML declaration if present
                if (svg.StartsWith("<?xml"))
                {
                    var idx = svg.IndexOf("?>");
                    if (idx > 0) svg = svg[(idx + 2)..].TrimStart();
                }

                return svg;
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }
        finally
        {
            slot.Dispose();
        }
    }

    /// <summary>
    /// One line describing content too tall for the page, or null.
    ///
    /// LaTeX has TWO ways of saying this and which one appears depends on
    /// whether the content floats:
    ///
    /// <list type="bullet">
    /// <item><c>Overfull \vbox (525.0pt too high)</c> — un-floated content, e.g.
    /// a bare <c>tabular</c> in the text flow.</item>
    /// <item><c>LaTeX Warning: Float too large for page by 1161.16pt</c> — the
    /// case Lilia actually produces, because table blocks are emitted inside a
    /// <c>table</c> float.</item>
    /// </list>
    ///
    /// Neither is cosmetic: a <c>tabular</c> cannot break across pages, so past
    /// the text height the remainder falls off the bottom — and the compile
    /// still exits 0. Summarised rather than passed through, because a document
    /// can emit one per page and the largest overflow is the actionable number.
    /// </summary>
    /// <summary>
    /// A warning that exists only because validation compiles once.
    ///
    /// <para>pdflatex resolves <c>\cite</c> and <c>\ref</c> through the .aux
    /// file, which the first pass writes and a second pass reads. Validation
    /// runs a single pass (see ValidateAsync), so on that pass every citation
    /// and every cross-reference is undefined by construction — whether or not
    /// anything is actually wrong. The warning carries no information here.</para>
    ///
    /// <para>Dropping these loses no signal, because the real check is made
    /// separately and directly: ValidateDocument compares the <c>\cite</c>,
    /// <c>\citep</c> and <c>\citet</c> keys in the blocks against the
    /// document's bibliography entries and reports "Missing bibliography
    /// entry: …" for any that have none. That check does not need a compile
    /// and does not depend on how many passes ran.</para>
    ///
    /// <para>Observed on a document whose bibliography was complete and whose
    /// exported PDF resolved both citations correctly: the Validate panel still
    /// reported "There were undefined citations."</para>
    /// </summary>
    /// <summary>
    /// A notice about how the server is configured, not about this document.
    ///
    /// <para><c>epstopdf</c> reports that shell escape is disabled when the
    /// package loads, which is before LaTeX has looked at any image. Every
    /// document carried it, EPS or not, so it never told the author anything
    /// about their own work — and a panel that always shows a warning teaches
    /// people to stop reading it.</para>
    ///
    /// <para>Nothing is lost by dropping it: an EPS that actually cannot be
    /// converted raises <c>! Package pdftex.def Error: File
    /// `NAME-eps-converted-to.pdf' not found</c>, which is a compile error, not
    /// a warning, so validation fails and says so. See HumaniseKnownErrors.</para>
    /// </summary>
    public static bool IsEnvironmentNotice(string warning) =>
        warning.Contains("epstopdf", StringComparison.Ordinal)
        && warning.Contains("Shell escape", StringComparison.Ordinal);

    private static readonly System.Text.RegularExpressions.Regex EpsConvertedRe =
        new(@"File `([^`']+)-eps-converted-to\.pdf' not found",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Rewrite compiler errors that name something the author never wrote.
    ///
    /// <para>When an EPS figure cannot be converted, pdftex.def reports a file
    /// the author has never heard of:</para>
    ///
    /// <code>! Package pdftex.def Error: File `fig-eps-converted-to.pdf' not found</code>
    ///
    /// <para>There is no <c>fig-eps-converted-to.pdf</c> in their document —
    /// it is the name the conversion would have produced. The figure they
    /// wrote is <c>fig.eps</c>, and the fix is to supply it as PDF or PNG.
    /// The untouched compiler log still travels on the result's Log, so
    /// nothing is hidden from anyone who wants it.</para>
    /// </summary>
    public static string HumaniseKnownErrors(string errorMessage)
    {
        if (string.IsNullOrEmpty(errorMessage)) return errorMessage;

        var eps = EpsConvertedRe.Match(errorMessage);
        if (eps.Success)
        {
            var original = $"{eps.Groups[1].Value}.eps";
            return $"{original} could not be included: converting EPS figures needs a "
                 + "feature this server keeps switched off. Save the figure as PDF or "
                 + "PNG and include that instead.";
        }

        return errorMessage;
    }

    public static bool IsSinglePassCitationArtifact(string warning) =>
        (warning.Contains("Citation", StringComparison.Ordinal)
            && warning.Contains("undefined", StringComparison.Ordinal))
        || (warning.Contains("Reference", StringComparison.Ordinal)
            && warning.Contains("undefined", StringComparison.Ordinal))
        || warning.Contains("There were undefined citations", StringComparison.Ordinal)
        || warning.Contains("There were undefined references", StringComparison.Ordinal)
        // natbib's own rerun notice — the sibling of "Label(s) may have
        // changed", which was already filtered above. It says the .aux moved
        // and a further pass would settle it, which is always true after the
        // only pass we run.
        || warning.Contains("Citation(s) may have changed", StringComparison.Ordinal);

    private static string? SummarisePageOverflow(string[] allWarnings)
    {
        var tooTall = allWarnings
            .Where(w => w.Contains("Overfull \\vbox") || w.Contains("Float too large for page"))
            .ToArray();
        if (tooTall.Length == 0) return null;

        // "(525.0pt too high)" for vbox, "by 1161.16606pt" for floats.
        var worst = tooTall
            .Select(w => System.Text.RegularExpressions.Regex.Match(
                w, @"(?:\(|by )([\d.]+)pt"))
            .Where(m => m.Success)
            .Select(m => double.TryParse(m.Groups[1].Value,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var pt) ? pt : 0)
            .DefaultIfEmpty(0)
            .Max();

        var where = tooTall.Length == 1 ? "in one place" : $"in {tooTall.Length} places";
        var byHowMuch = worst > 0 ? $", by up to {worst:0}pt" : "";

        return $"Content is too tall for the page {where}{byHowMuch}. Anything past the bottom "
             + "margin is cut off in the PDF — a table this tall has to be able to break "
             + "across pages.";
    }

    /// <summary>
    /// The check with the engine the LaTeX needs (EngineDetector): xeCJK → xelatex, fontspec or what only
    /// LuaTeX runs (Arabic and Hebrew's bidi=basic) → lualatex, else pdflatex. It was always pdflatex, so
    /// the editor's check failed every Chinese, Japanese, Korean, Arabic or Hebrew document whose PDF
    /// printed fine (LTX-34; the user's Arabic document, 20 Oct).
    /// </summary>
    public async Task<LatexValidationResult> ValidateAsync(string latex) =>
        await ValidateAsync(latex, Lilia.Engines.EngineDetector.Detect(latex).ToCli());

    /// <summary>
    /// Engine-aware validate. engine: "pdflatex" | "xelatex" | "lualatex".
    /// Falls back to pdflatex for any unrecognised value. Cache key
    /// includes the engine so a fontspec block doesn't get a stale
    /// pdflatex "Undefined control sequence" cached against it.
    /// </summary>
    public async Task<LatexValidationResult> ValidateAsync(string latex, string engine)
    {
        var resolvedEngine = ResolveEngine(engine);
        // Cache key includes engine so swapping engines invalidates cleanly.
        // Kept per user (18 Oct), in memory and in Redis; the key holds the check's procedure and
        // the installed TeX so a kept result outlives deploys only while it would still be the same.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            latex + "|" + resolvedEngine + "|" + CompileCache.ProcedureVersion + "|" + DocumentFormats.TexIdentity)));
        var scopedHash = CacheOwner.Scope(CacheOwner.Current) + ":" + hash;
        if (_validationCache.TryGetValue(scopedHash, out var cached))
        {
            _logger.LogDebug("Validation cache hit for hash {Hash} ({Engine})", hash[..12], resolvedEngine);
            Lilia.Core.Diagnostics.Timing.Mark("validate.cache hit");
            return FromCache(cached);
        }
        if (await UserCache.GetAsync("val", hash) is { } keptBytes && ValidationFromBytes(keptBytes) is { } kept)
        {
            Lilia.Core.Diagnostics.Timing.Mark("validate.cache hit (redis)");
            _validationCache[scopedHash] = kept;
            return FromCache(kept);
        }

        Lilia.Engines.CompileLine.Slot slot;
        using (Lilia.Core.Diagnostics.Timing.Measure("tex.queue"))
            slot = await Lilia.Engines.CompileSlots.EnterAsync();
        try
        {
            // Double-check after acquiring semaphore (another thread may have cached it)
            if (_validationCache.TryGetValue(scopedHash, out cached))
                return FromCache(cached);

            var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-latex-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmpDir);

            try
            {
                var texPath = Path.Combine(tmpDir, "document.tex");
                var logPath = Path.Combine(tmpDir, "document.log");
                Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(latex);
                await File.WriteAllTextAsync(texPath, latex);
                Lilia.Engines.Themes.ThemeCatalog.StageIfUsed(latex, tmpDir);

                // BuildPdflatexArgs works for lualatex/xelatex too — same
                // arg shape (`-interaction`, `-output-directory`, halt mode).
                // Only the precompiled .fmt is pdflatex-specific; skip it
                // when the engine differs so we don't hand pdflatex's fmt
                // file to lualatex.
                // The precompiled .fmt bakes in \documentclass{standalone}, so it
                // only works for FRAGMENTS. A self-contained document (its own
                // \documentclass — e.g. contextual per-block validation) would
                // collide → "Two \documentclass commands". Use the format only
                // for pdflatex AND only when the input has no \documentclass.
                var usePrecompiled = resolvedEngine == "pdflatex"
                    && !latex.Contains(@"\documentclass", StringComparison.Ordinal);
                var args = BuildPdflatexArgs(texPath, tmpDir, usePrecompiled: usePrecompiled);
                // A whole document starts from its precompiled preamble (DocumentFormats), as the
                // PDF does: after an edit, the check no longer loads every package again (18 Oct).
                // An error found with the format is checked again without it, so a format can never
                // report an error the document does not have.
                var docFormat = usePrecompiled ? null : DocumentFormats.Shared?.FormatFor(latex, resolvedEngine, BuildFormatAsyncForDocuments, _logger);
                if (docFormat is not null)
                {
                    await File.WriteAllTextAsync(texPath, DocumentFormats.WithEndOfDump(latex));
                    args = $"-interaction=nonstopmode -halt-on-error --no-shell-escape \"-fmt={docFormat}\" -output-directory {tmpDir} {texPath}";
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                using var validating = Lilia.Core.Diagnostics.Timing.Measure(docFormat is null ? "validate.compile" : "validate.compile (format)");
                var (exitCode, _, stderr) = await RunProcessAsync(resolvedEngine, args, tmpDir, 15);
                if (docFormat is not null && exitCode != 0)
                {
                    _logger.LogInformation("[Validate] error with the preamble format; checking again without it");
                    foreach (var f in Directory.EnumerateFiles(tmpDir, "document.*")) File.Delete(f);
                    await File.WriteAllTextAsync(texPath, latex);
                    args = BuildPdflatexArgs(texPath, tmpDir);
                    (exitCode, _, stderr) = await RunProcessAsync(resolvedEngine, args, tmpDir, 15);
                }
                sw.Stop();
                var durationMs = (int)sw.ElapsedMilliseconds;

                var logContent = File.Exists(logPath)
                    ? await File.ReadAllTextAsync(logPath)
                    : "";

                LatexValidationResult result;

                if (exitCode != 0)
                {
                    var errorLines = logContent.Split('\n')
                        .Where(l => l.StartsWith("!") || l.Contains("Error"))
                        .Take(5)
                        .ToArray();

                    var errorMsg = HumaniseKnownErrors(errorLines.Length > 0
                        ? string.Join("\n", errorLines)
                        : stderr.Length > 500 ? stderr[..500] : stderr);

                    // Parse into structured error for telemetry
                    var rawForParsing = logContent.Length > 0 ? logContent : stderr;
                    var parsed = LaTeXErrorParser.Parse(rawForParsing);

                    result = new LatexValidationResult(
                        false,
                        $"LaTeX compilation failed:\n{errorMsg}",
                        [],
                        parsed,
                        durationMs,
                        resolvedEngine,
                        logContent
                    );
                }
                else
                {
                    // Classify warnings: filter out cosmetic noise, keep actionable ones
                    var allWarnings = logContent.Split('\n')
                        .Where(l => l.Contains("Warning") || l.Contains("Underfull") || l.Contains("Overfull"))
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .ToArray();

                    var actionableWarnings = allWarnings
                        .Where(w => !w.Contains("Overfull \\hbox"))
                        .Where(w => !w.Contains("Underfull \\hbox"))
                        // The \hbox variants above are genuinely cosmetic — a
                        // line a few points too wide. The \vbox ones are not
                        // symmetrical with them: "Overfull \vbox" means content
                        // is too TALL for the page, i.e. material running off
                        // the bottom, and it had been discarded here because the
                        // name looks like its cosmetic siblings.
                        .Where(w => !w.Contains("Underfull \\vbox"))
                        .Where(w => !w.Contains("Font shape"))
                        .Where(w => !w.Contains("Size substitutions"))
                        .Where(w => !w.Contains("microtype"))
                        // Benign single-pass rerun notices — our validation
                        // compiles once, so hyperref/cross-ref/.out "rerun"
                        // warnings always appear and are NOT actionable. Without
                        // this, every block that compiles cleanly would still
                        // surface a "warning" (and the per-block "✓ compiles"
                        // indicator would never read green).
                        .Where(w => !w.Contains("rerunfilecheck"))
                        .Where(w => !w.Contains("Rerun to get"))
                        .Where(w => !w.Contains("Rerun LaTeX"))
                        .Where(w => !w.Contains("Label(s) may have changed"))
                        // longtable's own rerun notice: column widths settle on a
                        // second pass, which the single validation pass never runs.
                        // Every long table (over 40 rows, 2g) would report it.
                        .Where(w => !w.Contains("Column widths have changed"))
                        // Same class, and missed until 2026-09-09: on a single
                        // pass EVERY citation and cross-reference is undefined,
                        // because the .aux that defines them is only written by
                        // that pass. A document whose bibliography is complete
                        // and whose PDF resolves perfectly still reported
                        // "There were undefined citations" in the Validate
                        // panel. See IsSinglePassCitationArtifact for why
                        // dropping these loses no signal.
                        .Where(w => !IsSinglePassCitationArtifact(w))
                        // Environmental, and emitted when the package loads --
                        // before LaTeX has seen a single image -- so it appears
                        // on every document whether or not one contains an EPS.
                        // It never distinguished the two cases. A figure that
                        // genuinely fails to convert raises a pdftex.def *error*
                        // instead, which fails validation outright and is
                        // rewritten into something actionable by
                        // HumaniseKnownErrors.
                        .Where(w => !IsEnvironmentNotice(w))
                        // Self-inflicted: UnicodeShimService injects
                        // \newunicodechar for every mapped codepoint present,
                        // and the class or another package may already define
                        // some. The author neither caused it nor can act on it,
                        // and a document with a few Greek letters emits ten of
                        // these — enough on its own to exhaust the cap below
                        // and hide the warnings that matter.
                        .Where(w => !w.Contains("newunicodechar"))
                        // The two page-overflow signals are excluded here and
                        // hoisted ahead of the cap instead — see below. Note
                        // "\\v": in C# a single backslash-v is a vertical tab,
                        // which compiles happily and matches nothing.
                        .Where(w => !w.Contains("Overfull \\vbox"))
                        .Where(w => !w.Contains("Float too large for page"))
                        .Take(10)
                        .ToArray();

                    // Two warnings that mean content is MISSING from the PDF are
                    // hoisted ahead of the capped list above. Both would
                    // otherwise be crowded out by ordinary noise — which is
                    // exactly what was happening — and both describe text the
                    // reader will not see, so they outrank anything cosmetic.

                    // Content ran off the bottom of a page. "Overfull \vbox" is
                    // how a tabular too tall to fit reports itself; it had been
                    // filtered alongside the \hbox variants, which really are
                    // cosmetic.
                    //
                    // In a deck the overflow is a frame, and the author needs to
                    // know which one: the warning's line is inside the frame's
                    // source, which gives its number (FrameOverflow), so each
                    // frame that doesn't fit is named instead of summarised as a
                    // page.
                    var frames = Lilia.Engines.FrameOverflow.Messages(latex, logContent);
                    var overflow = frames.Count > 0 ? null : SummarisePageOverflow(allWarnings);

                    // Silently dropped glyphs. These never reach the filter
                    // above at all: a "Missing character:" line contains none of
                    // the words "Warning", "Underfull" or "Overfull". Scanned
                    // from the WHOLE log, and reported as DISTINCT code points —
                    // TeX emits one line per occurrence, so a paragraph of CJK
                    // produces hundreds.
                    var glyphs = LaTeXGlyphScanner.Describe(LaTeXGlyphScanner.Scan(logContent));
                    // Tables wider than the column (MCP-63): an \hbox warning, but not a cosmetic one.
                    var wideTables = Lilia.Engines.WideTables.Find(logContent, latex).Select(Lilia.Engines.WideTables.Message)
                        .Concat(Lilia.Engines.WideTables.FindCode(logContent, latex).Select(Lilia.Engines.WideTables.CodeMessage));

                    actionableWarnings =
                    [
                        .. new[] { glyphs, overflow }.Where(w => w is not null).Select(w => w!),
                        .. wideTables,
                        .. frames,
                        .. actionableWarnings,
                    ];

                    result = new LatexValidationResult(true, null, actionableWarnings, null, durationMs, resolvedEngine, logContent);
                }

                // Cache the result (with compile metadata so cache hits still
                // surface engine/log/timing for the validation page).
                CacheValidationResult(scopedHash, (result.Valid, result.Error, result.Warnings, result.Engine, result.Log, result.DurationMs));
                await UserCache.SetAsync("val", hash, ValidationToBytes(_validationCache[scopedHash]));

                return result;
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }
        finally
        {
            slot.Dispose();
        }
    }

    /// <summary>
    /// A cached result, with its parsed error read again from the cached log: a hit
    /// used to carry no parsed error, so the second check of a broken document lost
    /// the block its error stops in (10 Oct).
    /// </summary>
    private static LatexValidationResult FromCache((bool Valid, string? Error, string[] Warnings, string Engine, string Log, int DurationMs, DateTime CachedAt) cached) =>
        new(cached.Valid, cached.Error, cached.Warnings,
            cached.Valid ? null : LaTeXErrorParser.Parse(cached.Log),
            cached.DurationMs, cached.Engine, cached.Log);

    private sealed record KeptValidation(bool Valid, string? Error, string[] Warnings, string Engine, string Log, int DurationMs, DateTime CachedAt);

    private static byte[] ValidationToBytes((bool Valid, string? Error, string[] Warnings, string Engine, string Log, int DurationMs, DateTime CachedAt) v) =>
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new KeptValidation(v.Valid, v.Error, v.Warnings, v.Engine, v.Log, v.DurationMs, v.CachedAt));

    private static (bool Valid, string? Error, string[] Warnings, string Engine, string Log, int DurationMs, DateTime CachedAt)? ValidationFromBytes(byte[] bytes)
    {
        try
        {
            var k = System.Text.Json.JsonSerializer.Deserialize<KeptValidation>(bytes);
            return k is null ? null : (k.Valid, k.Error, k.Warnings, k.Engine, k.Log, k.DurationMs, k.CachedAt);
        }
        catch { return null; }
    }

    /// <summary>Drop one user's kept checks and bibliographies from this process (account closed); how many.</summary>
    internal static int ForgetScope(string scope)
    {
        var prefix = scope + ":";
        var n = 0;
        foreach (var k in _validationCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            if (_validationCache.TryRemove(k, out _)) n++;
        foreach (var k in _bblCache.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            if (_bblCache.TryRemove(k, out _)) n++;
        return n;
    }

    private static void CacheValidationResult(string hash, (bool Valid, string? Error, string[] Warnings, string Engine, string Log, int DurationMs) result)
    {
        // Simple eviction: clear all when we exceed the limit.
        // This is acceptable because validation results are cheap to recompute
        // relative to the cost of a more complex eviction policy.
        if (_validationCache.Count >= MaxValidationCacheEntries)
        {
            _validationCache.Clear();
        }

        _validationCache.TryAdd(hash, (result.Valid, result.Error, result.Warnings, result.Engine, result.Log, result.DurationMs, DateTime.UtcNow));
    }

    /// <summary>Normalise the engine name to one of the three supported binaries.</summary>
    internal static string ResolveEngine(string? engine) => (engine ?? "").ToLowerInvariant() switch
    {
        "xelatex"  => "xelatex",
        "lualatex" => "lualatex",
        _          => "pdflatex",
    };

    /// <summary>
    /// The .bbl of each project already built, by its exact files: a document with references paid a
    /// pdflatex pass and BibTeX before every PDF, ahead of the compile cache (LTX-110: ~2.5 s of a
    /// cached PDF's 3 s, 18 Oct). Exact, not by citations: a citation inside an author's own macro
    /// could otherwise leave a stale bibliography.
    /// </summary>
    private static readonly ConcurrentDictionary<string, string> _bblCache = new();
    private const int MaxBblCacheEntries = 512;

    public async Task<string?> GenerateBblAsync(
        IReadOnlyList<(string Path, string Content)> files,
        string mainStem = "main", int timeoutSeconds = 60)
    {
        // Per user (18 Oct): this process's memory, then Redis, then BibTeX.
        var bblKey = BblKey(files, mainStem);
        var scoped = CacheOwner.Scope(CacheOwner.Current) + ":" + bblKey;
        if (_bblCache.TryGetValue(scoped, out var kept))
        {
            Lilia.Core.Diagnostics.Timing.Mark("bbl.cache hit");
            return kept;
        }
        if (await UserCache.GetAsync("bbl", bblKey) is { } keptBytes)
        {
            Lilia.Core.Diagnostics.Timing.Mark("bbl.cache hit (redis)");
            return _bblCache[scoped] = Encoding.UTF8.GetString(keptBytes);
        }
        string? made;
        using (Lilia.Core.Diagnostics.Timing.Measure("bbl.build"))
            made = await GenerateBblUncachedAsync(files, mainStem, timeoutSeconds);
        if (!string.IsNullOrWhiteSpace(made))
        {
            if (_bblCache.Count >= MaxBblCacheEntries) _bblCache.Clear();
            _bblCache[scoped] = made;
            await UserCache.SetAsync("bbl", bblKey, Encoding.UTF8.GetBytes(made));
        }
        return made;
    }

    private static string BblKey(IReadOnlyList<(string Path, string Content)> files, string mainStem)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string v) { var b = Encoding.UTF8.GetBytes(v); sha.AppendData(BitConverter.GetBytes(b.Length)); sha.AppendData(b); }
        Add(CompileCache.ProcedureVersion);
        Add(DocumentFormats.TexIdentity);
        Add(mainStem);
        foreach (var (path, content) in files) { Add(path); Add(content); }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private async Task<string?> GenerateBblUncachedAsync(
        IReadOnlyList<(string Path, string Content)> files,
        string mainStem, int timeoutSeconds)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-bbl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            // Write the project out, creating subdirs (chapters/, etc.).
            foreach (var (rel, content) in files)
            {
                var full = Path.Combine(tmpDir, rel);
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(content);
                await File.WriteAllTextAsync(full, content);
            }
            foreach (var (_, content) in files) Lilia.Engines.Themes.ThemeCatalog.StageIfUsed(content, tmpDir);

            // Pass 1: pdflatex emits {mainStem}.aux with \citation/\bibdata/\bibstyle.
            // nonstopmode (no -halt-on-error) so a missing \includegraphics asset
            // doesn't abort before the .aux is written — BibTeX only needs the .aux.
            // It starts from the document's precompiled preamble when there is one (DocumentFormats);
            // a format that leaves BibTeX nothing to read is set aside and the pass runs without it.
            var mainPath = Path.Combine(tmpDir, $"{mainStem}.tex");
            var mainTex = files.FirstOrDefault(f => f.Path == $"{mainStem}.tex").Content;
            var format = mainTex is null ? null : DocumentFormats.Shared?.FormatFor(mainTex, "pdflatex", BuildFormatAsyncForDocuments, _logger);
            if (format is not null)
            {
                await File.WriteAllTextAsync(mainPath, DocumentFormats.WithEndOfDump(mainTex!));
                await RunProcessAsync("pdflatex", $"-interaction=nonstopmode \"-fmt={format}\" {mainStem}.tex", tmpDir, timeoutSeconds);
                if (!File.Exists(Path.Combine(tmpDir, $"{mainStem}.aux")))
                {
                    _logger.LogWarning("[bbl] the preamble format wrote no .aux; running the pass without it");
                    DocumentFormats.Shared!.Failed(format);
                    format = null;
                }
            }
            if (format is null)
            {
                if (mainTex is not null) await File.WriteAllTextAsync(mainPath, mainTex);
                await RunProcessAsync("pdflatex", $"-interaction=nonstopmode {mainStem}.tex", tmpDir, timeoutSeconds);
            }

            // BibTeX: {mainStem}.aux + references.bib -> {mainStem}.bbl.
            var (bibExit, bibOut, _) = await RunProcessAsync("bibtex", mainStem, tmpDir, timeoutSeconds);

            var bblPath = Path.Combine(tmpDir, $"{mainStem}.bbl");
            if (File.Exists(bblPath))
            {
                var bbl = await File.ReadAllTextAsync(bblPath);
                if (!string.IsNullOrWhiteSpace(bbl)) return bbl;
            }
            _logger.LogWarning("[bbl] BibTeX produced no .bbl (exit {Exit}): {Out}", bibExit, bibOut.Length > 400 ? bibOut[..400] : bibOut);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[bbl] .bbl generation failed");
            return null;
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// <paramref name="materialiseAssets"/> is handed the compile directory and
    /// may write anything the document needs beside the .tex — figures, most of
    /// all. It is a callback rather than a list of byte arrays so the caller can
    /// stream each file straight to disk; a paper with a dozen images should
    /// never hold a dozen images in memory to compile.
    ///
    /// <para>Without it the compile directory contained only the .tex, so
    /// <c>\IfFileExists</c> around every <c>\includegraphics</c> took its false
    /// branch and the PDF printed "[Missing figure: ...]" where the figure
    /// belonged (2026-09-09).</para>
    /// </summary>
    private async Task<(byte[] Pdf, string Log, string Aux)> CompileLatexAsync(
        string latex, int timeout, bool tolerant = false, string engine = "pdflatex",
        Func<string, Task>? materialiseAssets = null)
    {
        // Accents typed as a letter plus a combining mark (e + U+0301) stopped pdflatex ("Unicode character ́ (U+0301)
        // not set up"; the document sweep, E-015, 15 Nov 2026). Composed (NFC), they are the one character inputenc
        // knows (é). Canonical composition changes no ASCII, so LaTeX and line numbers are untouched.
        // Emoji are drawn by twemojis (EmojiLatex), before the catalog: an emoji drawn is no longer a gap.
        latex = WithCatalogGaps(Lilia.Engines.EmojiLatex.Apply(ComposeAccents(latex), Lilia.Engines.EmojiLatex.Installed, StaticallyMapped));
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-latex-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            if (materialiseAssets != null) await materialiseAssets(tmpDir);
            Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(latex);

            // An unchanged document is not compiled again (CompileCache): the key is the .tex, the
            // engine and every file beside it. Only a miss takes one of the compile slots.
            var key = CompileCache.Key(latex, engine, tolerant, tmpDir);
            // The document's last compile left its .aux and the rest (PassState): with them, one pass is often enough.
            var stateKey = PassState.Shared is null ? null : PassState.KeyFor(latex, engine, tolerant);
            var sw = Stopwatch.StartNew();
            var (entry, hit) = await CompileCache.Shared.GetOrCompileAsync(key, async () =>
            {
                Lilia.Engines.CompileLine.Slot slot;
                using (Lilia.Core.Diagnostics.Timing.Measure("tex.queue"))
                    slot = await Lilia.Engines.CompileSlots.EnterAsync();
                try
                {
                    using var compiling = Lilia.Core.Diagnostics.Timing.Measure("tex.compile");
                    var (pdf, log, aux) = await CompileInDirAsync(latex, timeout, tolerant, engine, tmpDir, stateKey);
                    return new CompileCache.Entry(pdf, log, aux);
                }
                finally
                {
                    slot.Dispose();
                }
            });
            if (hit) Lilia.Core.Diagnostics.Timing.Mark("tex.cache hit");
            _logger.LogInformation("[Compile] {Outcome} {Key} in {Ms}ms ({Engine}, {Bytes} bytes)",
                hit ? "cache hit" : "compiled", key[..12], sw.ElapsedMilliseconds, engine, entry.Pdf.Length);
            return (entry.Pdf, entry.Log, entry.Aux);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    /// <summary>The source in Unicode NFC (accents composed); unchanged when it already is.</summary>
    internal static string ComposeAccents(string latex) =>
        latex.IsNormalized(System.Text.NormalizationForm.FormC) ? latex : latex.Normalize(System.Text.NormalizationForm.FormC);

    /// <summary>The compile itself, in a directory that already holds the project's files.</summary>
    private async Task<(byte[] Pdf, string Log, string Aux)> CompileInDirAsync(
        string latex, int timeout, bool tolerant, string engine, string tmpDir, string? stateKey = null)
    {
        // Lilia's preamble, precompiled (DocumentFormats): about 1.7 s of each pass was loading it. A
        // compile the format cannot carry runs again without it, and the format is set aside.
        var format = DocumentFormats.Shared?.FormatFor(latex, engine, BuildFormatAsyncForDocuments, _logger);
        if (format is not null)
        {
            Lilia.Core.Diagnostics.Timing.Mark("tex.preamble format");
            try
            {
                return await CompilePassesAsync(DocumentFormats.WithEndOfDump(latex), timeout, tolerant, engine, tmpDir, format, stateKey);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning("[Compile] the preamble format could not compile this document, compiling without it: {Error}", ex.Message);
                DocumentFormats.Shared!.Failed(format);
                foreach (var f in Directory.EnumerateFiles(tmpDir, "document.*")) File.Delete(f);
            }
        }
        return await CompilePassesAsync(latex, timeout, tolerant, engine, tmpDir, null, stateKey);
    }

    private Task<bool> BuildFormatAsyncForDocuments(string dump, string engine, string path) =>
        BuildFormatAsync(dump, engine, path, timeoutSeconds: 60);

    private async Task<(byte[] Pdf, string Log, string Aux)> CompilePassesAsync(
        string latex, int timeout, bool tolerant, string engine, string tmpDir, string? format, string? stateKey = null)
    {
        {
            var texPath = Path.Combine(tmpDir, "document.tex");
            var pdfPath = Path.Combine(tmpDir, "document.pdf");
            var logPath = Path.Combine(tmpDir, "document.log");
            await File.WriteAllTextAsync(texPath, latex);
            // A themed document loads lilia-theme.sty, a themed deck its beamertheme….sty (LiliaIndex …),
            // from beside it (an exported project has already put its own copy there).
            Lilia.Engines.Themes.ThemeCatalog.StageIfUsed(latex, tmpDir);

            // Run the chosen engine twice (for references), three times at most with a bibliography. pdflatex is the
            // default; xelatex / lualatex take the same arg shape for our
            // use-case so the build-args helper just passes the command
            // through. Precompiled format is pdflatex-only, so other engines
            // skip it implicitly in BuildPdflatexArgs.
            // One builder for both ways a pass starts (ReadyEngines.PassArguments): on demand here, or ahead of the
            // request, where only the folder differs.
            var args = Lilia.Engines.TexSafety.ReadyEngines.PassArguments(format, tolerant, tmpDir, texPath);
            // An engine started ahead (ReadyEngines, #318, LILIA_READY_ENGINES=on) when one waits for this format;
            // otherwise, or when it can't serve, the pass starts its engine now, as before.
            async Task<int> Pass()
            {
                if (Lilia.Engines.TexSafety.ReadyEngines.Shared is { } ready
                    && await ready.TryRunPassAsync(engine, format, tolerant, tmpDir, latex, timeout,
                        Lilia.Engines.CompileSlots.With(default)) is { } served)
                {
                    Lilia.Core.Diagnostics.Timing.Mark("tex.ready engine");
                    return served.ExitCode;
                }
                return (await RunProcessAsync(engine, args, tmpDir, timeout)).ExitCode;
            }

            // What this document's last compile left (PassState): pass one starts from it.
            var kept = stateKey is null ? null : PassState.Shared?.Get(stateKey);
            if (kept is not null) PassState.Write(tmpDir, kept);

            var exitCode = await Pass();
            // A first pass that failed is the answer: another pass reads its half-written .aux and reports
            // that instead ("File ended while scanning use of \BKM@entry", the bot's #51, 11 Nov).
            if (exitCode != 0 && !tolerant) await ThrowCompileFailureAsync(logPath, latex);
            var settled = false;
            if (kept is not null)
            {
                // Pass one read the kept files. If it (and BibTeX) wrote them back unchanged and LaTeX asks for no
                // rerun, another pass would read the same files and print the same PDF: done in one.
                var auxPath0 = Path.Combine(tmpDir, "document.aux");
                var bib = kept.ContainsKey(".bbl")
                    || (File.Exists(auxPath0) && BibliographyPasses.HasDatabase(await File.ReadAllTextAsync(auxPath0), tmpDir));
                if (bib) await RunBibTeXAsync(tmpDir, timeout);
                var log1 = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : "";
                settled = PassState.Same(PassState.Read(tmpDir), kept) && !BibliographyPasses.NeedsRerun(log1);
                if (settled)
                {
                    Interlocked.Increment(ref PassState.OnePassCompiles);
                    Lilia.Core.Diagnostics.Timing.Mark("tex.one pass (kept .aux)");
                }
                else if (bib)
                {
                    // A bibliography's steps assume pass one started from an empty folder: start again, as before.
                    PassState.Clear(tmpDir);
                    exitCode = await Pass();
                    if (exitCode != 0 && !tolerant) await ThrowCompileFailureAsync(logPath, latex);
                }
                // Otherwise pass two (and three, when LaTeX asks) run as before, from what pass one wrote.
            }
            // A bibliography: BibTeX reads pass 1's .aux, and pass 2 starts with the citations it will
            // print already in the .aux (BibliographyPasses). A third pass only if TeX says so.
            if (settled) { /* one pass was enough */ }
            else if (await RunBibTeXAsync(tmpDir, timeout) is { } bbl)
            {
                var auxPath1 = Path.Combine(tmpDir, "document.aux");
                var natbib = BibliographyPasses.UsesNatbib(latex, File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : "");
                await File.AppendAllTextAsync(auxPath1, BibliographyPasses.Bibcites(bbl, natbib));
                var lists = await ReadListsAsync(tmpDir);
                var auxBefore = await File.ReadAllTextAsync(auxPath1);
                exitCode = await Pass();
                var log2 = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : "";
                var lists2 = await ReadListsAsync(tmpDir);
                if (BibliographyPasses.NeedsRerun(log2) || !lists.AsEnumerable().SequenceEqual(lists2)
                    || BibliographyPasses.TocWidthsMoved(auxBefore, File.Exists(auxPath1) ? await File.ReadAllTextAsync(auxPath1) : ""))
                {
                    Lilia.Core.Diagnostics.Timing.Mark("tex.pass 3");
                    exitCode = await Pass();
                }
            }
            else
            {
                var auxPath2 = Path.Combine(tmpDir, "document.aux");
                var auxBefore = File.Exists(auxPath2) ? await File.ReadAllTextAsync(auxPath2) : "";
                exitCode = await Pass();
                // A third pass when LaTeX asks for one ("Label(s) may have changed"): a contents that
                // moves the pages after it left the second pass's references, and the accessible PDF's
                // tags, one pass stale. veraPDF failed a tagged PDF with a contents on it (2 Nov).
                // And when revtex measured its contents' numbers in this pass (TocWidthsMoved).
                if ((File.Exists(logPath) && BibliographyPasses.NeedsRerun(await File.ReadAllTextAsync(logPath)))
                    || BibliographyPasses.TocWidthsMoved(auxBefore, File.Exists(auxPath2) ? await File.ReadAllTextAsync(auxPath2) : ""))
                {
                    Lilia.Core.Diagnostics.Timing.Mark("tex.pass 3");
                    exitCode = await Pass();
                }
            }

            // In tolerant mode, accept whatever PDF was produced even if
            // exit code indicates errors — the user gets a partial preview.
            if (exitCode != 0 && !tolerant) await ThrowCompileFailureAsync(logPath, latex);

            if (!File.Exists(pdfPath))
            {
                // Tolerant mode should still surface "no PDF at all" — likely
                // preamble / package error, not a body glitch.
                var logContent = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : "";
                var errorLines = CompileErrorLines(logContent, latex);
                if (errorLines.Any()) throw new LatexCompileException($"LaTeX compilation failed:\n{string.Join("\n", errorLines)}");
                throw new InvalidOperationException(
                    "LaTeX compilation failed: no PDF was made and LaTeX wrote no error. The end of its log:\n" + LogTail(logContent));
            }

            var pdf = await File.ReadAllBytesAsync(pdfPath);
            var log = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : "";

            // A PDF the engine never finished (an error after the last page, as the accessible PDF
            // met on 1 Nov) has no %%EOF and opens nowhere: the error, not the file.
            if (!System.Text.Encoding.ASCII.GetString(pdf, Math.Max(0, pdf.Length - 1024), Math.Min(1024, pdf.Length)).Contains("%%EOF"))
            {
                var errorLines = CompileErrorLines(log, latex);
                if (errorLines.Count > 0) throw new LatexCompileException($"LaTeX compilation failed:\n{string.Join("\n", errorLines)}");
                // No error in the log (4 Dec 2026: the tester's poetry book gave a bare "LaTeX compilation failed:"): its end.
                // Stopped by a signal (exit 128 + n: 137 is SIGKILL, the kernel's out-of-memory killer's) is said as such
                // (4 Dec 2026: War and Peace's PDF on the test copy stopped after page 31 with no error and no time-out;
                // the same book made its 1,372 pages in 219 s on a quiet machine).
                throw new InvalidOperationException(exitCode > 128
                        ? $"LaTeX compilation failed: LaTeX was stopped from outside (exit {exitCode}, signal {exitCode - 128}; on this server most often memory running out) before the PDF was finished. The end of its log:\n" + LogTail(log)
                        : "LaTeX compilation failed: the PDF was left unfinished and LaTeX wrote no error. The end of its log:\n" + LogTail(log));
            }

            // Read the .aux before the finally block deletes the directory. It
            // carries one \newlabel per block label, which is where the page map
            // comes from — see AuxPageMap. Accurate only because the loop above
            // runs the engine twice (pass one writes the labels, pass two settles
            // the page numbers), or once from kept files it wrote back unchanged.
            var auxPath = Path.Combine(tmpDir, "document.aux");
            var aux = File.Exists(auxPath) ? await File.ReadAllTextAsync(auxPath) : "";

            // Kept for this document's next compile (PassState).
            if (stateKey is not null) PassState.Shared?.Put(stateKey, PassState.Read(tmpDir));

            return (pdf, log, aux);
        }
    }

    /// <summary>
    /// BibTeX on pass 1's .aux, when it names a .bib that is beside the .tex (an exported project's
    /// references.bib). The .bbl it wrote, or null: no bibliography, or BibTeX made none, and the
    /// document compiles as it would have without one.
    /// </summary>
    private async Task<string?> RunBibTeXAsync(string tmpDir, int timeout)
    {
        var auxPath = Path.Combine(tmpDir, "document.aux");
        if (!File.Exists(auxPath) || !BibliographyPasses.HasDatabase(await File.ReadAllTextAsync(auxPath), tmpDir)) return null;
        using (Lilia.Core.Diagnostics.Timing.Measure("tex.bibtex"))
        {
            try
            {
                var (exit, stdout, _) = await RunProcessAsync("bibtex", "document", tmpDir, timeout);
                var bblPath = Path.Combine(tmpDir, "document.bbl");
                if (File.Exists(bblPath) && await File.ReadAllTextAsync(bblPath) is { } bbl && !string.IsNullOrWhiteSpace(bbl)) return bbl;
                _logger.LogWarning("[Compile] BibTeX produced no .bbl (exit {Exit}); citations will print [?]: {Out}",
                    exit, stdout.Length > 400 ? stdout[..400] : stdout);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("[Compile] BibTeX timed out; citations will print [?]");
            }
            return null;
        }
    }

    private static async Task<string[]> ReadListsAsync(string tmpDir) =>
        await Task.WhenAll(BibliographyPasses.ListExtensions.Select(async ext =>
        {
            var path = Path.Combine(tmpDir, "document" + ext);
            return File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
        }));

    public async Task<StandaloneSvgResult> CompileStandaloneSvgAsync(
        string latex, string engine = "pdflatex", int timeoutSeconds = 20, CancellationToken ct = default, string? formatPath = null)
    {
        Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(latex);
        engine = ResolveEngine(engine);
        var useFormat = formatPath is not null && engine == "pdflatex" && File.Exists(formatPath + ".fmt");

        var slot = await Lilia.Engines.CompileSlots.EnterAsync(ct);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-tikz-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var texPath = Path.Combine(tmpDir, "figure.tex");
            var pdfPath = Path.Combine(tmpDir, "figure.pdf");
            var logPath = Path.Combine(tmpDir, "figure.log");
            var svgPath = Path.Combine(tmpDir, "figure.svg");
            await File.WriteAllTextAsync(texPath, latex, ct);
            // lilia-theme.sty, when the figure names a theme colour.
            Lilia.Engines.Themes.ThemeCatalog.StageIfUsed(latex, tmpDir);

            async Task<(int Exit, string Log)> RunTex(bool withFormat)
            {
                var fmt = withFormat ? $"\"-fmt={formatPath}\" " : "";
                var (exit, _, _) = await RunProcessAsync(engine,
                    $"-interaction=nonstopmode -halt-on-error --no-shell-escape {fmt}-output-directory {tmpDir} {texPath}",
                    tmpDir, timeoutSeconds, ct);
                return (exit, File.Exists(logPath) ? await File.ReadAllTextAsync(logPath, ct) : "");
            }

            int exit;
            string log;
            var rejected = false;
            try
            {
                (exit, log) = await RunTex(useFormat);
                // A TeX error in the figure is the figure's: the same with or without the format.
                // No error in the log (no log at all) means the engine could not use the format.
                if (useFormat && (exit != 0 || !File.Exists(pdfPath)) && !HasTexError(log))
                {
                    rejected = true;
                    useFormat = false;
                    try { File.Delete(logPath); } catch { /* rewritten below */ }
                    (exit, log) = await RunTex(false);
                }
            }
            catch (TimeoutException)
            {
                return new StandaloneSvgResult(null, "", TimedOut: true, useFormat, rejected);
            }

            if (exit != 0 || !File.Exists(pdfPath))
                return new StandaloneSvgResult(null, log, TimedOut: false, useFormat, rejected);

            try
            {
                await RunProcessAsync("pdftocairo", $"-svg -f 1 -l 1 {pdfPath} {svgPath}", tmpDir, 15, ct);
            }
            catch (TimeoutException)
            {
                return new StandaloneSvgResult(null, log, TimedOut: true, useFormat, rejected);
            }
            if (!File.Exists(svgPath))
                throw new InvalidOperationException("SVG conversion failed (is pdftocairo installed?)");
            return new StandaloneSvgResult(await File.ReadAllBytesAsync(svgPath, ct), log, TimedOut: false, useFormat, rejected);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
            slot.Dispose();
        }
    }

    private static bool HasTexError(string log) =>
        log.StartsWith("! ", StringComparison.Ordinal) || log.Contains("\n! ", StringComparison.Ordinal);

    public async Task<bool> BuildFormatAsync(string preamble, string engine, string formatPath, int timeoutSeconds = 60, CancellationToken ct = default)
    {
        engine = ResolveEngine(engine);
        if (engine != "pdflatex") return false;
        Lilia.Engines.TexSafety.TexSourceGuard.ThrowIfUnsafe(preamble);

        var slot = await Lilia.Engines.CompileSlots.EnterAsync(ct);
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-fmt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var src = Path.Combine(tmpDir, "preamble.tex");
            // mylatexformat dumps everything up to \endofdump (or \begin{document}).
            await File.WriteAllTextAsync(src, preamble.TrimEnd() + "\n\\csname endofdump\\endcsname\n", ct);
            // A themed preamble loads lilia-theme.sty from beside it.
            Lilia.Engines.Themes.ThemeCatalog.StageIfUsed(preamble, tmpDir);
            int exit;
            try
            {
                (exit, _, _) = await RunProcessAsync(engine,
                    $"-ini -interaction=nonstopmode -halt-on-error --no-shell-escape -jobname=liliafmt \"&{engine}\" mylatexformat.ltx {src}",
                    tmpDir, timeoutSeconds, ct);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("[Tikz] building the precompiled format timed out");
                return false;
            }
            var built = Path.Combine(tmpDir, "liliafmt.fmt");
            if (exit != 0 || !File.Exists(built))
            {
                var log = Path.Combine(tmpDir, "liliafmt.log");
                _logger.LogWarning("[Tikz] could not build the precompiled format (exit {Exit}): {Log}", exit,
                    File.Exists(log) ? string.Join(" | ", (await File.ReadAllLinesAsync(log, ct)).Where(l => l.StartsWith("! ")).Take(3)) : "no log");
                return false;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(formatPath)!);
            var tmp = formatPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.Copy(built, tmp, overwrite: true);
            File.Move(tmp, formatPath + ".fmt", overwrite: true);
            return true;
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
            slot.Dispose();
        }
    }

    private async Task<byte[]> PdfToPngAsync(byte[] pdf, int dpi)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"lilia-png-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);

        try
        {
            var pdfPath = Path.Combine(tmpDir, "input.pdf");
            var outputPrefix = Path.Combine(tmpDir, "output");
            await File.WriteAllBytesAsync(pdfPath, pdf);

            await RunProcessAsync(
                "pdftoppm",
                $"-png -r {dpi} -singlefile {pdfPath} {outputPrefix}",
                tmpDir,
                10
            );

            var pngPath = outputPrefix + ".png";
            if (!File.Exists(pngPath))
                throw new InvalidOperationException("PNG conversion failed");

            return await File.ReadAllBytesAsync(pngPath);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    // One hardened launcher for every TeX process: shell escape off, scrubbed environment, optional other user.
    /// <summary>
    /// Why a compile failed, from its log. LaTeX that was stopped from outside (the server restarting mid-compile)
    /// writes no error, and the message was a bare "LaTeX compilation failed:" (the bot's #51, 11 Nov): it says so.
    /// </summary>
    private static async Task ThrowCompileFailureAsync(string logPath, string? source = null)
    {
        var logContent = File.Exists(logPath) ? await File.ReadAllTextAsync(logPath) : "";
        var errorLines = CompileErrorLines(logContent, source);
        if (errorLines.Count > 0) throw new LatexCompileException($"LaTeX compilation failed:\n{string.Join("\n", errorLines)}");
        throw new InvalidOperationException(InterruptedMessage);
    }

    /// <summary>
    /// Line <paramref name="lineNumber"/> (1-based) of the compiled source, when it lies between the Custom preamble's
    /// markers (RenderService.YourPreambleStart/End): the author's own text, shortened. Null anywhere else.
    /// </summary>
    internal static string? InYourPreamble(string[] sourceLines, int lineNumber)
    {
        var start = Array.FindIndex(sourceLines, l => l.TrimEnd() == Lilia.Engines.RenderService.YourPreambleStart);
        if (start < 0) return null;
        var end = Array.FindIndex(sourceLines, start + 1, l => l.TrimEnd() == Lilia.Engines.RenderService.YourPreambleEnd);
        var index = lineNumber - 1;
        if (index <= start || (end >= 0 && index >= end) || index >= sourceLines.Length) return null;
        var text = sourceLines[index].Trim();
        if (text.Length == 0) return null;
        return text.Length > 100 ? text[..100] + "…" : text;
    }

    /// <summary>The author's Custom preamble line that loads <paramref name="package"/>, shortened; null if none does.</summary>
    internal static string? YourPreambleLineLoading(string[] sourceLines, string package)
    {
        var start = Array.FindIndex(sourceLines, l => l.TrimEnd() == Lilia.Engines.RenderService.YourPreambleStart);
        if (start < 0) return null;
        var end = Array.FindIndex(sourceLines, start + 1, l => l.TrimEnd() == Lilia.Engines.RenderService.YourPreambleEnd);
        var loads = new System.Text.RegularExpressions.Regex(
            @"\\(usepackage|RequirePackage)\s*(\[[^\]]*\])?\s*\{[^}]*\b" + System.Text.RegularExpressions.Regex.Escape(package) + @"\b[^}]*\}");
        for (var i = start + 1; i < (end < 0 ? sourceLines.Length : end); i++)
        {
            var text = sourceLines[i].Trim();
            if (loads.IsMatch(text)) return text.Length > 100 ? text[..100] + "…" : text;
        }
        return null;
    }

    /// <summary>The last lines of a TeX log that say something (at most <paramref name="lines"/>), for a failure with no "!" line.</summary>
    internal static string LogTail(string log, int lines = 4)
    {
        var kept = log.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(lines).ToList();
        return kept.Count == 0 ? "(LaTeX wrote no log)" : string.Join("\n", kept);
    }

    internal const string InterruptedMessage =
        "LaTeX compilation failed: the compile was interrupted before LaTeX finished (the server may have restarted). Try again.";

    /// <summary>
    /// The log's errors, each with the source line LaTeX names after it ("l.12 \usepackage{isodate}"), which
    /// is what says where (the launch bot's TeX Stack Exchange run, 14 Nov 2026: the preview showed only
    /// "PDF compilation failed"). At most four errors; the first is the one that matters.
    /// <para>With the <paramref name="source"/> compiled, a line in the author's Custom preamble says so and quotes it:
    /// "l.401" is a line of the generated .tex, which the author never sees (the bot's #100 retest, 15 Nov).</para>
    /// </summary>
    internal static List<string> CompileErrorLines(string log, string? source = null)
    {
        var sourceLines = source?.Replace("\r\n", "\n").Split('\n');
        // The missing package's name: LaTeX follows "File `x.sty' not found" with "! Emergency stop.", and the
        // "l.<n>" line comes after that second error.
        string? missingPackage = null;
        var lines = log.Replace("\r\n", "\n").Split('\n');
        var result = new List<string>();
        var errors = 0;
        for (var i = 0; i < lines.Length && errors < 4; i++)
        {
            var line = lines[i].TrimEnd();
            if (!(line.StartsWith('!') || line.Contains("Error"))) continue;
            if (result.Contains(line)) continue;
            result.Add(line);
            errors++;
            var missingFile = System.Text.RegularExpressions.Regex.Match(line, @"File `([^']+)\.(sty|cls)' not found");
            if (missingFile.Success) missingPackage = missingFile.Groups[1].Value;
            if (!line.StartsWith('!')) continue;
            // The "l.<n> …" line follows within a few lines (after help text such as "Type X to quit").
            for (var j = i + 1; j < Math.Min(lines.Length, i + 15); j++)
            {
                if (lines[j].StartsWith('!')) break;
                if (System.Text.RegularExpressions.Regex.IsMatch(lines[j], @"^l\.\d+ "))
                {
                    var at = lines[j].TrimEnd();
                    at = at.Length > 160 ? at[..160] + "…" : at;
                    // A missing package is reported where LaTeX stopped reading (the line after it, often past the
                    // preamble): the author's line that loads it says where. Any other error: the line LaTeX names.
                    if (sourceLines is not null
                        && ((missingPackage is not null ? YourPreambleLineLoading(sourceLines, missingPackage) : null)
                            ?? (int.TryParse(System.Text.RegularExpressions.Regex.Match(at, @"^l\.(\d+)").Groups[1].Value, out var n)
                                ? InYourPreamble(sourceLines, n) : null)) is { } yours)
                        at += $"  ← your Custom preamble: {yours}";
                    result.Add(at);
                    i = j;
                    break;
                }
            }
        }
        return result;
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        string command, string arguments, string workingDir, int timeoutSeconds, CancellationToken ct = default) =>
        Lilia.Engines.TexSafety.TexProcessRunner.RunAsync(command, arguments, workingDir, timeoutSeconds,
            Lilia.Engines.CompileSlots.With(ct));
}
