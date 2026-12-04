using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// A big maths book through the EPUB v2 export and its check (3 Dec 2026). The tester's 1,799-block LaTeX import of a
/// calculus primer (inline and display maths on most pages, some tables) ran about two minutes with
/// <c>check=true</c>, and Cloudflare cut the request at 100 s (524). This book has the same shape, synthetic (no user
/// text): 1,800 blocks, a few thousand formulas, each one different so no cache helps, a preamble of maths macros, a
/// few formulas KaTeX refuses (drawn by LaTeX), tables with maths.
///
/// <para>The phases are timed by the export and the gate themselves (<see cref="EpubV2ExportResult.Timings"/>,
/// <see cref="EpubV2GateReport.Timings"/>); the test writes them to its output and to
/// <c>$TMPDIR/lilia-epubv2-validation/big-book-timings.txt</c>, and fails when export plus check go past 60 s
/// (Cloudflare's wall is 100 s; the web's export job takes over past 25 s, but the work itself must stay well under).</para>
/// </summary>
[Trait("Category", "RequiresEpubCheck")]
[Trait("Category", "Nightly")]
// One at a time: the machine runs one check at a time, and a wait for the other's check would count in the time.
[Collection("EPUB check timings")]
public class EpubV2BigBookTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    private static readonly string OutDir = Path.Combine(Path.GetTempPath(), "lilia-epubv2-validation");

    public EpubV2BigBookTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    [Fact]
    public async Task A_1800_block_maths_book_exports_and_passes_the_check_well_within_a_minute()
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        using var scope = Fixture.Factory.Services.CreateScope();
        var pictures = scope.ServiceProvider.GetRequiredService<IEpubV2PictureRenderer>();
        var gate = scope.ServiceProvider.GetRequiredService<EpubV2Gate>();
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("A Calculus Primer") with { CustomPreamble = EpubV2Fixtures.CalculusPreamble },
            EpubV2Fixtures.CalculusBook(1800));

        var all = Stopwatch.StartNew();
        // A math converter of its own: cold, as after a restart.
        using var math = new EpubV2KatexMath(Microsoft.Extensions.Logging.Abstractions.NullLogger<EpubV2KatexMath>.Instance,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var (epub, result) = await EpubV2ExportTests.ExportAsync(catalog, source, "3.4", math: math, pictures: pictures);
        var exported = all.Elapsed;
        Directory.CreateDirectory(OutDir);
        var path = Path.Combine(OutDir, "big-book-epub-3.4.epub");
        await File.WriteAllBytesAsync(path, epub);
        var target = EpubV2Target.Resolve(catalog, "3.4", out _)!;
        var report = await gate.CheckAsync(path, result, target);
        var total = all.Elapsed;

        var lines = new List<string>
        {
            $"{DateTime.UtcNow:u} big book: {result.Blocks} blocks, {result.Files} files, {epub.Length / 1024} KB, {result.Pictures} pictures, {result.Warnings.Count} warnings",
            $"export {exported.TotalSeconds:0.0} s: " + string.Join(", ", result.Timings.Select(t => t.Key == "formulas" ? $"{t.Value} formulas" : $"{t.Key} {t.Value / 1000.0:0.0} s")),
            $"check {(total - exported).TotalSeconds:0.0} s: " + string.Join(", ", report.Timings.Select(t => $"{t.Key} {t.Value / 1000.0:0.0} s")),
            $"total {total.TotalSeconds:0.0} s; check passed: {report.Passed}; {report.Unavailable}",
        };
        foreach (var l in lines) _out.WriteLine(l);
        foreach (var f in report.Findings.Take(30)) _out.WriteLine($"{f.Tool} {f.Severity} {f.Id} {f.Message} ({f.File}:{f.Line}, block {f.Block} {f.BlockType})");
        foreach (var w in result.Warnings.Take(20)) _out.WriteLine("warning: " + w);
        await File.AppendAllLinesAsync(Path.Combine(OutDir, "big-book-timings.txt"), lines);

        result.Blocks.Should().Be(1800);
        report.Unavailable.Should().BeNull();
        report.Passed.Should().BeTrue("the big book is a valid, accessible EPUB");
        total.Should().BeLessThan(TimeSpan.FromSeconds(60), "export and check of a 1,800-block maths book stay well under Cloudflare's 100 s");
    }
}
