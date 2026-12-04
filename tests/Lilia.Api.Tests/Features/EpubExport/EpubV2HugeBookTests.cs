using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// A novel the size of the tester's War and Peace (4 Dec 2026: 12,044 blocks; Ace ran past its 180 s and the export
/// answered "the checker isn't available"). Synthetic prose (no user text): 12,000 blocks, a chapter every 33 blocks
/// (365 chapters), a section heading now and then. With the check on, Ace reads a sample of the chapters covering every
/// kind of block (<see cref="EpubV2Gate.AceSample"/>), EPUBCheck the whole book; the check must finish, and pass.
/// </summary>
[Trait("Category", "RequiresEpubCheck")]
[Trait("Category", "Nightly")]
// One at a time: the machine runs one check at a time, and a wait for the other's check would count in the time.
[Collection("EPUB check timings")]
public class EpubV2HugeBookTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public EpubV2HugeBookTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private static string J(object o) => JsonSerializer.Serialize(o);

    public static List<(string, string)> Novel(int n)
    {
        var blocks = new List<(string, string)> { ("title", J(new { title = "A Long Novel", author = "Tester" })), ("tableOfContents", J(new { })) };
        var words = "the old prince walked through the long gallery and spoke of the war to his daughter who listened in silence".Split(' ');
        for (var i = 1; blocks.Count < n; i++)
        {
            if (i % 33 == 1) blocks.Add(("heading", J(new { text = $"Chapter {i / 33 + 1}", level = 1 })));
            else if (i % 250 == 0) blocks.Add(("heading", J(new { text = $"Part {i / 250}", level = 2 })));
            else blocks.Add(("paragraph", J(new { text = string.Join(' ', Enumerable.Range(0, 110).Select(k => words[(k * 5 + i) % words.Length])) + $" ({i})." })));
        }
        return blocks;
    }

    [Fact]
    public async Task A_12000_block_novel_is_checked_within_the_time_with_Ace_on_a_sample()
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        using var scope = Fixture.Factory.Services.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<EpubV2Gate>();
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("A Long Novel"), Novel(12000));

        var all = Stopwatch.StartNew();
        var (epub, result) = await EpubV2ExportTests.ExportAsync(catalog, source, "3.4");
        var exported = all.Elapsed;
        var dir = Path.Combine(Path.GetTempPath(), "lilia-epubv2-validation");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "huge-novel-epub-3.4.epub");
        await File.WriteAllBytesAsync(path, epub);
        var report = await gate.CheckAsync(path, result, EpubV2Target.Resolve(catalog, "3.4", out _)!);
        var total = all.Elapsed;

        _out.WriteLine($"{result.Blocks} blocks, {result.Files} files, {epub.Length / 1024} KB; export {exported.TotalSeconds:0.0} s, " +
                       $"check {(total - exported).TotalSeconds:0.0} s ({string.Join(", ", report.Timings.Select(t => $"{t.Key} {t.Value / 1000.0:0.0} s"))}); " +
                       $"Ace read {report.AceChapters}; tools {string.Join("; ", report.Tools.Select(t => $"{t.Key}={t.Value}"))}; {report.Unavailable}");
        foreach (var f in report.Findings.Take(20)) _out.WriteLine($"{f.Tool} {f.Severity} {f.Id} {f.Message}");

        report.TimedOut.Should().BeNull();
        report.Unavailable.Should().BeNull();
        report.AceChapters.Should().NotBeNull("past the budget Ace reads a sample");
        report.AceChapters!.Value.Read.Should().BeLessThan(report.AceChapters.Value.Of);
        report.Tools["ace"].Should().Contain($"{report.AceChapters.Value.Read} of {report.AceChapters.Value.Of} chapters");
        report.Passed.Should().BeTrue();
        report.Timings["ace"].Should().BeLessThan(150_000, "Ace stays well inside its 180 s on the sample");
    }
}
