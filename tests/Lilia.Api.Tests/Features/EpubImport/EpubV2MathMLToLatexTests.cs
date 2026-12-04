using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubImport.Services;

namespace Lilia.Api.Tests.Features.EpubImport;

/// <summary>
/// MathML back to LaTeX for the EPUB import (piece 3, launch-bot #291): the LaTeX a writer kept first, then alttext,
/// then the presentation-MathML conversion (the web editor's paste converter, ported). No database.
/// </summary>
public class EpubV2MathMLToLatexTests
{
    private static EpubV2MathMLToLatex.Result Read(string inner, string attrs = "") =>
        EpubV2MathMLToLatex.Read(XElement.Parse($"<math xmlns=\"http://www.w3.org/1998/Math/MathML\"{attrs}>{inner}</math>"));

    [Fact]
    public void The_deprecated_angle_brackets_are_langle_and_rangle()
    {
        // The tester's linear-algebra book (4 Dec 2026): <mo>〈</mo> (U+2329) came in as "\left〈", "Missing delimiter" in the PDF.
        var tex = Read("<mrow><mo fence=\"true\">\u2329</mo><mi>u</mi><mo>,</mo><mi>v</mi><mo fence=\"true\">\u232A</mo></mrow>").Latex;
        tex.Should().Contain(@"\langle").And.Contain(@"\rangle").And.NotContain("\u2329").And.NotContain("\u232A");
    }

    [Fact]
    public void Issue_291_block_and_inline_formulas_keep_their_superscripts()
    {
        Read("<mi>E</mi><mo>=</mo><mi>m</mi><msup><mi>c</mi><mn>2</mn></msup>", " display=\"block\"").Latex.Should().Be("E=mc^2");
        Read("<msup><mi>a</mi><mn>2</mn></msup><mo>+</mo><msup><mi>b</mi><mn>2</mn></msup><mo>=</mo><msup><mi>c</mi><mn>2</mn></msup>")
            .Latex.Should().Be("a^2+b^2=c^2");
    }

    [Fact]
    public void The_LaTeX_annotation_wins_then_alttext_then_the_conversion()
    {
        var annotated = Read("<semantics><mrow><mi>x</mi></mrow><annotation encoding=\"application/x-tex\">\\alpha^2 + \\beta^2</annotation></semantics>", " alttext=\"other\"");
        annotated.Latex.Should().Be(@"\alpha^2 + \beta^2");
        annotated.Source.Should().Be("annotation");
        var alt = Read("<mi>x</mi>", " alttext=\"\\frac{1}{2}\"");
        alt.Latex.Should().Be(@"\frac{1}{2}");
        alt.Source.Should().Be("alttext");
        // A spoken description in alttext isn't LaTeX: the MathML is converted instead.
        var spoken = Read("<mi>x</mi>", " alttext=\"x squared plus something\"");
        spoken.Source.Should().Be("converted");
        Read("<semantics><mi>x</mi><annotation encoding=\"TeX\">{\\displaystyle x^{2}}</annotation></semantics>").Latex.Should().Be("x^{2}");
    }

    [Theory]
    [InlineData("<mfrac><mi>a</mi><mi>b</mi></mfrac>", @"\frac{a}{b}")]
    [InlineData("<msqrt><mn>2</mn></msqrt>", @"\sqrt{2}")]
    [InlineData("<mroot><mi>x</mi><mn>3</mn></mroot>", @"\sqrt[3]{x}")]
    [InlineData("<msub><mi>x</mi><mi>i</mi></msub>", "x_i")]
    [InlineData("<msubsup><mi>x</mi><mi>i</mi><mn>2</mn></msubsup>", "x_i^2")]
    [InlineData("<munderover><mo>∑</mo><mrow><mi>k</mi><mo>=</mo><mn>1</mn></mrow><mi>n</mi></munderover><mi>k</mi>", @"\sum_{k=1}^nk")]
    [InlineData("<mi>α</mi><mo>≤</mo><mi>β</mi>", @"\alpha\le\beta")]
    [InlineData("<mi mathvariant=\"double-struck\">R</mi>", @"\mathbb{R}")]
    [InlineData("<mi>sin</mi><mi>x</mi>", @"\sin x")]
    [InlineData("<mover accent=\"true\"><mi>x</mi><mo>^</mo></mover>", @"\hat{x}")]
    [InlineData("<mtext>if </mtext><mi>x</mi>", @"\text{if }x")]
    [InlineData("<mfrac linethickness=\"0\"><mi>n</mi><mi>k</mi></mfrac>", @"\binom{n}{k}")]
    [InlineData("<mrow><mo>(</mo><mfrac><mn>1</mn><mn>2</mn></mfrac><mo>)</mo></mrow>", @"\left( \frac{1}{2} \right)")]
    public void Presentation_MathML_converts(string inner, string expected) => Read(inner).Latex.Should().Be(expected);

    [Fact]
    public void Matrices_aligned_rows_and_cases()
    {
        Read("<mrow><mo>(</mo><mtable><mtr><mtd><mn>1</mn></mtd><mtd><mn>2</mn></mtd></mtr><mtr><mtd><mn>3</mn></mtd><mtd><mn>4</mn></mtd></mtr></mtable><mo>)</mo></mrow>")
            .Latex.Should().Be(@"\begin{pmatrix}1 & 2 \\ 3 & 4\end{pmatrix}");
        Read("<mtable columnalign=\"right left\"><mtr><mtd><mi>a</mi></mtd><mtd><mo>=</mo><mi>b</mi></mtd></mtr><mtr><mtd><mi>c</mi></mtd><mtd><mo>=</mo><mi>d</mi></mtd></mtr></mtable>")
            .Latex.Should().Be(@"\begin{aligned}a & =b \\ c & =d\end{aligned}");
        Read("<mrow><mo>{</mo><mtable columnalign=\"left left\"><mtr><mtd><mn>1</mn></mtd><mtd><mtext>if </mtext><mi>x</mi></mtd></mtr><mtr><mtd><mn>0</mn></mtd><mtd><mtext>else</mtext></mtd></mtr></mtable></mrow>")
            .Latex.Should().Be(@"\begin{cases}1 & \text{if }x \\ 0 & \text{else}\end{cases}");
    }

    [Fact]
    public void What_is_out_of_scope_is_reported_and_its_text_kept()
    {
        var r = Read("<mstack><mn>12</mn><msline/></mstack>");
        r.Unsupported.Should().Contain("mstack");
        r.Latex.Should().Contain("12");
        Read("<apply><plus/><ci>x</ci><cn>1</cn></apply>").Unsupported.Should().Contain("apply");
    }

    [Theory]
    [InlineData(@"\frac{a}{b}", true)]
    [InlineData("x^2 + y_i", true)]
    [InlineData("x = 2y + 1", true)]
    [InlineData("A blue rectangle", false)]
    [InlineData("Figure showing the results", false)]
    [InlineData(@"\frac{a}{b", false)]
    public void Alt_text_reads_as_LaTeX_only_when_it_is(string alt, bool latex) => EpubV2MathMLToLatex.LooksLikeLatex(alt).Should().Be(latex);
}
