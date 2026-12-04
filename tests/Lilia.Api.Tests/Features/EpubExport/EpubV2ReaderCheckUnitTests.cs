using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>The reader check's pieces (4 Dec 2026), without a database: the MathML structure check, array column specs
/// for KaTeX, \intertext splitting, text direction runs, and what a preamble's macros do.</summary>
public class EpubV2ReaderCheckUnitTests
{
    private const string Ns = "xmlns=\"http://www.w3.org/1998/Math/MathML\"";

    [Theory]
    [InlineData("<math " + Ns + "><mrow><mo><mo>∑</mo><mo>∑</mo></mo><mi>x</mi></mrow></math>", "mo inside the token mo")]
    [InlineData("<math " + Ns + "><mi><munder><mo>∑</mo><mi>a</mi></munder></mi></math>", "munder inside the token mi")]
    [InlineData("<math " + Ns + "><mfrac><mn>1</mn></mfrac></math>", "mfrac has 1 children, not 2")]
    [InlineData("<math " + Ns + "><mtable><mtd><mn>1</mn></mtd></mtable></math>", "mtd directly inside mtable")]
    [InlineData("<math " + Ns + "><mrow>x</mrow></math>", "text directly inside mrow")]
    [InlineData("<math " + Ns + "><mblink/></math>", "mblink is not a MathML 3 presentation element")]
    public void The_structure_check_names_what_EPUBs_MathML_schema_refuses(string mathml, string problem) =>
        EpubV2MathSchema.Problems(mathml).Should().Contain(problem);

    [Fact]
    public void A_token_holding_elements_and_a_table_cell_outside_a_row_are_repaired()
    {
        var math = System.Xml.Linq.XElement.Parse("<math " + Ns + "><mrow><mo movablelimits=\"false\" class=\"op\"><mo>∑</mo><mo>∑</mo></mo><mtable><mtd><mn>1</mn></mtd></mtable></mrow></math>");
        EpubV2MathSchema.Repair(math, out var changed).Should().BeEmpty();
        changed.Should().BeTrue();
        var text = math.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
        text.Should().Contain("<mrow class=\"op\"><mo>∑</mo><mo>∑</mo></mrow>").And.Contain("<mtable><mtr><mtd><mn>1</mn></mtd></mtr></mtable>");
    }

    [Fact]
    public void A_valid_formula_is_not_changed()
    {
        var math = System.Xml.Linq.XElement.Parse("<math " + Ns + "><semantics><mrow><msup><mi>x</mi><mn>2</mn></msup></mrow><annotation encoding=\"application/x-tex\">x^2</annotation></semantics></math>");
        EpubV2MathSchema.Repair(math, out var changed).Should().BeEmpty();
        changed.Should().BeFalse();
    }

    [Theory]
    [InlineData("|c||*{3}{c|}", "|c||c|c|c|")]
    [InlineData("@{}c@{\\quad}l@{}", "cl")]
    [InlineData("p{2cm}|m{1in}b{3em}", "l|ll")]
    [InlineData("|*{2}{>{\\quad}c<{\\quad}|}", "|c|c|")]
    [InlineData("| .{2,2} | D{.}{.}{2} | S[table-format=1.2] |", "|c|c|c|")]
    [InlineData("c<{\\quad}|>{\\ }c>{\\qquad\\qquad}cr<{\\quad}", "c|ccr")]
    public void An_array_column_spec_is_written_in_the_columns_KaTeX_reads(string spec, string expected) =>
        EpubV2KatexTex.Spec(spec, 0).Should().Be(expected);

    [Fact]
    public void Only_the_array_spec_is_rewritten_and_page_breaks_go()
    {
        EpubV2KatexTex.Normalize(@"\begin{array}[t]{@{}c@{}} a \end{array} + \begin{aligned} a &= b \displaybreak[1]\\ c \end{aligned}")
            .Should().Be(@"\begin{array}[t]{c} a \end{array} + \begin{aligned} a &= b \\ c \end{aligned}");
    }

    [Fact]
    public void An_intertext_inside_an_aligned_closes_it_before_the_text_and_opens_it_after()
    {
        EpubV2DisplayMath.SplitIntertext(@"\begin{aligned}a &= b\\ \intertext{so that} c &= d\end{aligned}")
            .Should().Equal((false, @"\begin{aligned}a &= b\end{aligned}"), (true, "so that"), (false, @"\begin{aligned} c &= d\end{aligned}"));
    }

