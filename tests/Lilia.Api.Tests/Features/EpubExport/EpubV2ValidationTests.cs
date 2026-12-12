using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB v2 export's files, checked by the W3C's EPUBCheck (5.4.0, which checks against EPUB 3.4) and by DAISY Ace
/// (accessibility). The tools are installed user-locally on the server (no sudo):
/// <list type="bullet">
/// <item>Java: <c>~/.local/opt/jre</c> (Temurin 21 JRE), or <c>LILIA_JAVA</c>;</item>
/// <item>EPUBCheck: <c>~/.local/opt/epubcheck-5.4.0/epubcheck.jar</c>, or <c>LILIA_EPUBCHECK_JAR</c>;</item>
/// <item>Ace: <c>~/.local/bin/ace-puppeteer</c>, its headless runner (<c>npm i -g @daisy/ace --prefix ~/.local</c>), or <c>LILIA_ACE</c>.</item>
/// </list>
/// Category RequiresEpubCheck (and Nightly, so ci-local.sh's run leaves them out, as it does the TeX tests); a missing
/// tool fails the test by name rather than passing silently. Run them with
/// <c>dotnet test tests/Lilia.Api.Tests --filter Category=RequiresEpubCheck</c>. The files and the tools' reports are
/// kept in <c>$TMPDIR/lilia-epubv2-validation/</c>.
/// </summary>
[Trait("Category", "RequiresEpubCheck")]
[Trait("Category", "Nightly")]
public class EpubV2ValidationTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    private static readonly string Home = Environment.GetEnvironmentVariable("HOME") ?? "";
    private static readonly string OutDir = Path.Combine(Path.GetTempPath(), "lilia-epubv2-validation");

    public EpubV2ValidationTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    public static TheoryData<string, string> Samples() => new()
    {
        { "academic", "3.4" }, { "academic", "3.3" }, { "academic", "3.0" },
        { "every-block-type", "3.4" }, { "arabic", "3.4" }, { "large-300", "3.4" },
        // Piece 2 (3 Dec 2026): EPUB 2.0.1, and the pictures sample (maths KaTeX refuses, TikZ, raw LaTeX, sub-figures,
        // table notes and groups) drawn by the real LaTeX routes.
        { "academic", "2.0.1" }, { "every-block-type", "2.0.1" }, { "arabic", "2.0.1" }, { "large-300", "2.0.1" },
        { "pictures", "3.4" }, { "pictures", "3.3" }, { "pictures", "3.0" }, { "pictures", "2.0.1" },
        // 4 Dec 2026, the comparison's precision fixes: displays in a lemma and a proof, an align with a label per
        // line (ids inside MathML), styled letters, TikZ at its size, theorem heads, maths-only header cells, and
        // links that held links.
        { "precision", "3.4" }, { "precision", "3.3" }, { "precision", "3.0" }, { "precision", "2.0.1" },
        // Every KaTeX environment's MathML attributes, as EPUBCheck's MathML schema reads them (4 Dec 2026).
        { "katex", "3.4" }, { "katex", "3.0" }, { "katex", "2.0.1" },
        // The reader check's arXiv paper (2505.13991, 4 Dec 2026): EPUB 3 was refused, RSC-005 "element mo not allowed here".
        { "arxiv", "3.4" }, { "arxiv", "3.0" }, { "arxiv", "2.0.1" },
        // The reader's second pass (4 Dec 2026): Calculus Made Easy's \tag* displays, refused in EPUB 3 (RSC-005, mtd width).
        { "tags", "3.4" }, { "tags", "3.0" }, { "tags", "2.0.1" },
        // The tester's science document (12 Dec 2026): references read through the inline reader, list numbers hidden.
        { "science", "3.4" }, { "science", "2.0.1" },
        // Hassan's retest (12 Dec 2026): a drawn picture on white paper in its SVG, dc:date always, dc:creator a name.
        { "prism-fr", "3.4" }, { "prism-fr", "2.0.1" },
    };

    private async Task<string> WriteSampleAsync(string sample, string version) => (await ExportSampleAsync(sample, version)).Path;

    private async Task<(string Path, EpubV2ExportResult Result, EpubV2Target Target)> ExportSampleAsync(string sample, string version)
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        // The real pictures: Lilia's LaTeX routes (TeX, dvisvgm, pdftocairo), as the API wires them.
        using var scope = Fixture.Factory.Services.CreateScope();
        var pictures = scope.ServiceProvider.GetRequiredService<IEpubV2PictureRenderer>();
        var source = sample switch
        {
            "academic" => new InMemoryEpubSource(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), EpubV2Fixtures.Academic(), EpubV2Fixtures.Entries()),
            "every-block-type" => new InMemoryEpubSource(EpubV2Fixtures.Doc("Every block type"), EpubV2Fixtures.EveryBlockType()),
            "arabic" => new InMemoryEpubSource(EpubV2Fixtures.Doc("كتاب", "auto"), EpubV2Fixtures.Arabic()),
            "pictures" => new InMemoryEpubSource(EpubV2Fixtures.Doc("Pictures and Tables"), EpubV2Fixtures.PicturesAndTables()),
            "science" => new InMemoryEpubSource(EpubV2Fixtures.Doc("Damped oscillations"), EpubV2Fixtures.Science()),
            "prism-fr" => new InMemoryEpubSource(EpubV2Fixtures.Doc("Diffusion de la chaleur", "fr"), EpubV2Fixtures.PrismFrench(), EpubV2Fixtures.Entries()),
            "known-bad" => new InMemoryEpubSource(EpubV2Fixtures.Doc("Known bad cases"), EpubV2Fixtures.KnownBad()),
            "precision" => new InMemoryEpubSource(EpubV2Fixtures.PrecisionDoc(), EpubV2Fixtures.Precision(), EpubV2Fixtures.Entries()),
            "katex" => new InMemoryEpubSource(EpubV2Fixtures.Doc("KaTeX environments"), EpubV2Fixtures.KatexSample()),
            "arxiv" => await EpubV2Fixtures.TesterFileAsync("arxiv-2505.13991-abcAMM.tex"),
            "tags" => new InMemoryEpubSource(EpubV2Fixtures.Doc("Calculus tags") with { CustomPreamble = EpubV2Fixtures.GutenbergPreamble() }, EpubV2Fixtures.TagStar()),
            _ => new InMemoryEpubSource(EpubV2Fixtures.Doc("A Long Book"), EpubV2Fixtures.Large(300)),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(catalog, source, version, pictures: pictures);
        Directory.CreateDirectory(OutDir);
        var path = Path.Combine(OutDir, $"{sample}-epub-{version}.epub");
        await File.WriteAllBytesAsync(path, epub);
        foreach (var w in result.Warnings) _out.WriteLine("export warning: " + w);
        _out.WriteLine($"{result.Pictures} pictures drawn");
        if (sample == "pictures")
            result.Pictures.Should().BeGreaterThanOrEqualTo(4, "TeX draws the two formulas KaTeX refuses (\\sideset, \\idotsint), the TikZ figure and the raw LaTeX: the checkers see real pictures");
        return (path, result, EpubV2Target.Resolve(catalog, version, out _)!);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public async Task EPUBCheck_finds_no_error(string sample, string version)
    {
        var java = Tool("LILIA_JAVA", Path.Combine(Home, ".local/opt/jre/bin/java"));
        var jar = Tool("LILIA_EPUBCHECK_JAR", Path.Combine(Home, ".local/opt/epubcheck-5.4.0/epubcheck.jar"));
        var epub = await WriteSampleAsync(sample, version);
        var json = Path.ChangeExtension(epub, ".epubcheck.json");
        var (code, output) = await RunAsync(java, "-jar", jar, epub, "--json", json, "-u");
        _out.WriteLine(output);
        File.Exists(json).Should().BeTrue("EPUBCheck writes its JSON report (exit {0})", code);

        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(json));
        var messages = report.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => (Severity: m.GetProperty("severity").GetString()!, Id: m.GetProperty("ID").GetString()!, Text: m.GetProperty("message").GetString()!,
                Where: string.Join("; ", m.GetProperty("locations").EnumerateArray().Take(2).Select(l => $"{l.GetProperty("path").GetString()}:{l.GetProperty("line").GetInt32()}"))))
            .ToList();
        foreach (var m in messages) _out.WriteLine($"{m.Severity} {m.Id} {m.Text} ({m.Where})");
        var summary = string.Join(", ", messages.GroupBy(m => m.Severity).Select(g => $"{g.Key} {g.Count()}"));
        await File.AppendAllTextAsync(Path.Combine(OutDir, "summary.txt"), $"EPUBCheck {sample} {version}: {(summary.Length == 0 ? "no messages" : summary)}\n");

        messages.Where(m => m.Severity is "FATAL" or "ERROR").Select(m => $"{m.Id} {m.Text} ({m.Where})")
            .Should().BeEmpty($"EPUBCheck 5.4.0 reports no error on the {sample} sample written for EPUB {version}");
        messages.Where(m => m.Severity == "WARNING").Select(m => $"{m.Id} {m.Text} ({m.Where})").Should().BeEmpty("and no warning");
    }

    [Theory]
    [InlineData("academic", "3.4")]
    [InlineData("arabic", "3.4")]
    [InlineData("every-block-type", "3.4")]
    [InlineData("pictures", "3.4")]
    [InlineData("precision", "3.4")]
    public async Task Ace_finds_no_serious_or_critical_violation(string sample, string version)
    {
        // Ace's headless runner (piece 2): the Electron one ("ace") needs an X display, which a service or CI run hasn't.
        var ace = Tool("LILIA_ACE", Path.Combine(Home, ".local/bin/ace-puppeteer"));
        var epub = await WriteSampleAsync(sample, version);
        var dir = Path.Combine(OutDir, $"ace-{sample}-{version}");
        var (code, output) = await RunAsync(ace, "-f", "-s", "-o", dir, epub);
        _out.WriteLine(output);
        var reportPath = Path.Combine(dir, "report.json");
        File.Exists(reportPath).Should().BeTrue("Ace writes report.json (exit {0}): {1}", code, output);

        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
        var violations = new List<(string Impact, string Rule, string Where)>();
        void Walk(JsonElement e, string? where)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                if (e.TryGetProperty("earl:testSubject", out var subject) && subject.TryGetProperty("url", out var url)) where = url.GetString();
                if (e.TryGetProperty("earl:test", out var test) && test.TryGetProperty("earl:impact", out var impact)
                    && e.TryGetProperty("earl:result", out var res) && res.TryGetProperty("earl:outcome", out var outcome) && outcome.GetString() == "fail")
                    violations.Add((impact.GetString()!, test.TryGetProperty("dct:title", out var t) ? t.GetString()! : "?", where ?? "?"));
                foreach (var p in e.EnumerateObject()) Walk(p.Value, where);
            }
            else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) Walk(x, where);
        }
        Walk(report.RootElement, null);
        foreach (var v in violations) _out.WriteLine($"{v.Impact} {v.Rule} ({v.Where})");
        var summary = string.Join(", ", violations.GroupBy(v => v.Impact).Select(g => $"{g.Key} {g.Count()} ({string.Join("; ", g.Select(x => x.Rule).Distinct())})"));
        await File.AppendAllTextAsync(Path.Combine(OutDir, "summary.txt"), $"Ace {sample} {version}: {(summary.Length == 0 ? "no violations" : summary)}\n");

        violations.Where(v => v.Impact is "serious" or "critical").Select(v => $"{v.Impact} {v.Rule} ({v.Where})")
            .Should().BeEmpty($"Ace reports no serious or critical violation on the {sample} sample");
        // Header cells holding only maths have a name (4 Dec 2026): not even Ace's minor "empty-table-header".
        if (sample == "precision") violations.Select(v => v.Rule).Should().NotContain(r => r.Contains("empty-table-header") || r.Contains("Table header text"));
    }

    /// <summary>
    /// The gate (piece 2) on real files: a good file passes both checkers; the same file with an element XHTML doesn't
    /// have, put inside one paragraph, is refused, and the finding names that paragraph's block and is recorded.
    /// </summary>
    [Fact]
    public async Task The_gate_passes_a_good_file_and_refuses_a_broken_one_naming_its_block()
    {
        var gate = new EpubV2Gate(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<EpubV2Gate>.Instance);
        var (path, result, target) = await ExportSampleAsync("academic", "3.4");
        var good = await gate.CheckAsync(path, result, target);
        foreach (var f in good.Findings) _out.WriteLine($"good: {f.Tool} {f.Severity} {f.Id} {f.Message} ({f.File}:{f.Line}, block {f.Block} {f.BlockType})");
        good.Unavailable.Should().BeNull();
        good.Passed.Should().BeTrue();
        good.Tools.Keys.Should().BeEquivalentTo(new[] { "epubcheck", "ace" });

        // Break one paragraph: rewrite the file with an unknown element inside it.
        var broken = Path.Combine(OutDir, "academic-broken-epub-3.4.epub");
        File.Delete(broken);
        using (var input = System.IO.Compression.ZipFile.OpenRead(path))
        using (var output = System.IO.Compression.ZipFile.Open(broken, System.IO.Compression.ZipArchiveMode.Create))
            foreach (var entry in input.Entries)
            {
                using var r = new StreamReader(entry.Open());
                var text = await r.ReadToEndAsync();
                if (entry.FullName == "EPUB/ch002.xhtml") text = text.Replace("<strong>bold</strong>", "<strong><blink>bold</blink></strong>");
                var e = output.CreateEntry(entry.FullName, entry.FullName == "mimetype" ? System.IO.Compression.CompressionLevel.NoCompression : System.IO.Compression.CompressionLevel.Optimal);
                await using var w = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false));
                await w.WriteAsync(text);
            }
        var bad = await gate.CheckAsync(broken, result, target);
        foreach (var f in bad.Findings) _out.WriteLine($"broken: {f.Tool} {f.Severity} {f.Id} {f.Message} ({f.File}:{f.Line}, block {f.Block} {f.BlockType} {f.Construct})");
        bad.Passed.Should().BeFalse();
        bad.Findings.Should().Contain(f => f.Tool == "epubcheck" && f.Blocks && f.BlockType == "paragraph" && f.Block == 4,
            "the error is placed on the paragraph that holds it");

        await using var db = CreateDbContext();
        (await db.EpubConstructFindings.AsNoTracking().AnyAsync(f => f.Tool == "epubcheck" && f.BlockType == "paragraph" && f.VersionSlug == "epub-3.4"))
            .Should().BeTrue("findings are recorded against the catalog");
    }

    /// <summary>
    /// An Ace finding is placed on its block too (3 Dec 2026): a link without text (a serious "link-name" violation) in
    /// one paragraph. Ace's CSS pointer names no id there; its CFI gives the element, whose line gives the block.
    /// </summary>
    [Fact]
    public async Task An_Ace_finding_is_placed_on_the_paragraph_that_holds_it()
    {
        var gate = new EpubV2Gate(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<EpubV2Gate>.Instance);
        var (path, result, target) = await ExportSampleAsync("academic", "3.4");
        var broken = Path.Combine(OutDir, "academic-empty-link-epub-3.4.epub");
        File.Delete(broken);
        using (var input = System.IO.Compression.ZipFile.OpenRead(path))
        using (var output = System.IO.Compression.ZipFile.Open(broken, System.IO.Compression.ZipArchiveMode.Create))
            foreach (var entry in input.Entries)
            {
                using var r = new StreamReader(entry.Open());
                var text = await r.ReadToEndAsync();
                if (entry.FullName == "EPUB/ch002.xhtml") text = text.Replace("<strong>bold</strong>", "<strong>bold</strong><a href=\"https://example.com/\"> </a>");
                var e = output.CreateEntry(entry.FullName, entry.FullName == "mimetype" ? System.IO.Compression.CompressionLevel.NoCompression : System.IO.Compression.CompressionLevel.Optimal);
                await using var w = new StreamWriter(e.Open(), new System.Text.UTF8Encoding(false));
                await w.WriteAsync(text);
            }
        var bad = await gate.CheckAsync(broken, result, target);
        foreach (var f in bad.Findings) _out.WriteLine($"empty link: {f.Tool} {f.Severity} {f.Id} ({f.File}:{f.Line}, block {f.Block} {f.BlockType})");
        bad.Passed.Should().BeFalse();
        bad.Findings.Should().Contain(f => f.Tool == "ace" && f.Id == "link-name" && f.Blocks && f.BlockType == "paragraph" && f.Block == 4);
    }

    /// <summary>
    /// The tester's known-bad cases (3 Dec 2026), through the real gate: the links without text and the empty header
    /// cells are written with a name (or as plain cells), so EPUBCheck and Ace pass the file in both versions, Ace finds
    /// neither a "link-name" nor an "empty-table-header" (not even as a minor finding), and the export counts each case
    /// in its warnings. Before, 3.4 was refused (Ace link-name) and 2.0.1 passed with the empty link in it.
    /// </summary>
    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task The_known_bad_cases_are_written_so_the_checks_pass(string version)
    {
        var gate = new EpubV2Gate(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<EpubV2Gate>.Instance);
        var (path, result, target) = await ExportSampleAsync("known-bad", version);
        var report = await gate.CheckAsync(path, result, target);
        foreach (var f in report.Findings) _out.WriteLine($"known-bad {version}: {f.Tool} {f.Severity} {f.Id} {f.Message} ({f.File}:{f.Line}, block {f.Block} {f.BlockType})");
        foreach (var t in report.Tools) _out.WriteLine($"tool {t.Key}={t.Value}");

        report.Unavailable.Should().BeNull();
        report.Passed.Should().BeTrue();
        report.Findings.Should().NotContain(f => f.Id == "link-name" || f.Id == "empty-table-header");
        if (version == "2.0.1") report.Tools["ace"].Should().StartWith("not applicable");
        else report.Tools["ace"].Should().StartWith("Ace");
        result.Warnings.Count(w => w.Contains("a link without text")).Should().Be(3);
        result.Warnings.Should().Contain(w => w.StartsWith("table \"Empty headers\": the header row is empty"))
            .And.Contain(w => w.StartsWith("table \"Visits\": column 1 has no header"));
    }

    /// <summary>12 Dec 2026: the conformance claim written after a passed check keeps the book valid (EPUBCheck reads the
    /// a11y and dcterms properties), and the zip still starts with a stored <c>mimetype</c>.</summary>
    [Fact]
    public async Task A_book_with_the_conformance_claim_is_still_valid()
    {
        var java = Tool("LILIA_JAVA", Path.Combine(Home, ".local/opt/jre/bin/java"));
        var jar = Tool("LILIA_EPUBCHECK_JAR", Path.Combine(Home, ".local/opt/epubcheck-5.4.0/epubcheck.jar"));
        var epub = await WriteSampleAsync("academic", "3.4");
        var claimed = Path.Combine(OutDir, "academic-epub-3.4-claimed.epub");
        File.Copy(epub, claimed, overwrite: true);
        EpubV2Conformance.Claim(claimed, "Lilia automated check (EPUBCheck 5.4.0, DAISY Ace 1.4.6)");

        EpubV2Fixtures.Entry(await File.ReadAllBytesAsync(claimed), "EPUB/package.opf")
            .Should().Contain($"<meta property=\"dcterms:conformsTo\">{EpubV2Conformance.ConformsTo}</meta>");
        var json = Path.ChangeExtension(claimed, ".epubcheck.json");
        var (code, output) = await RunAsync(java, "-jar", jar, claimed, "--json", json, "-u");
        _out.WriteLine(output);
        using var report = JsonDocument.Parse(await File.ReadAllTextAsync(json));
        report.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => $"{m.GetProperty("severity").GetString()} {m.GetProperty("ID").GetString()} {m.GetProperty("message").GetString()}")
            .Should().BeEmpty("EPUBCheck 5.4.0 accepts the claimed book with no message (exit {0})", code);
    }

    private static string Tool(string env, string fallback)
    {
        var path = Environment.GetEnvironmentVariable(env) is { Length: > 0 } p ? p : fallback;
        File.Exists(path).Should().BeTrue($"{path} is needed (set {env}); see this class's summary for the user-local install");
        return path;
    }

    private static async Task<(int Code, string Output)> RunAsync(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await p.WaitForExitAsync(cts.Token);
        return (p.ExitCode, (await stdout) + (await stderr));
    }
}
