using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Engines.TexSafety;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Features.Export;

/// <summary>
/// The accessible PDF's formulas with spoken descriptions (13 Dec 2026): <see cref="TaggedMathAlt"/> finds each formula of
/// the tagged LaTeX and puts <c>\LiliaMathAlt{words}</c> before it; the plug in its preamble gives the words to the
/// formula's <c>/Alt</c>. The finder is checked on its own (delimiters, environments, what isn't maths), then a document
/// is exported, spoken by Speech Rule Engine and compiled with LuaLaTeX: each formula's /Alt is its words.
/// </summary>
public class TaggedMathAltTests
{
    private const string Body = """
        \documentclass{article}
        \usepackage{amsmath}
        \newcommand{\R}{\mathbb{R}}
        \begin{document}
        \section{About $x^2$}
        Price \$5 and 50\% off; inline $\frac{a}{b}$ and \(y_i\), a \text{word} and $x \text{ if $y$ holds}$.
        % a comment with $not maths$
        A line break\\[2pt] then \verb|$no$| and \url{http://e.org/$x} done.
        \begin{equation}\sum_{i=1}^{n} i \label{eq:sum}\end{equation}
        \begin{align*} a &= b \\ c &= d \end{align*}
        \[ \int_0^1 f(x)\,dx \]
        $$E = mc^2$$
        \begin{verbatim}
        $verbatim$
        \end{verbatim}
        \end{document}
        """;

    [Fact]
    public void Every_formula_of_the_body_is_found_once_in_order_and_nothing_else()
    {
        var found = TaggedMathAlt.Find(Body);

        found.Select(f => f.Tex.Trim()).Should().Equal(
            "x^2", @"\frac{a}{b}", "y_i", @"x \text{ if $y$ holds}", @"\sum_{i=1}^{n} i \label{eq:sum}", @"a &= b \\ c &= d",
            @"\int_0^1 f(x)\,dx", "E = mc^2");
        found.Select(f => f.Display).Should().Equal(false, false, false, false, true, true, true, true);
        found[4].Environment.Should().Be("equation");
        found[5].Environment.Should().Be("align*");
        // The formula's span is its delimiters and all.
        Body[found[0].Start..found[0].End].Should().Be("$x^2$");
        Body[found[4].Start..found[4].End].Should().StartWith(@"\begin{equation}").And.EndWith(@"\end{equation}");
    }

    [Fact]
    public void The_words_go_before_each_formula_and_the_plug_before_begin_document()
    {
        var found = TaggedMathAlt.Find(Body);
        var words = found.Select((f, k) => k == 1 ? "a over b" : k == 2 ? null : $"formula {k}").ToList();

        var tex = TaggedMathAlt.Apply(Body, found, words);

        tex.Should().Contain(@"inline \LiliaMathAlt{a over b}$\frac{a}{b}$");
        // No words: an empty marker, so the last words can't reach this formula.
        tex.Should().Contain(@"\LiliaMathAlt{}\(y_i\)");
        tex.Should().Contain(@"\LiliaMathAlt{formula 4}\begin{equation}");
        tex.Should().Contain(@"\section{About \LiliaMathAlt{formula 0}$x^2$}");
        tex.IndexOf(@"\NewTaggingSocketPlug", StringComparison.Ordinal).Should().BeLessThan(tex.IndexOf(@"\begin{document}", StringComparison.Ordinal));
        tex.Should().Contain(@"\$5").And.Contain(@"\verb|$no$|").And.Contain("$verbatim$");
        System.Text.RegularExpressions.Regex.Matches(tex, @"\\LiliaMathAlt\{").Count.Should().Be(found.Count);
        TexSourceGuard.Violation(tex).Should().BeNull();
    }

    [Fact]
    public void KaTeX_reads_the_formula_without_labels_and_with_its_own_alignments()
    {
        var found = TaggedMathAlt.Find(Body);
        TaggedMathAlt.ForKatex(found[4]).Should().Be(@"\sum_{i=1}^{n} i");
        TaggedMathAlt.ForKatex(found[5]).Should().Be(@"\begin{aligned}a &= b \\ c &= d\end{aligned}");
        TaggedMathAlt.ForKatex(new TaggedMathAlt.Formula(0, 0, @"a \\ b \notag", true, "gather")).Should().Be(@"\begin{gathered}a \\ b\end{gathered}");
    }

    [Fact]
    public void Words_are_made_safe_for_TeX_and_the_PDF()
    {
        TaggedMathAlt.ForTex(@"x {is} $5 \and# 50% ~ ^_&").Should().Be("x is 5 and 50");
        TaggedMathAlt.ForTex("le sommation de i égale 1 à n, d'abord (ouvrant)").Should().Be("le sommation de i égale 1 à n, d'abord (ouvrant)");
        TaggedMathAlt.ForTex("  ").Should().BeEmpty();
        TaggedMathAlt.ForTex(null).Should().BeEmpty();
    }

    /// <summary>The PDF part explicitly on (<c>Export:SpokenMathAlt=true</c>; it is on by default too).</summary>
    internal static readonly IConfiguration On =
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:SpokenMathAlt"] = "true" }).Build();