    [Fact]
    public void A_numbered_align_split_at_its_intertext_keeps_each_lines_number_and_label()
    {
        var display = EpubV2DisplayMath.Read("\\begin{align}\na &= b \\label{eq:a}\\\\\n\\intertext{and}\nc &= d \\label{eq:c}\n\\end{align}");
        display.PerRow.Should().BeTrue();
        var parts = EpubV2DisplayMath.Segments(display);
        parts.Select(p => p.Text ?? "math").Should().Equal("math", "and", "math");
        parts[0].Display!.Rows.Single().Label.Should().Be("eq:a");
        parts[2].Display!.Rows.Single().Label.Should().Be("eq:c");
        parts.Where(p => p.Display is not null).Should().OnlyContain(p => p.Display!.PerRow && p.Display.Rows.Single().Numbered);
    }

    [Fact]
    public void A_proofreaders_align_with_lintertext_is_a_display()
    {
        var display = EpubV2DisplayMath.FromEmbed("\\begin{DPalign*}\ndy &= 3x^2 dx, \\\\\n\\lintertext{and}\n\\frac{dy}{dx} &= 3x^2.\n\\end{DPalign*}");
        display.Should().NotBeNull();
        EpubV2DisplayMath.Segments(display!).Select(p => p.Text ?? "math").Should().Equal("math", "and", "math");
        EpubV2DisplayMath.FromEmbed(@"\begin{tikzpicture}\draw (0,0) -- (1,0);\end{tikzpicture}").Should().BeNull();
    }

    [Theory]
    [InlineData("هذا نص with an English phrase في وسطه.", true, "هذا نص <span dir=\"ltr\">with an English phrase</span> في وسطه.")]
    [InlineData("Back in English with كلمة inside.", false, "Back in English with <span dir=\"rtl\">كلمة</span> inside.")]
    [InlineData("Only English, 2026.", false, "Only English, 2026.")]
    public void A_run_of_the_other_direction_is_wrapped_from_its_first_strong_letter_to_its_last(string text, bool rtl, string expected) =>
        EpubV2Direction.Write(text, rtl).Should().Be(expected);

    [Fact]
    public void The_first_strong_letter_gives_a_paragraphs_direction_maths_aside()
    {
        EpubV2Direction.FirstStrong("123, «كتاب» and more").Should().BeTrue();
        EpubV2Direction.FirstStrong("  (x) The end").Should().BeFalse();
        EpubV2Direction.FirstStrong("١٢٣ - 42").Should().BeNull();
    }

    [Fact]
    public void A_preambles_picture_label_and_pick_macros_are_known()
    {
        var macros = EpubV2PreambleMacros.Read("""
            \newcommand{\Graphic}[2][]{\includegraphics[width=#1]{./images/#2.pdf}}
            \newcommand{\Figure}[3][2.25in]{\begin{figure}\centering\Graphic[#1]{#2}\phantomsection\label{fig:#3}\end{figure}}
            \newcommand{\DPPageSep}[2]{\Pagelabel{#2}}
            \newcommand{\Pagelabel}[1]
              {\phantomsection\label{#1}}
            \newcommand{\DPnote}[1]{}%
            \newcommand{\DPchg}[2]{#2}%
            \newcommand{\Fig}[1]{\hyperref[fig:#1]{Fig.~#1}}
            """);
        macros.Graphics.Should().BeEquivalentTo(new[] { "Graphic", "Figure" });
        macros.Silent.Should().BeEquivalentTo(new[] { "DPPageSep", "Pagelabel", "DPnote" });
        macros.Picks.Should().ContainKey("DPchg").WhoseValue.Should().Be(2);
    }
}

/// <summary>The second reader pass's pieces (4 Dec 2026): MathML attributes per element, \tag* and \displaybreak, page macros.</summary>
public class EpubV2SecondPassUnitTests
{
    private const string Ns = "xmlns=\"http://www.w3.org/1998/Math/MathML\"";

    [Fact]
    public void An_attribute_its_element_cannot_have_is_found_and_taken_out()
    {
        var mathml = "<math " + Ns + " display=\"block\"><mtable width=\"100%\"><mtr><mtd width=\"50%\" class=\"x\" columnalign=\"left\"><mi>a</mi></mtd></mtr></mtable></math>";
        EpubV2MathSchema.Problems(mathml).Should().Equal("attribute width on mtd");
        var math = System.Xml.Linq.XElement.Parse(mathml);
        EpubV2MathSchema.Repair(math, out var changed).Should().BeEmpty();
        changed.Should().BeTrue();
        math.ToString(System.Xml.Linq.SaveOptions.DisableFormatting).Should()
            .Contain("<mtable width=\"100%\">").And.Contain("<mtd class=\"x\" columnalign=\"left\">");
    }

