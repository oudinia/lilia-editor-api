using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.AskLilia;

/// <summary>
/// Everything charged to our Anthropic key is measured (the owner, 1 Dec 2026): every path that calls the model leaves
/// an <c>ai_requests</c> row with its model, tokens (cache included) and cost at list prices. Before, the editor's quick
/// actions wrote no row, the AI Architect and the structure hints stored no cost, and a maths or figure turn that
/// failed after a paid call kept 0 tokens. The credits charged are unchanged. The model is scripted.
/// </summary>
public class AnthropicKeySpendTests : IntegrationTestBase, IDisposable
{
    private readonly ScriptedChatClient _chat = new();
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public AnthropicKeySpendTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private WebApplicationFactory<Program> Factory()
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("AI:Anthropic:ApiKey", "sk-test-not-a-key");
            b.UseSetting("AI:Enabled", "true");
            b.ConfigureTestServices(s =>
            {
                foreach (var d in s.Where(d => d.ServiceType == typeof(IChatClient)).ToList()) s.Remove(d);
                s.AddSingleton<IChatClient>(_chat);
            });
        });
        _factories.Add(factory);
        return factory;
    }

    private HttpClient Caller(string userId)
    {
        var c = Factory().CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private static string NewId(string what) => $"keyspend_{what}_{Guid.NewGuid():N}"[..40];

    [Fact]
    public async Task A_quick_action_writes_its_request_with_tokens_and_cost_and_the_debit_points_to_it()
    {
        var author = NewId("quick");
        await SeedUserAsync(author);
        _chat.Usage = new UsageDetails { InputTokenCount = 2_000, OutputTokenCount = 500 };
        _chat.Enqueue("""{"improvedText":"A clearer sentence."}""");

        var res = await Caller(author).PostAsJsonAsync("/api/ai/improve-text", new { text = "A sentence that rambles.", action = "improve" });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        await using var db = CreateDbContext();
        var row = await db.AiRequests.AsNoTracking().SingleAsync(r => r.UserId == author);
        (row.Purpose, row.Skill, row.Status, row.PromptTokens, row.CompletionTokens).Should().Be(("rephrase", "editor:improve-text", "success", 2_000, 500));
        row.CostUsd.Should().Be(AiArchitectPricing.ComputeCostUsd(row.Model, 2_000, 500)).And.BeGreaterThan(0);
        var debit = await db.AiCreditLedger.AsNoTracking().SingleAsync(l => l.UserId == author);
        debit.AiRequestId.Should().Be(row.Id);
        debit.Note.Should().Contain("2000+500", "the credits are charged as before");
    }

    [Fact]
    public async Task A_quick_action_that_fails_after_the_model_answered_is_still_recorded()
    {
        var author = NewId("quickfail");
        await SeedUserAsync(author);
        _chat.Usage = new UsageDetails { InputTokenCount = 300, OutputTokenCount = 20 };
        _chat.Enqueue("not the JSON the action expects");

        await Caller(author).PostAsJsonAsync("/api/ai/generate-block", new { prompt = "A theorem." });

        await using var db = CreateDbContext();
        var row = await db.AiRequests.AsNoTracking().SingleAsync(r => r.UserId == author);
        (row.Skill, row.Status, row.PromptTokens, row.CompletionTokens).Should().Be(("editor:generate-block", "error", 300, 20));
        row.CostUsd.Should().BeGreaterThan(0, "Anthropic billed the call even though the reply was unusable");
    }

    [Fact]
    public async Task The_architect_stores_its_cost_with_the_cache_read()
    {
        var author = NewId("arch");
        await SeedUserAsync(author);
        _chat.Usage = new UsageDetails { InputTokenCount = 1_000, OutputTokenCount = 100, CachedInputTokenCount = 600 };
        _chat.Enqueue("""{"reply":"A skeleton.","operations":[]}""");

        var res = await Caller(author).PostAsJsonAsync("/api/ai/architect",
            new { documentId = "new", messages = new[] { new { role = "user", content = "Give my paper a structure." } } });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        await using var db = CreateDbContext();
        var row = await db.AiRequests.AsNoTracking().SingleAsync(r => r.UserId == author);
        row.CacheReadTokens.Should().Be(600);
        row.CostUsd.Should().Be(AiArchitectPricing.ComputeCostUsd(row.Model, new AiTokenUse(1_000, 100, 0, 600)));
        row.CostUsd.Should().BeLessThan(AiArchitectPricing.ComputeCostUsd(row.Model, 1_000, 100), "cache reads bill at a tenth");
    }

    [Fact]
    public async Task The_structure_hints_store_their_cost()
    {
        var author = NewId("hints");
        await SeedUserAsync(author);
        _chat.Usage = new UsageDetails { InputTokenCount = 4_000, OutputTokenCount = 300 };
        _chat.Enqueue("[]");

        using var scope = Factory().Services.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IAiOrchestrator>().RunAsync(new AiOrchestratorRequest(
            author, null, null, "review_finding", "Analyse these blocks for structural problems: an introduction, then results.",
            "Return JSON.", "claude-opus-5", 512));

        result.Status.Should().Be("success");
        await using var db = CreateDbContext();
        var row = await db.AiRequests.AsNoTracking().SingleAsync(r => r.Id == result.AiRequestId);
        row.CostUsd.Should().Be(AiArchitectPricing.ComputeCostUsd("claude-opus-5", 4_000, 300));
        row.Rounds.Should().Be(1);
    }

    [Fact]
    public async Task A_maths_turn_that_fails_after_a_paid_call_keeps_what_it_used()
    {
        var chat = new ScriptedChatClient("Name: -\n```latex\n\\sqrt{x}\n```")
        {
            Usage = new UsageDetails { InputTokenCount = 1_500, OutputTokenCount = 80, CachedInputTokenCount = 1_000 },
        };
        var tally = new AiCallTally();
        var runner = new MathAskRunner(chat, (_, _) => throw new InvalidOperationException("TeX is down"));

        var act = () => runner.RunAsync([new(ChatRole.System, "read"), new(ChatRole.User, "Read the maths.")], new ChatOptions(), default, tally);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (tally.Calls, tally.Use.Input, tally.Use.Output, tally.Use.CacheRead).Should().Be((1, 1_500, 80, 1_000));
        tally.CostUsd("claude-sonnet-5").Should().Be(AiArchitectPricing.ComputeCostUsd("claude-sonnet-5", new AiTokenUse(1_500, 80, 0, 1_000)));
    }
}
