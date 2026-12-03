using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Admin.Security;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The structure of each document a person created (3 Dec 2026, the owner: "an admin page or section for the structure of
/// each created document per user"), and the rule it keeps: what Lilia told a user on 2 Dec, our checks "look at the
/// structure, not at what you wrote". Every text field of every block below holds the marker <see cref="Secret"/> (the
/// title, headings, paragraphs, captions, table cells, list items, equations, code, raw LaTeX, labels, cite keys, the
/// image's file name, the bibliography): the pages must show the structure and never the marker.
/// </summary>
[Collection("Admin")]
public sealed class DocumentStructureTests(AdminFixture fx) : IDisposable
{
    private const string Secret = "ZQXSECRET";
    private readonly string _dir = Directory.CreateTempSubdirectory("doc-structure-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static Block B(Guid doc, int order, string type, string json, Guid? id = null) => new()
    {
        Id = id ?? Guid.NewGuid(), DocumentId = doc, Type = type, SortOrder = order, Content = JsonDocument.Parse(json),
    };

    /// <summary>A thesis-like document: every block type the page describes, and one of each red flag the checks look for.</summary>
    private static IEnumerable<Block> Thesis(Guid doc) =>
    [
        B(doc, 0, "title", $$"""{"title":"\\ttitle","author":"{{Secret}} Author"}"""),
        B(doc, 1, "heading", $$"""{"text":"{{Secret}} Introduction","level":1,"label":"sec:{{Secret}}"}"""),
        B(doc, 2, "paragraph", $$"""{"text":"{{Secret}} prose with a citation @cite{{{Secret}}key} and \\citep{{{Secret}}two}, see \\ref{sec:{{Secret}}}."}"""),
        B(doc, 3, "paragraph", """{"text":"\\zqxemptypage"}"""),
        B(doc, 4, "heading", $$"""{"text":"{{Secret}} Background","level":2,"numbered":false}"""),
        B(doc, 5, "equation", $$"""{"latex":"\\{{Secret}} = mc^2","equationMode":"display","label":"eq:{{Secret}}"}"""),
        B(doc, 6, "figure", $$"""{"src":"figures/{{Secret}}-plot.PNG","caption":"{{Secret}} caption","width":0.8}"""),
        B(doc, 7, "figure", $$"""{"src":"","caption":"{{Secret}} lost"}"""),
        B(doc, 8, "table", $$"""{"headers":["{{Secret}}","b"],"rows":[["\\makecell{{{Secret}}}","2"],["3","4"]],"caption":"{{Secret}}"}"""),
        B(doc, 9, "list", $$"""{"items":["{{Secret}} one","{{Secret}} two","three"],"ordered":true}"""),
        B(doc, 10, "code", $$"""{"code":"print('{{Secret}}')\nexit()","language":"python"}"""),
        B(doc, 11, "embed", $$"""{"code":"\\begin{tikzcd}{{Secret}}\\end{tikzcd}","engine":"latex"}"""),
        B(doc, 12, "paragraph", $$"""{"text":"\\include{{{Secret}}Biography}"}"""),
        B(doc, 13, "bibliography", $$"""{"entries":[{"key":"{{Secret}}key","title":"{{Secret}} paper"}]}"""),
    ];

    private async Task<(string Owner, Guid Live, Guid Trashed)> SeedAsync()
    {
        var owner = $"struct-{Guid.NewGuid():N}"[..26];
        Guid live = Guid.NewGuid(), trashed = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = owner, Email = $"{owner}@lilia.test", CreatedAt = now, UpdatedAt = now });
        db.Documents.Add(new Document
        {
            Id = live, OwnerId = owner, Title = $"{Secret} my private thesis", CreatedAt = now.AddDays(-2), UpdatedAt = now,
            LatexDocumentClass = "report", LatexEngine = "xelatex", Language = "fr", PaperSize = "a4",
            HeaderText = $"{Secret} header", AiSummary = $"{Secret} summary",
        });
        db.Documents.Add(new Document
        {
            Id = trashed, OwnerId = owner, Title = $"{Secret} old draft", CreatedAt = now.AddDays(-9), UpdatedAt = now.AddDays(-5), DeletedAt = now.AddDays(-1),
        });
        db.Blocks.AddRange(Thesis(live));
        db.Blocks.Add(B(trashed, 0, "paragraph", $$"""{"text":"{{Secret}} in the bin"}"""));
        db.BibliographyEntries.Add(new BibliographyEntry
        {
            Id = Guid.NewGuid(), DocumentId = live, CiteKey = $"{Secret}key", EntryType = "article",
            Data = JsonDocument.Parse($$"""{"title":"{{Secret}} title"}"""), FormattedText = $"{Secret} formatted",
        });
        db.ImportReviewSessions.Add(new ImportReviewSession
        {
            Id = Guid.NewGuid(), OwnerId = owner, DocumentId = live, DocumentTitle = $"{Secret} thesis", SourceFormat = "tex",
            QualityScore = 99, RawImportData = $"\\documentclass{{report}} {Secret}", Status = "imported", CreatedAt = now.AddDays(-2), UpdatedAt = now,
        });
        db.LaTeXCompilationEvents.Add(new LaTeXCompilationEvent
        {
            Id = Guid.NewGuid(), UserId = owner, DocumentId = live, EventType = "render_pdf", Success = false,
            ErrorCategory = "undefined_control_sequence", ErrorToken = "\\badcmd", ErrorRaw = $"l.12 {Secret} \\badcmd", OccurredAt = now.AddMinutes(-5),
        });
        await db.SaveChangesAsync();
        return (owner, live, trashed);
    }

    /// <summary>The checker's file with one review of <paramref name="doc"/> (the schema of ops/import-review.py).</summary>
    private string Reviews(Guid doc)
    {
        var path = Path.Combine(_dir, "reviews.db");
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            create table reviews (id integer primary key, session_id text, document_id text not null, user_id text not null,
              user_email_masked text not null, source_format text, via text not null, imported_at text not null, reviewed_at text not null,
              verdict text not null, problem_count integer not null, importer_score integer, importer_warnings integer not null default 0,
              block_count integer not null, block_types text not null, summary text not null, checker_version text not null,
              has_source integer not null default 0, unique (document_id, checker_version));
            insert into reviews values (41, null, '{doc}', 'u', 'str…@lilia.test', 'tex', 'upload', '2026-12-02T04:32:00Z',
              '2026-12-02T10:28:00Z', 'problems', 7, 99, 2, 14, '{"{}"}', 'summary', '1', 1);
            """;
        cmd.ExecuteNonQuery();
        return path;
    }

    private HttpClient Client(string? reviewsPath = null)
    {
        var factory = fx.Factory.WithWebHostBuilder(b => b.UseSetting("ImportReviews:DbPath", reviewsPath ?? Path.Combine(_dir, "none.db")));
        var c = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Add(AdminAccess.Header, AdminFixture.Token(AdminFixture.AdminEmail));
        return c;
    }

    private static string Row(string html, Guid doc) =>
        Regex.Match(html, $"<tr[^>]*data-document-id=\"{doc}\".*?</tr>", RegexOptions.Singleline).Value;

    [Fact]
    public async Task The_user_page_lists_each_document_s_structure_with_the_trash_folded_and_no_text()
    {
        var (owner, live, trashed) = await SeedAsync();
        using var client = Client(Reviews(live));

        // Read as a reader sees it: entities decoded, line breaks in the markup as spaces.
        var html = Regex.Replace(WebUtility.HtmlDecode(await client.GetStringAsync($"/users/{owner}")), @"\s+", " ");

        html.Should().NotContain(Secret, "the section shows the structure, never a title or a word of the text");
        html.Should().NotContainEquivalentOf(Secret);

        // The live document in the documents table, the trashed one only in the folded Trash.
        var liveTable = Regex.Match(html, "<table class=\"cards\"[^>]*data-testid=\"admin-user-documents\".*?</table>", RegexOptions.Singleline).Value;
        var trashTable = Regex.Match(html, "<details[^>]*data-testid=\"admin-user-documents-trash\".*?</details>", RegexOptions.Singleline).Value;
        liveTable.Should().Contain(live.ToString()).And.NotContain(trashed.ToString());
        trashTable.Should().Contain("In the Trash (1)").And.Contain(trashed.ToString()).And.Contain("in trash").And.NotContain(live.ToString());

        var row = Row(liveTable, live);
        row.Should().Contain("<strong>14</strong>: 3 paragraphs, 2 figures, 2 headings, 1 bibliography, 1 code block, 1 raw-LaTeX block, 1 equation, 1 list, 1 table, 1 title block");
        row.Should().Contain("headings levels 1–2").And.Contain("2 figures (1 with an image, 1 without)").And.Contain("1 table ·")
            .And.Contain("2 references, 2 citations").And.Contain("2 labels");
        row.Should().Contain("report · xelatex · fr · a4");
        row.Should().Contain("imported, LaTeX").And.Contain($"href=\"import-reviews/41\"").And.Contain(">Problems<");
        row.Should().Contain("failed, Unknown command \\badcmd");
        row.Should().Contain($"href=\"documents/{live}/structure\"").And.Contain($"href=\"documents/{live}\"");
        row.Should().MatchRegex("data-testid=\"admin-user-document-flags\">[1-9]");
        Regex.Matches(row, "<td(?![^>]*data-label\\b)[^>]*>").Should().BeEmpty("every cell of a card table has its label");

        Row(trashTable, trashed).Should().Contain("<strong>1</strong>: 1 paragraph").And.Contain("created in Lilia").And.Contain("no compile recorded");
    }

    [Fact]
    public async Task A_person_without_documents_sees_the_empty_line_and_no_trash()
    {
        var owner = $"struct-empty-{Guid.NewGuid():N}"[..26];
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = owner, Email = $"{owner}@lilia.test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var html = await Client().GetStringAsync($"/users/{owner}");

        html.Should().Contain("data-testid=\"admin-user-documents-empty\"").And.NotContain("data-testid=\"admin-user-documents-trash\"")
            .And.NotContain("data-testid=\"admin-user-document\"");
    }

    [Fact]
    public async Task The_structure_page_shows_types_levels_safe_facts_and_red_flags_and_never_a_word_of_the_text()
    {
        var (owner, live, _) = await SeedAsync();
        using var client = Client(Reviews(live));

        var r = await client.GetAsync($"/documents/{live}/structure");
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = Regex.Replace(WebUtility.HtmlDecode(await r.Content.ReadAsStringAsync()), @"\s+", " ");

        // The rule: no title, no heading or block text, no caption, no LaTeX, no file name, no label, no cite key.
        html.Should().NotContainEquivalentOf(Secret);
        html.Should().NotContain("my private thesis").And.NotContain("zqxemptypage").And.NotContain("ttitle").And.NotContain("Biography")
            .And.NotContain("makecell").And.NotContain("mc^2").And.NotContain("print(").And.NotContain("tikzcd");

        // The outline: one item per block, in order, with its type and heading level.
        Regex.Matches(html, "data-testid=\"admin-structure-block\" data-block-type=\"([^\"]+)\"").Select(m => m.Groups[1].Value).Should().Equal(
            "title", "heading", "paragraph", "paragraph", "heading", "equation", "figure", "figure", "table", "list", "code", "embed", "paragraph", "bibliography");
        Regex.Matches(html, "data-level=\"(\\d)\"").Select(m => m.Groups[1].Value).Should().Equal("1", "2");
        html.Should().Contain("level 2 · unnumbered").And.Contain("display · numbered").And.Contain("image: yes (.png) · width 0.8 · caption: yes")
            .And.Contain("image: no · caption: yes").And.Contain("3 rows × 2 columns · header row")
            .And.Contain("3 items · numbered").And.Contain("python · 2 lines").And.Contain("raw latex").And.Contain("1 entry")
            .And.Contain("2 citations · 1 cross-reference").And.Contain("title, author filled");

        // The red flags, as flags.
        var flags = Regex.Matches(html, "data-testid=\"admin-structure-flag\" data-flag=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        flags.Should().Contain(["title_unresolved", "macro_alone_paragraph", "images_lost", "table_garbled", "missing_file_text"]);
        html.Should().Contain("Macro shown as text").And.Contain("Figure without an image").And.Contain("Title not resolved");
        // A report whose two headings are at two levels: not flattened.
        html.Should().NotContain("data-flag=\"headings_flattened\"");

        // The document's facts, its owner masked, the review and the last compile.
        html.Should().Contain("report · xelatex · fr · a4").And.Contain("2 references · 2 citations · 1 cross-reference · 2 labels");
        html.Should().Contain("str…@lilia.test").And.NotContain($"{owner}@lilia.test");
        html.Should().Contain("href=\"import-reviews/41\"").And.Contain("importer score 99/100").And.Contain("failed, Unknown command \\badcmd");
        html.Should().Contain($"href=\"documents/{live}\"");
    }

    [Fact]
    public async Task A_trashed_document_s_structure_opens_and_says_it_is_in_the_trash()
    {
        var (_, _, trashed) = await SeedAsync();

        var html = WebUtility.HtmlDecode(await Client().GetStringAsync($"/documents/{trashed}/structure"));

        html.Should().Contain("data-testid=\"admin-structure-trashed\"").And.Contain("1 paragraph").And.Contain("Created in Lilia");
        html.Should().NotContainEquivalentOf(Secret);
    }

    [Fact]
    public async Task An_unknown_document_says_so()
    {
        var html = await Client().GetStringAsync($"/documents/{Guid.NewGuid()}/structure");
        html.Should().Contain("No such document");
    }

    [Fact]
    public void Only_values_picked_from_a_list_pass_as_tokens_and_an_image_shows_only_its_extension()
    {
        DocumentStructureAnalyzer.Token("python").Should().Be("python");
        DocumentStructureAnalyzer.Token("align*").Should().Be("align*");
        DocumentStructureAnalyzer.Token("my secret words").Should().BeNull();
        DocumentStructureAnalyzer.Token("\\ttitle").Should().BeNull();
        DocumentStructureAnalyzer.Token("figures/a.png").Should().BeNull();
        DocumentStructureAnalyzer.Extension("figures/Private Name.JPG?x=1").Should().Be(".jpg");
        DocumentStructureAnalyzer.Extension("figures.v2/noext").Should().BeNull();
        DocumentStructureAnalyzer.Extension("a.private-words").Should().BeNull();
        DocumentStructureAnalyzer.Levels([1, 2, 3]).Should().Be("levels 1–3");
        DocumentStructureAnalyzer.Levels([1, 3]).Should().Be("levels 1, 3");
        DocumentStructureAnalyzer.Levels([]).Should().Be("none");
    }

    [Fact]
    public void A_long_document_of_paragraphs_only_and_a_thesis_with_flat_headings_are_flagged()
    {
        var doc = Guid.NewGuid();
        var paragraphs = Enumerable.Range(0, 30).Select(i => (Guid.NewGuid(), "paragraph", 0, JsonDocument.Parse("""{"text":"words here"}""").RootElement));
        DocumentStructureAnalyzer.Analyze(paragraphs).DocumentFlags.Should().Contain(DocumentStructureAnalyzer.StructureLost);

        var flat = Enumerable.Range(0, 6).Select(i => (Guid.NewGuid(), "heading", 0, JsonDocument.Parse("""{"text":"h","level":1}""").RootElement)).ToList();
        DocumentStructureAnalyzer.Analyze(flat, "report").DocumentFlags.Should().Contain(DocumentStructureAnalyzer.HeadingsOneLevel);
        DocumentStructureAnalyzer.Analyze(flat, "article").DocumentFlags.Should().BeEmpty("an article's sections are all level 1 by design");

        var placeholder = DocumentStructureAnalyzer.Analyze([(doc, "paragraph", 0, JsonDocument.Parse("""{"text":"\\lipsum[2]"}""").RootElement)]);
        placeholder.Outline[0].Flags.Should().Equal(DocumentStructureAnalyzer.Placeholder);
        placeholder.Counts.Flags.Should().Be(0, "a template's placeholder isn't an import fault");
    }
}
