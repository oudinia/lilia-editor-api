using System.Diagnostics;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.EpubValidate;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The upload validator with the real EPUBCheck and Ace, and the memory cap proved by a kill (12 Dec 2026, step 1).
///
/// <para>Like the export gate's tests (<see cref="EpubV2ValidationTests"/>): Category RequiresEpubCheck and Nightly, so
/// CI's run leaves them out, and a missing tool fails the test by name rather than passing silently. They also need the
/// user's systemd (<c>systemd-run --user</c>), which is how the cap works. Run them with
/// <c>dotnet test tests/Lilia.Api.Tests --filter FullyQualifiedName~EpubValidateRealToolTests</c>.</para>
///
/// <para>The timing test reads the Gutenberg books of <c>lilia-docs/testing/epub-samples</c> (or <c>LILIA_EPUB_CORPUS</c>)
/// and prints the time per check.</para>
/// </summary>
[Trait("Category", "RequiresEpubCheck")]
[Trait("Category", "Nightly")]
public class EpubValidateRealToolTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lilia-epub-validate-real-{Guid.NewGuid():N}");
    private static readonly string Home = Environment.GetEnvironmentVariable("HOME") ?? "";

    public EpubValidateRealToolTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private static IConfiguration Config(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["EpubExport:JavaPath"] = Environment.GetEnvironmentVariable("LILIA_JAVA"),
            ["EpubExport:EpubCheckJar"] = Environment.GetEnvironmentVariable("LILIA_EPUBCHECK_JAR"),
            ["EpubExport:AcePath"] = Environment.GetEnvironmentVariable("LILIA_ACE"),
        };
        foreach (var (k, v) in settings) values[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static async Task<EpubCheckRunner> CappedRunner(IConfiguration config)
    {
        var runner = new EpubCheckRunner(config, NullLogger<EpubCheckRunner>.Instance, new EpubCheckQueue());
        (await runner.CapAvailableAsync()).Should().BeTrue("the cap needs the user's systemd (systemd-run --user --scope); this machine doesn't answer");
        File.Exists(runner.JavaPath).Should().BeTrue($"{runner.JavaPath} is needed (LILIA_JAVA)");
        File.Exists(runner.EpubCheckJar).Should().BeTrue($"{runner.EpubCheckJar} is needed (LILIA_EPUBCHECK_JAR)");
        File.Exists(runner.AcePath).Should().BeTrue($"{runner.AcePath} is needed (LILIA_ACE)");
        return runner;
    }

    /// <summary>
    /// The cap kills: a process that keeps taking memory is stopped by the kernel at its scope's limit and reported as
    /// over memory; the same process under the limit runs to its end.
    /// </summary>
    [Fact]
    public async Task A_checker_over_its_memory_cap_is_killed_and_said_so()
    {
        var runner = await CappedRunner(Config(("EpubExport:EpubCheckMemoryMB", "128"), ("EpubExport:CheckTimeoutSeconds", "60")));
        // 10 MB at a time, touched, kept: 400 MB against a 128 MB cap.
        var hog = Path.Combine(_dir, "hog.sh");
        await File.WriteAllTextAsync(hog, "#!/bin/sh\nexec python3 -c \"a=[bytearray(10*1024*1024) for i in range(int('$1'))]; print('done')\"\n");
        File.SetUnixFileMode(hog, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var over = await runner.RunAsync(EpubCheckTool.EpubCheck, hog, CancellationToken.None, "40");
        _out.WriteLine($"400 MB under a 128 MB cap: exit {over.Code}, over memory {over.OverMemory}, {over.Ms} ms");
        over.OverMemory.Should().BeTrue("the kernel stops it at the cap");
        over.TimedOut.Should().BeFalse();
        over.Output.Should().NotContain("done");

        var under = await runner.RunAsync(EpubCheckTool.EpubCheck, hog, CancellationToken.None, "5");
        _out.WriteLine($"50 MB under a 128 MB cap: exit {under.Code}, over memory {under.OverMemory}");
        (under.Code, under.OverMemory).Should().Be((0, false));
        under.Output.Should().Contain("done");
    }

    /// <summary>The real EPUBCheck (a JVM) given 96 MB is killed and reported as over its allowance, not as a crash.</summary>
    [Fact]
    public async Task The_real_EPUBCheck_over_its_cap_is_reported_as_over_memory()
    {
        var config = Config(("EpubExport:EpubCheckMemoryMB", "96"), ("EpubValidate:TempRoot", _dir));
        var runner = await CappedRunner(config);
        var validator = new EpubUploadValidator(config, runner, NullLogger<EpubUploadValidator>.Instance);
        var work = validator.NewWorkFolder();
        EpubValidateFixtures.Epub3(Path.Combine(work, "book.epub"));
        var report = await validator.ValidateAsync(work, CancellationToken.None);
        _out.WriteLine($"{report.Unavailable} ({string.Join(", ", report.Timings.Select(t => $"{t.Key} {t.Value} ms"))})");
        report.OverMemory.Should().Be("epubcheck");
        report.Unavailable.Should().Contain("memory allowance (96 MB)");
        report.Passed.Should().BeFalse();
        Directory.Exists(work).Should().BeFalse();
    }

    /// <summary>A small valid EPUB 3 passes both checkers; the same book with an unknown element and a link without text doesn't.</summary>
    [Fact]
    public async Task A_valid_book_passes_and_a_broken_one_is_refused_with_both_checkers()
    {
        var config = Config(("EpubValidate:TempRoot", _dir));
        var runner = await CappedRunner(config);
        var validator = new EpubUploadValidator(config, runner, NullLogger<EpubUploadValidator>.Instance);

        var work = validator.NewWorkFolder();
        EpubValidateFixtures.Epub3(Path.Combine(work, "book.epub"));
        var good = await validator.ValidateAsync(work, CancellationToken.None);
        foreach (var f in good.Findings) _out.WriteLine($"good: {f.Tool} {f.Severity} {f.Id} {f.Message} ({f.Location})");
        _out.WriteLine($"good: {string.Join(", ", good.Timings.Select(t => $"{t.Key} {t.Value} ms"))}; {good.Limits}");
        good.Unavailable.Should().BeNull();
        good.Passed.Should().BeTrue();
        good.Tools["epubcheck"].Should().StartWith("EPUBCheck 5.4");
        good.Tools["ace"].Should().StartWith("Ace");
        good.Limits.Should().StartWith("systemd scope");

        work = validator.NewWorkFolder();
        EpubValidateFixtures.Epub3(Path.Combine(work, "book.epub"),
            "<p>A <blink>blinking</blink> word and a link with no text: <a href=\"https://example.com/\"> </a></p>");
        var bad = await validator.ValidateAsync(work, CancellationToken.None);
        foreach (var f in bad.Findings) _out.WriteLine($"broken: {f.Tool} {f.Severity} {f.Id} {f.Message} ({f.Location})");
        bad.Passed.Should().BeFalse();
        bad.Findings.Should().Contain(f => f.Tool == "epubcheck" && f.Blocking && f.Id == "RSC-005" && f.File == "EPUB/ch1.xhtml" && f.Line != null);
        bad.Findings.Should().Contain(f => f.Tool == "ace" && f.Blocking && f.Id == "link-name");
        Directory.EnumerateFileSystemEntries(Path.Combine(_dir, "lilia-epub-validate")).Should().BeEmpty("each upload's folder is removed");
    }

    /// <summary>Time per check on real books, small to big (printed; the PR reports them).</summary>
    [Theory]
    [InlineData("alice-wonderland.epub")]
    [InlineData("crime-punishment.epub")]
    [InlineData("pride-prejudice.epub")]
    public async Task Time_per_check_on_real_books(string name)
    {
        var corpus = Environment.GetEnvironmentVariable("LILIA_EPUB_CORPUS") is { Length: > 0 } c ? c
            : Path.Combine(Home, "workspace/lilia/lilia-docs/testing/epub-samples");
        var source = Path.Combine(corpus, name);
        File.Exists(source).Should().BeTrue($"{source} is needed (set LILIA_EPUB_CORPUS)");
        var config = Config(("EpubValidate:TempRoot", _dir));
        var runner = await CappedRunner(config);
        var validator = new EpubUploadValidator(config, runner, NullLogger<EpubUploadValidator>.Instance);
        var work = validator.NewWorkFolder();
        File.Copy(source, Path.Combine(work, "book.epub"));
        var clock = Stopwatch.StartNew();
        var report = await validator.ValidateAsync(work, CancellationToken.None);
        _out.WriteLine($"{name} ({new FileInfo(source).Length / 1024} KB): {clock.ElapsedMilliseconds} ms; "
            + string.Join(", ", report.Timings.Select(t => $"{t.Key} {t.Value} ms"))
            + $"; {report.Errors} blocking, {report.Warnings} other; Ace sampled {report.AceSampled} {report.AceChaptersRead}/{report.AceChaptersOf}; "
            + string.Join("; ", report.Tools.Select(t => $"{t.Key}={t.Value}")));
        report.Unavailable.Should().BeNull();
        report.Tools.Should().ContainKeys("epubcheck", "ace");
        Directory.Exists(work).Should().BeFalse();
    }
}
