using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The tester's retest (4 Dec 2026): Calculus Made Easy exported with its check in 94 s, and again in 69 s. The export was
/// cached the second time (1.4 s); the checkers ran again on the same book. A book checked once is not checked again:
/// the same content, exported at another time, takes the verdict kept for it. The checker here is a stand-in that counts
/// its runs (no Java needed).
/// </summary>
public class EpubV2CheckCacheTests : IntegrationTestBase
{
    public EpubV2CheckCacheTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static string Book(string dir, string name, string text, DateTime modified)
    {
        var path = Path.Combine(dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Put(string entry, string content)
        {
            using var w = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false));
            w.Write(content);
        }
        Put("mimetype", "application/epub+zip");
        Put("OEBPS/content.opf", $"<package><metadata><meta property=\"dcterms:modified\">{modified:yyyy-MM-dd'T'HH:mm:ss'Z'}</meta></metadata></package>");
        Put("OEBPS/ch001.xhtml", $"<html><body><p>{text}</p></body></html>");
        return path;
    }

    [Fact]
    public async Task The_same_book_exported_again_is_not_checked_again()
    {
        var dir = Directory.CreateTempSubdirectory("lilia-epub-checkcache-").FullName;
        try
        {
            var counter = Path.Combine(dir, "runs");
            var java = Path.Combine(dir, "java");
            // EPUBCheck's stand-in: writes a clean report where --json says, and counts its runs.
            await File.WriteAllTextAsync(java,
                "#!/bin/sh\nfor a; do last=\"$a\"; done\necho '{\"checker\":{\"checkerVersion\":\"5.4.0\"},\"messages\":[]}' > \"$last\"\necho run >> " + counter + "\n");
            File.SetUnixFileMode(java, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var jar = Path.Combine(dir, "epubcheck.jar");
            await File.WriteAllTextAsync(jar, "stand-in");
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EpubExport:JavaPath"] = java, ["EpubExport:EpubCheckJar"] = jar,
            }).Build();
            var gate = new EpubV2Gate(config, Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<EpubV2Gate>.Instance);
            await using var db = CreateDbContext();
            var target = EpubV2Target.Resolve(await EpubV2CatalogProvider.LoadAsync(db), "2.0.1", out _)!;
            var result = new EpubV2ExportResult("epub-2.0.1", 1, 1, 0, 1, Array.Empty<string>(), new[] { ("nav-type", "ncx") });
            int Runs() => File.Exists(counter) ? File.ReadAllLines(counter).Length : 0;
            var text = "A book " + Guid.NewGuid();

            var first = await gate.CheckAsync(Book(dir, "a.epub", text, new DateTime(2026, 12, 4, 7, 37, 0)), result, target);
            first.Passed.Should().BeTrue(first.Unavailable);
            Runs().Should().Be(1);

            var again = await gate.CheckAsync(Book(dir, "b.epub", text, new DateTime(2026, 12, 4, 7, 39, 22)), result, target);
            again.Passed.Should().BeTrue();
            again.Tools.Should().ContainKey("epubcheck");
            Runs().Should().Be(1, "the same book, exported two minutes later, takes the verdict kept for it");
            again.Timings.Should().ContainKey("cached");

            await gate.CheckAsync(Book(dir, "c.epub", text + " changed", new DateTime(2026, 12, 4, 7, 40, 0)), result, target);
            Runs().Should().Be(2, "a book whose content changed is checked");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_check_that_could_not_run_is_not_kept()
    {
        var report = new EpubV2GateReport(true, "epub-3.4", Array.Empty<EpubV2Finding>(), new Dictionary<string, string> { ["epubcheck"] = "EPUBCheck 5.4.0" }, null);
        EpubV2CheckCache.Read(EpubV2CheckCache.Write(report))!.Should().Match<EpubV2GateReport>(r => r.Passed && r.Tools["epubcheck"] == "EPUBCheck 5.4.0");
        var key = "k-" + Guid.NewGuid();
        EpubV2CheckCache.SetAsync(key, report with { Passed = false, TimedOut = "ace" }).GetAwaiter().GetResult();
        EpubV2CheckCache.GetAsync(key).GetAwaiter().GetResult().Should().BeNull();
    }
}