    [Fact]
    public async Task KaTeXs_tagged_display_comes_out_with_no_refused_attribute()
    {
        var mathml = await EpubV2ExportTests.SharedMath.ToMathMLAsync(@"a = b \tag*{[A]}", true, new Dictionary<string, string>());
        mathml.Should().NotBeNull();
        EpubV2MathSchema.Problems(mathml!).Should().BeEmpty();
        mathml.Should().NotContain("mtd width");
    }

    [Fact]
    public void A_starred_tag_with_braces_inside_is_taken_out_of_the_formula_and_printed_as_is()
    {
        var display = EpubV2DisplayMath.Read("\\begin{align*}\nx &= 1 \\\\\n y &= 2. \\tag*{[\\textsc{a}]}\n\\end{align*}");
        display.Tex.Should().NotContain(@"\tag");
        var row = display.Rows[1];
        (row.Tag, row.TagBare, row.Numbered).Should().Be(("[A]", true, true));
        display.Rows[0].Numbered.Should().BeFalse();
        EpubV2DisplayMath.Read(@"\begin{equation} E = mc^2 \tag{3a} \end{equation}").Rows[0].Should().Match<EpubV2MathRow>(r => r.Tag == "3a" && !r.TagBare);
    }

    [Fact]
    public void Display_breaks_are_dropped_from_a_display()
    {
        EpubV2DisplayMath.Read("\\begin{align*}\na &= b \\displaybreak[1] \\\\\nc &= d \\allowdisplaybreaks\n\\end{align*}").Tex
            .Should().NotContain("displaybreak");
    }

    [Fact]
    public void A_preambles_page_label_and_page_reference_macros_are_known_by_their_arguments()
    {
        var macros = EpubV2PreambleMacros.Read("""
            \newcommand{\Pagelabel}[1]
              {\phantomsection\label{#1}}
            \newcommand{\DPPageSep}[2]{\Pagelabel{#2}}
            \newcommand{\Pageref}[2][p.]{\hyperref[#2]{#1~\pageref{#2}}}
            \newcommand{\Pagerange}[2]{pp.~\hyperref[#1]{\pageref{#1}}--\hyperref[#2]{\pageref{#2}}}
            \newcommand{\DPchg}[2]{#2}
            \newcommand{\Opt}[2][x]{#2}
            """);
        macros.Labels.Should().BeEquivalentTo(new Dictionary<string, int> { ["Pagelabel"] = 1, ["DPPageSep"] = 2 });
        macros.PageRefs["Pageref"].Should().Equal(1);
        macros.PageRefs["Pagerange"].Should().Equal(1, 2);
        macros.Picks.Should().ContainKey("DPchg").And.NotContainKey("Opt");
    }

    [Fact]
    public void A_pick_macro_reaches_KaTeX_as_its_argument()
    {
        var macros = Lilia.Api.Features.EpubExport.Services.EpubV2Exporter.WithPicks(new Dictionary<string, string>(), @"\newcommand{\DPchg}[2]{#2}%");
        macros.Should().Contain(@"\DPchg", @"\@secondoftwo{#1}{#2}");
    }

    [Fact]
    public async Task A_formula_using_a_pick_macro_is_MathML()
    {
        var macros = Lilia.Api.Features.EpubExport.Services.EpubV2Exporter.WithPicks(new Dictionary<string, string>(), @"\newcommand{\DPchg}[2]{#2}%");
        var mathml = await EpubV2ExportTests.SharedMath.ToMathMLAsync(@"l = \frac{\DPchg{\overset{-}{1}.6990}{-0.3010}}{-0.02 \times 0.4343}", true, macros);
        mathml.Should().NotBeNull().And.Contain("0.3010").And.NotContain("6990</mn>");
    }
}

public class EpubV2KatexBreakSpacingTests
{
    [Fact]
    public void A_line_breaks_space_in_a_unit_KaTeX_lacks_is_a_plain_break() =>
        EpubV2KatexTex.Normalize(@"\begin{aligned} y &= ax + b,\\[-0.6\baselineskip] c &= d \\[1ex] e \end{aligned}")
            .Should().Be(@"\begin{aligned} y &= ax + b,\\ c &= d \\[1ex] e \end{aligned}");
}
