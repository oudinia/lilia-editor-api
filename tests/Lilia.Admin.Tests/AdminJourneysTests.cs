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
            Step(2, "session.start", source: "connector", detail: "Claude", session: "srv-1"),
            Step(2, "connector.connected", source: "connector", detail: "Claude (a808971e2c4c)", session: "srv-1"),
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
                ErrorCategory = "missing_package", ErrorToken = "tikz-cd", ErrorRaw = RawError, OccurredAt = t0.AddMinutes(4).AddSeconds(30) },
            new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, DocumentId = other, EventType = "validate_document", Success = false,
                ErrorCategory = "math_mode_error", ErrorToken = null, ErrorRaw = RawError, OccurredAt = t0.AddMinutes(4).AddSeconds(40) });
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

        story.Funnel.Select(b => b.Label).Should().Equal("Account created", "Email address confirmed", "First document created", "First tool call through an app");
        story.Funnel.Should().OnlyContain(b => b.At != null);
        story.Funnel.Skip(1).Select(b => b.After).Should().Equal("1 min after sign-up", "3 min after sign-up", "2 min after sign-up");

        var lines = story.Days.SelectMany(d => d.Sessions).SelectMany(s => s.Lines).Select(l => l.Text).ToList();
        lines.Should().Contain("Signed up").And.Contain("Came from the Connect page (ref=chatgpt)").And.Contain("Opened Lilia (desktop · Chrome)")
            .And.Contain("Connected Claude (first time)").And.Contain("Edited a document");
        lines.Should().NotContain(l => l.Contains("a808971e2c4c"), "the app's registration id is a tooltip, not text");
        lines.Should().NotContain(l => l.StartsWith("Started a visit through"), "the first connection says it once");
        story.Days.SelectMany(d => d.Sessions).SelectMany(s => s.Lines).Single(l => l.Text.StartsWith("Connected Claude")).Title
            .Should().Be("App registration …a808971e2c4c");
        story.Days.SelectMany(d => d.Sessions).Should().Contain(v => v.Source == "connector" && v.App == "Claude");
        lines.Should().Contain("Claude: get_outline — ok, 120 ms");
        story.Days.SelectMany(d => d.Sessions).SelectMany(s => s.Lines).Single(l => l.Text.StartsWith("Claude: get_outline")).Count
            .Should().Be(2, "the same call twice in a row is one line");
        lines.Should().Contain("Error 500 (server error) on /api/documents/{id}/compile, 900 ms");
        lines.Should().Contain("Whole-document check — failed: Unknown command \\foo (fixed later)");
        lines.Should().Contain("Whole-document check — failed: Missing package tikz-cd (still failing)");
        story.Days.SelectMany(d => d.Sessions).Should().Contain(s => s.GapBefore == "then nothing for 3 days");
        string.Join("\n", lines).Should().NotContain("secret").And.NotContain("Secret");
    }

    [Fact]
    public async Task The_story_page_renders_and_never_shows_a_raw_error_or_a_title()
    {
        var (id, _) = await SeedStoryAsync("page");
        var html = await Client().GetStringAsync($"/users/{id}/story");

        html.Should().Contain("data-testid=\"admin-story-funnel\"").And.Contain("data-testid=\"admin-story-line\"").And.Contain("data-testid=\"admin-story-gap\"");
        html.Should().Contain("Came from the Connect page").And.Contain("Times are Paris time.").And.Contain("Visit through Claude");
        html.Should().NotContain("milestone").And.NotContain("data-testid=\"admin-story-cards-note\"", "this story has steps");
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
        (Stopped(after, "Edited") - Stopped(before, "Edited")).Should().Be(1);
        (after.UsedApp - before.UsedApp).Should().Be(1, "using an app is a side column, counted apart");
        after.Stages.Select(st => st.Stage).Should().NotContain(st => st.Contains("connector"));
        var farRow = after.Rows.Single(r => r.UserId == far);
        farRow.Should().BeEquivalentTo(new { Furthest = "Edited", UsedApp = true });
        after.Rows.Select(r => r.Stage).Should().BeInDescendingOrder("furthest first");
        after.Rows.Should().NotContain(r => r.UserId == tester);
    }

    [Fact]
    public async Task Failed_compiles_and_imports_say_fixed_later_or_still_failing_without_their_text()
    {
        var (id, doc) = await SeedStoryAsync("fail", at: DateTime.UtcNow.AddDays(-1));
        using var scope = fx.Factory.Services.CreateScope();
        var compiles = (await Journeys(scope).CompileFailuresAsync()).Where(c => c.UserId == id).ToList();
        compiles.Should().HaveCount(3);
        compiles.Single(c => c.Token == "\\foo").FixedLater.Should().BeTrue();
        compiles.Single(c => c.Token == "tikz-cd").FixedLater.Should().BeFalse();
        compiles.Should().OnlyContain(c => !c.Test);

        var imports = (await Journeys(scope).ImportFailuresAsync()).Where(i => i.UserId == id).ToList();
        imports.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Format = "docx", ErrorClass = "could not be read", FixedLater = false });

        var totals = await Journeys(scope).CompileTotalsAsync();
        totals.Failed.Should().BeGreaterThanOrEqualTo(3);
        totals.Total.Should().BeGreaterThan(totals.Failed);

        var html = await Client().GetStringAsync("/compiles");
        html.Should().Contain("Whole-document check").And.Contain("Maths outside a maths block").And.Contain("Unknown command");
        html.Should().Contain("data-testid=\"admin-compiles-total\"").And.Contain("Times are Paris time.");
        html.Should().MatchRegex("<td data-label=\"Token\">\\s*<span class=\"muted\">—</span>", "a dash when there's no token");
        html.Should().Contain($"href=\"documents/{doc}\"");
        html.Should().Contain("data-testid=\"admin-compiles-days-option\"");
        (await Client().GetStringAsync("/compiles?days=30")).Should().Contain("Failed compiles and imports of the last 30 days");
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
        html.Should().MatchRegex(@"\d+ reached · \d+ stopped here").And.Contain("data-testid=\"admin-journeys-steps-note\"")
            .And.Contain("data-testid=\"admin-journeys-used-app\"").And.Contain("data-testid=\"admin-journeys-stage-option\"");
    }

    [Fact]
    public async Task An_app_s_edits_and_exports_count_as_Edited_and_Exported_from_steps_and_the_operations_log()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var steps = $"user-live-app1-{Guid.NewGuid():N}"[..30];
        var ops = $"user-live-app2-{Guid.NewGuid():N}"[..30];
        var reads = $"user-live-app3-{Guid.NewGuid():N}"[..30];
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            foreach (var id in new[] { steps, ops, reads })
            {
                db.Users.Add(new User { Id = id, Email = $"{id}@example.org", CreatedAt = now.AddHours(-2), UpdatedAt = now });
                db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "x", CreatedAt = now, UpdatedAt = now });
            }
            UserStep Call(string user, string detail) => new() { UserId = user, At = now, Kind = "connector.call", Source = "connector", Route = "/api/mcp", Detail = detail, SessionId = "srv-a" };
            db.UserSteps.AddRange(Call(steps, "edit_block: ok"), Call(steps, "export_document: ok"),
                Call(reads, "get_outline: ok"), Call(reads, "edit_block: error"));
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = ops, Kind = "edit.small", Source = "connector", Points = 1, CreatedAt = now });
            await db.SaveChangesAsync();
        }

        var j = await Journeys(scope).JourneysAsync(7, AccountFilter.Real);

        j.Rows.Single(r => r.UserId == steps).Furthest.Should().Be("Exported or compiled");
        j.Rows.Single(r => r.UserId == ops).Furthest.Should().Be("Edited");
        j.Rows.Single(r => r.UserId == reads).Furthest.Should().Be("Created a document", "a read, or a failed edit, is not an edit");
        j.Rows.Where(r => r.UserId == steps || r.UserId == ops || r.UserId == reads).Should().OnlyContain(r => r.UsedApp);
    }

    [Fact]
    public async Task A_story_without_steps_says_its_cards_come_from_the_account_s_records()
    {
        var id = $"user-live-old-{Guid.NewGuid():N}"[..30];
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = id, Email = $"{id}@example.org", CreatedAt = DateTime.UtcNow.AddDays(-20), UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var html = await Client().GetStringAsync($"/users/{id}/story");
        html.Should().Contain("data-testid=\"admin-story-cards-note\"").And.Contain("No step-by-step history yet: it starts on 30 Nov 2026 at 19:34. The dates above come from the account");
        html.Should().NotContain("Story, oldest first", "one explanation, under the cards");
    }

    [Theory]
    [InlineData("oussama.dinia+mcp11@gmail.com", "oussama.…+mcp11@gmail.com")]
    [InlineData("ada+x@example.org", "ada+x@example.org")]
    [InlineData("plain@example.org", "plain@example.org")]
    [InlineData("odd+@", "odd+@")]
    public void A_plus_address_is_cut_before_its_tag(string email, string shown) => Fmt.ShortEmail(email).Should().Be(shown);

    // ── Second pass (1 Dec 2026, launch-bot #305) ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Last_step_falls_back_to_the_operations_log_with_the_app_s_name_when_known()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var named = $"user-live-ops1-{Guid.NewGuid():N}"[..30];
        var unnamed = $"user-live-ops2-{Guid.NewGuid():N}"[..30];
        var newerStep = $"user-live-ops3-{Guid.NewGuid():N}"[..30];
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            foreach (var id in new[] { named, unnamed, newerStep })
                db.Users.Add(new User { Id = id, Email = $"{id}@example.org", CreatedAt = now.AddDays(-3), UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = named, At = now.AddDays(-3), Kind = "connector.connected", Source = "connector", Detail = "Claude (abc)", SessionId = "srv-x" });
            db.UserSteps.Add(new UserStep { UserId = newerStep, At = now.AddHours(-1), Kind = "editor.edit", Source = "web", SessionId = "tab-x" });
            db.Operations.AddRange(
                new Operation { Id = Guid.NewGuid(), UserId = named, Kind = "read", Source = "connector", Points = 1, CreatedAt = now.AddDays(-2) },
                new Operation { Id = Guid.NewGuid(), UserId = unnamed, Kind = "help", Source = "connector", Points = 0, CreatedAt = now.AddDays(-1) },
                new Operation { Id = Guid.NewGuid(), UserId = newerStep, Kind = "export.pdf", Source = "screens", Points = 5, CreatedAt = now.AddDays(-2) });
            await db.SaveChangesAsync();
        }

        var rows = (await Journeys(scope).JourneysAsync(7, AccountFilter.Real)).Rows;

        rows.Single(r => r.UserId == named).Should().BeEquivalentTo(new { LastWhat = "Claude: read" });
        rows.Single(r => r.UserId == named).LastStep.Should().BeCloseTo(now.AddDays(-2), TimeSpan.FromSeconds(1), "the operation is newer than the step");
        rows.Single(r => r.UserId == unnamed).LastWhat.Should().Be("App: help", "no step names the app");
        rows.Single(r => r.UserId == newerStep).LastWhat.Should().Be("Edited", "the step is newer than the operation");

        var html = await Client().GetStringAsync("/journeys");
        html.Should().Contain("Claude: read", "the middle dot is HTML-encoded in a computed string");
        html.Should().Contain("data-sort=\"stage\"").And.Contain("data-sort=\"joined\"").And.Contain("data-sort=\"last\"");
        html.Should().MatchRegex("<tr class=\"clickable\" data-testid=\"admin-journeys-row\"", "a card opens the story, as on Compiles");
        html.Should().Contain($">{named}@example.org</a>", "a real account's address stays whole");
    }

    [Fact]
    public async Task An_app_connected_without_a_tool_call_says_so_on_its_card()
    {
        var id = $"user-live-conn-{Guid.NewGuid():N}"[..30];
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = id, Email = $"{id}@example.org", CreatedAt = now.AddHours(-5), UpdatedAt = now });
            db.UserSteps.AddRange(
                new UserStep { UserId = id, At = now.AddHours(-1), Kind = "session.start", Source = "connector", Detail = "Claude", SessionId = "srv-c" },
                new UserStep { UserId = id, At = now.AddHours(-1), Kind = "connector.connected", Source = "connector", Detail = "Claude (abc)", SessionId = "srv-c" },
                new UserStep { UserId = id, At = now.AddHours(-1), Kind = "error", Source = "connector", Status = 405, DurationMs = 0, Detail = "connector.call", SessionId = "srv-c" });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var story = (await Journeys(scope).StoryAsync(id))!;

        story.Funnel.Single(b => b.Label == "First tool call through an app").Should().BeEquivalentTo(new { At = (DateTime?)null, Missing = "Connected Claude, no tool call yet" });
        var lines = story.Days.SelectMany(d => d.Sessions).SelectMany(v => v.Lines).Select(l => l.Text).ToList();
        lines.Should().Contain("Error 405 (method not allowed) on an app call");
        lines.Should().NotContain(l => l.Contains("(no route)") || l.Contains("connector.call"));
        (await Client().GetStringAsync($"/users/{id}/story")).Should().Contain("Connected Claude, no tool call yet");
    }

    [Theory]
    [InlineData(3, "3 min")]
    [InlineData(252, "4 h 12 min")]
    [InlineData(240, "4 h")]
    [InlineData(26 * 60, "1 day")]
    [InlineData(3 * 24 * 60 - 5, "3 days")]
    public void Spans_under_a_day_keep_hours_and_minutes(int minutes, string expected) =>
        Fmt.Span(TimeSpan.FromMinutes(minutes)).Should().Be(expected);

    [Theory]
    [InlineData("undefined_control_sequence")] [InlineData("undefined_environment")] [InlineData("missing_package")]
    [InlineData("math_mode_error")] [InlineData("environment_mismatch")] [InlineData("missing_file")] [InlineData("syntax_error")]
    [InlineData("bibliography_error")] [InlineData("timeout")] [InlineData("unicode_character")] [InlineData("already_defined")]
    [InlineData("fontspec")] [InlineData("needs_xelatex")] [InlineData("package_error")] [InlineData("unknown")]
    public void Every_category_the_error_parser_writes_has_a_plain_label(string category) =>
        StoryText.CategoryLabel(category).Should().NotBe(category).And.NotContain("_");

    [Fact]
    public void Import_errors_and_formats_read_in_plain_words()
    {
        StoryText.ImportErrorLabel("docx", "other").Should().Be("Other Word import problem");
        StoryText.ImportErrorLabel("latex", "other").Should().Be("Other LaTeX import problem");
        StoryText.ImportErrorLabel("pdf", "timeout").Should().Be("timeout");
        StoryText.CategoryLabel("unicode_character").Should().Be("Character LaTeX can't print");
        StoryText.CategoryLabel("already_defined").Should().Be("Defined twice");
        StoryText.CategoryLabel("something_new").Should().Be("something_new", "an unknown value is shown raw");
    }

    [Fact]
    public async Task The_compiles_page_names_the_window_it_shows()
    {
        var html = await Client().GetStringAsync("/compiles?days=30");
        html.Should().Contain("of the last 30 days").And.Contain("Failed compiles, last 30 days").And.NotContain("last 7 days");
    }

    // ── Connector sign-ups (1 Dec 2026) ────────────────────────────────────────────────────────────────────────────

    private async Task<string> SeedAppPersonAsync(string tag, string reference, bool call, bool document)
    {
        var id = $"user-live-{tag}-{Guid.NewGuid():N}"[..30];
        var t0 = DateTime.UtcNow.AddHours(-2);
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = id, Email = $"{id}@example.org", CreatedAt = t0, UpdatedAt = t0 });
        UserStep Step(int minutes, string kind, string source, string? detail, string? route = null, string session = "srv-1") =>
            new() { UserId = id, At = t0.AddMinutes(minutes), Kind = kind, Source = source, Detail = detail, Route = route, SessionId = session };
        db.UserSteps.AddRange(
            Step(0, "entry", "web", $"ref={reference}", "/oauth/authorize", "tab-1"),
            Step(1, "session.start", "connector", "Claude"),
            Step(1, "connector.connected", "connector", $"Claude (abc); ref={reference}"),
            Step(1, "connector.tools_listed", "connector", "client=ClaudeAI; tools=36; bytes=48211", "/api/mcp"),
            Step(1, "connector.prompts_listed", "connector", "client=ClaudeAI; prompts=3; bytes=900", "/api/mcp"));
        if (call) db.UserSteps.Add(Step(4, "connector.call", "connector", "create_document: ok", "/api/mcp"));
        if (document) db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "x", CreatedAt = t0.AddMinutes(4), UpdatedAt = t0.AddMinutes(4) });
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task A_story_says_the_app_path_from_the_listing_to_the_first_tool_call_or_none()
    {
        var silent = await SeedAppPersonAsync("path1", "glama", call: false, document: false);
        var busy = await SeedAppPersonAsync("path2", "site", call: true, document: true);
        using var scope = fx.Factory.Services.CreateScope();

        var story = (await Journeys(scope).StoryAsync(silent))!;
        story.ConnectorPath.Should().Be("Came from Glama → Connected Claude (first time) → Claude loaded 36 tools → no tool call yet");
        var lines = story.Days.SelectMany(d => d.Sessions).SelectMany(v => v.Lines).ToList();
        lines.Select(l => l.Text).Should().Contain("Connected Claude (first time), came from Glama")
            .And.Contain("Claude loaded 36 tools and 3 prompts (client ClaudeAI, 47 KB)")
            .And.NotContain(l => l.StartsWith("Claude loaded 3 prompts"), "the prompt list joins the tool list's line");
        lines.Single(l => l.Text.StartsWith("Connected Claude")).Title.Should().Be("App registration …abc");

        (await Journeys(scope).StoryAsync(busy))!.ConnectorPath.Should()
            .Be("Came from Lilia's site → Connected Claude (first time) → Claude loaded 36 tools → first tool call 3 min later: create_document");
        (await Client().GetStringAsync($"/users/{silent}/story")).Should().Contain("data-testid=\"admin-story-connector-path\"");
    }

    [Fact]
    public async Task The_connector_funnel_counts_app_sign_ups_by_stage_and_by_listing()
    {
        var refA = $"t-{Guid.NewGuid():N}"[..10];
        var refB = $"t-{Guid.NewGuid():N}"[..10];
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Journeys(scope).ConnectorFunnelAsync(7, AccountFilter.Real);
        await SeedAppPersonAsync("fun1", refA, call: false, document: false);
        await SeedAppPersonAsync("fun2", refA, call: false, document: false);
        await SeedAppPersonAsync("fun3", refB, call: true, document: true);
        await using (var db = fx.CreateDbContext())
        {
            var web = $"user-live-web-{Guid.NewGuid():N}"[..30];
            db.Users.Add(new User { Id = web, Email = $"{web}@example.org", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            db.UserSteps.Add(new UserStep { UserId = web, At = DateTime.UtcNow, Kind = "editor.edit", Source = "web", SessionId = "tab-w" });
            await db.SaveChangesAsync();
        }

        var after = await Journeys(scope).ConnectorFunnelAsync(7, AccountFilter.Real);

        (after.Accounts - before.Accounts).Should().Be(3, "a web-only account is not a connector sign-up");
        int Reached(ConnectorFunnel f, string stage) => f.Stages.Single(st => st.Stage == stage).Reached;
        int Stopped(ConnectorFunnel f, string stage) => f.Stages.Single(st => st.Stage == stage).StoppedHere;
        (Reached(after, "Connected") - Reached(before, "Connected")).Should().Be(3);
        (Reached(after, "Tools listed") - Reached(before, "Tools listed")).Should().Be(3);
        (Reached(after, "First tool call") - Reached(before, "First tool call")).Should().Be(1);
        (Stopped(after, "Tools listed") - Stopped(before, "Tools listed")).Should().Be(2, "listed the tools, never called one");
        (Stopped(after, "First document") - Stopped(before, "First document")).Should().Be(1);
        after.BySource.Single(r => r.Ref == refA).Should().BeEquivalentTo(new { Accounts = 2, Connected = 2, ToolsListed = 2, ToolCall = 0, Document = 0 });
        after.BySource.Single(r => r.Ref == refB).Should().BeEquivalentTo(new { Accounts = 1, ToolCall = 1, Document = 1 });

        var html = await Client().GetStringAsync("/journeys");
        html.Should().Contain("data-testid=\"admin-connector-funnel\"").And.MatchRegex("<table class=\"cards\"[^>]*data-testid=\"admin-connector-sources\"");
    }

    [Theory]
    [InlineData("/oauth/authorize", "an app's sign-in page (connecting Claude, ChatGPT or another app)")]
    [InlineData("/connect", "the Connect page")]
    [InlineData("/new?example=latex-tables-booktabs-siunitx", "a blog example (latex-tables-booktabs-siunitx)")]
    [InlineData("/sign-in", "the sign-in page")]
    [InlineData("/help/connect-claude", "the help (/help/connect-claude)")]
    [InlineData("/documents/123", "/documents/123")]
    [InlineData(null, "an unknown page")]
    public void The_first_page_reads_in_plain_words(string? route, string expected)
    {
        // 1 Dec 2026, Grok: the Story read "Came from /oauth/authorize".
        StoryText.EntryPlace(route).Should().Be(expected);
    }
}
