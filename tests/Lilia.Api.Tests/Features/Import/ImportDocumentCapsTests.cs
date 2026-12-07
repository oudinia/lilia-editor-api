using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// Free's per-document caps on the editor's imports (the owner, 7 Dec 2026, launch-bot #312). Before, only the connector
/// checked them: a fresh Free author imported a .tex with 6 display equations through "Import file(s)" (upload, review,
/// finalize) and kept the document. Now finalize refuses it with 402 <c>PLAN_DOCUMENT_CAP</c> and keeps nothing, under
/// the connector's switch (<c>Connector:MonthlyCredits</c> with <c>Entitlements:Enforce</c>) and rules.
/// </summary>
public class ImportDocumentCapsTests : IntegrationTestBase, IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public ImportDocumentCapsTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private HttpClient Caller(string userId)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
        });
        _factories.Add(factory);
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private static string NewId(string what) => $"caps_{what}_{Guid.NewGuid():N}"[..36];

    private async Task GivePlanAsync(string userId, string slug)
    {
        await using var db = CreateDbContext();
        var plan = await db.Plans.SingleAsync(p => p.Slug == slug);
        db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = userId, PlanId = plan.Id, Status = "active", StartedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    /// <summary>A short paper with this many display equations.</summary>
    private static string Paper(int equations)
    {
        var tex = new StringBuilder("\\documentclass{article}\n\\begin{document}\n\\section{Results}\nSome text before the equations.\n\n");
        for (var i = 1; i <= equations; i++)
            tex.Append($"\\begin{{equation}}\nx_{i} = {i}a + b\n\\end{{equation}}\n\n");
        tex.Append("A closing paragraph.\n\\end{document}\n");
        return tex.ToString();
    }

    /// <summary>The web's upload (POST /api/lilia/imports/latex), then the wait for the review to be ready.</summary>
    private async Task<(Guid SessionId, string Status)> UploadAsync(HttpClient client, string tex, bool autoFinalize = false)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(tex));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-tex");
        form.Add(file, "file", "paper.tex");
        var res = await client.PostAsync($"/api/lilia/imports/latex?autoFinalize={(autoFinalize ? "true" : "false")}", form);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var sessionId = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();

        for (var attempt = 0; attempt < 120; attempt++)
        {
            await using var db = CreateDbContext();
            var status = await db.ImportReviewSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.Status).FirstAsync();
            if (status is "pending_review" or "imported" or "cancelled") return (sessionId, status);
            await Task.Delay(500);
        }
        throw new TimeoutException($"Import session {sessionId} did not get ready within 60 s");
    }

    private static Task<HttpResponseMessage> FinalizeAsync(HttpClient client, Guid sessionId) =>
        client.PostAsJsonAsync($"/api/lilia/import-review/sessions/{sessionId}/finalize", new { force = true });

    private async Task<int> DocumentsOfAsync(string userId)
    {
        await using var db = CreateDbContext();
        return await db.Documents.IgnoreQueryFilters().CountAsync(d => d.OwnerId == userId);
    }

    [Fact]
    public async Task A_free_import_with_six_equations_is_refused_at_finalize_and_leaves_no_document()
    {
        var id = NewId("free6");
        await SeedUserAsync(id);
        var client = Caller(id);

        var (sessionId, status) = await UploadAsync(client, Paper(6));
        status.Should().Be("pending_review");

        var res = await FinalizeAsync(client, sessionId);
        res.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("PLAN_DOCUMENT_CAP");
        body.GetProperty("message").GetString().Should().Be(
            "This file has 6 equations; the free plan allows 5 per document. Nothing was imported. Lilia Pro has no per-document limits.");

        (await DocumentsOfAsync(id)).Should().Be(0, "nothing is kept");
        await using var db = CreateDbContext();
        var session = await db.ImportReviewSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
        session.Status.Should().Be("pending_review", "the review stays, so blocks can be removed and the import tried again");
        session.DocumentId.Should().BeNull();
    }

    [Fact]
    public async Task A_free_import_with_six_equations_and_auto_finalize_waits_in_review_without_a_document()
    {
        var id = NewId("freeauto");
        await SeedUserAsync(id);
        var client = Caller(id);

        var (_, status) = await UploadAsync(client, Paper(6), autoFinalize: true);

        status.Should().Be("pending_review");
        (await DocumentsOfAsync(id)).Should().Be(0);
    }

    [Fact]
    public async Task A_free_import_with_five_equations_passes()
    {
        var id = NewId("free5");
        await SeedUserAsync(id);
        var client = Caller(id);

        var (sessionId, _) = await UploadAsync(client, Paper(5));
        var res = await FinalizeAsync(client, sessionId);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await DocumentsOfAsync(id)).Should().Be(1);
    }

    [Fact]
    public async Task A_pro_import_with_six_equations_passes()
    {
        var id = NewId("pro6");
        await SeedUserAsync(id);
        await GivePlanAsync(id, "pro");
        var client = Caller(id);

        var (sessionId, _) = await UploadAsync(client, Paper(6));
        var res = await FinalizeAsync(client, sessionId);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await DocumentsOfAsync(id)).Should().Be(1);
    }
}
