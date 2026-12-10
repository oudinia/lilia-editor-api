using System.Text.Json;
using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// Prompt insights (10 Dec 2026, the owner: "insight on the prompts … without GDPR issues"): what a person asks Ask Lilia,
/// told as facts (topic, length in words, files, model, whether the answer changed the document, failures, credits),
/// never the words of a question, an answer or a conversation's title.
/// </summary>
[Collection("Admin")]
public class AdminAskInsightsTests(AdminFixture fx)
{
    private const string Secret = "Zanzibar-private-thesis-sentence";

    private static AiMessage Msg(Guid conv, int order, DateTime at, string role, object content) => new()
    {
        Id = Guid.NewGuid(), ConversationId = conv, Role = role, SortOrder = order, CreatedAt = at,
        Content = JsonDocument.Parse(JsonSerializer.Serialize(content)),
    };

    [Fact]
    public async Task Tells_what_a_person_asks_without_the_words()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var user = $"user-live-{tag}";
        var now = DateTime.UtcNow;
        Guid conv = Guid.NewGuid(), doc = Guid.NewGuid();
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = user, Email = $"asker{tag}@example.org", CreatedAt = now.AddDays(-3), UpdatedAt = now });
            db.Documents.Add(new Document { Id = doc, OwnerId = user, Title = Secret, CreatedAt = now.AddDays(-2), UpdatedAt = now });
            db.AiConversations.Add(new AiConversation { Id = conv, OwnerId = user, DocumentId = doc, Title = Secret, CreatedAt = now.AddHours(-3), UpdatedAt = now });
            // 1: four words, a picture; answered by Equation, which edited the document.
            db.AiMessages.Add(Msg(conv, 0, now.AddHours(-3), "user", new { role = "user", text = $"fix {Secret} this equation", files = new[] { new { name = "x.png" } } }));
            db.AiMessages.Add(Msg(conv, 1, now.AddHours(-3).AddSeconds(5), "lilia",
                new { role = "lilia", reply = Secret, skillName = "Equation", model = "claude-haiku-5-5", commands = new[] { new { op = "edit" } }, undoVersionId = Guid.NewGuid() }));
            // 2: no answer (the next message is another question).
            db.AiMessages.Add(Msg(conv, 2, now.AddHours(-2), "user", new { role = "user", text = "hello" }));
            // 3: a long question, answered in the chat only by the Tutor.
            db.AiMessages.Add(Msg(conv, 3, now.AddHours(-1), "user", new { role = "user", text = string.Join(' ', Enumerable.Repeat("word", 70)) }));
            db.AiMessages.Add(Msg(conv, 4, now.AddHours(-1).AddSeconds(3), "lilia",
                new { role = "lilia", reply = Secret, skillName = "Tutor", model = "claude-sonnet-5", commands = Array.Empty<object>() }));
            // Older than the window: left out.
            db.AiMessages.Add(Msg(conv, 5, now.AddDays(-40), "user", new { role = "user", text = "old" }));
            var ok = new AiRequest { Id = Guid.NewGuid(), UserId = user, Purpose = "other", Model = "claude-haiku-5-5", PromptHash = "h",
                Status = "success", LatencyMs = 4000, CreatedAt = now.AddHours(-3) };
            db.AiRequests.Add(ok);
            db.AiRequests.Add(new AiRequest { Id = Guid.NewGuid(), UserId = user, Purpose = "other", Model = "claude-sonnet-5", PromptHash = "h",
                Status = "error", CreatedAt = now.AddHours(-2) });
            db.AiRequests.Add(new AiRequest { Id = Guid.NewGuid(), UserId = user, Purpose = "other", Model = "claude-sonnet-5", PromptHash = "h",
                Status = "pending", CreatedAt = now.AddHours(-1) });
            db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = user, Delta = -6, Reason = "spend", AiRequestId = ok.Id, CreatedAt = now.AddHours(-3) });
            db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = user, Delta = 75, Reason = "grant", CreatedAt = now.AddDays(-3) });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var i = await scope.ServiceProvider.GetRequiredService<AdminAskInsights>().LoadAsync(user);

        i.Questions.Should().Be(3, "the 40-day-old question is outside the 30 days");
        i.Conversations.Should().Be(1);
        i.Changed.Should().Be(1, "only the equation's answer wrote to the document");
        i.WithFiles.Should().Be(1);
        i.Credits.Should().Be(6, "spends only, not the monthly grant");
        i.Short.Should().Be(2);
        i.Long.Should().Be(1);
        i.MedianWords.Should().Be(4);
        i.Requests.Should().Be(3);
        i.Failed.Should().Be(1);
        i.Unfinished.Should().Be(1, "a request still pending an hour later never finished");
        i.MedianSeconds.Should().Be(4.0);
        i.Topics.Select(t => t.Label).Should().BeEquivalentTo(["Equations", "How to use Lilia", "No answer"]);
        i.Recent.Should().HaveCount(3);
        i.Recent[0].Topic.Should().Be("How to use Lilia", "newest first");
        i.Recent[0].Words.Should().Be(70);
        i.Recent[0].Changed.Should().BeFalse();
        i.Recent[1].Answered.Should().BeFalse("its next message is another question");
        i.Recent[2].Should().Match<AskQuestion>(q => q.Words == 4 && q.Files == 1 && q.Model == "Haiku 5.5" && q.Changed && q.DocumentId == doc);
        JsonSerializer.Serialize(i).Should().NotContain(Secret, "no question, answer or title text ever reaches the console");
    }

    [Fact]
    public async Task Tells_what_a_person_did_through_apps_by_tool_and_prompt_names()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var user = $"user-live-{tag}-app";
        var now = DateTime.UtcNow;
        var doc = Guid.NewGuid();
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = user, Email = $"app{tag}@example.org", CreatedAt = now.AddDays(-2), UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-2), Kind = "connector.connected", Source = "connector", SessionId = "s-claude", Detail = "Claude (a808971e2c4c)" });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-2).AddMinutes(1), Kind = "connector.prompt", Source = "connector", SessionId = "s-claude", Detail = "write_paper: ok" });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-2).AddMinutes(2), Kind = "connector.call", Source = "connector", SessionId = "s-claude", Detail = "create_document: ok", DurationMs = 300 });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-2).AddMinutes(3), Kind = "connector.call", Source = "connector", SessionId = "s-claude", Detail = "add_block: ok", DurationMs = 100, DocumentId = doc });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-1), Kind = "session.start", Source = "connector", SessionId = "s-gpt", Detail = "ChatGPT" });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-1).AddMinutes(1), Kind = "connector.call", Source = "connector", SessionId = "s-gpt", Detail = "export_document: error", DurationMs = 900, DocumentId = doc });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-1).AddMinutes(2), Kind = "editor.edit", Source = "web", SessionId = "s-web" });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var a = (await scope.ServiceProvider.GetRequiredService<AdminAskInsights>().LoadAsync(user)).Apps!;

        a.Calls.Should().Be(3);
        a.Failed.Should().Be(1);
        a.Visits.Should().Be(2);
        a.Documents.Should().Be(1);
        a.MedianMs.Should().Be(300);
        a.Apps.Should().BeEquivalentTo([new AskCount("Claude", 2), new AskCount("ChatGPT", 1)]);
        a.Prompts.Should().Equal(new AskCount("Write a paper", 1));
        a.FailedTools.Should().Equal(new AskCount("export_document", 1));
        a.Recent[0].Should().Match<AppCall>(c => c.Tool == "export_document" && !c.Ok && c.App == "ChatGPT" && c.DocumentId == doc, "newest first");
        a.Tools.Select(t => t.Label).Should().BeEquivalentTo(["create_document", "add_block", "export_document"]);
    }

    [Fact]
    public async Task A_visit_through_an_app_without_a_tool_call_still_counts()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var user = $"user-live-{tag}-visit";
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = user, Email = $"visit{tag}@example.org", CreatedAt = now.AddDays(-1), UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddHours(-1), Kind = "connector.connected", Source = "connector", SessionId = "v1", Detail = "Claude" });
            db.UserSteps.Add(new UserStep { UserId = user, At = now.AddMinutes(-20), Kind = "session.start", Source = "connector", SessionId = "v2", Detail = "Claude" });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var a = (await scope.ServiceProvider.GetRequiredService<AdminAskInsights>().LoadAsync(user)).Apps!;
        a.Calls.Should().Be(0);
        a.Visits.Should().Be(2, "connected and loaded tools, no call yet: still two visits");
        a.Apps.Should().BeEmpty("the per-app counts are tool calls");
    }

    [Fact]
    public async Task A_person_who_never_asked_gets_empty_insights()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var i = await scope.ServiceProvider.GetRequiredService<AdminAskInsights>().LoadAsync($"user-live-none-{Guid.NewGuid():N}");
        i.Questions.Should().Be(0);
        i.Requests.Should().Be(0);
        i.MedianWords.Should().BeNull();
        i.Busiest.Should().Be(-1);
        i.Apps.Should().NotBeNull();
        i.Apps!.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("claude-haiku-5-5", "Haiku 5.5")]
    [InlineData("claude-sonnet-5", "Sonnet 5")]
    [InlineData("claude-sonnet-4-6", "Sonnet 4.6")]
    [InlineData("gpt-x", "gpt-x")]
    [InlineData(null, null)]
    public void Model_names_read_plainly(string? id, string? expected) => AdminAskInsights.ModelName(id).Should().Be(expected);
}
