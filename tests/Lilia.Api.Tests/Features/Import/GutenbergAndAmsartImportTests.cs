using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// Two kinds of LaTeX the tester imported on 3 Dec 2026, as synthetic fixtures of the same shape (no real text):
/// a Project Gutenberg book (boilerplate header, ifthen switches, a licence environment, \def and \csname macros, a
/// trailer of tool settings after \end{document}), and an arXiv note in amsart (maths in the title, \address,
/// \email, \thanks, \dedicatory, \subjclass, \keywords). Each goes through the real import route and the real
/// LaTeX export; the TeX ones compile it.
/// </summary>
public class GutenbergAndAmsartImportTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public GutenbergAndAmsartImportTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    internal static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tester-files", name));

    private string _user = "";

    /// <summary>The PDF through the API's own route, as the editor's preview asks for it, with the problems LaTeX went past.</summary>
    private async Task<(System.Net.HttpStatusCode Status, string Problems, string Body)> PdfAsync(Guid docId)
    {
        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/documents/{docId}/export/pdf?engine=pdflatex");
        var problems = res.Headers.TryGetValues("X-Compile-Problem-Lines", out var v) ? Uri.UnescapeDataString(v.First()) : "";
        var body = res.IsSuccessStatusCode ? "" : await res.Content.ReadAsStringAsync();
        _out.WriteLine($"pdf route: {(int)res.StatusCode}; problems: {problems}; {body}");
        return (res.StatusCode, problems, body);
    }

    private async Task<(Document Doc, List<Block> Blocks, string Latex)> ImportAsync(string fileName)
    {
        var user = _user = $"gut-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(user);
        using var client = CreateClientAs(user);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(Fixture(fileName)));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/x-tex");
        form.Add(file, "file", fileName);
        var res = await client.PostAsync("/api/lilia/imports/latex?autoFinalize=true", form);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        var sessionId = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("sessionId").GetGuid();

        Guid? docId = null;
        for (var i = 0; i < 120 && docId is null; i++)
        {
            await using var db0 = base.Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
            var s = await db0.ImportReviewSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sessionId);
            if (s?.Status == "imported" && s.DocumentId.HasValue) docId = s.DocumentId; else await Task.Delay(500);
        }
        docId.Should().NotBeNull("the import finishes");

        await using var db = base.Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
        var doc = await db.Documents.AsNoTracking().Include(d => d.Blocks).Include(d => d.BibliographyEntries).FirstAsync(d => d.Id == docId);
        var blocks = doc.Blocks.OrderBy(b => b.SortOrder).ToList();
        var latex = new LaTeXExportService(db, null!, NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, blocks, doc.BibliographyEntries.ToList(), new LaTeXExportOptions());
        _out.WriteLine($"title: {doc.Title}");
        _out.WriteLine($"preamble:\n{doc.CustomPreamble}\n---");
        foreach (var b in blocks) _out.WriteLine($"{b.SortOrder} {b.Type}: {b.Content.RootElement.GetRawText()}");
        return (doc, blocks, latex);
    }

    private static string Text(Block b, string field = "text") =>
        b.Content.RootElement.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    [Fact]
    public async Task A_Gutenberg_book_reads_as_the_book_with_its_licence_in_one_section_at_the_end()
    {
        var (doc, blocks, latex) = await ImportAsync("gutenberg-shaped-2026-12-03.tex");

        doc.Title.Should().Be("A Little Book of Growth", "the header's Title: line, the source having no \\title");
        var all = string.Join("\n", blocks.Select(b => b.Content.RootElement.GetRawText()));
        all.Should().NotContain("PGtext").And.NotContain("ControlwordReplace").And.NotContain("lprep");
        blocks.Where(b => b.Type == "equation").Select(b => Text(b, "latex")).Should().NotContain(l => l.Contains("BY A. N. AUTHOR"),
            "a line break with a skip, \\\\[2ex], doesn't open display maths");
        blocks.Where(b => b.Type == "heading").Select(b => Text(b)).Should().Equal("Prologue", "Chapter I. On Small Quantities", "Project Gutenberg licence");
        var licence = blocks.SkipWhile(b => Text(b) != "Project Gutenberg licence").Skip(1).ToList();
        licence.Should().ContainSingle().Which.Type.Should().Be("code");
        Text(licence[0], "code").Should().Contain("START OF THIS FREE LIBRARY EBOOK").And.Contain("Produced by volunteers").And.Contain("THE FULL LICENCE");
        blocks.Last().Should().BeSameAs(licence[0], "the boilerplate is at the end, the book first");

        var preamble = doc.CustomPreamble!;
        preamble.Should().Contain("\\newboolean{ForPrinting}");
        preamble.Should().Contain("\\ifthenelse{\\boolean{ForPrinting}}{%");
        System.Text.RegularExpressions.Regex.Matches(preamble, @"\\newcommand\{\\HLinkColor\}").Count.Should().Be(2, "both branches, inside the one switch");
        preamble.Should().Contain("\\expandafter\\def\\csname PGsep\\endcsname");
        preamble.Should().Contain("{\\end{alltt}}", "the environment's end part, on the line after a comment");
        preamble.Should().Contain("\\iftrue\n  \\HalfTitletrue\n\\fi");
        latex.Should().Contain("\\chapter*{Prologue}");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_Gutenberg_book_compiles_without_a_LaTeX_problem()
    {
        var (doc, _, _) = await ImportAsync("gutenberg-shaped-2026-12-03.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty("the preamble's switches, \\csname macro and licence environment are kept whole");
    }

    [Fact]
    public async Task An_amsart_title_keeps_its_maths_in_the_LaTeX()
    {
        var (doc, blocks, latex) = await ImportAsync("amsart-note-2026-12-03.tex");
        Text(blocks[0], "title").Should().Be("A note on $abc$ triples with $c < 2^{n}$");
        latex.Should().Contain("\\title[On $abc$ triples]{A note on $abc$ triples with $c < 2^{n}$}", "maths in the title is maths, not \\$ signs");
        latex.Should().Contain("\\subjclass[2020]{Primary 11D75; Secondary 11J25}").And.Contain("\\dedicatory{To the memory of a teacher.}");
        latex.Should().Contain("\\email{ben@example.org}\n\\urladdr{https://example.org/~ben}", "amsart's \\urladdr is kept with its author (4 Dec 2026)");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task An_amsart_note_compiles_without_a_LaTeX_problem_and_its_references_are_numbered_after_the_import()
    {
        var (doc, _, _) = await ImportAsync("amsart-note-2026-12-03.tex");
        // The numbers measured in the background right after the import (ImportedLabelNumbers), before any PDF.
        string? numbers = null;
        for (var i = 0; i < 120 && numbers is null; i++)
        {
            await using var db = base.Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
            numbers = await db.Documents.AsNoTracking().Where(d => d.Id == doc.Id).Select(d => d.LabelNumbers).FirstAsync();
            if (numbers is null) await Task.Delay(500);
        }
        numbers.Should().NotBeNull("the import measures its labels' numbers without waiting for a PDF");
        var parsed = Lilia.Engines.LabelNumbers.Parse(numbers);
        parsed["sec:intro"].Number.Should().Be("1");
        parsed["thm:main"].Number.Should().Be("1.1");

        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }
    // ── The tester's retest, 4 Dec 2026 ─────────────────────────────────

    /// <summary>The references index as the editor asks for it, right after the import (no compile).</summary>
    private async Task<Dictionary<string, string?>> ReferenceNumbersAsync(Guid docId)
    {
        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/documents/{docId}/references");
        res.IsSuccessStatusCode.Should().BeTrue();
        using var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("targets").EnumerateArray()
            .ToDictionary(t => t.GetProperty("key").GetString()!, t => t.GetProperty("number").ValueKind == JsonValueKind.String ? t.GetProperty("number").GetString() : null);
    }

    [Fact]
    public async Task A_proofreaders_book_reads_without_its_macros_and_its_licence_is_fixed_width()
    {
        var (_, blocks, latex) = await ImportAsync("gutenberg-dp-macros-2026-12-04.tex");

        var all = string.Join("\n", blocks.Select(b => b.Content.RootElement.GetRawText()));
        all.Should().NotContain("phantomsection").And.NotContain("pdfbookmark").And.NotContain("DPtypo").And.NotContain("DPnote").And.NotContain("\\\\TNote");
        blocks.Where(b => b.Type == "heading").Select(b => Text(b)).Should().Contain(["Preface", "Prologue", "Of Small Things", "A note.", "Project Gutenberg licence"]);
        blocks.Should().Contain(b => b.Type == "paragraph" && Text(b).Contains("a small part.") && Text(b).Contains("\\footnote{A word was missing"));
        var licence = blocks.SkipWhile(b => Text(b) != "Project Gutenberg licence").Skip(1).ToList();
        licence.Should().ContainSingle().Which.Type.Should().Be("code");
        Text(licence[0], "code").Should().Contain("THE FULL LICENCE").And.Contain("Produced by volunteers");
        latex.Should().NotContain("\\normalsizeTHOSE");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_proofreaders_book_compiles_its_missing_publishers_mark_a_frame()
    {
        var (doc, _, _) = await ImportAsync("gutenberg-dp-macros-2026-12-04.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }

    [Fact]
    public async Task An_amsart_authors_affiliation_written_in_author_is_its_lines()
    {
        var (_, blocks, _) = await ImportAsync("amsart-arxiv-macros-2026-12-04.tex");

        Text(blocks[0], "author").Should().StartWith(@"Ada Example\\Department of Mathematics\\Example University\\ada@example.org");
    }

    [Fact]
    public async Task The_arXiv_papers_operator_reaches_the_editor_and_its_references_are_numbered_at_once()
    {
        var (doc, blocks, _) = await ImportAsync("arxiv-2505.13991-abcAMM.tex");

        doc.CustomPreamble.Should().Contain(@"\DeclareMathOperator\rad{rad}").And.Contain(@"\numberwithin{equation}{section}");
        Lilia.Engines.MathMacros.ForEditor(doc.CustomPreamble).Should().Contain(@"\rad", @"\operatorname{rad}");
        Text(blocks[0], "author").Should().StartWith(@"Jared Duker Lichtman\\Department of Mathematics\\Stanford University");

        // No compile yet: the numbers the structure gives, as the PDF prints them (theorems within sections, one counter
        // shared by the kinds; equations within sections).
        var numbers = await ReferenceNumbersAsync(doc.Id);
        numbers.Should().Contain("thm:deBr", "1.1").And.Contain("thm:power", "1.2").And.Contain("lem:div", "2.1")
            .And.Contain("lem:radical", "2.2").And.Contain("cor:rad", "2.3").And.Contain("eq:abc", "1.1");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_arXiv_paper_compiles_without_a_LaTeX_problem()
    {
        var (doc, _, _) = await ImportAsync("arxiv-2505.13991-abcAMM.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }

}

/// <summary>The preamble pieces of a Project Gutenberg book, read without a database (3 Dec 2026).</summary>
public class GutenbergPreambleTests
{
    [Fact]
    public void A_switch_is_kept_whole_and_the_packages_it_loads_are_left_to_the_package_list()
    {
        var source = "\\documentclass{book}\n\\usepackage{ifthen}\n\\newboolean{P}\n\\ifthenelse{\\boolean{P}}{%\n  \\usepackage[draft]{graphicx}\n  \\newcommand{\\X}{a}%\n}{%\n  \\newcommand{\\X}{b}%\n}\n\\begin{document}\nx\n\\end{document}\n";
        var preamble = LatexPreambleExtractor.Extract(source).CustomPreamble!;
        preamble.Should().Be("\\newboolean{P}\n\\ifthenelse{\\boolean{P}}{%\n  \n  \\newcommand{\\X}{a}%\n}{%\n  \\newcommand{\\X}{b}%\n}");
    }

    [Fact]
    public void A_tex_conditional_is_kept_whole_but_one_in_a_macro_body_stays_in_its_macro()
    {
        var source = "\\documentclass{article}\n\\newif\\ifdraft\n\\ifdraft\n\\newcommand{\\Y}{d}\n\\else\n\\newcommand{\\Y}{f}\n\\fi\n\\newcommand{\\Z}{\\ifmmode z\\else t\\fi}\n\\begin{document}\n\\iftrue body\\fi\n\\end{document}\n";
        var statements = Lilia.Import.Services.LatexDefinitions.Statements(source).Select(s => s.Text).ToList();
        statements.Should().Equal("\\newif\\ifdraft", "\\ifdraft\n\\newcommand{\\Y}{d}\n\\else\n\\newcommand{\\Y}{f}\n\\fi", "\\newcommand{\\Z}{\\ifmmode z\\else t\\fi}");
    }

    [Fact]
    public void A_csname_definition_keeps_its_expandafter()
    {
        var statements = Lilia.Import.Services.LatexDefinitions.Statements("\\expandafter\\def\\csname PGsep\\endcsname{* * *}\n").Select(s => s.Text);
        statements.Should().Equal("\\expandafter\\def\\csname PGsep\\endcsname{* * *}");
    }

    [Fact]
    public async Task A_line_break_with_a_skip_is_not_display_maths_and_a_heading_macro_is_its_heading()
    {
        var doc = await new Lilia.Import.Services.LatexParser().ParseTextAsync(
            "\\documentclass{book}\n\\newcommand{\\Chapter}[2][]{\\cleardoublepage\\chapter*{#2}}\n\\begin{document}\n{\\Large TITLE}\\\\[2ex]\nBY SOMEONE\n\n\\Chapter[Short]{The Long Title}\nText with \\[ x^2 \\] maths.\n\\end{document}\n",
            new Lilia.Import.Interfaces.LatexImportOptions { ConvertDisplayMath = true, ConvertEquationEnvironments = true });
        doc.Elements.OfType<Lilia.Import.Models.ImportEquation>().Should().ContainSingle();
        doc.Elements.OfType<Lilia.Import.Models.ImportHeading>().Should().ContainSingle().Which.Text.Should().Be("The Long Title");
    }

}
