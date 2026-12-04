using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>A picture for the book: its bytes, media type, and the height it should print at (em) for inline maths.</summary>
public sealed record EpubV2Picture(byte[] Data, string MediaType, double? HeightEm = null)
{
    public string DataUri => $"data:{MediaType};base64,{Convert.ToBase64String(Data)}";

    private static readonly Regex SvgWidth = new(@"<svg\b[^>]*?\swidth=['""](?<w>[0-9.]+)(?<unit>pt|px)?['""]", RegexOptions.Compiled);

    /// <summary>
    /// A drawn picture's width in em, as it prints in the PDF (4 Dec 2026, the comparison's fix 5): the TikZ compile's
    /// SVG gives its size in TeX points without a unit, which a reader takes as pixels, so a 6 cm picture showed at
    /// 75% and its labels were too small on a phone. The picture is drawn on 10 pt text, so 10 pt is 1 em: its labels
    /// print at the size of the text around them. Null for a picture that isn't an SVG or names no width.
    /// </summary>
    public double? WidthEm
    {
        get
        {
            if (MediaType != "image/svg+xml") return null;
            var head = Encoding.UTF8.GetString(Data, 0, Math.Min(Data.Length, 2048));
            if (SvgWidth.Match(head) is not { Success: true } m
                || !double.TryParse(m.Groups["w"].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w)
                || w <= 0) return null;
            var pt = m.Groups["unit"].Value == "px" ? w * 0.75 : w;
            return Math.Round(pt / 10, 2);
        }
    }
}

/// <summary>A picture, or why there is none. <see cref="Transient"/>: not the source's fault (the line of compiles was
/// full, a timeout, the budget): the fragment is then not cached, so the next export tries again.</summary>
public sealed record EpubV2PictureResult(EpubV2Picture? Picture, string? Error = null, bool Transient = false)
{
    public static EpubV2PictureResult Failed(string error, bool transient = false) => new(null, error, transient);

    /// <summary>The export's time for pictures ran out (<c>EpubExport:PictureSeconds</c>): passing, so the next export tries again.</summary>
    public const string TimeUpMessage = "the export's time for pictures ran out";
    public static EpubV2PictureResult TimeUp => new(null, TimeUpMessage, true);
    public bool IsTimeUp => Picture is null && Error == TimeUpMessage;
}

/// <summary>
/// Pictures made by Lilia's own LaTeX pipeline for what the book can't write as text (EPUB v2 export, piece 2):
/// a formula KaTeX can't turn into MathML (or any non-trivial formula in EPUB 2, which has no MathML), a TikZ figure,
/// raw LaTeX in an embed block.
/// </summary>
public interface IEpubV2PictureRenderer
{
    /// <summary>A formula as SVG (<paramref name="png"/> false) or as a 200 dpi PNG, with the document's macros it uses.</summary>
    Task<EpubV2PictureResult> MathAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default);

    /// <summary>A TikZ picture or a piece of raw LaTeX, drawn as SVG in its document's setup (packages, preamble, engine).</summary>
    Task<EpubV2PictureResult> LatexAsync(EpubV2SourceDocument doc, string source, CancellationToken ct = default);

    /// <summary>
    /// Many formulas at once, in order (3 Dec 2026: the export's pre-pass collects a book's formulas KaTeX refuses and
    /// asks for them together). By default one after the other; Lilia's LaTeX renderer draws them in a few compiles.
    /// </summary>
    async Task<IReadOnlyList<EpubV2PictureResult>> MathManyAsync(IReadOnlyList<(string Tex, bool Display)> formulas,
        IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default)
    {
        var results = new List<EpubV2PictureResult>(formulas.Count);
        foreach (var (tex, display) in formulas) results.Add(await MathAsync(tex, display, macros, png, ct));
        return results;
    }

    /// <summary>
    /// Many raw-LaTeX pictures at once, in order (4 Dec 2026: a book's embed blocks, gathered by the pre-pass). By
    /// default one after the other; Lilia's LaTeX renderer draws them in a few compiles.
    /// </summary>
    async Task<IReadOnlyList<EpubV2PictureResult>> LatexManyAsync(EpubV2SourceDocument doc, IReadOnlyList<string> sources, CancellationToken ct = default)
    {
        var results = new List<EpubV2PictureResult>(sources.Count);
        foreach (var source in sources) results.Add(await LatexAsync(doc, source, ct));
        return results;
    }
}

