using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.Documents;

/// <summary>
/// Opening a document while a save of it lands (10 Dec 2026, Mohammed's report: GET /api/documents/{id} answered 409
/// three times in one run). The last-opened stamp went through the tracked entity, so its update carried the version
/// check, and a save between the load and the stamp failed the read itself.
/// </summary>
public class OpenDuringSaveTests : IntegrationTestBase
{
    public OpenDuringSaveTests(TestDatabaseFixture fixture) : base(fixture) { }

    [Fact]
    public async Task A_save_landing_while_the_document_is_read_does_not_fail_the_read()
    {
        var owner = $"open409-{Guid.NewGuid():N}"[..24];
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "Opened while saved");

        using var scope = Fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
        var documents = scope.ServiceProvider.GetRequiredService<IDocumentService>();

        // The read's context has the document as it was loaded…
        var loaded = await db.Documents.FirstAsync(d => d.Id == doc.Id);
        // …and a save from elsewhere moves its version before the stamp is written.
        await using (var other = CreateDbContext())
            await other.Documents.Where(d => d.Id == doc.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Version, d => d.Version + 1));

        var read = await documents.GetDocumentAsync(doc.Id, owner);

        read.Should().NotBeNull("the read must not fail because a save landed");
        await using var check = CreateDbContext();
        var row = await check.Documents.AsNoTracking().FirstAsync(d => d.Id == doc.Id);
        row.Version.Should().Be(loaded.Version + 1, "the other save's version stays");
        row.LastOpenedAt.Should().NotBeNull().And.BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Opening_stamps_last_opened_only()
    {
        var owner = $"open409-{Guid.NewGuid():N}"[..24];
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "Just opened");
        await using var before = CreateDbContext();
        var was = await before.Documents.AsNoTracking().FirstAsync(d => d.Id == doc.Id);

        (await CreateClientAs(owner).GetAsync($"/api/documents/{doc.Id}")).EnsureSuccessStatusCode();

        await using var after = CreateDbContext();
        var now = await after.Documents.AsNoTracking().FirstAsync(d => d.Id == doc.Id);
        now.LastOpenedAt.Should().NotBeNull();
        now.Version.Should().Be(was.Version);
        now.UpdatedAt.Should().Be(was.UpdatedAt);
    }
}
