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
}

/// <summary>A picture, or why there is none. <see cref="Transient"/>: not the source's fault (the line of compiles was
/// full, a timeout, the budget): the fragment is then not cached, so the next export tries again.</summary>
public sealed record EpubV2PictureResult(EpubV2Picture? Picture, string? Error = null, bool Transient = false)
{
    public static EpubV2PictureResult Failed(string error, bool transient = false) => new(null, error, transient);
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
/// Formulas are cached in memory by (LaTeX, display, macros used, format); TikZ drawings by TikzFigureService's own
/// disk cache, so a figure the editor already drew costs no compile.
/// </summary>
public sealed class EpubV2LatexPictures : IEpubV2PictureRenderer
{
    private static readonly MemoryCache Formulas = new(new MemoryCacheOptions { SizeLimit = 64L * 1024 * 1024 });
    private static readonly Regex MacroName = new(@"^\\[A-Za-z]+$", RegexOptions.Compiled);
    private static readonly Regex SvgHeight = new(@"<svg\b[^>]*?\sheight=['""]([0-9.]+)pt['""]", RegexOptions.Compiled);

    private readonly ILaTeXRenderService _latex;
    private readonly ITikzFigureService _tikz;
    private readonly ILogger<EpubV2LatexPictures> _logger;

    public EpubV2LatexPictures(ILaTeXRenderService latex, ITikzFigureService tikz, ILogger<EpubV2LatexPictures> logger)
    {
        _latex = latex;
        _tikz = tikz;
        _logger = logger;
    }

    public async Task<EpubV2PictureResult> MathAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default)
    {
        tex = tex.Trim();
        if (tex.Length == 0) return EpubV2PictureResult.Failed("empty formula");
        var definitions = MacroDefinitions(tex, macros);
        var key = "f:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{tex}\u0000{display}\u0000{definitions}\u0000{png}")));
        if (Formulas.TryGetValue(key, out EpubV2Picture? cached) && cached is not null) return new EpubV2PictureResult(cached);
        try
        {
            EpubV2Picture picture;
            if (png)
            {
                var wrapped = display ? $"\\[{tex}\\]" : $"${tex}$";
                var bytes = await _latex.RenderBlockToPngAsync(wrapped, definitions.Length > 0 ? definitions : null, dpi: 200);
                if (bytes is not { Length: > 0 }) return EpubV2PictureResult.Failed("the formula did not compile");
                // 1em of 10 pt at 200 dpi is 27.8 px: the picture prints at the size of the text around it.
                picture = new EpubV2Picture(bytes, "image/png", PngHeight(bytes) is { } h ? Math.Round(h / 27.78, 2) : null);
            }
            else
            {
                // The SVG route wraps the formula itself; the macros it uses are defined inside the formula's group.
                var svg = await _latex.RenderToSvgAsync(definitions + tex, display);
                if (string.IsNullOrWhiteSpace(svg)) return EpubV2PictureResult.Failed("the formula did not compile");
                // dvisvgm ran with --zoom=1.4 on 10 pt text.
                double? em = SvgHeight.Match(svg) is { Success: true } m && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var pt) ? Math.Round(pt / 1.4 / 10, 2) : null;
                picture = new EpubV2Picture(Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + svg), "image/svg+xml", em);
            }
            Formulas.Set(key, picture, new MemoryCacheEntryOptions { Size = picture.Data.Length, SlidingExpiration = TimeSpan.FromHours(12) });
            return new EpubV2PictureResult(picture);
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
/// One export's pictures: the renderer, with a ceiling on how many compiles one export may start
/// (<c>EpubExport:MaxPictures</c>, 300 by default), so a book of 2,000 formulas in EPUB 2 can't hold the person's
/// compile slots for minutes. Past it, a formula stays as text with a warning.
/// </summary>
public sealed class EpubV2PictureBudget
{
    private readonly IEpubV2PictureRenderer _renderer;
    private int _left;

    public EpubV2PictureBudget(IEpubV2PictureRenderer renderer, int max)
    {
        _renderer = renderer;
        _left = max;
    }

    public int Made { get; private set; }

    public async Task<EpubV2PictureResult> MathAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, bool png)
    {
        if (Interlocked.Decrement(ref _left) < 0) return EpubV2PictureResult.Failed("this export has drawn as many pictures as it may (EpubExport:MaxPictures)", transient: true);
        var r = await _renderer.MathAsync(tex, display, macros, png);
        if (r.Picture is not null) Made++;
        return r;
    }

    public async Task<EpubV2PictureResult> LatexAsync(EpubV2SourceDocument doc, string source)
    {
        if (Interlocked.Decrement(ref _left) < 0) return EpubV2PictureResult.Failed("this export has drawn as many pictures as it may (EpubExport:MaxPictures)", transient: true);
        var r = await _renderer.LatexAsync(doc, source);
        if (r.Picture is not null) Made++;
        return r;
    }
}
