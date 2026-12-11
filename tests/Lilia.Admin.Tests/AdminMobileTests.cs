using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Admin.Components.Layout;
using Lilia.Core.Entities;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The console on a phone (29 Nov 2026, the owner: "mobile cards please", "a more standard theme, mobile navigation"):
/// what the server sends has the Menu button with the page's name, and data tables whose cells carry their column's
/// name (data-label), which the stylesheet turns into cards under 640 px. The look itself is the stylesheet's: these
/// check what it relies on, not how it is drawn.
/// </summary>
[Collection("Admin")]
public class AdminMobileTests(AdminFixture fx)
{
    private HttpClient Client() => fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));

    [Fact]
    public async Task The_bar_has_a_menu_button_the_page_s_name_and_every_link()
    {
        var users = await Client().GetStringAsync("/users");

        users.Should().MatchRegex("<button[^>]*aria-expanded=\"false\"[^>]*aria-controls=\"admin-menu\"[^>]*data-testid=\"admin-nav-toggle\"");
        users.Should().MatchRegex("<div id=\"admin-menu\" class=\"menu ?\"", "closed until the button opens it");
        users.Should().MatchRegex("data-testid=\"admin-nav-current\"[^>]*>Users<");
        foreach (var link in new[] { "overview", "stats", "users", "journeys", "watchlist", "errors", "compiles", "import-reviews", "emails", "feedback", "operations", "usage", "credits", "actions" })
            users.Should().Contain($"data-testid=\"admin-nav-{link}\"");
        users.Should().Contain("data-testid=\"admin-nav\"").And.Contain("data-testid=\"admin-who\"");

        (await Client().GetStringAsync("/")).Should().MatchRegex("data-testid=\"admin-nav-current\"[^>]*>Overview<");
    }

    [Theory]
    [InlineData("", "Overview")]
    [InlineData("users", "Users")]
    [InlineData("users/user-live-1?x=1", "Users")]
    [InlineData("users/user-live-1/story", "Story")]
    [InlineData("compiles", "Compiles")]
    [InlineData("import-reviews/12", "Import reviews")]
    [InlineData("emails?show=failed", "Emails")]
    [InlineData("watchlist", "Watchlist")]
    [InlineData("stats?days=7", "Stats")]
    [InlineData("documents/0b0c", "Document")]
    [InlineData("documents/0b0c/structure", "Structure")]
    [InlineData("Operations", "Operations")]
    [InlineData("credits", "Credits")]
    [InlineData("usage", "Usage")]
    [InlineData("not-found", "")]
    public void The_page_s_name_comes_from_the_address(string path, string name) =>
        MainLayout.PageName(path).Should().Be(name);

    [Fact]
    public async Task The_users_list_s_cells_carry_their_column_s_name_for_the_cards()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = $"user-live-{tag}", Email = $"mob{tag}@example.org", Name = "Mobile Reader", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var users = await Client().GetStringAsync("/users");

        users.Should().MatchRegex("<table class=\"cards\"[^>]*data-testid=\"admin-users\"");
        var row = Regex.Match(users, $"<tr[^>]*data-user-id=\"user-live-{tag}\".*?</tr>", RegexOptions.Singleline).Value;
        row.Should().NotBeEmpty();
        Regex.Matches(row, "<td[^>]*data-label=\"([^\"]*)\"").Select(m => m.Groups[1].Value)
            .Should().Equal("Email", "Name", "Plan", "Documents", "Connector today / 30 days", "Last active", "Joined (Paris time)");
        row.Should().MatchRegex("<td[^>]*data-label=\"Email\"[^>]*><a[^>]*data-testid=\"admin-user-open\"", "the card's title is the link to the account");
        row.Should().MatchRegex("<td[^>]*data-label=\"Name\"[^>]*>Mobile Reader</td>");
    }

    [Fact]
    public async Task Every_data_table_is_a_card_table_and_each_of_its_cells_has_a_label()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var id = $"user-live-{tag}";
        await using (var db = fx.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            db.Users.Add(new User { Id = id, Email = $"mob{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "Draft", CreatedAt = now, UpdatedAt = now });
            db.Feedback.Add(new Feedback { Id = Guid.NewGuid(), Type = "bug", Message = "The menu covers the page", Status = "new", UserId = id, CreatedAt = now, UpdatedAt = now });
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "export.pdf", Format = "pdf", Source = "screens", Points = 5, CreatedAt = now });
            db.AdminActions.Add(new AdminAction { Id = Guid.NewGuid(), AdminEmail = AdminFixture.AdminEmail, Action = "grant_credits", TargetUserId = id, Reason = "mobile test", CreatedAt = now });
            db.LaTeXCompilationEvents.Add(new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, EventType = "compile", Success = false, ErrorCategory = "undefined_control_sequence", ErrorToken = "\\mob", OccurredAt = now });
            await db.SaveChangesAsync();
        }

        var expected = new Dictionary<string, string[]>
        {
            ["/users"] = ["admin-users"],
            [$"/users/{id}"] = ["admin-user-history", "admin-user-documents"],
            ["/feedback"] = ["admin-feedback"],
            ["/actions"] = ["admin-actions"],
            ["/errors"] = ["admin-errors-compiles"],
            ["/compiles"] = ["admin-compiles-failed"],
            ["/operations?days=7"] = ["admin-operation-kinds", "admin-operations-per-day", "admin-operations-accounts"],
            ["/credits"] = ["admin-credits"],
            ["/usage"] = ["admin-usage-bands", "admin-usage-accounts", "admin-usage-sources"],
        };
        foreach (var (path, tables) in expected)
        {
            var html = await Client().GetStringAsync(path);
            foreach (var testId in tables)
                html.Should().MatchRegex($"<table class=\"cards\"[^>]*data-testid=\"{testId}\"", $"{path} shows {testId} as cards on a phone");
            // In a card table a cell without its label would show a bare value.
            foreach (Match table in Regex.Matches(html, "<table class=\"cards\".*?</table>", RegexOptions.Singleline))
            {
                var body = table.Value[table.Value.IndexOf("<tbody", StringComparison.Ordinal)..];
                Regex.Matches(body, "<td(?![^>]*data-label\\b)[^>]*>").Should().BeEmpty($"every cell of a card table on {path} has a data-label");
            }
        }
    }
}
