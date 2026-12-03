using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB v2 export's files, checked by the W3C's EPUBCheck (5.4.0, which checks against EPUB 3.4) and by DAISY Ace
/// (accessibility). The tools are installed user-locally on the server (no sudo):
/// <list type="bullet">
/// <item>Java: <c>~/.local/opt/jre</c> (Temurin 21 JRE), or <c>LILIA_JAVA</c>;</item>
/// <item>EPUBCheck: <c>~/.local/opt/epubcheck-5.4.0/epubcheck.jar</c>, or <c>LILIA_EPUBCHECK_JAR</c>;</item>
/// <item>Ace: <c>~/.local/bin/ace</c> (<c>npm i -g @daisy/ace --prefix ~/.local</c>), or <c>LILIA_ACE</c>.</item>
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
    };

    private async Task<string> WriteSampleAsync(string sample, string version)
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        var source = sample switch
        {
            "academic" => new InMemoryEpubSource(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), EpubV2Fixtures.Academic(), EpubV2Fixtures.Entries()),
            "every-block-type" => new InMemoryEpubSource(EpubV2Fixtures.Doc("Every block type"), EpubV2Fixtures.EveryBlockType()),
            "arabic" => new InMemoryEpubSource(EpubV2Fixtures.Doc("كتاب", "auto"), EpubV2Fixtures.Arabic()),
            _ => new InMemoryEpubSource(EpubV2Fixtures.Doc("A Long Book"), EpubV2Fixtures.Large(300)),
        };
        var (epub, result) = await EpubV2ExportTests.ExportAsync(catalog, source, version);
        Directory.CreateDirectory(OutDir);
        var path = Path.Combine(OutDir, $"{sample}-epub-{version}.epub");
        await File.WriteAllBytesAsync(path, epub);
        foreach (var w in result.Warnings) _out.WriteLine("export warning: " + w);
        return path;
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
    public async Task Ace_finds_no_serious_or_critical_violation(string sample, string version)
    {
        var ace = Tool("LILIA_ACE", Path.Combine(Home, ".local/bin/ace"));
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
