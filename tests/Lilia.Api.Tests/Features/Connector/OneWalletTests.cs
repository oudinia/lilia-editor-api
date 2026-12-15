using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.Steps.Activity;
using Lilia.Api.Mcp;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Import.Models;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// One wallet (the owner, 15 Dec 2026): the editor's exports spend the same monthly credits as the connector, at the
/// same prices, from the same counter; the live preview is free; a failed export is given back; the same version and
/// format within a day is not charged twice; a format at -1 is refused as part of Pro; staff are free. And every
/// download leaves one [Activity] line naming it ("Trace download actions from ui"), the preview none.
/// </summary>
public class OneWalletTests : IntegrationTestBase, IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    private const string Staff = "wallet_staff_member";

    public OneWalletTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    /// <summary>A PDF that compiles at once (or fails, <see cref="FakePdf.Fail"/>): no TeX needed.</summary>
    private sealed class FakePdf : IDocumentExportService
    {
        public bool Fail { get; set; }
        public int Compiles;
        private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n" + new string('x', 200) + "\n%%EOF");

        public Task<ExportDocument> BuildExportDocumentAsync(Guid documentId) => throw new NotSupportedException();
        public Task<byte[]> ExportToDocxAsync(Guid documentId) => Task.FromResult(new byte[] { 0x50, 0x4b, 3, 4 });
        public Task<byte[]> ExportToPdfAsync(Guid documentId) => Make();
        public async Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint = null) => (await Make(), "typst");
        public async Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint, string? lookTheme, bool printSafe) =>
            (await Make(), "typst");

        private Task<byte[]> Make()
        {
            Interlocked.Increment(ref Compiles);
            if (Fail) throw new LatexCompileException("LaTeX compilation failed:\n! Undefined control sequence.");
            return Task.FromResult(Pdf);
        }
    }

    private sealed class Lines : IActivityObserver
    {
        public readonly ConcurrentQueue<ActivityEvent> Seen = new();
        public void Observe(ActivityEvent activity) => Seen.Enqueue(activity);
    }

    private (HttpClient Client, WebApplicationFactory<Program> Factory, FakePdf Pdf, Lines Lines) Caller(string userId, bool wallet = true)
    {
        var pdf = new FakePdf();
        var lines = new Lines();
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", wallet ? "true" : "false");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
            b.ConfigureTestServices(s =>
            {
                s.PostConfigure<EntitlementOptions>(o => { o.Enforce = true; o.StaffUserIds = [Staff]; });
                s.AddScoped<IDocumentExportService>(_ => pdf);
                s.AddSingleton<IActivityObserver>(lines);
            });
        });
        _factories.Add(factory);
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return (c, factory, pdf, lines);
    }

    private static string NewId(string what) => $"wallet_{what}_{Guid.NewGuid():N}"[..36];

    private async Task GivePlanAsync(string userId, string slug)
    {
        await using var db = CreateDbContext();
        var plan = await db.Plans.SingleAsync(p => p.Slug == slug);
        db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = userId, PlanId = plan.Id, Status = "active", StartedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> DocumentAsync(string userId)
    {
        await SeedUserAsync(userId);
        var doc = await SeedDocumentAsync(userId, "Wallet");
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"Hello."}""", 0);
        return doc.Id;
    }

    private static async Task<(bool IsError, string Text)> CallAsync(HttpClient client, string tool, object? args = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = args ?? new { } } }),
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
        return (isError, result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    private static string? Header(HttpResponseMessage res, string name) =>
        res.Headers.TryGetValues(name, out var v) ? v.First() : null;

    private static async Task<JsonElement> WalletAsync(HttpClient client, Guid? doc = null)
    {
        var res = await client.GetAsync("/api/me/wallet" + (doc is { } d ? $"?documentId={d}" : ""));
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task An_editor_PDF_spends_the_connectors_counter_and_both_sides_see_the_same_balance()
    {
        var id = NewId("same");
        var doc = await DocumentAsync(id);
        var (client, _, _, _) = Caller(id);

        var res = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Header(res, ExportCharging.CostHeader).Should().Be("10", "Free's PDF export costs 10 credits, as through Claude");
        Header(res, ExportCharging.LeftHeader).Should().Be("90");
        Header(res, ExportCharging.CapHeader).Should().Be("100");

        // The connector reads the same counter.
        var who = await CallAsync(client, "whoami");
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(90);

        // And what the connector spends, the editor sees.
        var eq = await CallAsync(client, "add_block", new { documentId = doc.ToString(), type = "equation", content = "{\"latex\":\"E = mc^2\"}" });
        eq.IsError.Should().BeFalse(eq.Text);
        var wallet = await WalletAsync(client);
        wallet.GetProperty("left").GetDecimal().Should().Be(82.5m);
        wallet.GetProperty("prices").GetProperty("pdf").GetDecimal().Should().Be(10);
        wallet.GetProperty("prices").GetProperty("docx").ValueKind.Should().Be(JsonValueKind.Null, "Word is part of Pro on Free");
        wallet.GetProperty("prices").GetProperty("md").GetDecimal().Should().Be(0);
    }

    [Fact]
    public async Task The_live_preview_compile_never_costs()
    {
        var id = NewId("preview");
        var doc = await DocumentAsync(id);
        var (client, _, pdf, lines) = Caller(id);

        for (var i = 0; i < 3; i++)
        {
            var res = await client.GetAsync($"/api/documents/{doc}/export/pdf");
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            Header(res, ExportCharging.CostHeader).Should().BeNull();
        }
        pdf.Compiles.Should().BeGreaterThan(0);
        (await WalletAsync(client)).GetProperty("left").GetDecimal().Should().Be(100);
        lines.Seen.Should().NotContain(l => l.Source == ActivityLog.Web && l.Action.Contains("pdf"), "the preview is not a download");
    }

    [Fact]
    public async Task A_failed_export_is_given_back()
    {
        var id = NewId("fail");
        var doc = await DocumentAsync(id);
        var (client, _, pdf, _) = Caller(id);
        pdf.Fail = true;

        var res = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true");
        res.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await WalletAsync(client)).GetProperty("left").GetDecimal().Should().Be(100);
    }

    [Fact]
    public async Task The_same_version_again_within_the_window_is_free_and_an_edit_is_charged()
    {
        var id = NewId("again");
        var doc = await DocumentAsync(id);
        var (client, _, _, _) = Caller(id);

        (await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await WalletAsync(client, doc)).GetProperty("paid").EnumerateArray().Select(e => e.GetString()).Should().Contain("pdf");
        var again = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true&via=preview");
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        Header(again, ExportCharging.CostHeader).Should().Be("0");
        Header(again, ExportCharging.WhyFreeHeader).Should().Be("reused");
        (await WalletAsync(client)).GetProperty("left").GetDecimal().Should().Be(90);

        await SeedBlockAsync(doc, "paragraph", """{"text":"A change."}""", 1);
        var changed = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true");
        Header(changed, ExportCharging.CostHeader).Should().Be("10", "a new version is a new export");
        (await WalletAsync(client)).GetProperty("left").GetDecimal().Should().Be(80);
    }

    [Fact]
    public async Task Free_Word_is_refused_as_part_of_Pro_and_Pro_pays_its_price()
    {
        var id = NewId("word");
        var doc = await DocumentAsync(id);
        var (client, _, _, _) = Caller(id);

        var res = await client.GetAsync($"/api/documents/{doc}/export/docx?download=true");
        res.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("code").GetString().Should().Be(ExportCharging.NotOnPlanCode);
        body.GetProperty("message").GetString().Should().Contain("part of Lilia Pro");

        var pro = NewId("wordpro");
        var proDoc = await DocumentAsync(pro);
        await GivePlanAsync(pro, "pro");
        var (proClient, _, _, _) = Caller(pro);
        var word = await proClient.GetAsync($"/api/documents/{proDoc}/export/docx?download=true");
        word.StatusCode.Should().Be(HttpStatusCode.OK, await word.Content.ReadAsStringAsync());
        Header(word, ExportCharging.CostHeader).Should().Be("20");
        Header(word, ExportCharging.LeftHeader).Should().Be("480");
    }

    [Fact]
    public async Task An_empty_wallet_refuses_with_the_cost_what_is_left_and_the_renewal()
    {
        var id = NewId("empty");
        var doc = await DocumentAsync(id);
        var (client, factory, _, _) = Caller(id);
        var cache = factory.Services.GetRequiredService<IDistributedCache>();
        var now = DateTime.UtcNow;
        // 97.5 of 100 used, and today's 3 free PDFs too.
        await cache.SetStringAsync(CreditWallet.MonthKey(id, now), "390");
        await cache.SetStringAsync(CreditWallet.FreePdfDayKey(id, now), "3");

        var res = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true");
        res.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("code").GetString().Should().Be(ExportCharging.EmptyCode);
        var credits = body.GetProperty("credits");
        credits.GetProperty("cost").GetDecimal().Should().Be(10);
        credits.GetProperty("left").GetDecimal().Should().Be(2.5m);
        credits.GetProperty("cap").GetDecimal().Should().Be(100);
        credits.GetProperty("renewsAt").GetDateTime().Should().Be(CreditWallet.NextMonth(now));
        body.GetProperty("message").GetString().Should().Contain("Credit packs add more").And.Contain("renew on");
        // Nothing was spent by the refusal.
        (await cache.GetStringAsync(CreditWallet.MonthKey(id, now))).Should().Be("390");
    }

    [Fact]
    public async Task Past_the_credits_a_PDF_is_one_of_the_days_free_PDFs_as_through_the_connector()
    {
        var id = NewId("freepdf");
        var doc = await DocumentAsync(id);
        var (client, factory, _, _) = Caller(id);
        var cache = factory.Services.GetRequiredService<IDistributedCache>();
        await cache.SetStringAsync(CreditWallet.MonthKey(id, DateTime.UtcNow), "400");

        var res = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        Header(res, ExportCharging.CostHeader).Should().Be("0");
        Header(res, ExportCharging.WhyFreeHeader).Should().Be("free-pdf");
    }

    [Fact]
    public async Task Staff_are_not_charged()
    {
        var doc = await DocumentAsync(Staff);
        var (client, _, _, _) = Caller(Staff);
        var res = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        Header(res, ExportCharging.CostHeader).Should().BeNull();
        (await WalletAsync(client)).GetProperty("limited").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task With_the_wallet_off_exports_are_not_charged()
    {
        var id = NewId("off");
        var doc = await DocumentAsync(id);
        var (client, _, _, _) = Caller(id, wallet: false);
        var res = await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        Header(res, ExportCharging.CostHeader).Should().BeNull();
        (await WalletAsync(client)).GetProperty("wallet").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_download_leaves_exactly_one_activity_line_with_its_action_and_credits()
    {
        var id = NewId("trace");
        var doc = await DocumentAsync(id);
        var (client, _, _, lines) = Caller(id);

        (await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/documents/{doc}/export/pdf?download=true&via=preview")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/documents/{doc}/export/markdown?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/documents/{doc}/export/pdf")).StatusCode.Should().Be(HttpStatusCode.OK);

        var web = lines.Seen.Where(l => l.Source == ActivityLog.Web && l.UserId == id).ToList();
        web.Select(l => l.Action).Should().Equal("export pdf", "download pdf", "export md");
        web[0].Result.Should().Be("200 +10cr");
        web[1].Result.Should().Be("200 +0cr", "the same version again is free");
        web[2].Result.Should().Be("200 +0cr");
        web.Should().OnlyContain(l => l.DocumentId == doc);
    }

    [Fact]
    public void The_result_with_credits_fits_the_table()
    {
        WebActivityMiddleware.ResultOf(200, "17.5").Length.Should().BeLessThanOrEqualTo(16);
        WebActivityMiddleware.ResultOf(402, null).Should().Be("402");
    }
}