/// <summary>
/// The pictures, made by routes Lilia already has, never a new one (piece 2, 3 Dec 2026):
/// <list type="bullet">
/// <item><b>Maths:</b> <see cref="ILaTeXRenderService.RenderToSvgAsync"/> (latex then dvisvgm, the route
/// <c>/api/latex/render/svg</c> uses) or <see cref="ILaTeXRenderService.RenderBlockToPngAsync"/> at 200 dpi (the Word
/// export's equation picture, <c>LaTeXEquationImageRenderer</c>). Both go through <c>TexSourceGuard</c>, the TeX process
/// runner (no shell escape, scrubbed environment, the bubblewrap sandbox when it is on) and a compile slot
/// (<c>CompileSlots</c>, the person's share included).</item>
/// <item><b>TikZ and raw LaTeX:</b> <see cref="ITikzFigureService.ProposalAsync"/>, the TikZ figures' own compile
/// (standalone document with the document's packages and preamble, precompiled format, disk cache by source,
/// <c>pdftocairo -svg</c>, the same guard, sandbox and slots). The proposal path is the one that records nothing on the
/// document (no block validation, no "last good" drawing): an export must not change the document.</item>
/// </list>
///
/// <para><b>Many at once</b> (4 Dec 2026, the tester's book: 188 raw-LaTeX blocks and about 800 formulas in EPUB 2). Both
/// kinds are drawn in batches, one page each, through <see cref="ILaTeXRenderService.RenderPagesAsync"/>: one compile
/// that doesn't stop at the first error. A batch TeX refuses names the pictures it refused (the log's line numbers): those
/// are dropped with their reason and the rest drawn again, instead of halving the batch down to each bad formula. A
/// raw-LaTeX picture gets the document's own definitions it needs (<see cref="EpubV2PicturePreamble"/>), not the whole
/// preamble; a TikZ one keeps the TikZ figures' own route and cache.</para>
///
/// <para>Every picture, and every lasting refusal, is kept by <see cref="EpubV2PictureCache"/> (memory, then the
/// person's Redis store), so a second export draws nothing it has drawn before.</para>
/// </summary>
public sealed class EpubV2LatexPictures : IEpubV2PictureRenderer
{
    private static readonly Regex MacroName = new(@"^\\[A-Za-z]+$", RegexOptions.Compiled);
    private static readonly Regex SvgHeight = new(@"<svg\b[^>]*?\sheight=['""]([0-9.]+)pt['""]", RegexOptions.Compiled);
    /// <summary>Raw LaTeX that draws with TikZ (or names a theme colour): the TikZ figures' own route, with its libraries and cache.</summary>
    private static readonly Regex TikzLike = new(@"\\begin\s*\{(?:tikzpicture|tikzcd|axis|semilogxaxis|semilogyaxis|loglogaxis|polaraxis|circuitikz|forest|pgfpicture)\}|\\tikz\b|\\(?:usetikzlibrary|tikzset|pgfplotsset)\b", RegexOptions.Compiled);

    private readonly ILaTeXRenderService _latex;
    private readonly ITikzFigureService _tikz;
    private readonly ILogger<EpubV2LatexPictures> _logger;
    private readonly EpubV2PictureCache _cache;

    public EpubV2LatexPictures(ILaTeXRenderService latex, ITikzFigureService tikz, ILogger<EpubV2LatexPictures> logger, EpubV2PictureCache? cache = null)
    {
        _latex = latex;
        _tikz = tikz;
        _logger = logger;
        _cache = cache ?? EpubV2PictureCache.MemoryOnly;
    }

    /// <summary>Formulas per compile in <see cref="MathManyAsync"/>: a compile of 100 formulas and its PNGs take about 2.5 s.</summary>
    internal const int BatchSize = 100;
    /// <summary>Raw-LaTeX pictures per compile in <see cref="LatexManyAsync"/> (each is a larger page than a formula).</summary>
    internal const int LatexBatchSize = 50;
    /// <summary>Compiles one batch may take to drop what TeX refuses and draw the rest (and to leave out a definition that breaks).</summary>
    internal const int MaxRounds = 4;

    private static string MathKey(string tex, bool display, string definitions, bool png) =>
        EpubV2PictureCache.Key(png ? "math-png" : "math-svg", (display ? "D:" : "I:") + tex, definitions, "");

