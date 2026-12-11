using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Mcp;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Engines;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// The accessible (tagged) PDF on the connector (the owner's go, 11 Dec 2026): export_document with accessible true asks
/// the export for the "tagged" engine, the Export dialog's compile (AccessiblePdfJobs); another format is refused plainly;
/// a compile longer than the call's wait answers "preparing", uncharged, and the next call gives the link; a document
/// LaTeX can't tag (Chinese, Japanese or Korean) gets the reason; the link costs what a PDF export costs.
/// With monthly credits on (Free: 100 credits, a PDF 10). The waits are 0.2 s here; a slow compile ends when the test says.
/// </summary>
public class McpAccessiblePdfTests : IntegrationTestBase, IDisposable
{
    private const string CjkRefusal = "An accessible PDF isn't available yet for a document with Chinese, Japanese or Korean text.";
    private readonly FakeExport _export = new();
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public McpAccessiblePdfTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private WebApplicationFactory<Program> Factory(bool fakeExport = true)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
            b.UseSetting("Connector:AccessibleWaitSeconds", "0.2");
            b.UseSetting("Export:AccessibleWaitSeconds", "0.2");
            if (fakeExport)
                b.ConfigureTestServices(s =>
                {
                    foreach (var d in s.Where(d => d.ServiceType == typeof(IDocumentExportService)).ToList()) s.Remove(d);
                    s.AddSingleton<IDocumentExportService>(_export);
                });
        });
        _factories.Add(factory);
        return factory;
    }

    private static HttpClient As(WebApplicationFactory<Program> factory, string userId)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private static string NewId(string what) => $"a11y_{what}_{Guid.NewGuid():N}"[..32];

    private static async Task<(bool IsError, JsonElement Json)> CallAsync(HttpClient client, string tool, object args)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = args } }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var text = await res.Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{') ? text : text.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        var result = JsonDocument.Parse(json).RootElement.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var e) && e.GetBoolean();
        return (isError, JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement.Clone());
    }

    private static async Task<decimal> CreditsLeftAsync(HttpClient client) =>
        (await CallAsync(client, "whoami", new { })).Json.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal();

    /// <summary>A document of the author's whose current version check_document found compiling (the link's download asks).</summary>
    private async Task<Guid> CompilingDocumentAsync(WebApplicationFactory<Program> factory, string userId, string title)
    {
        var doc = await SeedDocumentAsync(userId, title);
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"Read aloud by a screen reader."}""", 0);
        await using var db = CreateDbContext();
        var updatedAt = (await db.Documents.AsNoTracking().FirstAsync(d => d.Id == doc.Id)).UpdatedAt;
        factory.Services.GetRequiredService<CheckMemoStore>()
            .Set(doc.Id, new CheckMemoStore.Memo(updatedAt, DateTime.UtcNow, Compiles: true, PrintsCorrectly: true));
        return doc.Id;
    }

    [Fact]
    public async Task Accessible_true_reaches_the_tagged_engine_and_its_link_gives_the_tagged_PDF_counted_as_an_accessible_export()
    {
        var factory = Factory();
        var id = NewId("tagged");
        await SeedUserAsync(id);
        var client = As(factory, id);
        var docId = await CompilingDocumentAsync(factory, id, "Accessible paper");

        var (isError, reply) = await CallAsync(client, "export_document", new { documentId = docId.ToString(), format = "pdf", accessible = true });

        isError.Should().BeFalse(reply.ToString());
        reply.GetProperty("accessible").GetBoolean().Should().BeTrue();
        reply.GetProperty("standard").GetString().Should().Be("PDF/UA-2", "the fake made it with LuaLaTeX, not Typst");
        _export.Calls.Where(c => c.Doc == docId).Select(c => c.Engine).Should().OnlyContain(e => e == AccessiblePdfJobs.Engine).And.NotBeEmpty();

        var url = reply.GetProperty("url").GetString()!;
        var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        var file = await anonymous.GetAsync(new Uri(url).PathAndQuery);
        file.StatusCode.Should().Be(HttpStatusCode.OK, await file.Content.ReadAsStringAsync());
        file.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        (await file.Content.ReadAsByteArrayAsync()).Should().StartWith("%PDF"u8.ToArray());
        _export.Calls.Where(c => c.Doc == docId).Should().OnlyContain(c => c.Engine == AccessiblePdfJobs.Engine,
            "the link's download is the tagged PDF too, never the usual one");

        await using var db = CreateDbContext();
        (await db.Operations.AsNoTracking().Where(o => o.UserId == id && o.DocumentId == docId).Select(o => new { o.Kind, o.Source }).ToListAsync())
            .Should().ContainSingle().Which.Should().Be(new { Kind = "export.accessible_pdf", Source = "connector" });
    }

    [Fact]
    public async Task Accessible_with_another_format_is_refused_plainly_and_costs_nothing()
    {
        var factory = Factory();
        var id = NewId("format");
        await SeedUserAsync(id);
        var client = As(factory, id);
        var doc = await SeedDocumentAsync(id, "Not a PDF");

        var (isError, reply) = await CallAsync(client, "export_document", new { documentId = doc.Id.ToString(), format = "tex", accessible = true });

        isError.Should().BeTrue();
        reply.GetProperty("error").GetString().Should().StartWith("accessible applies to the pdf format only").And.Contain("tex without accessible");
        reply.TryGetProperty("url", out _).Should().BeFalse();
        _export.Calls.Should().NotContain(c => c.Doc == doc.Id);
        (await CreditsLeftAsync(client)).Should().Be(100);
    }

    [Fact]
    public async Task A_slow_accessible_PDF_says_preparing_uncharged_then_the_next_call_gives_the_link_from_one_compile()
    {
        var factory = Factory();
        var id = NewId("slow");
        await SeedUserAsync(id);
        var client = As(factory, id);
        var docId = await CompilingDocumentAsync(factory, id, "Long thesis");
        var gate = _export.Hold(docId);
        var args = new { documentId = docId.ToString(), format = "pdf", accessible = true };

        var (firstError, first) = await CallAsync(client, "export_document", args);
        firstError.Should().BeFalse("still preparing is not an error: " + first);
        first.GetProperty("status").GetString().Should().Be("preparing");
        first.GetProperty("retryAfterSeconds").GetInt32().Should().Be(LiliaMcpTools.AccessibleRetryAfterSeconds);
        first.GetProperty("message").GetString().Should().Contain("Call export_document again").And.Contain("accessible true").And.Contain("Nothing was charged");
        first.TryGetProperty("url", out _).Should().BeFalse();
        first.TryGetProperty("usage", out _).Should().BeFalse("an uncharged call has no cost line");
        (await CallAsync(client, "export_document", args)).Json.GetProperty("status").GetString().Should().Be("preparing", "the same compile is still running");
        _export.Calls.Count(c => c.Doc == docId).Should().Be(1, "both calls waited on one compile");
        (await CreditsLeftAsync(client)).Should().Be(100, "nothing is charged while it is being prepared");

        gate.SetResult();
        JsonElement done = default;
        for (var i = 0; i < 40; i++)
        {
            var (_, r) = await CallAsync(client, "export_document", args);
            if (r.TryGetProperty("url", out _)) { done = r; break; }
            await Task.Delay(100);
        }

        done.ValueKind.Should().Be(JsonValueKind.Object, "the link comes once the compile is done");
        done.GetProperty("accessible").GetBoolean().Should().BeTrue();
        (await CreditsLeftAsync(client)).Should().Be(90, "charged once, a PDF export's 10 credits, when the link was given");
    }

    [Fact]
    public async Task A_document_LaTeX_cannot_tag_gets_the_reason_and_costs_nothing()
    {
        var factory = Factory();
        var id = NewId("cjk");
        await SeedUserAsync(id);
        var client = As(factory, id);
        var doc = await SeedDocumentAsync(id, "論文");
        _export.Throws[doc.Id] = new TaggedPdfUnavailableException(CjkRefusal);

        var (isError, reply) = await CallAsync(client, "export_document", new { documentId = doc.Id.ToString(), accessible = true });

        isError.Should().BeTrue();
        reply.GetProperty("error").GetString().Should().Be(CjkRefusal);
        reply.GetProperty("category").GetString().Should().Be("accessible-pdf-unavailable");
        reply.GetProperty("note").GetString().Should().Contain("without accessible");
        (await CreditsLeftAsync(client)).Should().Be(100);
    }

    [Fact]
    public async Task Chinese_text_is_refused_by_the_real_export_before_any_compile()
    {
        // The real DocumentExportService: a document that asks for LaTeX's PDF goes to the tagged LaTeX path, where
        // Chinese text (set with xeCJK, XeTeX only) is refused before TeX runs.
        var factory = Factory(fakeExport: false);
        var id = NewId("zh");
        await SeedUserAsync(id);
        var client = As(factory, id);
        var doc = await SeedDocumentAsync(id, "中文论文");
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"这是一篇关于无障碍文档的论文。屏幕阅读器需要带标签的PDF。"}""", 0);
        await using (var db = CreateDbContext())
        {
            var d = await db.Documents.FirstAsync(x => x.Id == doc.Id);
            d.PdfEngine = "latex";
            await db.SaveChangesAsync();
        }

        // The real export takes longer than the 0.2 s wait here: "preparing", then the next call reads the kept failure.
        var args = new { documentId = doc.Id.ToString(), format = "pdf", accessible = true };
        var (isError, reply) = await CallAsync(client, "export_document", args);
        for (var i = 0; i < 60 && reply.TryGetProperty("status", out _); i++)
        {
            await Task.Delay(500);
            (isError, reply) = await CallAsync(client, "export_document", args);
        }

        isError.Should().BeTrue(reply.ToString());
        reply.GetProperty("error").GetString().Should().Be(CjkRefusal);
        (await CreditsLeftAsync(client)).Should().Be(100);
    }

    [Fact]
    public void The_accessible_PDF_is_priced_as_the_plans_PDF_export_unless_the_plan_prices_it()
    {
        static IReadOnlyDictionary<string, JsonElement> Args(string json) =>
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        var free = ConnectorCredits.For("free", JsonDocument.Parse("{}").RootElement);
        var pro = ConnectorCredits.For("pro", JsonDocument.Parse("{}").RootElement);

        ConnectorCredits.Before(free, "export_document", Args("""{"format":"pdf","accessible":true}"""))
            .Should().Be((ConnectorCredits.AccessiblePdfKey, 40));
        ConnectorCredits.Before(pro, "export_document", Args("""{"accessible":"true"}"""))
            .Should().Be((ConnectorCredits.AccessiblePdfKey, 40), "pdf is the default format; a string true counts");
        ConnectorCredits.Before(free, "export_document", Args("""{"format":"pdf","accessible":false}"""))
            .Should().Be(("export.pdf", 40));
        ConnectorCredits.Before(free, "export_document", Args("""{"format":"docx","accessible":true}"""))
            .Should().Be((ConnectorCredits.AccessiblePdfKey, 0), "the tool refuses it, not the plan (Word is Pro only on Free)");

        var cheaper = ConnectorCredits.For("pro", JsonDocument.Parse("""{"creditPoints":{"export.pdf":5}}""").RootElement);
        cheaper[ConnectorCredits.AccessiblePdfKey].Should().Be(20, "unset, it follows the plan's PDF export (5 credits)");
        var own = ConnectorCredits.For("pro", JsonDocument.Parse("""{"creditPoints":{"export.pdf":5,"export.pdf.accessible":12.5}}""").RootElement);
        own[ConnectorCredits.AccessiblePdfKey].Should().Be(50, "a plan that prices it is read");
        own["export.pdf"].Should().Be(20);

        ConnectorCredits.IsPdfExport(ConnectorCredits.AccessiblePdfKey).Should().BeTrue("it runs free once the credits are used, as a PDF does");
        ConnectorCredits.Actions.Should().ContainKey(ConnectorCredits.AccessiblePdfKey);
    }

    [Fact]
    public void A_preparing_reply_is_pending_and_not_failed()
    {
        static CallToolResult Reply(string text) => new() { Content = [new TextContentBlock { Text = text }] };
        var preparing = Reply("""{"status":"preparing","retryAfterSeconds":20}""");
        ConnectorAllowance.Pending(preparing).Should().BeTrue();
        ConnectorAllowance.Failed(preparing).Should().BeFalse();
        ConnectorAllowance.Pending(Reply("""{"url":"https://x","format":"pdf"}""")).Should().BeFalse();
        ConnectorAllowance.Pending(Reply("not json")).Should().BeFalse();
    }

    /// <summary>
    /// Every PDF asked of it, with its engine: immediate, or held until the test releases it (<see cref="Hold"/>), or a
    /// refusal (<see cref="Throws"/>).
    /// </summary>
    private sealed class FakeExport : IDocumentExportService
    {
        private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n" + new string('x', 200));
        public ConcurrentQueue<(Guid Doc, string? Engine)> Calls { get; } = new();
        public ConcurrentDictionary<Guid, Exception> Throws { get; } = new();
        private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _held = new();

        public TaskCompletionSource Hold(Guid documentId) =>
            _held.GetOrAdd(documentId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

        public async Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint, string? lookTheme, bool printSafe)
        {
            Calls.Enqueue((documentId, engineHint));
            if (Throws.TryGetValue(documentId, out var refusal)) throw refusal;
            if (_held.TryGetValue(documentId, out var gate)) await gate.Task.WaitAsync(TimeSpan.FromSeconds(30));
            return (Pdf, engineHint == AccessiblePdfJobs.Engine ? "lualatex" : "pdflatex");
        }

        public Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint = null) =>
            ExportToPdfWithEngineAsync(documentId, engineHint, null, false);

        public Task<byte[]> ExportToPdfAsync(Guid documentId) => throw new NotSupportedException();
        public Task<Lilia.Import.Models.ExportDocument> BuildExportDocumentAsync(Guid documentId) => throw new NotSupportedException();
        public Task<byte[]> ExportToDocxAsync(Guid documentId) => throw new NotSupportedException();
    }
}
