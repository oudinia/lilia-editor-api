using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// A drawn picture's SVG made smaller without changing how it looks (4 Dec 2026, the tester's retest: Calculus Made Easy
/// grew from 236 KB to 1.8 MB once its 175 raw-LaTeX pictures were drawn; 8.6 MB of SVG before the zip). The SVGs come
/// from pdftocairo and dvisvgm, which write every coordinate with six decimals, every glyph's colour as
/// <c>fill="rgb(0%, 0%, 0%)" fill-opacity="1"</c>, a closing <c>M x y</c> after each <c>Z</c>, and a line per element.
///
/// <list type="bullet">
/// <item>Numbers keep three decimals: a thousandth of a point (0.00035 mm), far under a screen's or a printer's dot. A
/// transform's scale (0.999126) keeps three too: over a 600 pt picture that moves a mark by under a tenth of a point.</item>
/// <item>Black is <c>#000</c> and an opacity of 1 (the default) goes; any other colour stays as written.</item>
/// <item>A path's trailing <c>M x y</c> after its last <c>Z</c> draws nothing and goes; the space between tags goes.</item>
/// </list>
/// Anything that isn't an SVG (no <c>&lt;svg</c>), or that holds text as text (<c>&lt;text</c>), is returned unchanged.
/// </summary>
public static class EpubV2SvgMinify
{
    private static readonly Regex LongNumber = new(@"(?<![\w#.-])(-?\d+\.\d{4,})(?![\w%])", RegexOptions.Compiled);
    private static readonly Regex Black = new(@"rgb\(0%,\s*0%,\s*0%\)", RegexOptions.Compiled);
    private static readonly Regex OpacityOne = new(@"\s(?:fill|stroke)-opacity=""1""", RegexOptions.Compiled);
    private static readonly Regex TrailingMove = new(@"Z\s+M\s+-?[\d.]+\s+-?[\d.]+\s*""", RegexOptions.Compiled);
    private static readonly Regex BetweenTags = new(@">\s+<", RegexOptions.Compiled);
    private static readonly Regex PathSpaces = new(@"\sd=""([^""]*)""", RegexOptions.Compiled);

    public static byte[] Minify(byte[] svg)
    {
        var text = Encoding.UTF8.GetString(svg);
        if (!text.Contains("<svg", StringComparison.Ordinal)) return svg;
        var smaller = Minify(text);
        var bytes = Encoding.UTF8.GetBytes(smaller);
        return bytes.Length < svg.Length ? bytes : svg;
    }

    public static string Minify(string svg)
    {
        // Text drawn as text (a label "3.14159") would change: such a picture is left as it is.
        if (!svg.Contains("<svg", StringComparison.Ordinal) || svg.Contains("<text", StringComparison.Ordinal)) return svg;
        svg = LongNumber.Replace(svg, m =>
        {
            var v = Math.Round(double.Parse(m.Value, CultureInfo.InvariantCulture), 3, MidpointRounding.AwayFromZero);
            var s = v.ToString("0.###", CultureInfo.InvariantCulture);
            return s == "-0" ? "0" : s;
        });
        svg = Black.Replace(svg, "#000");
        svg = OpacityOne.Replace(svg, "");
        svg = TrailingMove.Replace(svg, "Z\"");
        svg = PathSpaces.Replace(svg, m => " d=\"" + Regex.Replace(m.Groups[1].Value.Trim(), @"\s+", " ") + "\"");
        svg = BetweenTags.Replace(svg, "><");
        return svg;
    }
}

/// <summary>
/// A drawn picture's white paper (12 Dec 2026, Hassan's retest): TikZ and raw-LaTeX pictures are black lines on a
/// transparent page, and vanished in a reader's dark theme. The stylesheet gives <c>img.drawn</c> a white background;
/// readers that ignore a background on an image get it from the picture itself: a white <c>rect</c> as the SVG's first
/// child, the size of its <c>viewBox</c> (or the whole picture without one). Nothing else in the picture changes, and its
/// alt text is the <c>img</c>'s, untouched.
/// </summary>
public static class EpubV2SvgPaper
{
    private static readonly Regex SvgOpen = new(@"<svg\b[^>]*>", RegexOptions.Compiled);
    private static readonly Regex ViewBox = new(
        @"\sviewBox\s*=\s*[""']\s*(?<x>-?[\d.]+(?:e-?\d+)?)[\s,]+(?<y>-?[\d.]+(?:e-?\d+)?)[\s,]+(?<w>[\d.]+(?:e-?\d+)?)[\s,]+(?<h>[\d.]+(?:e-?\d+)?)\s*[""']",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The class that marks the paper, so a picture is never given two (a class: SVG 1.1, which EPUBCheck reads
    /// a picture by, has no data- attributes).</summary>
    public const string Marker = "class=\"lilia-paper\"";

    public static byte[] White(byte[] svg)
    {
        var text = Encoding.UTF8.GetString(svg);
        var white = White(text);
        return ReferenceEquals(white, text) ? svg : Encoding.UTF8.GetBytes(white);
    }

    public static string White(string svg)
    {
        if (svg.Contains(Marker, StringComparison.Ordinal)) return svg;
        var open = SvgOpen.Match(svg);
        // Not an SVG, or an empty one (<svg … />): nothing to put paper under.
        if (!open.Success || open.Value.EndsWith("/>", StringComparison.Ordinal)) return svg;
        var box = ViewBox.Match(open.Value);
        var rect = box.Success
            ? $"<rect {Marker} x=\"{box.Groups["x"].Value}\" y=\"{box.Groups["y"].Value}\" width=\"{box.Groups["w"].Value}\" height=\"{box.Groups["h"].Value}\" fill=\"#fff\"/>"
            : $"<rect {Marker} width=\"100%\" height=\"100%\" fill=\"#fff\"/>";
        var at = open.Index + open.Length;
        return string.Concat(svg.AsSpan(0, at), rect, svg.AsSpan(at));
    }
}
