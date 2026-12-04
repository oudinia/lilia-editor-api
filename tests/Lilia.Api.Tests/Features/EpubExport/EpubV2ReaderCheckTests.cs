using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The tester's reader check of 4 Dec 2026 (fresh EPUB 3 and 2.0.1 exports of five books in Thorium 3.5.1 and Calibre),
/// each finding as a test on the export itself: arXiv 2505.13991's EPUB 3 refused by EPUBCheck (an <c>mo</c> inside an
/// <c>mo</c>), English paragraphs laid out right to left in an Arabic book, raw LaTeX left and cut off, a Gutenberg
/// book's page labels and front-matter leftovers printed as text, and a contents list missing entries.
/// </summary>
public class EpubV2ReaderCheckTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    private static readonly XNamespace M = "http://www.w3.org/1998/Math/MathML";
    private static readonly XNamespace H = "http://www.w3.org/1999/xhtml";

    public EpubV2ReaderCheckTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private static string All(byte[] epub) =>
        string.Concat(EpubV2Fixtures.Xhtml(epub).Where(k => k.Key != "EPUB/nav.xhtml").OrderBy(k => k.Key).Select(k => EpubV2Fixtures.Entry(epub, k.Key)));

    /// <summary>What a reader reads: the pages' text without MathML's LaTeX annotations.</summary>
    private static string ReadText(byte[] epub) => string.Concat(Bodies(epub).SelectMany(b => b.DescendantNodes().OfType<XText>())
        .Where(t => t.Parent?.Name.LocalName is not ("annotation" or "annotation-xml")).Select(t => t.Value));

    /// <summary>The prose: <see cref="ReadText"/> without the formulas kept as LaTeX text (code.tex), which hold their source as written.</summary>
    private static string ReadProse(byte[] epub) => string.Concat(Bodies(epub).SelectMany(b => b.DescendantNodes().OfType<XText>())
        .Where(t => t.Parent?.Name.LocalName is not ("annotation" or "annotation-xml") && !t.Ancestors(H + "code").Any()).Select(t => t.Value));

    private static IEnumerable<XElement> Bodies(byte[] epub) =>
        EpubV2Fixtures.Xhtml(epub).Where(k => k.Key != "EPUB/nav.xhtml").OrderBy(k => k.Key).SelectMany(k => k.Value.Descendants(H + "body"));

    // ── 1. The arXiv paper's EPUB 3: MathML as EPUB's schema wants it ──

    [Fact]
    public async Task The_arXiv_papers_MathML_has_no_element_inside_a_token()
    {
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await EpubV2Fixtures.TesterFileAsync("arxiv-2505.13991-abcAMM.tex"), "3.4");
        var maths = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(M + "math")).ToList();
        maths.Should().NotBeEmpty();
        // mi, mn, mo, mtext and ms hold only text, mglyph and malignmark (EPUBCheck RSC-005 "element mo not allowed here").
        var inTokens = maths.SelectMany(m => m.Descendants())
            .Where(e => e.Name.LocalName is "mi" or "mn" or "mo" or "mtext" or "ms")
            .SelectMany(e => e.Elements().Where(c => c.Name.LocalName is not ("mglyph" or "malignmark")).Select(c => $"{c.Name.LocalName} in {e.Name.LocalName}"))
            .ToList();
        inTokens.Should().BeEmpty();
        // The sums under \underset are still MathML, not LaTeX text.
        maths.Should().Contain(m => m.Descendants(M + "munder").Any() && m.Descendants(M + "mo").Count(o => o.Value == "∑") >= 3);
        foreach (var w in result.Warnings) _out.WriteLine(w);
    }

    [Theory]
    [InlineData(@"\mathop{\sum\sum} x")]
    [InlineData(@"\underset{\substack{a\\b}}{\sum\sum} 1")]
    public async Task An_operator_made_of_several_symbols_is_MathML_with_no_token_holding_tokens(string tex)
    {
        var mathml = await EpubV2ExportTests.SharedMath.ToMathMLAsync(tex, true, new Dictionary<string, string>());
        mathml.Should().NotBeNull();
        mathml.Should().NotContain("<mo><mo>").And.NotContain("<mi><munder>");
        XElement.Parse(mathml!).Descendants().Where(e => e.Name.LocalName is "mi" or "mo").Should().OnlyContain(e => !e.HasElements);
    }

    // ── 2. Mixed direction ──

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task In_an_Arabic_book_an_English_paragraph_and_heading_run_left_to_right(string version)
    {
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await EpubV2Fixtures.TesterFileAsync("tester-rtl-arabic-2026-12-04.tex", "auto"), version);
        var html = EpubV2Fixtures.Xhtml(epub).Values.Select(d => d.Root!).First(r => r.Descendants().Any(e => e.Value.Contains("This is an English paragraph")));
        ((string?)html.Attribute("dir")).Should().Be("rtl", "the book is Arabic");
        ((string?)Bodies(epub).SelectMany(b => b.Descendants(H + "p")).Single(p => p.Value.StartsWith("This is an English paragraph"))
            .Attribute("dir")).Should().Be("ltr");
        ((string?)Bodies(epub).SelectMany(b => b.Descendants(H + "p")).Single(p => p.Value.StartsWith("The Arabic sections should stay RTL"))
            .Attribute("dir")).Should().Be("ltr");
        ((string?)Bodies(epub).SelectMany(b => b.Descendants()).Single(e => Regex.IsMatch(e.Name.LocalName, "^h[1-6]$") && e.Value.Contains("Mixed direction"))
            .Attribute("dir")).Should().Be("ltr");
        // Arabic paragraphs take the book's direction: nothing to say.
        Bodies(epub).SelectMany(b => b.Descendants(H + "p")).Where(p => p.Value.StartsWith("فقرة أخرى")).Should().ContainSingle()
            .Which.Attribute("dir").Should().BeNull();
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_run_of_the_other_direction_inside_a_paragraph_keeps_its_own(string version)
    {
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await EpubV2Fixtures.TesterFileAsync("stress-rtl-language-switches-2026-12-04.tex", "auto"), version);
        var spans = Bodies(epub).SelectMany(b => b.Descendants(H + "span")).Where(s => s.Attribute("dir") is not null).ToList();
        spans.Should().Contain(s => (string?)s.Attribute("dir") == "ltr" && s.Value == "with an English phrase", "an English phrase inside an Arabic sentence");
        spans.Should().Contain(s => (string?)s.Attribute("dir") == "rtl" && s.Value == "كلمة", "an Arabic word inside an English sentence");
    }

    // ── 3. Raw LaTeX: converted, or wrapping ──

    [Theory]
    [InlineData(@"\begin{array}{|c||*{2}{c|}} a & b \end{array}")]
    [InlineData(@"\begin{array}{@{}c@{\quad}l@{}} a & b \end{array}")]
    [InlineData(@"\begin{array}{p{2cm}l} a & b \end{array}")]
    [InlineData(@"\begin{array}{|*{2}{>{\quad}c<{\quad}|}} a & b \end{array}")]
    [InlineData(@"\begin{array}{| D{.}{.}{2} | c |} 1.5 & b \end{array}")]
    public async Task An_array_whose_column_spec_KaTeX_refuses_is_MathML_with_the_source_as_alt_text(string tex)
    {
        var mathml = await EpubV2ExportTests.SharedMath.ToMathMLAsync(tex, true, new Dictionary<string, string>());
        mathml.Should().NotBeNull();
        ((string?)XElement.Parse(mathml!).Attribute("alttext")).Should().Be(tex.Trim());
        XElement.Parse(mathml!).Descendants(M + "mtd").Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task An_intertext_splits_the_display_and_its_text_is_read_between_the_formulas(string version)
    {
        var blocks = new List<(string, string)>
        {
            ("heading", J(new { text = "Growing", level = 1 })),
            ("equation", J(new { latex = "\\begin{align*}\ny + dy &= (x + dx)^2.\n\\intertext{\\indent Doing the squaring, we get}\ny + dy &= x^2 + 2x \\cdot dx + (dx)^2.\n\\end{align*}", equationMode = "display" })),
            ("equation", J(new { latex = "\\begin{aligned}a &= b\\\\\n\\shortintertext{so that}\nc &= d\\end{aligned}", equationMode = "display" })),
            ("embed", J(new { engine = "latex", code = "\\begin{DPalign*}\ndy &= 3x^2 \\cdot dx, \\\\\n\\lintertext{and}\n\\frac{dy}{dx} &= 3x^2.\n\\end{DPalign*}" })),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(EpubV2Fixtures.Doc("Calculus"), blocks), version);
        var all = All(epub);
        foreach (var w in result.Warnings) _out.WriteLine(w);
        ReadText(epub).Should().NotContain(@"\intertext").And.NotContain(@"\lintertext").And.NotContain("[LaTeX picture]");
        all.Should().Contain("Doing the squaring, we get</span>").And.Contain(">so that</span>").And.Contain(">and</span>");
        if (version == "3.4")
        {
            result.Warnings.Should().NotContain(w => w.Contains("maths kept as LaTeX text"));
            // Six formulas, each MathML: the parts of the three displays.
            EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(M + "math")).Should().HaveCount(6);
        }
    }

    [Fact]
    public async Task LaTeX_kept_as_text_wraps_instead_of_running_off_the_page()
    {
        var blocks = new List<(string, string)>
        {
            // A tabbing (a tabular is read as an array since the third reader pass, 4 Dec 2026).
            ("equation", J(new { latex = @"\begin{tabbing} a very long row of text that KaTeX will never read as maths \= and a second cell \\ more \> more \end{tabbing}", equationMode = "display" })),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(EpubV2Fixtures.Doc("Fallback"), blocks), "3.4");
        result.Warnings.Should().Contain(w => w.StartsWith("maths kept as LaTeX text"));
        var code = Bodies(epub).SelectMany(b => b.Descendants(H + "code")).Single();
        ((string?)code.Attribute("class")).Should().Contain("tex");
        code.Ancestors(M + "math").Should().BeEmpty("XHTML text wraps; an mtext inside MathML never does");
        var css = EpubV2Fixtures.Entry(epub, "EPUB/lilia.css");
        css.Should().MatchRegex(@"code\.tex \{[^}]*white-space: pre-wrap;[^}]*overflow-wrap: anywhere;");
    }

    // ── 4. A Gutenberg book's page labels and front-matter leftovers ──

    private const string DpPreamble = """
        \newcommand{\Graphic}[2][]{\ifthenelse{\equal{#1}{}}{\includegraphics{./images/#2.pdf}}{\includegraphics[width=#1]{./images/#2.pdf}}}
        \newcommand{\Figure}[3][2.25in]{\begin{figure}[hbt]\centering\Graphic[#1]{#2}\phantomsection\label{fig:#3}\end{figure}}
        \newcommand{\DPPageSep}[2]{\Pagelabel{#2}}
        \newcommand{\Pagelabel}[1]{\phantomsection\label{#1}}
        \newcommand{\DPchg}[2]{#2}
        """;

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task Page_labels_bookmarks_lengths_and_picture_names_do_not_print_and_a_missing_picture_is_a_placeholder(string version)
    {
        var doc = EpubV2Fixtures.Doc("Calculus Made Easy") with { CustomPreamble = DpPreamble };
        var blocks = new List<(string, string)>
        {
            ("paragraph", J(new { text = @"\phantomsection\pdfbookmark[-1]{Front Matter}{Front Matter}\pdfbookmark[0]{Boilerplate}{Boilerplate}Start." })),
            ("paragraph", J(new { text = @"\Graphic[2in]{pubmark} \\[3\MySkip] MACMILLAN AND CO., ^^Limited^^ \\[\MySkip] LONDON" })),
            ("paragraph", J(new { text = @"\setlength{\MySkip}{12pt}**CALCULUS MADE EASY:** once wrote:\enlargethispage{12pt} the end." })),
            ("paragraph", J(new { text = "\\DPPageSep{001.png}{i}Page one 002.png{ii} and on; \\DPchg{colour}{color}." })),
            ("paragraph", J(new { text = "018a{1}" })),
            ("paragraph", J(new { text = "All along it the elementary triangles -12pt{\\Graphic{197b}} have the same proportion." })),
            ("paragraph", J(new { text = "as we have taken $dx$ as 019a{019b}{2}{3} quite a small part." })),
            ("paragraph", J(new { text = "the base and the height of a right-angled triangle, of which 022a{4} the slope is fixed." })),
            ("figure", J(new { src = "", caption = "", alt = "", label = "fig:6" })),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), version);
        var text = ReadText(epub);
        _out.WriteLine(text);
        foreach (var junk in new[] { "Front Matter", "Boilerplate", "pubmark", "12pt", "^^", "Limited^", "001.png", "002.png", "pngi", "018a", "019", "022a", "MySkip", "[]", "LaTeX picture" })
            text.Should().NotContain(junk);
        text.Should().Contain("Start.").And.Contain("MACMILLAN AND CO.").And.Contain("Limited").And.Contain("Page one").And.Contain("and on; color.");
        var all = All(epub);
        all.Should().Contain("<span class=\"smallcaps\">Limited</span>");
        // The figures the import left as names: placeholders that say which figure, the lone one a figure of its own.
        all.Should().Contain("[Figure 1]").And.Contain("[Figure 4]").And.Contain("[Figure 2]").And.Contain("[Figure 3]");
        all.Should().MatchRegex(version == "3.4" ? "<figure class=\"inline-figure\">" : "class=\"inline-figure\"");
        // The figure with no picture: a placeholder that names a figure, styled as one, not red.
        all.Should().Contain("[Figure]");
        EpubV2Fixtures.Entry(epub, "EPUB/lilia.css").Should().NotMatchRegex(@"\.lilia-missing-image[^{]*\{[^}]*color: #a33");
        foreach (var w in result.Warnings) _out.WriteLine(w);
    }

    [Fact]
    public async Task The_Gutenberg_books_export_holds_none_of_the_leftovers_the_reader_saw()
    {
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await EpubV2Fixtures.TesterFileAsync("gutenberg-33283-t-2026-12-04.tex"), "3.4");
        // Formulas no route converts here (no pictures in this test) stay as their LaTeX, wrapping; the prose is checked.
        var text = ReadProse(epub);
        var found = new[] { "pubmark", "^^", "12pt", "018a", "022a", "088a", "223a", "\\intertext", "\\lintertext", "[LaTeX picture]" }
            .SelectMany(junk => Regex.Matches(text, Regex.Escape(junk)).Select(m => $"{junk}: …{text[Math.Max(0, m.Index - 60)..Math.Min(text.Length, m.Index + 60)]}…"))
            .ToList();
        found.Should().BeEmpty();
        result.Warnings.Where(w => w.Contains("maths kept as LaTeX text")).Should().NotContain(w => w.Contains("intertext"),
            "the arrays still kept as text are built on the book's own cell macros (\\Td, \\PadTo), not on a column spec");
        foreach (var w in result.Warnings) _out.WriteLine(w);
    }

    // ── 5. The contents ──

    [Fact]
    public async Task The_contents_list_three_levels_by_default_and_the_NCX_lists_the_same_with_the_references()
    {
        var blocks = new List<(string, string)>
        {
            ("title", J(new { title = "Deep", author = "Tester" })),
            ("heading", J(new { text = "One", level = 1 })),
            ("heading", J(new { text = "One one", level = 2 })),
            ("heading", J(new { text = "One one one", level = 3 })),
            ("heading", J(new { text = "Too deep", level = 4 })),
            ("paragraph", J(new { text = "As \\cite{knuth84} says." })),
            ("heading", J(new { text = "Two", level = 1 })),
            ("paragraph", J(new { text = "End." })),
        };
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("Deep"), blocks, EpubV2Fixtures.Entries());
        var catalog = await CatalogAsync();
        var (epub3, _) = await EpubV2ExportTests.ExportAsync(catalog, source, "3.4");
        var (epub2, _) = await EpubV2ExportTests.ExportAsync(catalog, source, "2.0.1");

        var nav = XDocument.Parse(EpubV2Fixtures.Entry(epub3, "EPUB/nav.xhtml")).Descendants(H + "nav").First();
        var navTexts = nav.Descendants(H + "a").Select(a => a.Value).ToList();
        navTexts.Should().Equal("1 One", "1.1 One one", "1.1.1 One one one", "2 Two", "References");

        XNamespace ncx = "http://www.daisy.org/z3986/2005/ncx/";
        var toc = XDocument.Parse(EpubV2Fixtures.Entry(epub2, "EPUB/toc.ncx"));
        toc.Descendants(ncx + "navPoint").Select(p => p.Element(ncx + "navLabel")!.Value).Should().Equal(navTexts, "the NCX lists what the nav lists");
        toc.Descendants(ncx + "meta").Single(m => (string?)m.Attribute("name") == "dtb:depth").Attribute("content")!.Value.Should().Be("3");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_heading_that_refers_to_a_theorem_reads_its_number_in_the_contents_and_the_references_are_listed(string version)
    {
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await EpubV2Fixtures.TesterFileAsync("arxiv-2505.13991-abcAMM.tex"), version);
        var contents = version == "3.4" ? EpubV2Fixtures.Entry(epub, "EPUB/nav.xhtml") : EpubV2Fixtures.Entry(epub, "EPUB/toc.ncx");
        _out.WriteLine(contents);
        contents.Should().Contain("3 Proof of Theorem 1.1").And.NotContain("thm:deBr").And.Contain(">References<");
        if (version == "2.0.1") contents.Should().NotContain("$abc$", "the NCX's title is the title as text");
    }

    private static string J(object o) => JsonSerializer.Serialize(o);
}