    public async Task<EpubV2PictureResult> MathAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default)
    {
        tex = tex.Trim();
        if (tex.Length == 0) return EpubV2PictureResult.Failed("empty formula");
        var definitions = MacroDefinitions(tex, macros);
        var key = MathKey(tex, display, definitions, png);
        if (await _cache.GetAsync(key, ct) is { } cached) return cached;
        try
        {
            EpubV2Picture picture;
            if (png)
            {
                var wrapped = display ? $"\\[{tex}\\]" : $"${tex}$";
                var bytes = await _latex.RenderBlockToPngAsync(wrapped, definitions.Length > 0 ? definitions : null, dpi: 200);
                if (bytes is not { Length: > 0 }) return EpubV2PictureResult.Failed("the formula did not compile");
                picture = PngPicture(bytes);
            }
            else
            {
                // The SVG route wraps the formula itself; the macros it uses are defined inside the formula's group.
                var svg = await _latex.RenderToSvgAsync(definitions + tex, display);
                if (string.IsNullOrWhiteSpace(svg)) return EpubV2PictureResult.Failed("the formula did not compile");
                picture = SvgPicture(svg);
            }
            var result = new EpubV2PictureResult(picture);
            await _cache.SetAsync(key, result, ct);
            return result;
        }
        catch (Lilia.Engines.CompileBusyException ex)
        {
            return EpubV2PictureResult.Failed(ex.Message, transient: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return EpubV2PictureResult.Failed("the formula's compile timed out", transient: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A formula LaTeX refuses too (or an unsafe command the guard stops) stays as text with a warning.
            _logger.LogInformation("[EpubV2] a formula picture failed: {Error}", ex.GetType().Name);
            return EpubV2PictureResult.Failed("the formula did not compile with LaTeX either");
        }
    }

    /// <summary>
    /// The formulas in compiles of up to <see cref="BatchSize"/>, one page each. What TeX refuses is found in the log
    /// and dropped with its reason, and the rest drawn again (4 Dec 2026; before, a failed compile was split in two
    /// again and again, about log₂(60) compiles per bad formula). Only a failure the log can't place (the preamble's
    /// macros, a fatal error) still splits the batch.
    /// </summary>
    public async Task<IReadOnlyList<EpubV2PictureResult>> MathManyAsync(IReadOnlyList<(string Tex, bool Display)> formulas,
        IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default)
    {
        var results = new EpubV2PictureResult?[formulas.Count];
        var keys = new string[formulas.Count];
        var todo = new List<int>();
        for (var i = 0; i < formulas.Count; i++)
        {
            var tex = formulas[i].Tex.Trim();
            if (tex.Length == 0) { results[i] = EpubV2PictureResult.Failed("empty formula"); continue; }
            keys[i] = MathKey(tex, formulas[i].Display, MacroDefinitions(tex, macros), png);
            if (await _cache.GetAsync(keys[i], ct) is { } cached) results[i] = cached;
            else if (Lilia.Engines.TexSafety.TexSourceGuard.Violation(tex) is { } unsafeWhy) results[i] = EpubV2PictureResult.Failed(unsafeWhy);
            else todo.Add(i);
        }
        foreach (var chunk in todo.Chunk(BatchSize))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                await DrawMathAsync(chunk, formulas, keys, macros, png, results, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
        // What the export's time for pictures (the caller's token) left undrawn says so.
        return results.Select(r => r ?? (ct.IsCancellationRequested ? EpubV2PictureResult.TimeUp : EpubV2PictureResult.Failed("the formula did not compile"))).ToList();
    }

    private async Task DrawMathAsync(IReadOnlyList<int> indexes, IReadOnlyList<(string Tex, bool Display)> formulas, string[] keys,
        IReadOnlyDictionary<string, string> macros, bool png, EpubV2PictureResult?[] results, CancellationToken ct)
    {
        if (indexes.Count == 1)
        {
            var (tex, display) = formulas[indexes[0]];
            results[indexes[0]] = await MathAsync(tex, display, macros, png, ct);
            return;
        }
        var texts = indexes.Select(i => formulas[i].Tex.Trim()).ToList();
        var definitions = MacroDefinitions(string.Join(" ", texts), macros);
        var head = LaTeXRenderService.FormulaPagesHead(definitions);
        var items = indexes.Select((i, k) => formulas[i].Display ? $"$\\displaystyle {texts[k]}$" : $"${texts[k]}$").ToList();
        var (outcomes, _) = await DrawPagesAsync(items.Count,
            sub => _latex.RenderPagesAsync(head, sub.Select(k => items[k]).ToList(), png ? TexPageOutput.PdfPng : TexPageOutput.DviSvg, ct: ct),
            null, ct);
        var unknown = new List<int>();
        for (var k = 0; k < indexes.Count; k++)
        {
            var i = indexes[k];
            switch (outcomes[k])
            {
                case null: unknown.Add(i); break;
                case { Page: { } page }:
                    results[i] = new EpubV2PictureResult(png ? PngPicture(page) : SvgPicture(Encoding.UTF8.GetString(page)));
                    await _cache.SetAsync(keys[i], results[i]!, ct);
                    break;
                case { Transient: true } t: results[i] = EpubV2PictureResult.Failed(t.Reason, transient: true); break;
                case { } refused:
                    results[i] = EpubV2PictureResult.Failed($"the formula did not compile with LaTeX either ({Short(refused.Reason)})");
                    await _cache.SetAsync(keys[i], results[i]!, ct);
                    break;
            }
        }
        if (unknown.Count == 0) return;
        _logger.LogInformation("[EpubV2] a compile of {Count} formulas failed where the log doesn't say: split in two", unknown.Count);
        if (unknown.Count < indexes.Count) { await DrawMathAsync(unknown, formulas, keys, macros, png, results, ct); return; }
        var half = unknown.Count / 2;
        await DrawMathAsync(unknown.Take(half).ToList(), formulas, keys, macros, png, results, ct);
        await DrawMathAsync(unknown.Skip(half).ToList(), formulas, keys, macros, png, results, ct);
    }

    /// <summary>One picture's end in a batch: its page, or why not (<see cref="Transient"/>: not the picture's fault).</summary>
    private sealed record PageOutcome(byte[]? Page, string Reason, bool Transient, TexPageError? Error = null, TexPagesResult? From = null, int Position = -1);

    /// <summary>
    /// A batch: compiled once; the pictures TeX refused (by the log's lines) are dropped with their reason and the rest
    /// compiled again, up to <see cref="MaxRounds"/> compiles. An error outside every picture (the preamble) goes to
    /// <paramref name="fixHead"/>, which may leave a definition out and ask for another round. A null outcome: the log
    /// couldn't place the failure; the second value says what TeX said last.
    /// </summary>
    private static async Task<(PageOutcome?[] Outcomes, string? LastError)> DrawPagesAsync(int count,
        Func<IReadOnlyList<int>, Task<TexPagesResult>> compile, Func<TexPageError, bool>? fixHead, CancellationToken ct)
    {
        var outcomes = new PageOutcome?[count];
        var pending = Enumerable.Range(0, count).ToList();
        string? last = null;
        for (var round = 0; round < MaxRounds && pending.Count > 0; round++)
        {
            ct.ThrowIfCancellationRequested();
            TexPagesResult r;
            try
            {
                r = await compile(pending);
            }
            catch (Lilia.Engines.CompileBusyException ex)
            {
                foreach (var k in pending) outcomes[k] = new PageOutcome(null, ex.Message, true);
                return (outcomes, ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                // The pages came out, but not one per picture: nothing to place.
                return (outcomes, ex.Message);
            }
            if (r.Pages is { } pages)
            {
                for (var k = 0; k < pending.Count; k++) outcomes[pending[k]] = new PageOutcome(pages[k], "", false);
                return (outcomes, null);
            }
            if (r.TimedOut)
            {
                foreach (var k in pending) outcomes[k] = new PageOutcome(null, "the pictures' compile timed out", true);
                return (outcomes, "timed out");
            }
            last = r.Errors.FirstOrDefault()?.Message;
            var refused = r.Errors.Where(e => e.Item >= 0 && e.Item < pending.Count).GroupBy(e => e.Item).ToList();
            if (refused.Count == 0)
            {
                // Outside every picture: a definition the batch was given, or a fatal error.
                if (fixHead is not null && r.Errors.Where(e => e.Item < 0).ToList() is { Count: > 0 } outside && outside.Select(fixHead).ToList().Any(fixedOne => fixedOne))
                    continue;
                return (outcomes, last);
            }
            foreach (var g in refused)
                outcomes[pending[g.Key]] = new PageOutcome(null, g.First().Message, false, g.First(), r, g.Key);
            var dropped = refused.Select(g => g.Key).ToHashSet();
            pending = pending.Where((_, k) => !dropped.Contains(k)).ToList();
        }
        return (outcomes, last);
    }

    private static string Short(string s) => s.Length <= 100 ? s : s[..97] + "...";

    /// <summary>A 200 dpi PNG with its height in em (1em of 10 pt at 200 dpi is 27.8 px).</summary>
    private static EpubV2Picture PngPicture(byte[] bytes) =>
        new(bytes, "image/png", PngHeight(bytes) is { } h ? Math.Round(h / 27.78, 2) : null);

    /// <summary>dvisvgm's SVG (it ran with --zoom=1.4 on 10 pt text) with its height in em.</summary>
    private static EpubV2Picture SvgPicture(string svg)
    {
        if (svg.StartsWith("<?xml", StringComparison.Ordinal) && svg.IndexOf("?>", StringComparison.Ordinal) is var idx and > 0) svg = svg[(idx + 2)..].TrimStart();
        double? em = SvgHeight.Match(svg) is { Success: true } m && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var pt) ? Math.Round(pt / 1.4 / 10, 2) : null;
        return new EpubV2Picture(Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + svg), "image/svg+xml", em);
    }

    public async Task<EpubV2PictureResult> LatexAsync(EpubV2SourceDocument doc, string source, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(source)) return EpubV2PictureResult.Failed("no source");
        var document = new Document
        {
            Id = doc.Id, OwnerId = doc.OwnerId ?? "", Title = doc.Title, LatexEngine = doc.LatexEngine ?? "pdflatex", LatexPackages = doc.LatexPackages,
            LatexDocumentClass = doc.LatexDocumentClass, Look = doc.Look, CustomPreamble = doc.CustomPreamble,
        };
        // The document's figure colours (no chapter colour: the export doesn't load the whole outline for it).
        var theme = TikzFigureThemes.From(document, null).For(Guid.Empty);
        try
        {
            var result = await _tikz.ProposalAsync(document, source, doc.BudgetKey, theme, null, ct);
            if (result.Svg is { Length: > 0 } svg) return new EpubV2PictureResult(new EpubV2Picture(svg, "image/svg+xml"));
            var error = result.Error;
            return EpubV2PictureResult.Failed(error is null ? "the picture did not draw" : TikzErrors.Describe(error), transient: error is { Kind: not "tex" });
        }
        catch (Lilia.Engines.CompileBusyException ex)
        {
            return EpubV2PictureResult.Failed(ex.Message, transient: true);
        }
    }

    /// <summary>
    /// Raw LaTeX in batches (4 Dec 2026): each picture a page of one standalone document holding the document's
    /// packages and the definitions the batch's pictures use (<see cref="EpubV2PicturePreamble"/>), compiled with the
    /// document's engine, each page turned into an SVG as a TikZ figure's is. A definition that breaks the compile is left
    /// out and the batch compiled again. TikZ keeps its own route (<see cref="LatexAsync"/>), one at a time.
    /// </summary>
    public async Task<IReadOnlyList<EpubV2PictureResult>> LatexManyAsync(EpubV2SourceDocument doc, IReadOnlyList<string> sources, CancellationToken ct = default)
    {
        var results = new EpubV2PictureResult?[sources.Count];
        var keys = new string[sources.Count];
        var preamble = EpubV2PicturePreamble.Parse(doc.CustomPreamble);
        var setup = LatexSetup(doc);
        var todo = new List<int>();
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (string.IsNullOrWhiteSpace(source)) { results[i] = EpubV2PictureResult.Failed("no source"); continue; }
            if (TikzLike.IsMatch(source) || Lilia.Engines.Themes.FigureColours.Uses(source))
            {
                try
                {
                    results[i] = ct.IsCancellationRequested ? EpubV2PictureResult.TimeUp : await LatexAsync(doc, source, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    results[i] = EpubV2PictureResult.TimeUp;
                }
                continue;
            }
            keys[i] = EpubV2PictureCache.Key("latex", source, preamble.For(new[] { source }), setup);
            if (await _cache.GetAsync(keys[i], ct) is { } cached) results[i] = cached;
            else if (Lilia.Engines.TexSafety.TexSourceGuard.Violation(source) is { } unsafeWhy) results[i] = EpubV2PictureResult.Failed(unsafeWhy);
            else todo.Add(i);
        }
        foreach (var chunk in todo.Chunk(LatexBatchSize))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                await DrawLatexAsync(doc, preamble, setup, chunk, sources, keys, results, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
        return results.Select(r => r ?? (ct.IsCancellationRequested ? EpubV2PictureResult.TimeUp : EpubV2PictureResult.Failed("the picture did not draw"))).ToList();
    }

    private async Task DrawLatexAsync(EpubV2SourceDocument doc, EpubV2PicturePreamble preamble, string setup, IReadOnlyList<int> indexes,
        IReadOnlyList<string> sources, string[] keys, EpubV2PictureResult?[] results, CancellationToken ct)
    {
        var items = indexes.Select(i => sources[i]).ToList();
        var needed = preamble.Needed(items).ToList();
        var left = new HashSet<EpubV2PicturePreamble.Statement>();
        // Where each definition sits in the head, to leave out one TeX refuses.
        var placed = new List<(EpubV2PicturePreamble.Statement Statement, int Start, int End)>();
        string Head()
        {
            var (head, at) = LatexHead(doc, setup, needed.Where(s => !left.Contains(s)).ToList());
            placed = at;
            return head;
        }
        bool LeaveOut(TexPageError e)
        {
            var hit = placed.FirstOrDefault(p => e.Line >= p.Start && e.Line <= p.End);
            if (hit.Statement is null || !left.Add(hit.Statement)) return false;
            _logger.LogInformation("[EpubV2] a definition the pictures were given doesn't compile alone ({Error}): left out", e.Message);
            return true;
        }
        var (outcomes, last) = await DrawPagesAsync(items.Count,
            sub => _latex.RenderPagesAsync(Head(), sub.Select(k => items[k]).ToList(), TexPageOutput.PdfSvg, doc.LatexEngine ?? "pdflatex", ct: ct),
            LeaveOut, ct);
        var unknown = new List<int>();
        for (var k = 0; k < indexes.Count; k++)
        {
            var i = indexes[k];
            switch (outcomes[k])
            {
                case null: unknown.Add(i); break;
                case { Page: { } page }:
                    results[i] = new EpubV2PictureResult(new EpubV2Picture(page, "image/svg+xml"));
                    if (left.Count == 0) await _cache.SetAsync(keys[i], results[i]!, ct);
                    break;
                case { Transient: true } t: results[i] = EpubV2PictureResult.Failed(t.Reason, transient: true); break;
                case { } refused:
                    results[i] = EpubV2PictureResult.Failed(Describe(refused, items[k]));
                    if (left.Count == 0) await _cache.SetAsync(keys[i], results[i]!, ct);
                    break;
            }
        }
        if (unknown.Count == 0) return;
        if (unknown.Count == 1 || unknown.Count == indexes.Count && indexes.Count == 1)
        {
            foreach (var i in unknown) results[i] = EpubV2PictureResult.Failed(last is null ? "the picture did not draw" : $"TeX stopped: {Short(last)}");
            return;
        }
        _logger.LogInformation("[EpubV2] a compile of {Count} LaTeX pictures failed where the log doesn't say: split in two", unknown.Count);
        if (unknown.Count < indexes.Count) { await DrawLatexAsync(doc, preamble, setup, unknown, sources, keys, results, ct); return; }
        var half = unknown.Count / 2;
        await DrawLatexAsync(doc, preamble, setup, unknown.Take(half).ToList(), sources, keys, results, ct);
        await DrawLatexAsync(doc, preamble, setup, unknown.Skip(half).ToList(), sources, keys, results, ct);
    }

    private static readonly Regex LastCommand = new(@"(\\[A-Za-z@]+)\s*$", RegexOptions.Compiled);

    /// <summary>
    /// A refused picture's reason, by its own lines ("line 2: Undefined control sequence \foo."). When the undefined
    /// command is inside one of the document's macros, TeX's first context line ends with it, not the source line
    /// (<c>\flushpage ->\clearpage \fancyhf</c>): that one is named.
    /// </summary>
    private static string Describe(PageOutcome refused, string source)
    {
        if (refused.Error is not { } e || refused.From is not { } from || refused.Position < 0 || refused.Position >= from.ItemStartLines.Count)
            return refused.Reason;
        var first = from.ItemStartLines[refused.Position] + 1;
        if (e.Message.StartsWith(@"Incomplete \if", StringComparison.Ordinal))
            return $"line {Math.Max(1, e.Line - first + 1)}: an \\if… is never closed (no \\fi), so everything after it was skipped";
        // The picture's source starts on the line after its \begin{liliapage}.
        var err = TikzErrors.FromLog(e.Log, source.Replace("\r\n", "\n"), first);
        var message = err.Message;
        var context = e.Log.Split('\n').Skip(1).FirstOrDefault() ?? "";
        if (message.StartsWith("Undefined control sequence", StringComparison.Ordinal) && !context.StartsWith("l.", StringComparison.Ordinal)
            && LastCommand.Match(context) is { Success: true } inner)
            message = $"Undefined control sequence {inner.Groups[1].Value}.";
        return err.Line is { } line ? $"line {line}: {message}" : message;
    }

    /// <summary>
    /// The raw-LaTeX pictures' setup, everything but the definitions: the TikZ figures' standalone (border, varwidth),
    /// the fonts and maths, the document's own packages a picture can use, Lilia's Unicode list, and plain stand-ins for
    /// hyperref's and fancyhdr's commands (a picture has no links or running heads; the book's own macros call
    /// <c>\phantomsection</c>, <c>\pdfbookmark</c>, <c>\fancyhf</c>).
    /// </summary>
    internal static string LatexSetup(EpubV2SourceDocument doc)
    {
        var engine = (doc.LatexEngine ?? "").Trim().ToLowerInvariant() is "xelatex" or "lualatex" ? doc.LatexEngine!.Trim().ToLowerInvariant() : "pdflatex";
        var sb = new StringBuilder();
        sb.Append(@"\PassOptionsToPackage{dvipsnames,svgnames,table}{xcolor}").Append('\n');
        sb.Append(@"\documentclass[border=2pt,varwidth,multi=").Append(TexPages.Environment).Append("]{standalone}\n");
        if (engine == "pdflatex") sb.Append(@"\usepackage[utf8]{inputenc}").Append('\n').Append(@"\usepackage[T1]{fontenc}").Append('\n');
        sb.Append(@"\usepackage{lmodern}").Append('\n');
        sb.Append(@"\usepackage{amsmath,amssymb,amsfonts}").Append('\n');
        sb.Append(@"\usepackage{xcolor}").Append('\n');
        sb.Append(@"\usepackage{graphicx}").Append('\n');
        if (!string.IsNullOrWhiteSpace(doc.LatexPackages))
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(doc.LatexPackages);
                if (json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var pkg in json.RootElement.EnumerateArray())
                    {
                        if (pkg.ValueKind != System.Text.Json.JsonValueKind.Object || !pkg.TryGetProperty("name", out var n) || n.GetString() is not { Length: > 0 } raw) continue;
                        var name = raw.Trim();
                        if (TikzFigureService.NotForPictures(name) || !Regex.IsMatch(name, @"^[A-Za-z0-9\-_.]+$")) continue;
                        if (engine == "pdflatex" && TikzFigureService.UnicodeEngineOnly.Contains(name)) continue;
                        var options = pkg.TryGetProperty("options", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.String ? o.GetString() : null;
                        var load = string.IsNullOrWhiteSpace(options) ? $@"\usepackage{{{name}}}" : $@"\usepackage[{options}]{{{name}}}";
                        sb.Append($@"\IfFileExists{{{name}.sty}}{{{load}}}{{}}").Append('\n');
                    }
            }
            catch (System.Text.Json.JsonException) { /* unreadable: none */ }
        }
        sb.Append(Lilia.Engines.LaTeXPreamble.UnicodeShims.Trim()).Append('\n');
        sb.Append(LinkStandIns);
        sb.Append("% engine: ").Append(engine).Append('\n');
        return sb.ToString();
    }

    private const string LinkStandIns = @"\providecommand{\phantomsection}{}
\providecommand{\pdfbookmark}[3][]{}
\providecommand{\hyperref}[2][]{#2}
\providecommand{\hyperlink}[2]{#2}
\providecommand{\hypertarget}[2]{#2}
\providecommand{\href}[2]{#2}
\providecommand{\url}[1]{\texttt{#1}}
\providecommand{\nolinkurl}[1]{\texttt{#1}}
\providecommand{\texorpdfstring}[2]{#1}
\providecommand{\hypersetup}[1]{}
\providecommand{\fancyhf}[1]{}
\providecommand{\fancyhead}[2][]{}
\providecommand{\fancyfoot}[2][]{}
\providecommand{\fancypagestyle}[2]{}
";

    /// <summary>The head: the setup, then the definitions (and the lines each one sits on), then the page's own settings.</summary>
    private static (string Head, List<(EpubV2PicturePreamble.Statement, int, int)> Placed) LatexHead(EpubV2SourceDocument doc, string setup,
        IReadOnlyList<EpubV2PicturePreamble.Statement> definitions)
    {
        var sb = new StringBuilder(setup);
        var placed = new List<(EpubV2PicturePreamble.Statement, int, int)>();
        var line = setup.Count(c => c == '\n') + 1;
        var at = false;
        foreach (var s in definitions)
        {
            if (s.AtLetter != at)
            {
                sb.Append(s.AtLetter ? @"\makeatletter" : @"\makeatother").Append('\n');
                at = s.AtLetter;
                line++;
            }
            var lines = s.Output.Count(c => c == '\n') + 1;
            placed.Add((s, line, line + lines - 1));
            sb.Append(s.Output).Append('\n');
            line += lines;
        }
        if (at) sb.Append(@"\makeatother").Append('\n');
        sb.Append(@"\setlength{\parindent}{0pt}").Append('\n');
        return (sb.ToString(), placed);
    }

    /// <summary>
    /// <c>\providecommand</c> lines for the document's macros the formula uses (and the macros those use), so the
    /// picture reads the formula as the editor does. <c>\providecommand</c>: a name LaTeX already has keeps its meaning.
    /// </summary>
    internal static string MacroDefinitions(string tex, IReadOnlyDictionary<string, string> macros)
    {
        var used = new List<(string Name, string Body)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var text = tex;
        for (var round = 0; round < 4; round++)
        {
            var added = false;
            foreach (var (name, body) in macros)
            {
                if (seen.Contains(name) || !MacroName.IsMatch(name)) continue;
                if (!Regex.IsMatch(text, Regex.Escape(name) + @"(?![A-Za-z])")) continue;
                seen.Add(name);
                used.Add((name, body));
                text += " " + body;
                added = true;
            }
            if (!added) break;
        }
        var sb = new StringBuilder();
        foreach (var (name, body) in used)
        {
            var args = Regex.Matches(body, @"#([1-9])").Select(m => m.Groups[1].Value[0] - '0').DefaultIfEmpty(0).Max();
            sb.Append(@"\providecommand{").Append(name).Append('}');
            if (args > 0) sb.Append('[').Append(args).Append(']');
            sb.Append('{').Append(body).Append("}\n");
        }
        return sb.ToString();
    }

    /// <summary>A PNG's height in pixels, from its IHDR chunk.</summary>
    internal static int? PngHeight(byte[] png) =>
        png.Length >= 24 && png[12] == 'I' && png[13] == 'H' && png[14] == 'D' && png[15] == 'R'
            ? (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]
            : null;
}

/// <summary>
/// One export's pictures: the renderer, with a ceiling on how many pictures one export may ask for
/// (<c>EpubExport:MaxPictures</c>, 2,000 by default since 4 Dec 2026, when pictures came to be drawn in batches; 300
/// before) and a time (below). Past either, a formula stays as text with a warning.
///
/// <para><b>Gathered first</b> (3 Dec 2026, the big-book timeout: 20 formulas drawn one by one took 31 s). While
/// <see cref="Gathering"/> is on (the export's parallel pre-pass), a formula asked for is only noted and a TikZ or raw
/// LaTeX drawing is started in the background (two at a time); both answer "not yet" (a passing failure, so the
/// pre-pass's fragment isn't cached). <see cref="DrawGatheredAsync"/> then draws the noted formulas together
/// (<see cref="IEpubV2PictureRenderer.MathManyAsync"/>, a few compiles in all), and the writing pass finds every answer
/// here.</para>
///
/// <para><b>A time for pictures</b> (4 Dec 2026, the tester: a 261-block slice of the book in EPUB 2.0.1 was still
/// "making" after 8 minutes): <c>EpubExport:PictureSeconds</c> (60 by default) from the export's start. Past it no
/// compile starts and the one running is stopped; the pictures not drawn stay as text or placeholders, the export says
/// so in one warning (<see cref="Late"/>), and the next export draws them (what was drawn is kept,
/// <see cref="EpubV2PictureCache"/>).</para>
///
/// <para>Since 4 Dec 2026 an embed block's raw LaTeX is gathered too (<c>batch</c>), and drawn with the others in a few
/// compiles (<see cref="IEpubV2PictureRenderer.LatexManyAsync"/>); a TikZ figure still starts in the background.</para>
/// </summary>
public sealed class EpubV2PictureBudget
{
    private readonly IEpubV2PictureRenderer _renderer;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Tex, bool Display, bool Png), EpubV2PictureResult> _formulas = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Tex, bool Display, bool Png), byte> _wanted = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<EpubV2PictureResult>> _drawings = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, EpubV2PictureResult> _latex = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _wantedLatex = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _drawingSlots = new(2, 2);
    private EpubV2SourceDocument? _doc;
    private int _left;
    private int _made;
    private long _ticks;

    private readonly CancellationTokenSource _time = new();
    private int _late;

    public EpubV2PictureBudget(IEpubV2PictureRenderer renderer, int max, TimeSpan? time = null)
    {
        _renderer = renderer;
        _left = max;
        Time = time is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(60);
        _time.CancelAfter(Time);
    }

    /// <summary>The export's time for pictures (<c>EpubExport:PictureSeconds</c>).</summary>
    public TimeSpan Time { get; }

    /// <summary>Whether the time for pictures is over.</summary>
    public bool OutOfTime => _time.IsCancellationRequested;

    /// <summary>Pictures asked for and not drawn because the time for pictures ran out (each asked-for picture once per answer).</summary>
    public int Late => Volatile.Read(ref _late);

    public int Made => Volatile.Read(ref _made);

    /// <summary>The time spent in the pictures' compiles, summed (3 Dec 2026, the big-book timings).</summary>
    public long Milliseconds => (long)TimeSpan.FromTicks(Interlocked.Read(ref _ticks)).TotalMilliseconds;

    /// <summary>On during the export's pre-pass: requests are noted, not drawn (see the class summary).</summary>
    public bool Gathering { get; set; }

    private static EpubV2PictureResult NotYet => EpubV2PictureResult.Failed("gathered for drawing", transient: true);
    private static EpubV2PictureResult Spent => EpubV2PictureResult.Failed("this export has drawn as many pictures as it may (EpubExport:MaxPictures)", transient: true);

    public async Task<EpubV2PictureResult> MathAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, bool png)
    {
        if (_formulas.TryGetValue((tex, display, png), out var known)) return Count(known);
        if (Gathering)
        {
            _wanted.TryAdd((tex, display, png), 0);
            return NotYet;
        }
        if (OutOfTime) return Count(EpubV2PictureResult.TimeUp);
        if (Interlocked.Decrement(ref _left) < 0) return Spent;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        EpubV2PictureResult r;
        try
        {
            r = await _renderer.MathAsync(tex, display, macros, png, _time.Token);
        }
        catch (OperationCanceledException) when (OutOfTime)
        {
            r = EpubV2PictureResult.TimeUp;
        }
        Interlocked.Add(ref _ticks, System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks);
        _formulas.TryAdd((tex, display, png), r);
        return Count(r);
    }

    /// <summary>Draws every formula noted while gathering, together, within the ceiling.</summary>
    public async Task DrawGatheredAsync(IReadOnlyDictionary<string, string> macros, CancellationToken ct = default)
    {
        Gathering = false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _time.Token);
        var token = linked.Token;
        var wanted = _wanted.Keys.Where(k => !_formulas.ContainsKey(k)).ToList();
        _wanted.Clear();
        foreach (var group in wanted.GroupBy(w => w.Png))
        {
            var list = group.ToList();
            var allowed = Math.Max(0, Math.Min(list.Count, Interlocked.Add(ref _left, -list.Count) + list.Count));
            foreach (var over in list.Skip(allowed)) _formulas.TryAdd(over, Spent);
            if (allowed == 0) continue;
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            IReadOnlyList<EpubV2PictureResult> results;
            try
            {
                results = await _renderer.MathManyAsync(list.Take(allowed).Select(w => (w.Tex, w.Display)).ToList(), macros, group.Key, token);
            }
            catch (OperationCanceledException) when (OutOfTime && !ct.IsCancellationRequested)
            {
                results = Array.Empty<EpubV2PictureResult>();
            }
            Interlocked.Add(ref _ticks, System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks);
            for (var i = 0; i < allowed; i++) _formulas.TryAdd(list[i], i < results.Count ? results[i] : EpubV2PictureResult.TimeUp);
        }

        var sources = _wantedLatex.Keys.Where(s => !_latex.ContainsKey(s)).ToList();
        _wantedLatex.Clear();
        if (sources.Count == 0 || _doc is null) return;
        var begin = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var drawn = OutOfTime ? Array.Empty<EpubV2PictureResult>() : await _renderer.LatexManyAsync(_doc, sources, token);
            for (var i = 0; i < sources.Count; i++) _latex.TryAdd(sources[i], i < drawn.Count ? drawn[i] : EpubV2PictureResult.TimeUp);
        }
        catch (OperationCanceledException) when (OutOfTime && !ct.IsCancellationRequested)
        {
            foreach (var s in sources) _latex.TryAdd(s, EpubV2PictureResult.TimeUp);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var s in sources) _latex.TryAdd(s, EpubV2PictureResult.Failed($"the picture did not draw ({ex.GetType().Name})", transient: true));
        }
        Interlocked.Add(ref _ticks, System.Diagnostics.Stopwatch.GetElapsedTime(begin).Ticks);
    }

    /// <summary>
    /// A TikZ figure or raw LaTeX drawn as SVG. <paramref name="batch"/> (an embed block's raw LaTeX): while gathering, only
    /// noted, and drawn with the others by <see cref="DrawGatheredAsync"/>; otherwise started in the background at once.
    /// </summary>
    public async Task<EpubV2PictureResult> LatexAsync(EpubV2SourceDocument doc, string source, bool batch = false)
    {
        if (batch)
        {
            if (_latex.TryGetValue(source, out var known)) return Count(known);
            if (Gathering)
            {
                _doc ??= doc;
                if (_wantedLatex.TryAdd(source, 0) && Interlocked.Decrement(ref _left) < 0) _latex.TryAdd(source, Spent);
                return NotYet;
            }
            if (OutOfTime) return Count(EpubV2PictureResult.TimeUp);
            if (Interlocked.Decrement(ref _left) < 0) return Spent;
            var begin = System.Diagnostics.Stopwatch.GetTimestamp();
            EpubV2PictureResult one;
            try
            {
                one = (await _renderer.LatexManyAsync(doc, new[] { source }, _time.Token))[0];
            }
            catch (OperationCanceledException) when (OutOfTime)
            {
                one = EpubV2PictureResult.TimeUp;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                one = EpubV2PictureResult.Failed($"the picture did not draw ({ex.GetType().Name})", transient: true);
            }
            Interlocked.Add(ref _ticks, System.Diagnostics.Stopwatch.GetElapsedTime(begin).Ticks);
            _latex.TryAdd(source, one);
            return Count(one);
        }
        if (_drawings.TryGetValue(source, out var started)) return Count(await started);
        if (OutOfTime) return Count(EpubV2PictureResult.TimeUp);
        if (Interlocked.Decrement(ref _left) < 0) return Spent;
        var task = _drawings.GetOrAdd(source, s => DrawAsync(doc, s, background: Gathering));
        if (Gathering) return NotYet;
        return Count(await task);
    }

    private async Task<EpubV2PictureResult> DrawAsync(EpubV2SourceDocument doc, string source, bool background)
    {
        if (background) await _drawingSlots.WaitAsync();
        try
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            if (OutOfTime) return EpubV2PictureResult.TimeUp;
            var r = await _renderer.LatexAsync(doc, source, _time.Token);
            Interlocked.Add(ref _ticks, System.Diagnostics.Stopwatch.GetElapsedTime(start).Ticks);
            return r;
        }
        catch (OperationCanceledException) when (OutOfTime)
        {
            return EpubV2PictureResult.TimeUp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return EpubV2PictureResult.Failed($"the picture did not draw ({ex.GetType().Name})", transient: true);
        }
        finally
        {
            if (background) _drawingSlots.Release();
        }
    }

    private EpubV2PictureResult Count(EpubV2PictureResult r)
    {
        if (r.Picture is not null) Interlocked.Increment(ref _made);
        else if (r.IsTimeUp) Interlocked.Increment(ref _late);
        return r;
    }
}
