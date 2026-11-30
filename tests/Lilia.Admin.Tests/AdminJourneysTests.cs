using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// People's journeys (30 Nov 2026): a person's story from their steps and compiles, where new accounts stopped, and
/// the failed compiles and imports. Never a compile's raw error, an import's error text or a document's title.
/// </summary>
[Collection("Admin")]
public class AdminJourneysTests(AdminFixture fx)
{
    private HttpClient Client() => fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));
    private static AdminJourneys Journeys(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminJourneys>();

    private const string RawError = "! Undefined control sequence. l.42 My secret theorem";
    private const string ImportError = "Could not parse 'Confidential grant proposal.docx': unexpected token";

    private async Task<(string Id, Guid Doc)> SeedStoryAsync(string tag, string? email = null, DateTime? at = null)
    {
        var id = $"user-live-{tag}-{Guid.NewGuid():N}"[..30];
        var t0 = at ?? DateTime.UtcNow.AddDays(-4);
        var doc = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = id, Email = email ?? $"{id}@example.org", CreatedAt = t0, UpdatedAt = t0 });
        db.Documents.Add(new Document { Id = doc, OwnerId = id, Title = "Secret title", CreatedAt = t0.AddMinutes(3), UpdatedAt = t0.AddMinutes(3) });
        UserStep Step(int minutes, string kind, string source = "web", string? route = null, int? status = null, int? ms = null, string? detail = null, string session = "tab-1") =>
            new() { UserId = id, At = t0.AddMinutes(minutes), Kind = kind, Source = source, Route = route, Status = status, DurationMs = ms, Detail = detail, SessionId = session };
        db.UserSteps.AddRange(
            Step(0, "session.start", detail: "desktop · Chrome"),
            Step(0, "account.created"),
            Step(0, "entry", route: "/connect", detail: "ref=chatgpt"),
            Step(1, "email.confirmed", detail: "emailed link"),
            Step(2, "connector.connected", source: "connector", detail: "Claude (abc)", session: "srv-1"),
            Step(2, "connector.call", source: "connector", route: "/api/mcp", ms: 120, detail: "get_outline: ok", session: "srv-1"),
            Step(3, "connector.call", source: "connector", route: "/api/mcp", ms: 80, detail: "get_outline: ok", session: "srv-1"),
            Step(4, "error", route: "/api/documents/{id}/compile", status: 500, ms: 900),
            // Three days later.
            Step(3 * 24 * 60, "session.start", detail: "phone · Safari", session: "tab-2"),
            Step(3 * 24 * 60 + 1, "editor.edit", route: "/api/documents/{id}/blocks/{id}", status: 200, session: "tab-2"));
        db.LaTeXCompilationEvents.AddRange(
            new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, DocumentId = doc, EventType = "validate_document", Success = false,
                ErrorCategory = "undefined_control_sequence", ErrorToken = "\\foo", ErrorRaw = RawError, OccurredAt = t0.AddMinutes(4) },
            new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, DocumentId = doc, EventType = "validate_document", Success = true, DurationMs = 300,
                OccurredAt = t0.AddMinutes(5) },
            new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, DocumentId = other, EventType = "validate_document", Success = false,
                ErrorCategory = "missing_package", ErrorToken = "tikz-cd", ErrorRaw = RawError, OccurredAt = t0.AddMinutes(4).AddSeconds(30) });
        db.Jobs.Add(new Job { Id = Guid.NewGuid(), TenantId = id, UserId = id, JobType = "IMPORT", Status = "FAILED", SourceFormat = "docx",
            ErrorMessage = ImportError, CreatedAt = DateTime.UtcNow.AddHours(-1), UpdatedAt = DateTime.UtcNow.AddHours(-1) });
        await db.SaveChangesAsync();
        return (id, doc);
    }

    [Fact]
    public async Task A_story_goes_by_day_and_session_in_plain_words_with_gaps_and_the_funnel()
    {
        var (id, _) = await SeedStoryAsync("story");
        using var scope = fx.Factory.Services.CreateScope();
        var story = (await Journeys(scope).StoryAsync(id))!;

        story.Funnel.Select(b => b.Label).Should().Equal("Signed up", "Confirmed", "First document", "First connector call");
        story.Funnel.Should().OnlyContain(b => b.At != null);
        story.Funnel[1].After.Should().Be("+1 min");

        var lines = story.Days.SelectMany(d => d.Sessions).SelectMany(s => s.Lines).Select(l => l.Text).ToList();
        lines.Should().Contain("Signed up").And.Contain("Came from /connect (ref=chatgpt)").And.Contain("Opened Lilia (desktop · Chrome)")
            .And.Contain("Connected an app: Claude (abc)").And.Contain("Edited a document");
        lines.Should().Contain("Connector: get_outline — ok, 120 ms");
        story.Days.SelectMany(d => d.Sessions).SelectMany(s => s.Lines).Single(l => l.Text.StartsWith("Connector: get_outline")).Count
            .Should().Be(2, "the same call twice in a row is one line");
        lines.Should().Contain(l => l.StartsWith("Error 500 on /api/documents/{id}/compile"));
        lines.Should().Contain("Checked the document — failed: undefined_control_sequence \\foo (fixed later)");
        lines.Should().Contain("Checked the document — failed: missing_package tikz-cd (still failing)");
        story.Days.SelectMany(d => d.Sessions).Should().Contain(s => s.GapBefore == "then nothing for 3 days");
        string.Join("\n", lines).Should().NotContain("secret").And.NotContain("Secret");
    }

    [Fact]
    public async Task The_story_page_renders_and_never_shows_a_raw_error_or_a_title()
    {
        var (id, _) = await SeedStoryAsync("page");
        var html = await Client().GetStringAsync($"/users/{id}/story");

        html.Should().Contain("data-testid=\"admin-story-funnel\"").And.Contain("data-testid=\"admin-story-line\"").And.Contain("data-testid=\"admin-story-gap\"");
        html.Should().Contain("Came from /connect");
        html.Should().NotContain("My secret theorem").And.NotContain("Secret title");
        (await Client().GetStringAsync($"/users/{id}")).Should().Contain($"href=\"users/{id}/story\"");
    }

    [Fact]
    public async Task Journeys_count_new_accounts_by_their_furthest_stage_real_and_test_apart()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Journeys(scope).JourneysAsync(7, AccountFilter.Real);
        var beforeTest = await Journeys(scope).JourneysAsync(7, AccountFilter.Test);
        var (far, _) = await SeedStoryAsync("far", at: DateTime.UtcNow.AddDays(-2));
        var bare = $"user-live-bare-{Guid.NewGuid():N}"[..30];
        var tester = $"user-live-tst-{Guid.NewGuid():N}"[..30];
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = bare, Email = $"{bare}@example.org", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.Users.Add(new User { Id = tester, Email = $"{tester}@lilia.test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var after = await Journeys(scope).JourneysAsync(7, AccountFilter.Real);
        var afterTest = await Journeys(scope).JourneysAsync(7, AccountFilter.Test);

        (after.Accounts - before.Accounts).Should().Be(2);
        (afterTest.Accounts - beforeTest.Accounts).Should().Be(1, "the test account is counted apart");
        int Stopped(Journeys j, string stage) => j.Stages.Single(s => s.Stage == stage).StoppedHere;
        (Stopped(after, "Signed up") - Stopped(before, "Signed up")).Should().Be(1);
        (Stopped(after, "Used the connector") - Stopped(before, "Used the connector")).Should().Be(1);
        after.Rows.Single(r => r.UserId == far).Furthest.Should().Be("Used the connector");
        after.Rows.Should().NotContain(r => r.UserId == tester);
    }

    [Fact]
    public async Task Failed_compiles_and_imports_say_fixed_later_or_still_failing_without_their_text()
    {
        var (id, _) = await SeedStoryAsync("fail", at: DateTime.UtcNow.AddDays(-1));
        using var scope = fx.Factory.Services.CreateScope();
        var compiles = (await Journeys(scope).CompileFailuresAsync()).Where(c => c.UserId == id).ToList();
        compiles.Should().HaveCount(2);
        compiles.Single(c => c.Token == "\\foo").FixedLater.Should().BeTrue();
        compiles.Single(c => c.Token == "tikz-cd").FixedLater.Should().BeFalse();
        compiles.Should().OnlyContain(c => !c.Test);

        var imports = (await Journeys(scope).ImportFailuresAsync()).Where(i => i.UserId == id).ToList();
        imports.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Format = "docx", ErrorClass = "could not be read", FixedLater = false });

        var html = await Client().GetStringAsync("/compiles");
        html.Should().Contain("data-testid=\"admin-compiles-failed\"").And.Contain("data-testid=\"admin-imports-failed\"");
        html.Should().Contain($"users/{id}/story");
        html.Should().NotContain("My secret theorem").And.NotContain("Confidential grant proposal");
        // Phone cards: every cell labelled.
        foreach (Match table in Regex.Matches(html, "<table class=\"cards\".*?</table>", RegexOptions.Singleline))
            Regex.Matches(table.Value[table.Value.IndexOf("<tbody", StringComparison.Ordinal)..], "<td(?![^>]*data-label\\b)[^>]*>").Should().BeEmpty();
    }

    [Fact]
    public async Task The_journeys_page_renders_its_funnel_and_accounts()
    {
        await SeedStoryAsync("jp", at: DateTime.UtcNow.AddHours(-3));
        var html = await Client().GetStringAsync("/journeys");
        html.Should().Contain("data-testid=\"admin-journeys-funnel\"").And.MatchRegex("<table class=\"cards\"[^>]*data-testid=\"admin-journeys-accounts\"");
        html.Should().MatchRegex("data-testid=\"admin-nav-current\"[^>]*>Journeys<");
    }
}
