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
