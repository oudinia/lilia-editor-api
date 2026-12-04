using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Controllers;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The precision fixes from the comparison with Pandoc and tex4ebook (4 Dec 2026, reports/2026-12-03-epub-comparison):
/// display maths inside theorems and proofs, a number and a target per labelled align line, styled letters as Unicode,
/// TikZ at its printed size, the equation's number beside it, theorems as amsthm prints them, header cells of maths with
/// a name, the warnings listed, and no link inside a link.
/// </summary>
public class EpubV2PrecisionTests : IntegrationTestBase
{
    public EpubV2PrecisionTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static readonly XNamespace H = "http://www.w3.org/1999/xhtml";
    private static readonly XNamespace M = "http://www.w3.org/1998/Math/MathML";

    private async Task<(byte[] Epub, EpubV2ExportResult Result, string All)> ExportAsync(string version = "3.4")
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        var source = new InMemoryEpubSource(EpubV2Fixtures.PrecisionDoc(), EpubV2Fixtures.Precision(), EpubV2Fixtures.Entries());
        var (epub, result) = await EpubV2ExportTests.ExportAsync(catalog, source, version, pictures: new FakeEpubPictures());
        var all = string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Where(k => !k.EndsWith("nav.xhtml")).OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));
        return (epub, result, all);
    }

    /// <summary>Every link inside the book lands on an id that exists in its file.</summary>
    private static void EveryInternalLinkLands(byte[] epub)
    {
        var docs = EpubV2Fixtures.Xhtml(epub);
        var ids = docs.ToDictionary(d => Path.GetFileName(d.Key), d => d.Value.Descendants().Select(e => (string?)e.Attribute("id")).Where(i => i is not null).ToHashSet());
        foreach (var (name, doc) in docs)
            foreach (var href in doc.Descendants(H + "a").Select(a => (string?)a.Attribute("href")).Where(h => h is not null && !h.Contains(':')))
            {
                var parts = href!.Split('#');
                var file = parts[0].Length == 0 ? Path.GetFileName(name) : parts[0];
                ids.Should().ContainKey(file, href);
                if (parts.Length > 1) ids[file].Should().Contain(parts[1], $"{href} in {name} lands on an id");
            }
    }

    /// <summary>The text a reader sees outside the maths.</summary>
    private static string Visible(XElement e) =>
        string.Concat(e.DescendantNodes().OfType<XText>().Where(t => !t.Ancestors(M + "math").Any()).Select(t => t.Value));

    private static XElement Block(byte[] epub, string id) =>
        EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants()).Single(e => (string?)e.Attribute("id") == id);

    [Fact]
    public async Task Display_maths_inside_a_lemma_and_a_proof_is_displayed_MathML_not_stripped_LaTeX()
    {
        var (epub, result, all) = await ExportAsync();
        var lemma = Block(epub, "lem-sums");
        Visible(lemma).Should().NotContain("gather").And.NotContain("_k=0");
        var shown = lemma.Descendants(M + "math").Where(m => (string?)m.Attribute("display") == "block").ToList();
        shown.Should().ContainSingle("the gather is one displayed formula");
        shown[0].Descendants(M + "mtext").Select(t => t.Value).Should().Contain(new[] { "(2)", "(3)" }, "each line of the gather has its number");

        var proof = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(H + "div")).Single(d => ((string?)d.Attribute("class") ?? "").Contains("thm-proof"));
        proof.Descendants(M + "math").Should().Contain(m => (string?)m.Attribute("display") == "block", "the proof's equation* is displayed");
        Visible(proof).Should().NotContain("equation");
        result.Warnings.Should().NotContain(w => (w.Contains("unknown label") || w.Contains("not in this document")), string.Join("; ", result.Warnings));
    }

    [Fact]
    public async Task An_align_with_a_label_per_line_numbers_each_line_and_each_eqref_links_to_its_line()
    {
        var (epub, result, all) = await ExportAsync();
        all.Should().NotContain("[eq:series]").And.NotContain("[eq:flux]").And.NotContain("[eq:sums]");
        var refs = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(H + "a")).Where(a => ((string?)a.Attribute("href") ?? "").Contains("#b") && a.Value.StartsWith('('))
            .GroupBy(a => a.Value).ToDictionary(g => g.Key, g => (string)g.First().Attribute("href")!);
        refs.Keys.Should().Contain(new[] { "(2)", "(3)", "(4)", "(5)" }, "the lemma's two lines and the align's two lines (eq:one is cited only inside a link)");
        refs["(4)"].Should().NotBe(refs["(5)"], "each line is its own target");
        refs["(2)"].Should().NotBe(refs["(3)"]);
        var align = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(M + "mtr")).Where(r => r.Attribute("id") is not null).ToList();
        align.Select(r => r.Descendants(M + "mtext").Last().Value).Should().Contain(new[] { "(4)", "(5)" });
        EveryInternalLinkLands(epub);
        result.Warnings.Should().NotContain(w => (w.Contains("unknown label") || w.Contains("not in this document")));
    }

    [Fact]
    public async Task Styled_letters_are_the_Unicode_mathematical_letters()
    {
        var (_, _, all) = await ExportAsync();
        all.Should().Contain("<mi>ℝ</mi>").And.Contain("𝒪").And.Contain("𝖳").And.Contain("𝔤").And.Contain("ℒ");
        all.Should().NotContain("mathvariant=\"double-struck\"").And.NotContain("mathvariant=\"script\"").And.NotContain("mathvariant=\"sans-serif\"");
        EpubV2MathVariants.Letter("double-struck", 'N').Should().Be("ℕ");
        EpubV2MathVariants.Letter("bold", '1').Should().Be("𝟏");
        EpubV2MathVariants.Apply("<mi mathvariant=\"bold\">α</mi>").Should().Be("<mi mathvariant=\"bold\">α</mi>", "Greek is left as it was");
        EpubV2MathText.TryXhtml("<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mi>𝒪</mi></math>").Should().BeNull("EPUB 2 draws a letter beyond the BMP");
    }

    [Fact]
    public async Task A_TikZ_picture_prints_at_its_PDF_size_with_its_labels_as_large_as_the_text()
    {
        var (_, _, all) = await ExportAsync();
        // The fake SVG is 20 pt wide: on 10 pt text, 2 em.
        all.Should().MatchRegex("<img [^>]*class=\"drawn\" style=\"width:2em\"");
        new EpubV2Picture(System.Text.Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"178.6\" height=\"107\">"), "image/svg+xml")
            .WidthEm.Should().Be(17.86);
    }

    [Fact]
    public async Task The_number_sits_beside_the_equation_and_wide_formulas_scroll()
    {
        var (epub, _, _) = await ExportAsync();
        var css = EpubV2Fixtures.Entry(epub, "EPUB/lilia.css");
        css.Should().Contain("display: flex").And.Contain("overflow-x: auto").And.NotContain("float: right");
        var eq = Block(epub, "eq-one");
        eq.Elements().Select(e => (string?)e.Attribute("class")).Should().Equal("eq-body", "eq-number");
        eq.Elements().Last().Value.Should().Be("(1)");
    }

    [Fact]
    public async Task Theorems_read_as_amsthm_prints_them()
    {
        var (epub, _, _) = await ExportAsync();
        var theorem = Block(epub, "thm-gelfand");
        ((string)theorem.Attribute("class")!).Should().Contain("thm-plain");
        var first = theorem.Elements(H + "p").First();
        first.Elements().First().Attribute("class")!.Value.Should().Be("theorem-head", "the head runs into the first paragraph");
        first.Value.Should().StartWith("Theorem 1.1 (Gelfand). For every matrix norm");

        Block(epub, "lem-sums").Elements(H + "p").First().Value.Should().StartWith("Lemma 1.2.", "the lemma shares the theorem counter, within the section");
        var definition = Block(epub, "def-rho");
        ((string)definition.Attribute("class")!).Should().Contain("thm-definition");
        definition.Value.Should().StartWith("Definition 1 (Spectral radius).");
        EpubV2Fixtures.Entry(epub, "EPUB/lilia.css").Should().Contain(".thm-plain p { font-style: italic; }");
        var refs = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(H + "a")).Select(a => a.Value);
        refs.Should().Contain("1.2", "Lemma~\\ref{lem:sums} prints the shared number");
    }

    [Fact]
    public void The_theorem_kinds_are_read_from_the_preamble()
    {
        var kinds = EpubV2Theorems.Read(EpubV2Fixtures.PrecisionPreamble + "\n\\theoremstyle{remark}\\newtheorem{remark}{Remark}\\newtheorem{claim}[lemma]{Claim}");
        kinds["lemma"].Counter.Should().Be("theorem");
        kinds["lemma"].Within.Should().Be("section");
        kinds["claim"].Counter.Should().Be("theorem");
        kinds["definition"].Style.Should().Be("definition");
        EpubV2Theorems.StyleOf(kinds, "remark").Should().Be("remark");
        EpubV2Theorems.StyleOf(kinds, "corollary").Should().Be("plain", "Lilia's own kinds are plain, as in the PDF");
    }

    [Fact]
    public async Task A_header_cell_of_maths_alone_has_a_name()
    {
        var (epub, _, _) = await ExportAsync();
        var headers = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(H + "th")).ToList();
        headers.Should().HaveCount(3);
        headers[1].Descendants(M + "math").Single().Attribute("aria-label")!.Value.Should().Be("Δx");
        headers[2].Descendants(M + "math").Single().Attribute("aria-label")!.Value.Should().Be("r");
        headers[0].Descendants(M + "math").Should().BeEmpty();
        var (epub2, _, _) = await ExportAsync("2.0.1");
        EpubV2Fixtures.Entry(epub2, EpubV2Fixtures.Xhtml(epub2).Keys.First(k => EpubV2Fixtures.Entry(epub2, k).Contains("<th"))).Should().NotContain("aria-label");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_link_never_holds_a_link(string version)
    {
        var (epub, result, all) = await ExportAsync(version);
        var nested = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(H + "a")).Where(a => a.Ancestors(H + "a").Any()).ToList();
        nested.Select(a => a.Parent!.ToString()).Should().BeEmpty();
        all.Should().Contain("see https://example.org/b</a>").And.Contain("as [1] says</a>").And.Contain("by (1)</a>");
        all.Should().MatchRegex(@"noted</a><a [^>]*class=""noteref""", "the note's mark follows the link");
        result.Warnings.Should().Contain(w => w.Contains("a link inside a link's text"))
            .And.Contain(w => w.Contains("a citation inside a link's text"))
            .And.Contain(w => w.Contains("a reference inside a link's text"))
            .And.Contain(w => w.Contains("a note inside a link's text"));
    }

    /// <summary>
    /// Every KaTeX environment's MathML keeps to EPUB's MathML schema (4 Dec 2026, the tester's Gutenberg book: a
    /// one-column aligned got columnspacing="", which EPUBCheck refuses). The lengths and keywords are read with the
    /// schema's own pattern (EPUBCheck 5.4.0, mathml3-common.rnc).
    /// </summary>
    [Fact]
    public async Task KaTeX_MathML_attributes_keep_to_the_schema()
    {
        var length = new Regex(@"^((-?[0-9]*([0-9]\.?|\.[0-9])[0-9]*(e[mx]|in|cm|mm|p[xtc]|%)?)|(negative)?((very){0,2}thi(n|ck)|medium)mathspace)$");
        var macros = new Dictionary<string, string>();
        foreach (var tex in EpubV2Fixtures.KatexEnvironments)
        {
            var display = EpubV2DisplayMath.Read(tex);
            var mathml = await EpubV2ExportTests.SharedMath.ToMathMLAsync(display.Tex, true, macros);
            mathml.Should().NotBeNull(tex);
            foreach (Match a in Regex.Matches(mathml!, @"\s(columnspacing|rowspacing|framespacing)=""([^""]*)"""))
                a.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Should().NotBeEmpty($"{a.Value} in {tex}")
                    .And.OnlyContain(t => length.IsMatch(t), $"{a.Value} in {tex}");
        }
        EpubV2MathAttributes.Sanitize("<mtable rowspacing=\"0.25em\" columnalign=\"right\" columnspacing=\"\">")
            .Should().Be("<mtable rowspacing=\"0.25em\" columnalign=\"right\">");
        EpubV2MathAttributes.Sanitize("<mpadded width=\"+0.5em\"><mspace width=\"wide\"/>").Should().Be("<mpadded width=\"+0.5em\"><mspace/>");
    }

    [Fact]
    public void The_warning_list_is_short_lines_url_encoded_and_capped()
    {
        var warnings = Enumerable.Range(1, 30).Select(i => $"warning {i}: " + new string('x', 200)).Append("warning 1: " + new string('x', 200)).ToList();
        var lines = EpubV2WarningList.Lines(warnings);
        lines.Should().HaveCount(EpubV2WarningList.MaxLines + 1);
        lines.Take(EpubV2WarningList.MaxLines).Should().OnlyContain(l => l.Length <= EpubV2WarningList.MaxLength);
        lines[^1].Should().Be("… and 10 more");
        var header = EpubV2WarningList.Header(warnings);
        header.Length.Should().BeLessThanOrEqualTo(4000);
        header.Should().MatchRegex("^[A-Za-z0-9%._~-]+$", "a header holds ASCII only");
        var decoded = Uri.UnescapeDataString(header).Split('\n');
        decoded[0].Should().StartWith("warning 1:");
        decoded[^1].Should().MatchRegex(@"^… and \d+ more$");
    }

    [Fact]
    public async Task The_export_answers_its_warnings_as_a_list()
    {
        var owner = $"epubv2-warnlist-{Guid.NewGuid():N}";
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "Warnings");
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"See \\ref{nowhere} and \\href{https://example.org}{a \\url{https://example.org/x}}."}""", 0);
        await using var on = Fixture.Factory.WithWebHostBuilder(b => b.UseSetting("Features:EpubExportV2", "true"));
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", owner);

        var response = await client.GetAsync($"/api/documents/{doc.Id}/export/epub?check=false");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("X-Lilia-Epub-Warnings").Single().Should().Be("2");
        var list = Uri.UnescapeDataString(response.Headers.GetValues("X-Lilia-Epub-Warning-List").Single()).Split('\n');
        list.Should().HaveCount(2).And.Contain("references to labels not in this document, written as plain text (1): nowhere").And.Contain(l => l.Contains("a link inside a link's text"));
    }
}
