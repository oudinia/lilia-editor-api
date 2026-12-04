using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The tester's second reader pass (4 Dec 2026, launch-bot #307): EPUB 3 of Calculus Made Easy refused by EPUBCheck for its
/// four <c>\tag*{[\textsc{a}]}</c> displays (KaTeX's tagged layout writes <c>mtd width</c>), page references printing their
/// keys (<c>\pageref{diffrule1}</c>, <c>\Pagerange{stdforms1}{stdforms2}</c>), a label in a chapter's <c>&lt;title&gt;</c>,
/// and an optional-argument picture macro printing its file name.
/// </summary>
public class EpubV2SecondPassTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    private static readonly XNamespace M = "http://www.w3.org/1998/Math/MathML";
    private static readonly XNamespace H = "http://www.w3.org/1999/xhtml";

    public EpubV2SecondPassTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private static string ReadText(byte[] epub) => string.Concat(EpubV2Fixtures.Xhtml(epub).Where(k => k.Key != "EPUB/nav.xhtml").OrderBy(k => k.Key)
        .SelectMany(k => k.Value.Descendants(H + "body")).SelectMany(b => b.DescendantNodes().OfType<XText>())
        .Where(t => t.Parent?.Name.LocalName is not ("annotation" or "annotation-xml")).Select(t => t.Value));

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_starred_tag_is_the_lines_label_as_printed_and_no_MathML_attribute_is_one_the_schema_refuses(string version)
    {
        var doc = EpubV2Fixtures.Doc("Calculus tags") with { CustomPreamble = EpubV2Fixtures.GutenbergPreamble() };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, EpubV2Fixtures.TagStar()), version);
        foreach (var w in result.Warnings) _out.WriteLine(w);
        var maths = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(M + "math")).ToList();
        // mtd takes rowspan, columnspan and alignments only: KaTeX's tagged layout wrote width="50%" there.
        maths.SelectMany(m => m.Descendants(M + "mtd")).SelectMany(d => d.Attributes()).Select(a => a.Name.LocalName)
            .Should().NotContain("width");
        maths.Select(m => (string?)m.Attribute("alttext") ?? "").Should().NotContain(a => a.Contains(@"\tag"));
        var text = ReadText(epub);
        // \tag*: the text as printed, small capitals as capitals, without parentheses around it.
        text.Should().Contain("(i)").And.Contain("(iv)").And.NotContain("((i))").And.NotContain("([");
        if (version == "3.4")
        {
            text.Should().Contain("[A]").And.Contain("[B]").And.Contain("[C]").And.Contain("[D]").And.NotContain(@"\textsc");
            maths.Should().NotBeEmpty();
            foreach (var m in maths) EpubV2MathSchema.Problems(m).Should().BeEmpty();
        }
    }

    private const string PagePreamble = """
        \newcommand{\Pagelabel}[1]
          {\phantomsection\label{#1}}
        \newcommand{\DPPageSep}[2]{\Pagelabel{#2}}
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
        \newcommand{\Graphic}[2][]{%
          \ifthenelse{\equal{#1}{}}{%
            \IfFileExists{./images/#2.pdf}{\includegraphics{./images/#2.pdf}}{\fbox{\parbox{0.5\linewidth}{\small\textit{[Missing figure: \detokenize{./images/#2.pdf}]}}}}%
          }{%
            \IfFileExists{./images/#2.pdf}{\includegraphics[width=#1]{./images/#2.pdf}}{\fbox{\parbox{0.5\linewidth}{\small\textit{[Missing figure: \detokenize{./images/#2.pdf}]}}}}%
          }%
        }
        """;

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task Page_references_link_to_their_page_labels_and_a_picture_macro_with_an_option_is_a_placeholder(string version)
    {
        var doc = EpubV2Fixtures.Doc("Calculus Made Easy") with { CustomPreamble = PagePreamble };
        var blocks = new List<(string, string)>
        {
            ("paragraph", J(new { text = @"\Graphic[2in]{pubmark} MACMILLAN AND CO., ^^Limited^^ LONDON" })),
            ("heading", J(new { text = "IV. Simplest Cases", level = 1, numbered = false })),
            ("paragraph", J(new { text = @"The rule\Pagelabel{diffrule1} is this. \DPPageSep{045.png}{33}Then a table\Pagelabel{stdforms1} of forms\Pagelabel{stdforms2}." })),
            ("heading", J(new { text = "V. Next Stage", level = 1, numbered = false })),
            ("paragraph", J(new { text = @"By the rules already learned (pp.\ \pageref{diffrule1}~and~\Pageref{diffrule1} \textit{ante}); see the forms on \Pagerange{stdforms1}{stdforms2}, and the curve\Pagelabel{curve}." })),
            ("paragraph", J(new { text = @"Look back (\pageref{curve})." })),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(doc, blocks), version);
        foreach (var w in result.Warnings) _out.WriteLine(w);
        result.Warnings.Should().NotContain(w => w.Contains("unknown label") || w.Contains("not in this document"));
        var text = ReadText(epub);
        _out.WriteLine(text);
        text.Should().NotContain("stdforms").And.NotContain("diffrule").And.NotContain("pubmark").And.NotContain("045.png");
        text.Should().Contain("[Figure]");
        var all = string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Select(k => EpubV2Fixtures.Entry(epub, k)));
        // Each label is a target once, and each reference links to it, read as the section it is in.
        Regex.Matches(all, "id=\"lbl-diffrule1\"").Should().HaveCount(1);
        Regex.Matches(all, "href=\"[^\"]*#lbl-diffrule1\"").Should().HaveCount(2);
        // \Pagerange{stdforms1}{stdforms2} inside one section names it once (the third pass): one link, to the range's start.
        all.Should().Contain("#lbl-stdforms1\"").And.NotContain("#lbl-stdforms2\"").And.Contain("#lbl-curve\"");
        all.Should().Contain(">Simplest Cases</a>").And.Contain(">Next Stage</a>");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_chapters_title_reads_the_number_its_heading_refers_to(string version)
    {
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await EpubV2Fixtures.TesterFileAsync("arxiv-2505.13991-abcAMM.tex"), version);
        var titles = EpubV2Fixtures.Xhtml(epub).Values.Select(d => d.Descendants(H + "title").Single().Value).ToList();
        titles.Should().Contain("Proof of Theorem 1.1").And.NotContain(t => t.Contains("thm:"));
    }

    private static string J(object o) => System.Text.Json.JsonSerializer.Serialize(o);
}