    [Fact]
    public async Task The_PDF_part_is_on_by_default_and_the_setting_turns_it_off()
    {
        // On by default (13 Dec 2026): NVDA with Edge reads the PDF's text layer, not its MathML, so without the words the
        // formulas were glyph soup. Export:SpokenMathAlt=false leaves the LaTeX as it was.
        using var speech = MathSpeechTests.NewSpeech();
        foreach (var config in new IConfiguration?[] { null, new ConfigurationBuilder().Build(), On })
            new TaggedMathSpeech(MathSpeechTests.Katex, speech, NullLogger<TaggedMathSpeech>.Instance, config).Enabled.Should().BeTrue();
        var off = new TaggedMathSpeech(MathSpeechTests.Katex, speech, NullLogger<TaggedMathSpeech>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:SpokenMathAlt"] = "false" }).Build());
        off.Enabled.Should().BeFalse();
        var (tex, outcome) = await off.AddAsync(Body, "en", null);
        tex.Should().Be(Body);
        outcome.Formulas.Should().Be(0);
    }

    [Fact]
    public async Task Without_the_speech_engine_the_LaTeX_is_left_as_it_was()
    {
        var speech = new SreMathSpeech(NullLogger<SreMathSpeech>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["MathSpeech:SrePath"] = "/nonexistent/sre" }).Build());
        var step = new TaggedMathSpeech(MathSpeechTests.Katex, speech, NullLogger<TaggedMathSpeech>.Instance, On);

        var (tex, outcome) = await step.AddAsync(Body, "en", null);

        tex.Should().Be(Body);
        outcome.Spoken.Should().Be(0);
    }

    private int _order;
    private Block B(string type, object content) => new()
    {
        Id = Guid.NewGuid(), Type = type, SortOrder = _order++, Content = JsonDocument.Parse(JsonSerializer.Serialize(content)),
    };

    [Fact]
    [Trait("Category", "TaggedCompile")]
    public async Task Each_formula_of_the_accessible_PDF_has_its_spoken_words_as_Alt()
    {
        var doc = new Document { Id = Guid.NewGuid(), Title = "Spoken maths", Language = "en", PaperSize = "a4", FontFamily = "serif", FontSize = 11 };
        var blocks = new List<Block>
        {
            B("heading", new { text = "Method", level = 1 }),
            B("paragraph", new { text = "Take $\\frac{a}{b}$ and $x_i^2$." }),
            B("equation", new { latex = @"\sum_{i=1}^{n} i = \frac{n(n+1)}{2}" }),
            B("equation", new { latex = @"\begin{pmatrix} a & b \\ c & d \end{pmatrix}" }),
            // KaTeX has no \sideset: no words, the formula keeps its MathML alone.
            B("equation", new { latex = @"\sideset{}{'}\sum_{n} a_n" }),
        };
        doc.Blocks = blocks;
        var tex = new LaTeXExportService(null!, null!, NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, blocks, [], new LaTeXExportOptions { Tagged = true });
        var made = TaggedPdf.Apply(tex, doc.Language, doc.Title);
        using var speech = MathSpeechTests.NewSpeech();
        var (spoken, outcome) = await new TaggedMathSpeech(MathSpeechTests.Katex, speech, NullLogger<TaggedMathSpeech>.Instance, On)
            .AddAsync(made.Latex, doc.Language, null);

        outcome.Formulas.Should().BeGreaterThanOrEqualTo(5);
        spoken.Should().Contain(@"\LiliaMathAlt{a over b}");
        spoken.Should().Contain(@"\LiliaMathAlt{x sub i squared}");
        spoken.Should().Contain(@"\LiliaMathAlt{}", "the formula KaTeX refuses has no words");
        TexSourceGuard.Violation(spoken).Should().BeNull();

        var pdf = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance).RenderToPdfAsync(spoken, TaggedPdf.Engine, timeout: 240);

        var raw = System.Text.Encoding.Latin1.GetString(TaggedPdfTestsInflate.Inflated(pdf));
        raw.Should().Contain("/Formula").And.Contain("/StructTreeRoot");
        foreach (var words in new[] { "a over b", "x sub i squared" })
            raw.Should().Contain("/Alt <FEFF" + Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes(words)) + ">", words);
        raw.Should().Contain("/Alt <FEFF" + Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes("the 2 by 2 matrix")));
        // Never the LaTeX template of the tagging code.
        raw.Should().NotContain(Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes("LaTeX formula starts")));
    }
}

/// <summary>The PDF with its compressed streams inflated beside it, to read its tags.</summary>
internal static class TaggedPdfTestsInflate
{
    public static byte[] Inflated(byte[] pdf)
    {
        var text = System.Text.Encoding.Latin1.GetString(pdf);
        var output = new MemoryStream();
        output.Write(pdf);
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(text, "stream\r?\n"))
        {
            try
            {
                using var z = new System.IO.Compression.ZLibStream(new MemoryStream(pdf, m.Index + m.Length, pdf.Length - m.Index - m.Length), System.IO.Compression.CompressionMode.Decompress);
                var buffer = new byte[1 << 16];
                int n;
                while ((n = z.Read(buffer)) > 0) output.Write(buffer, 0, n);
            }
            catch (InvalidDataException) { }
        }
        return output.ToArray();
    }
}
