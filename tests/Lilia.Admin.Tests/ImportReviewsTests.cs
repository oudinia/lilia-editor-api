using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Admin.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// Import reviews (2 Dec 2026, the owner: "make diagnostic reports one by one in admin tool"): the console reads, read-only,
/// the small SQLite file ops/import-review.py writes. The list (newest first, the problems filter), one review's page
/// (findings, snippets, whether the importer flagged it, its own diagnostics, the person's pages), and the empty state when
/// the file isn't there yet. The schema below is the script's (ops/import-review.py, SCHEMA).
/// </summary>
[Collection("Admin")]
public sealed class ImportReviewsTests(AdminFixture fx) : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("import-reviews-").FullName;

    private const string Schema = """
        create table reviews (id integer primary key, session_id text, document_id text not null, user_id text not null,
          user_email_masked text not null, source_format text, via text not null, imported_at text not null, reviewed_at text not null,
          verdict text not null, problem_count integer not null, importer_score integer, importer_warnings integer not null default 0,
          block_count integer not null, block_types text not null, summary text not null, checker_version text not null,
          has_source integer not null default 0, unique (document_id, checker_version));
        create table findings (id integer primary key, review_id integer not null, kind text not null, severity text not null,
          count integer not null, title text not null, detail text not null, examples text not null, importer_flagged integer not null);
        create table importer_diagnostics (id integer primary key, review_id integer not null, category text, severity text, code text,
          count integer not null, message text);
        create table state (key text primary key, value text not null);
        """;

    private string Seed()
    {
        var path = Path.Combine(_dir, "reviews.db");
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = Schema + """
            insert into reviews values (1, 'a1b2c3d4-0000-4000-8000-000000000001', '0d0c0000-0000-4000-8000-000000000001', 'user-live-thesis',
              'man…@uni.example', 'tex', 'upload', '2026-12-02T04:32:00Z', '2026-12-02T10:28:00Z', 'problems', 26, 99, 3, 252,
              '{"paragraph": 160, "heading": 85, "figure": 4, "title": 1}',
              'LaTeX upload, 252 blocks: 3 kind(s) of problem — macros shown as text (16); the importer scored it 99/100.', '1', 1);
            insert into reviews values (2, null, '0d0c0000-0000-4000-8000-000000000002', 'user-live-notes', 'hac…@mail.example', 'latex',
              'connector', '2026-12-02T03:51:00Z', '2026-12-02T10:28:00Z', 'good', 0, null, 0, 61, '{"paragraph": 40, "heading": 21}',
              'LaTeX through the connector, 61 blocks: imported well, no red flags.', '1', 0);
            insert into findings values (1, 1, 'macro_alone_paragraph', 'high', 16, 'Macros shown as text',
              '16 paragraph(s) hold only a LaTeX command.', '[{"block_id": "b1", "text": "\\myemptypage"}, {"block_id": "b2", "text": "\\singlespacing"}]', 0);
            insert into findings values (2, 1, 'missing_file_text', 'high', 1, 'Missing file shown as text',
              '1 paragraph(s) are an \\include line.', '[{"block_id": "b3", "text": "\\include{Biography}"}]', 1);
            insert into findings values (3, 1, 'comment_kept', 'low', 2, 'Comments kept', '2 block(s) hold a comment line.', '[]', 0);
            insert into importer_diagnostics values (1, 1, 'auto_shimmed', 'warning', '', 1, 'Could not resolve these \\input/\\include references: Biography');
            """;
        cmd.ExecuteNonQuery();
        return path;
    }

    private HttpClient Client(string dbPath)
    {
        var factory = fx.Factory.WithWebHostBuilder(b => b.UseSetting("ImportReviews:DbPath", dbPath));
        var c = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Add(AdminAccess.Header, AdminFixture.Token(AdminFixture.AdminEmail));
        return c;
    }

    [Fact]
    public async Task The_list_shows_each_review_newest_first_with_its_verdict_and_the_problems_filter()
    {
        using var client = Client(Seed());

        // Blazor encodes "…" and "—" as entities: the text is checked as a reader sees it.
        var all = WebUtility.HtmlDecode(await client.GetStringAsync("/import-reviews"));
        all.Should().Contain("data-testid=\"admin-nav-import-reviews\"").And.MatchRegex("data-testid=\"admin-nav-current\"[^>]*>Import reviews<");
        all.Should().MatchRegex("<table class=\"cards\"[^>]*data-testid=\"admin-import-reviews\"");
        Regex.Matches(all, "data-review-id=\"(\\d+)\"").Select(m => m.Groups[1].Value).Should().Equal("1", "2");
        var thesis = Regex.Match(all, "<tr[^>]*data-review-id=\"1\".*?</tr>", RegexOptions.Singleline).Value;
        thesis.Should().Contain("man…@uni.example").And.Contain(">Problems<").And.Contain("99/100").And.Contain("macros shown as text (16)");
        Regex.Matches(thesis, "<td[^>]*data-label=\"([^\"]*)\"").Select(m => m.Groups[1].Value)
            .Should().Equal("Imported", "Account", "Via", "Verdict", "Problems", "Importer score", "Summary");
        Regex.Match(all, "<tr[^>]*data-review-id=\"2\".*?</tr>", RegexOptions.Singleline).Value
            .Should().Contain("Connector").And.Contain("Imported well").And.Contain("—");
        all.Should().Contain("1 with problems").And.Contain("of 2 reviewed imports");

        var problems = await client.GetStringAsync("/import-reviews?show=problems");
        Regex.Matches(problems, "data-review-id=\"(\\d+)\"").Select(m => m.Groups[1].Value).Should().Equal("1");
    }

    [Fact]
    public async Task A_review_shows_its_findings_snippets_the_importer_s_view_and_the_person_s_pages()
    {
        using var client = Client(Seed());

        var html = WebUtility.HtmlDecode(await client.GetStringAsync("/import-reviews/1"));
        html.Should().Contain("data-testid=\"admin-import-review-summary\"").And.Contain("the importer scored it 99/100");
        Regex.Matches(html, "data-testid=\"admin-import-finding\" data-kind=\"([a-z_]+)\" data-severity=\"([a-z]+)\"")
            .Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}")
            .Should().Equal("macro_alone_paragraph:high", "missing_file_text:high", "comment_kept:low");
        html.Should().Contain(@"\myemptypage").And.Contain(@"\include{Biography}");
        Regex.Matches(html, "the importer flagged this: (yes|no)").Select(m => m.Groups[1].Value).Should().Equal("no", "yes", "no");
        html.Should().MatchRegex("data-type=\"paragraph\"[^>]*>paragraph 160<");
        html.Should().Contain("Could not resolve these").And.MatchRegex("<table class=\"cards\"[^>]*data-testid=\"admin-import-review-diagnostics\"");
        html.Should().Contain("href=\"users/user-live-thesis/story\"").And.Contain("href=\"users/user-live-thesis\"")
            .And.Contain("href=\"documents/0d0c0000-0000-4000-8000-000000000001\"");
        html.Should().Contain("compared with the uploaded source");

        var connector = await client.GetStringAsync("/import-reviews/2");
        connector.Should().Contain("data-testid=\"admin-import-review-no-findings\"").And.Contain("no source kept")
            .And.Contain("this import had no review session");

        (await client.GetStringAsync("/import-reviews/99")).Should().Contain("No such review");
    }

    [Fact]
    public async Task Without_the_file_the_pages_say_how_reviews_get_there_not_an_error()
    {
        var missing = Path.Combine(_dir, "nothing-here", "reviews.db");
        using var client = Client(missing);

        var list = await client.GetAsync("/import-reviews");
        list.IsSuccessStatusCode.Should().BeTrue();
        var html = await list.Content.ReadAsStringAsync();
        html.Should().Contain("data-testid=\"admin-import-reviews-missing\"").And.Contain("ops/import-review.py").And.Contain(missing);
        html.Should().NotContain("data-testid=\"admin-import-reviews\"");

        (await client.GetStringAsync("/import-reviews/1")).Should().Contain("data-testid=\"admin-import-reviews-missing\"");
        File.Exists(missing).Should().BeFalse("the console never creates the file: it only reads it");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
