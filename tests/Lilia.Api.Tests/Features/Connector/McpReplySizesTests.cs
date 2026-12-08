using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// What the connector costs an assistant, measured (30 Nov 2026, launch-bot #302: the owner asked for measured figures
/// before and after the lean replies): the size of <c>tools/list</c>, of the server instructions, and of the replies to
/// the same calls on the same seeded 20-block document, in characters and estimated tokens (characters / 4). A Free
/// account on a host with the plan limits on, as in production.
///
/// <para>Run it on any branch to compare: <c>MCP_SIZES_OUT=/path/sizes.tsv lilia test McpReplySizes</c> writes one
/// "name, characters, tokens" line per measure. The ceilings at the end keep the replies from growing back.</para>
/// </summary>
public class McpReplySizesTests : IntegrationTestBase, IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public McpReplySizesTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _output = output;

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private HttpClient App(string userId)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
        });
        _factories.Add(factory);
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", "Ada Lovelace");
        c.DefaultRequestHeaders.Add("X-Test-ClientId", "connected-app-test-claude");
        c.DefaultRequestHeaders.Add("X-Test-Scope", "openid documents:read documents:write");
        return c;
    }

    private static async Task<JsonElement> RpcAsync(HttpClient client, string method, object @params)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var text = await res.Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{') ? text : text.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        return JsonDocument.Parse(json).RootElement.GetProperty("result").Clone();
    }

    /// <summary>One tools/call: everything the assistant reads back (every text block), and whether it was an error.</summary>
    private static async Task<(string Text, bool IsError)> CallAsync(HttpClient client, string tool, object args)
    {
        var result = await RpcAsync(client, "tools/call", new { name = tool, arguments = args });
        var text = string.Concat(result.GetProperty("content").EnumerateArray()
            .Select(c => c.TryGetProperty("text", out var t) ? t.GetString() : ""));
        return (text, result.TryGetProperty("isError", out var e) && e.GetBoolean());
    }

    /// <summary>About <paramref name="words"/> words of plain prose, the same every run.</summary>
    private static string Prose(int words, int seed)
    {
        string[] bank =
        [
            "tide", "the", "moon", "pulls", "a", "sea", "toward", "its", "nearer", "side", "and", "water", "rises", "twice",
            "each", "day", "along", "coast", "where", "harbour", "gauges", "record", "level", "every", "hour", "for", "years",
            "we", "compare", "these", "records", "with", "model", "of", "equilibrium", "theory", "find", "that", "amplitude",
            "depends", "on", "depth", "shape", "basin", "rather", "than", "latitude", "alone",
        ];
        var sb = new StringBuilder();
        for (var i = 0; i < words; i++)
        {
            var w = bank[(i * 7 + seed * 13 + i / 5) % bank.Length];
            sb.Append(i % 17 == 0 ? char.ToUpperInvariant(w[0]) + w[1..] : w).Append(i % 17 == 16 ? ". " : " ");
        }
        return sb.ToString().TrimEnd(' ', '.') + ".";
    }

    /// <summary>A 20-block paper of about 1,500 words: four sections, fourteen paragraphs, an equation and a list.</summary>
    private async Task<(Guid DocId, List<Guid> Blocks)> SeedPaperAsync(string owner)
    {
        var doc = await SeedDocumentAsync(owner, "Tides of the northern coast");
        var ids = new List<Guid>();
        var order = 0;
        async Task AddAsync(string type, object content) =>
            ids.Add((await SeedBlockAsync(doc.Id, type, JsonSerializer.Serialize(content), order++)).Id);

        var seed = 0;
        foreach (var section in new[] { "Introduction", "Method", "Results", "Discussion" })
        {
            await AddAsync("heading", new { text = section, level = 1 });
            for (var p = 0; p < (section is "Introduction" or "Results" ? 4 : 3); p++)
                await AddAsync("paragraph", new { text = Prose(105, seed++) });
            if (section == "Method")
                await AddAsync("equation", new { latex = @"\eta(t) = \sum_{k} A_k \cos(\omega_k t + \phi_k)", equationMode = "display", label = "eq:tide" });
            if (section == "Results")
                await AddAsync("list", new { kind = "bullet", items = new[] { new { text = Prose(12, 90) }, new { text = Prose(12, 91) }, new { text = Prose(12, 92) } } });
        }
        ids.Should().HaveCount(20);
        return (doc.Id, ids);
    }

    private static string PasteOfAbout1000Words()
    {
        var sb = new StringBuilder();
        var seed = 40;
        foreach (var title in new[] { "Related work", "Limitations" })
        {
            sb.Append(@"\section{").Append(title).Append("}\n\n");
            for (var p = 0; p < 5; p++) sb.Append(Prose(100, seed++)).Append("\n\n");
        }
        return sb.ToString();
    }

    [Fact]
    public async Task The_tool_list_the_instructions_and_the_replies_are_measured()
    {
        var id = $"sizes_{Guid.NewGuid():N}"[..30];
        await SeedUserAsync(id, name: "Ada Lovelace");
        var (docId, blocks) = await SeedPaperAsync(id);
        var doc = docId.ToString();
        var app = App(id);
        var cache = _factories[^1].Services.GetRequiredService<IDistributedCache>();
        var dayKey = $"mcp-actions:{id}:{DateTime.UtcNow:yyyy-MM-dd}";
        var sizes = new List<(string Name, int Chars)>();

        var init = await RpcAsync(app, "initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "sizes", version = "1" } });
        var instructions = init.GetProperty("instructions").GetString()!;
        sizes.Add(("instructions", instructions.Length));
        var tools = await RpcAsync(app, "tools/list", new { });
        sizes.Add(("tools/list", tools.GetRawText().Length));
        sizes.Add(("tools/list, descriptions only", tools.GetProperty("tools").EnumerateArray().Sum(t => t.GetProperty("description").GetString()!.Length)));

        async Task<string> MeasureAsync(string name, string tool, object args, bool expectError = false)
        {
            var (text, isError) = await CallAsync(app, tool, args);
            isError.Should().Be(expectError, $"{name}: {text[..Math.Min(300, text.Length)]}");
            sizes.Add((name, text.Length));
            return text;
        }

        await MeasureAsync("list_documents", "list_documents", new { });
        await MeasureAsync("get_outline", "get_outline", new { documentId = doc });
        var whole = await MeasureAsync("get_document", "get_document", new { documentId = doc });
        await MeasureAsync("get_block", "get_block", new { documentId = doc, blockId = blocks[1].ToString() });
        var edit = await MeasureAsync("edit_block", "edit_block", new { documentId = doc, blockId = blocks[1].ToString(), content = JsonSerializer.Serialize(new { text = Prose(105, 70) }) });
        await MeasureAsync("add_block", "add_block", new { documentId = doc, type = "paragraph", content = JsonSerializer.Serialize(new { text = Prose(40, 71) }), afterId = blocks[2].ToString() });
        var paste = PasteOfAbout1000Words();
        sizes.Add(("paste_content: the text sent", paste.Length));
        var pasted = await MeasureAsync("paste_content (about 1,000 words of LaTeX)", "paste_content", new { documentId = doc, content = paste });
        await MeasureAsync("check_document", "check_document", new { documentId = doc });
        var me = await MeasureAsync("whoami", "whoami", new { });
        // Three actions left of Free's 25: the next one is where a usage line shows.
        await cache.SetStringAsync(dayKey, "21");
        await MeasureAsync("edit_block, 3 actions left today", "edit_block", new { documentId = doc, blockId = blocks[1].ToString(), content = JsonSerializer.Serialize(new { text = Prose(105, 70) }) });
        await cache.SetStringAsync(dayKey, "25");
        var refusal = await MeasureAsync("over the daily limit (refusal)", "list_documents", new { }, expectError: true);

        var table = new StringBuilder();
        foreach (var (name, chars) in sizes) table.Append(name).Append('\t').Append(chars).Append('\t').Append((chars + 3) / 4).Append('\n');
        _output.WriteLine(table.ToString());
        if (Environment.GetEnvironmentVariable("MCP_SIZES_OUT") is { Length: > 0 } path) await File.WriteAllTextAsync(path, table.ToString());

        // Sanity: the calls did what they were measured for.
        JsonDocument.Parse(whole).RootElement.GetProperty("blocks").GetArrayLength().Should().Be(20);
        JsonDocument.Parse(edit).RootElement.GetProperty("changedBlocks").GetArrayLength().Should().Be(1);
        JsonDocument.Parse(pasted).RootElement.GetProperty("changedBlocks").GetArrayLength().Should().BeGreaterThan(5);
        JsonDocument.Parse(me).RootElement.GetProperty("plan").GetProperty("slug").GetString().Should().Be("free");
        refusal.Should().Contain("25 connector actions a day");

        // Ceilings, so the replies don't grow back (measured 30 Nov 2026; before the lean replies: get_document 20,145
        // characters, a 1,000-word LaTeX paste 7,672, an edit 495, whoami 1,005, the instructions 2,320).
        int Size(string name) => sizes.Single(x => x.Name == name).Chars;
        // 2,353 since API #783 (8 Dec 2026): the owner's credits counter, one sentence asking the assistant to end its reply
        // with the latest counter line. Red on main since then; the ceiling follows it.
        Size("instructions").Should().BeLessThan(2400);
        Size("get_document").Should().BeLessThan(12500);
        Size("paste_content (about 1,000 words of LaTeX)").Should().BeLessThan(2000);
        Size("edit_block").Should().BeLessThan(420);
        Size("add_block").Should().BeLessThan(420);
        Size("whoami").Should().BeLessThan(900);
        Size("edit_block, 3 actions left today").Should().Be(Size("edit_block") + ",\"usage\":\"3 of 25 actions left today\"".Length);
        Size("over the daily limit (refusal)").Should().BeLessThan(280);
    }
}
