using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The tester's third reader pass (4 Dec 2026, launch-bot #307 comment 7420182260): the cleaned Gutenberg book printed
/// "pubmark" (its preamble renews \Graphic as a box), a page range inside one section printed the section twice, a part of
/// the book imported alone reported the other parts' labels as unknown, "([section:5])" showed in the prose, two
/// <c>\DPchg</c> formulas were pictures, and the tables and aligned blocks built on the book's own macros (<c>\Td</c>,
/// <c>\efrac</c>, <c>\TmpColA</c>, <c>\PadTo</c>) stayed LaTeX.
/// </summary>
public class EpubV2ThirdPassTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    private static readonly XNamespace M = "http://www.w3.org/1998/Math/MathML";
    private static readonly XNamespace H = "http://www.w3.org/1999/xhtml";

    public EpubV2ThirdPassTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private static string ReadText(byte[] epub) => string.Concat(EpubV2Fixtures.Xhtml(epub).Where(k => k.Key != "EPUB/nav.xhtml").OrderBy(k => k.Key)
        .SelectMany(k => k.Value.Descendants(H + "body")).SelectMany(b => b.DescendantNodes().OfType<XText>())
        .Where(t => t.Parent?.Name.LocalName is not ("annotation" or "annotation-xml")).Select(t => t.Value));

    private static string All(byte[] epub) => string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Select(k => EpubV2Fixtures.Entry(epub, k)));

    private static string J(object o) => System.Text.Json.JsonSerializer.Serialize(o);

    // 33283-clean.tex's preamble, in short: \Graphic places the picture, then a placeholder box replaces it.
    private const string CleanPreamble = """
        \newcommand{\Graphic}[2][]{%
          \ifthenelse{\equal{#1}{}}{%
            \includegraphics{./images/#2.pdf}%
          }{%
            \includegraphics[width=#1]{./images/#2.pdf}%
          }%
        }
        \newcommand{\Pagelabel}[1]
          {\phantomsection\label{#1}}
        \newcommand{\Pageref}[2][p.]{%
          \ifthenelse{\not\equal{#1}{}}{%
            \hyperref[#2]{#1~\pageref{#2}}%
          }{%
            \hyperref[#2]{\pageref{#2}}%
          }%
        }
        \newcommand{\Pagerange}[2]{%
          \ifthenelse{\equal{\pageref{#1}}{\pageref{#2}}}{%
            \hyperref[#1]{p.~\pageref{#1}}%
          }{%
            pp.~\hyperref[#1]{\pageref{#1}}--\hyperref[#2]{\pageref{#2}}%
          }%
        }
        % Placeholder figures: the Gutenberg image assets were not bundled with this fixture.
        \renewcommand{\Graphic}[2][]{%
          \ifthenelse{\equal{#1}{}}{%
            \fbox{\rule{1.6em}{1.2em}}%
          }{%
            \fbox{\rule{#1}{0.75em}}%
          }%
        }
        """;

    [Fact]
    public void A_macro_that_places_a_picture_in_any_of_its_definitions_is_a_picture_macro() =>
        EpubV2PreambleMacros.Read(CleanPreamble).Graphics.Should().Contain("Graphic");

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task The_cleaned_books_publishers_mark_is_a_figure_placeholder_not_its_file_name(string version)
    {
        var doc = EpubV2Fixtures.Doc("33283-clean") with { CustomPreamble = CleanPreamble };
        var blocks = new List<(string, string)>
        {
            ("paragraph", J(new { text = @"\Graphic[2in]{pubmark} MACMILLAN AND CO., ^^Limited^^ LONDON : BOMBAY : CALCUTTA" })),
        };
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), version);
        var text = ReadText(epub);
        _out.WriteLine(text);
        text.Should().NotContain("pubmark").And.Contain("[Figure]").And.Contain("MACMILLAN AND CO.");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_page_range_inside_one_section_names_it_once_and_across_two_names_both(string version)
    {
        var doc = EpubV2Fixtures.Doc("Calculus Made Easy") with { CustomPreamble = CleanPreamble };
        var blocks = new List<(string, string)>
        {
            ("heading", J(new { text = "Table of Standard Forms", level = 1, numbered = false })),
            ("paragraph", J(new { text = @"The forms\Pagelabel{stdforms1} go on\Pagelabel{stdforms2} here." })),
            ("heading", J(new { text = "Answers", level = 1, numbered = false })),
            ("paragraph", J(new { text = @"The answers\Pagelabel{ans1}." })),
            ("paragraph", J(new { text = @"See the forms on \Pagerange{stdforms1}{stdforms2}; and from \Pagerange{stdforms1}{ans1}." })),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), version);
        var text = ReadText(epub);
        _out.WriteLine(text);
        text.Should().NotContain("Table of Standard Forms–Table of Standard Forms")
            .And.Contain("See the forms on Table of Standard Forms;")
            .And.Contain("from Table of Standard Forms–Answers.");
        var all = All(epub);
        all.Should().Contain("#lbl-stdforms1\"").And.Contain("#lbl-ans1\"");
        result.Warnings.Should().NotContain(w => w.Contains("not in this document"));
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_reference_to_a_label_another_part_holds_is_plain_text_named_once_in_the_notes(string version)
    {
        var doc = EpubV2Fixtures.Doc("33283-slice-5") with { CustomPreamble = CleanPreamble };
        var blocks = new List<(string, string)>
        {
            ("heading", J(new { text = "XIX. On Finding Areas by Integrating", level = 1, numbered = false, label = "chap:XIX" })),
            ("paragraph", J(new { text = @"By the rule (\Pageref{diffrule}) and again (\Pageref{diffrule}), as in Chapter~\ref{chap:IX}; see \ref{chap:XIX}." })),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), version);
        foreach (var w in result.Warnings) _out.WriteLine(w);
        var text = ReadText(epub);
        _out.WriteLine(text);
        text.Should().Contain("By the rule (diffrule) and again (diffrule)").And.Contain("chap:IX").And.NotContain("[diffrule]")
            .And.NotContain("[chap:IX]").And.Contain("see On Finding Areas by Integrating.");
        result.Warnings.Should().NotContain(w => w.Contains("unknown label"));
        result.Warnings.Where(w => w.Contains("not in this document")).Should().ContainSingle()
            .Which.Should().Contain("(2)").And.Contain("diffrule").And.Contain("chap:IX").And.NotContain("chap:XIX");
    }

    // Calculus Made Easy (Project Gutenberg #33283, public domain): a \Section numbered by its own counter, referred to by
    // \Pageref{section:2}, imported from LaTeX and exported.
    private const string SectionTex = """
        \documentclass{book}
        \usepackage{ifthen}
        \usepackage{hyperref}
        \newcounter{SectionNo}
        \setcounter{SectionNo}{0}
        \newcommand\Section[2][]{%
          \section*{\centering\normalfont\normalsize\bfseries#2}%
          \refstepcounter{SectionNo}%
          \phantomsection\pdfbookmark[1]{#2}{#2}\label{section:\theSectionNo}%
          \ifthenelse{\not\equal{#1}{}}{\SetOddHead{#1}}{}%
        }
        \newcommand\Note[1]{\section*{\centering\normalfont\normalsize #1}}
        \newcommand{\Pageref}[2][p.]{%
          \ifthenelse{\not\equal{#1}{}}{%
            \hyperref[#2]{#1~\pageref{#2}}%
          }{%
            \hyperref[#2]{\pageref{#2}}%
          }%
        }
        \begin{document}
        \chapter*{XIII. Other Useful Dodges}
        \Note{NOTE TO CHAPTER III.}
        Some text.
        \Section{Partial Fractions.}
        Fractions here.
        \Section{The Die-away Curve.}
        A die-away curve.

        Here is another case---that of the \emph{die-away curve} (\Pageref{section:2}).
        \end{document}
        """;

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_heading_macro_labelled_by_its_own_counter_is_the_target_of_its_references(string version)
    {
        var source = await EpubV2Fixtures.FromTexAsync(SectionTex, "calculus-sections.tex");
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), source, version);
        foreach (var w in result.Warnings) _out.WriteLine(w);
        var text = ReadText(epub);
        _out.WriteLine(text);
        text.Should().Contain("die-away curve (The Die-away Curve.)").And.NotContain("section:2").And.NotContain("[section");
        result.Warnings.Should().NotContain(w => w.Contains("not in this document"));
    }

    // The book's maths macros (its preamble, as the import keeps it) and formulas of the book that stayed LaTeX or became
    // pictures, as the test copy stores them.
    public static TheoryData<string, string> BookFormulas() => new()
    {
        // \DPchg{as printed}{corrected}: KaTeX read the bare "#2" as a macro of no arguments.
        { "dpchg-paren", "\\frac{du}{dv} = \\frac{1}{{2v}^{\\efrac{1}{2}}};\\quad\r\n\\frac{dv}{dx} = 2x;\\quad\r\n\\frac{du}{dx} = \\frac{x}{(x^2+a)^{\\efrac{1}{2}}}.\\DPchg{)}{}" },
        { "dpchg-log", "l = \\frac{\\DPchg{\\overset{-}{1}.6990}{-0.3010}}{-0.02 \u00d7 0.4343}\r\n = 34.7~\\text{centimetres nearly}." },
        // \Td[2][r]: an optional argument, \settowidth, \ifthenelse{\equal…} and \makebox in its body.
        { "td-table", "\\begin{array}{|c||*{8}{c|}}\r\n\\hline\r\n\\rule{0pt}{16pt} \r\n\\Td[c]{x} & \\Td{-1\\Z} & \\Td[c]{0} & \\Td[c]{1\\Z} & \\Td[c]{2\\Z} & \\Td[c]{3} & \\Td{4\\Z} & \\Td{5\\Z} & \\Td{6} \\\\\r\n\\hline\r\n\\rule{0pt}{16pt} \r\n\\Td[c]{y} & \\Td{-4\\tfrac{1}{3}} & \\Td[c]{1} &  \\Td[c]{2\\tfrac{1}{3}} &  \\Td[c]{1\\tfrac{2}{3}} & \\Td[c]{1} & \\Td{2\\tfrac{1}{3}} & \\Td{7\\tfrac{2}{3}} & \\Td{19} \\\\\r\n\\hline\r\n\\end{array}" },
        // \TmpColA (a tabular of maths), \PadTo[3][c] built on \PadTxt[3][c], tabulars in an aligned.
        { "tmpcol", "\\begin{aligned}& \\TmpColA \\;\r\n  \\PadTo[l]{\\TmpColB}{u + du}\r\n  \\begin{tabular}{|c@{}}\r\n    $\\dfrac{u}{v} + \\dfrac{du}{v} - \\dfrac{u\u00b7 dv}{v^2}\\rule[-12pt]{0pt}{32pt} $\\\\\\hline\r\n  \\end{tabular}\\\\[-2.ex]\r\n& \\phantom{\\TmpColA}\r\n  \\TmpColB\\\\& \\phantom{\\TmpColA \\;u + {}}\r\n  \\begin{tabular}{@{}l@{}}\r\n    $du - \\dfrac{u\u00b7 dv}{v}$ \\\\\r\n    $du + \\dfrac{du\u00b7 dv}{v}\\rule[-12pt]{0pt}{32pt} $ \\\\\\hline\r\n  \\end{tabular}\\end{aligned}" },
        { "padto", "\\left\\{\r\n  \\begin{aligned}\r\n \\frac{d(1 + 3xy)}{dy}=3x, \\\\\r\n  \\PadTo{\\dfrac{d(1 + 3xy)}{dy}}{\\dfrac{d(x^2)}{dx}} = 2x,\r\n  \\end{aligned}\r\n\\right." },
        // \efrac in an aligned with a \raisebox{…}{\parbox{…}{text}} in it.
        { "efrac-parbox", "\\begin{aligned}y+dy &= (x+dx)^{\\efrac{1}{2}} = x^{\\efrac{1}{2}}\r\n        \\left(1 + \\frac{dx}{x} \\right)^{\\efrac{1}{2}}\\\\&= \\sqrt{x} + \\frac{1}{2} \\frac{dx}{\\sqrt{x}} - \\frac{1}{8}\r\n        \\frac{(dx)^2}{x\\sqrt{x}} +\r\n        \\raisebox{-1.5ex}{\\parbox[c]{\\TmpLen}{\\begin{center}\r\n          terms with higher\\\\\r\n          powers of $dx$.\\end{center}}}\\end{aligned}" },
    };

    [Theory]
    [MemberData(nameof(BookFormulas))]
    public async Task The_books_own_maths_macros_are_expanded_and_the_formula_is_MathML(string name, string tex)
    {
        var doc = EpubV2Fixtures.Doc("Calculus " + name) with { CustomPreamble = EpubV2Fixtures.GutenbergPreamble() };
        var blocks = new List<(string, string)> { ("equation", J(new { latex = tex, numbered = false, equationMode = "display" })) };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), "3.4");
        foreach (var w in result.Warnings) _out.WriteLine(w);
        result.Warnings.Should().NotContain(w => w.Contains("maths kept as LaTeX"));
        var all = All(epub);
        all.Should().NotContain("<img").And.NotContain("code class=\"tex");
        var maths = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(M + "math")).ToList();
        maths.Should().ContainSingle();
        EpubV2MathSchema.Problems(maths[0]).Should().BeEmpty();
        // The source stays the formula's alternative text, as written.
        ((string?)maths[0].Attribute("alttext") ?? "").Should().Contain(tex.Contains(@"\Td") ? @"\Td" : tex.Contains(@"\DPchg") ? @"\DPchg" : @"\");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_page_reference_in_a_formula_reads_its_sections_name(string version)
    {
        var doc = EpubV2Fixtures.Doc("Calculus refs") with { CustomPreamble = EpubV2Fixtures.GutenbergPreamble() };
        const string tex = "\\begin{alignedat}{4}&x^{-1} &&\\text{(\\Pageref{differlog});}\\qquad &&\r\n  \\int x^{-1}\\, dx      &&= \\log_\\epsilon x + C.\\\\&\\epsilon^x && \\text{(\\Pageref{unchanged});} &&\r\n  \\int \\epsilon^x\\, dx    &&= \\epsilon ^x + C.\\end{alignedat}";
        var blocks = new List<(string, string)>
        {
            ("heading", J(new { text = "XIV. On true Compound Interest", level = 1, numbered = false })),
            ("paragraph", J(new { text = @"The logarithm\Pagelabel{differlog} is here." })),
            ("equation", J(new { latex = tex, numbered = false, equationMode = "display" })),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), version);
        foreach (var w in result.Warnings) _out.WriteLine(w);
        var all = All(epub);
        all.Should().NotContain("ZZLILIAREF").And.NotContain(EpubV2Tokens.Open.ToString());
        if (version == "3.4")
        {
            result.Warnings.Should().NotContain(w => w.Contains("maths kept as LaTeX"));
            var math = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(M + "math")).Single();
            var mtexts = string.Join("|", math.Descendants(M + "mtext").Select(t => t.Value));
            mtexts.Should().Contain("(On true Compound Interest);").And.Contain("unchanged").And.NotContain("differlog");
            result.Warnings.Should().Contain(w => w.Contains("not in this document") && w.Contains("unchanged"));
        }
    }

    [Fact]
    public void A_macro_that_never_ends_expanding_leaves_the_formula_as_it_was()
    {
        var macros = EpubV2UserMacros.Read(@"\newcommand{\Loop}[1][x]{\Loop[#1]#1}");
        macros.Expand(@"a + \Loop b").Tex.Should().Be(@"a + \Loop b");
        // A formula without the document's own layout macros is left to KaTeX as it is.
        EpubV2UserMacros.Read(EpubV2Fixtures.GutenbergPreamble()).Expand(@"\frac{a}{b} + \efrac{1}{2}").Tex.Should().Be(@"\frac{a}{b} + \efrac{1}{2}");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task An_English_paragraph_or_phrase_in_an_Arabic_book_carries_its_language(string version)
    {
        var doc = EpubV2Fixtures.Doc("كتاب", "ar");
        var blocks = new List<(string, string)>
        {
            ("paragraph", J(new { text = "This is an English paragraph between two Arabic sections.", lang = "en" })),
            ("paragraph", J(new { text = "هذا نص عربي قصير with an English phrase في وسطه.", spanLang = "en" })),
            ("paragraph", J(new { text = "فقرة أخرى بلا إنجليزية." })),
        };
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), version);
        var all = All(epub);
        _out.WriteLine(all);
        var attr = version == "3.4" ? "lang=\"en\"" : "xml:lang=\"en\"";
        all.Should().MatchRegex($"<p[^>]* dir=\"ltr\"[^>]*{attr}[^>]*>This is an English paragraph");
        all.Should().MatchRegex($"<span dir=\"ltr\"[^>]*{attr}[^>]*>with an English phrase</span>");
        if (version == "2.0.1") all.Should().NotMatchRegex(" lang=\"en\"");
    }
}
