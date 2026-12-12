using System.IO.Compression;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.EpubValidate;
using Lilia.Core.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB upload validator's own rules, without the real checkers (12 Dec 2026, step 1): DRM versus font
/// obfuscation, the zip checks, the bounded line for the check slot, and the private folder removed on every outcome.
/// The checkers are stand-in shell scripts that write a report in EPUBCheck's and Ace's shape (or sleep past the time
/// limit); the real ones, and the memory cap's kill, are in <see cref="EpubValidateRealToolTests"/>.
/// </summary>
public class EpubValidateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lilia-epub-validate-tests-{Guid.NewGuid():N}");

    public EpubValidateTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private string Book(string name = "book.epub", string body = EpubValidateFixtures.GoodParagraph, Action<ZipArchive>? more = null) =>
        EpubValidateFixtures.Epub3(Path.Combine(_dir, name), body, more);

    private static EpubUploadRefusedException Refusal(string path, ZipLimitsOptions? limits = null)
    {
        var act = () => EpubUploadInspector.Inspect(path, limits);
        return act.Should().Throw<EpubUploadRefusedException>().Which;
    }

    // ---- DRM and font obfuscation ----

    private string? Drm(Action<ZipArchive> more)
    {
        using var zip = ZipFile.OpenRead(Book($"drm-{Guid.NewGuid():N}.epub", more: more));
        return EpubUploadInspector.DrmScheme(zip);
    }

    [Fact]
    public void Font_obfuscation_alone_is_not_DRM()
    {
        Drm(_ => { }).Should().BeNull("no encryption file");
        Drm(z => EpubValidateFixtures.Add(z, "META-INF/encryption.xml", EpubValidateFixtures.Encryption(EpubUploadInspector.IdpfFontObfuscation)))
            .Should().BeNull("IDPF font obfuscation");
        Drm(z => EpubValidateFixtures.Add(z, "META-INF/encryption.xml", EpubValidateFixtures.Encryption(EpubUploadInspector.AdobeFontObfuscation)))
            .Should().BeNull("Adobe font obfuscation");
        Drm(z => EpubValidateFixtures.Add(z, "META-INF/encryption.xml",
                EpubValidateFixtures.Encryption(EpubUploadInspector.IdpfFontObfuscation, EpubUploadInspector.AdobeFontObfuscation)))
            .Should().BeNull("both kinds of obfuscation");
    }

    [Fact]
    public void Real_encryption_is_DRM_and_named()
    {
        const string aes = "http://www.w3.org/2001/04/xmlenc#aes128-cbc";
        Drm(z => EpubValidateFixtures.Add(z, "META-INF/encryption.xml", EpubValidateFixtures.Encryption(aes)))
            .Should().Be("encrypted content: aes128-cbc");
        Drm(z => EpubValidateFixtures.Add(z, "META-INF/encryption.xml", EpubValidateFixtures.Encryption(EpubUploadInspector.IdpfFontObfuscation, aes)))
            .Should().Be("encrypted content: aes128-cbc", "obfuscated fonts don't excuse encrypted chapters");
        Drm(z =>
        {
            EpubValidateFixtures.Add(z, "META-INF/encryption.xml", EpubValidateFixtures.Encryption(aes));
            EpubValidateFixtures.Add(z, "META-INF/rights.xml", "<rights/>");
        }).Should().Be("Adobe ADEPT");
        Drm(z => EpubValidateFixtures.Add(z, "META-INF/license.lcpl", "{}")).Should().Be("Readium LCP");
        Drm(z => EpubValidateFixtures.Add(z, "META-INF/sinf.xml", "<fairplay/>")).Should().Be("Apple FairPlay");
    }

    [Fact]
    public void A_book_under_DRM_is_refused_with_a_clear_message()
    {
        var path = Book(more: z => EpubValidateFixtures.Add(z, "META-INF/encryption.xml",
            EpubValidateFixtures.Encryption("http://www.w3.org/2001/04/xmlenc#aes256-cbc")));
        var refusal = Refusal(path);
        refusal.Code.Should().Be("epub_drm");
        refusal.Status.Should().Be(422);
        refusal.Message.Should().Contain("protected by DRM").And.Contain("no checker can read them");
    }

    // ---- The zip checks ----

    [Fact]
    public void A_file_that_is_not_a_zip_is_refused()
    {
        var path = Path.Combine(_dir, "not.epub");
        File.WriteAllText(path, "Just some text, not a zip.");
        Refusal(path).Code.Should().Be("epub_not_zip");
    }

    [Fact]
    public void A_zip_without_the_epub_mimetype_is_refused()
    {
        var none = EpubValidateFixtures.Epub3(Path.Combine(_dir, "no-mimetype.epub"), withMimetype: false);
        Refusal(none).Code.Should().Be("epub_not_epub");
        var wrong = EpubValidateFixtures.Epub3(Path.Combine(_dir, "wrong-mimetype.epub"), mimetype: "application/zip");
        var refusal = Refusal(wrong);
        refusal.Code.Should().Be("epub_not_epub");
        refusal.Message.Should().Contain("application/zip");
    }

    [Fact]
    public void A_zip_bomb_is_refused_before_anything_unpacks()
    {
        // 20 MB of zeros packs to about 20 KB: 1,000 to 1.
        var path = Book("bomb.epub", more: z =>
        {
            var e = z.CreateEntry("EPUB/zeros.bin", CompressionLevel.Optimal);
            using var s = e.Open();
            var block = new byte[1024 * 1024];
            for (var i = 0; i < 20; i++) s.Write(block);
        });
        var refusal = Refusal(path);
        refusal.Code.Should().Be("epub_too_large");
        refusal.Status.Should().Be(413);
        refusal.Message.Should().Contain("zip bomb");

        // The total unpacked size and the number of files, with the limits lowered.
        var many = Book("many.epub", more: z => { for (var i = 0; i < 30; i++) EpubValidateFixtures.Add(z, $"EPUB/x{i}.txt", "x"); });
        Refusal(many, new ZipLimitsOptions { MaxEntries = 20 }).Message.Should().Contain("files");
        Refusal(Book("total.epub"), new ZipLimitsOptions { MaxTotalBytes = 1000 }).Message.Should().Contain("unpacks to");
    }

    [Fact]
    public void A_good_book_is_read_for_its_version_and_blocks()
    {
        var inspection = EpubUploadInspector.Inspect(Book());
        inspection.PackageVersion.Should().Be("3.0");
        inspection.IsEpub3.Should().BeTrue();
        inspection.PackagePath.Should().Be("EPUB/package.opf");
        inspection.Blocks.Should().HaveCount(3, "one heading and two paragraphs in the only spine document");
        inspection.Blocks.Select(b => b.File).Distinct().Should().Equal("ch1.xhtml");
    }

    // ---- The line for the check slot ----

    [Fact]
    public async Task A_full_line_answers_busy_at_once_with_when_to_try_again()
    {
        var queue = new EpubCheckQueue();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var first = await queue.EnterAsync(1, TimeSpan.FromSeconds(30), cts.Token);
        first.Should().NotBeNull("the slot is free");
        queue.IsFull(1).Should().BeFalse("nobody waits yet");

        var second = queue.EnterAsync(1, TimeSpan.FromSeconds(30), cts.Token);
        second.IsCompleted.Should().BeFalse("it waits in the line");
        queue.Waiting.Should().Be(1);
        queue.IsFull(1).Should().BeTrue();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        (await queue.EnterAsync(1, TimeSpan.FromSeconds(30), cts.Token)).Should().BeNull("the line is full");
        clock.ElapsedMilliseconds.Should().BeLessThan(1000, "refused at once, not after waiting");
        queue.RetryAfterSeconds.Should().BeInRange(5, 600);

        first!.Dispose();
        using (var lease = await second) lease.Should().NotBeNull("the one waiting gets the slot when it is given back");
        queue.Waiting.Should().Be(0);
        queue.Running.Should().BeFalse();
    }

    [Fact]
    public async Task With_no_line_a_taken_slot_answers_busy()
    {
        var queue = new EpubCheckQueue();
        using var held = await queue.EnterAsync(0, TimeSpan.FromSeconds(1), CancellationToken.None);
        (await queue.EnterAsync(0, TimeSpan.FromSeconds(10), CancellationToken.None)).Should().BeNull();
    }

    // ---- The validator end to end, with stand-in checkers ----

    private const string FakeEpubCheck = """
        #!/bin/sh
        out=""; prev=""
        for a in "$@"; do [ "$prev" = "--json" ] && out="$a"; prev="$a"; done
        printf '%s' '{"checker":{"checkerVersion":"5.4.0-fake"},"messages":[{"ID":"RSC-005","severity":"ERROR","message":"Error while parsing file: element \"blink\" not allowed here","locations":[{"path":"EPUB/ch1.xhtml","line":7}]},{"ID":"OPF-999","severity":"USAGE","message":"usage, left out","locations":[]}]}' > "$out"
        exit 1
        """;

    private const string FakeAce = """
        #!/bin/sh
        out=""; prev=""
        for a in "$@"; do [ "$prev" = "-o" ] && out="$a"; prev="$a"; done
        mkdir -p "$out"
        printf '%s' '{"earl:assertedBy":{"doap:release":{"doap:revision":"1.3.2-fake"}},"assertions":[{"earl:testSubject":{"url":"EPUB/ch1.xhtml"},"assertions":[{"earl:test":{"earl:impact":"serious","dct:title":"link-name"},"earl:result":{"earl:outcome":"fail","dct:description":"Links must have discernible text"}}]}]}' > "$out/report.json"
        """;

    private const string Sleeps = "#!/bin/sh\nsleep 30\n";

    private string Script(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text.Replace("\r\n", "\n"));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private (EpubUploadValidator Validator, string TempRoot) Validator(string java, string ace, EpubCheckQueue? queue = null, int timeoutSeconds = 30,
        int queueLength = 3)
    {
        var root = Path.Combine(_dir, "temp");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EpubExport:JavaPath"] = java,
            ["EpubExport:EpubCheckJar"] = Script("epubcheck.jar", "not a jar"),
            ["EpubExport:AcePath"] = ace,
            ["EpubExport:CheckTimeoutSeconds"] = timeoutSeconds.ToString(),
            // The stand-ins run uncapped here (the cap is proved with the real checkers).
            ["EpubExport:CheckCap"] = "none",
            ["EpubValidate:RequireMemoryCap"] = "false",
            ["EpubValidate:TempRoot"] = root,
            ["EpubValidate:QueueLength"] = queueLength.ToString(),
            ["EpubValidate:QueueWaitSeconds"] = "1",
        }).Build();
        var runner = new EpubCheckRunner(config, NullLogger<EpubCheckRunner>.Instance, queue ?? new EpubCheckQueue());
        return (new EpubUploadValidator(config, runner, NullLogger<EpubUploadValidator>.Instance), Path.Combine(root, "lilia-epub-validate"));
    }

    private static string Upload(EpubUploadValidator validator, string book)
    {
        var work = validator.NewWorkFolder();
        File.Copy(book, Path.Combine(work, "book.epub"));
        return work;
    }

    [Fact]
    public async Task A_checked_book_gives_its_findings_in_the_gates_shape_and_its_folder_is_gone()
    {
        var (validator, root) = Validator(Script("java", FakeEpubCheck), Script("ace", FakeAce));
        var work = Upload(validator, Book());
        if (!OperatingSystem.IsWindows())
            File.GetUnixFileMode(work).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, "a private folder");

        var report = await validator.ValidateAsync(work, CancellationToken.None);

        Directory.Exists(work).Should().BeFalse("the upload is deleted right after the check");
        Directory.EnumerateFileSystemEntries(root).Should().BeEmpty();
        report.Unavailable.Should().BeNull();
        report.Passed.Should().BeFalse();
        report.EpubVersion.Should().Be("3.0");
        report.Tools.Should().Contain("epubcheck", "EPUBCheck 5.4.0-fake").And.Contain("ace", "Ace 1.3.2-fake");
        report.Findings.Should().HaveCount(2, "the usage message is left out");
        report.Findings.Should().ContainSingle(f => f.Tool == "epubcheck" && f.Severity == "error" && f.Id == "RSC-005" && f.Blocking
            && f.File == "EPUB/ch1.xhtml" && f.Line == 7 && f.Location == "EPUB/ch1.xhtml:7");
        report.Findings.Should().ContainSingle(f => f.Tool == "ace" && f.Severity == "serious" && f.Id == "link-name" && f.Blocking);
        report.AceSampled.Should().BeFalse();
        report.Timings.Keys.Should().Contain(new[] { "inspect", "wait", "epubcheck", "ace", "total" });
        report.Limits.Should().StartWith("none");
    }

    [Fact]
    public async Task A_refused_book_leaves_no_folder()
    {
        var (validator, root) = Validator(Script("java", FakeEpubCheck), Script("ace", FakeAce));
        var work = Upload(validator, Book("drm.epub", more: z => EpubValidateFixtures.Add(z, "META-INF/license.lcpl", "{}")));
        var act = () => validator.ValidateAsync(work, CancellationToken.None);
        (await act.Should().ThrowAsync<EpubUploadRefusedException>()).Which.Code.Should().Be("epub_drm");
        Directory.Exists(work).Should().BeFalse();
        Directory.EnumerateFileSystemEntries(root).Should().BeEmpty();
    }

    [Fact]
    public async Task A_checker_out_of_time_is_said_and_leaves_no_folder()
    {
        var (validator, root) = Validator(Script("java", Sleeps), Script("ace", Sleeps), timeoutSeconds: 1);
        var work = Upload(validator, Book());
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var report = await validator.ValidateAsync(work, CancellationToken.None);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20), "both checkers are stopped at the limit");
        report.Passed.Should().BeFalse();
        report.TimedOut.Should().Be("epubcheck");
        report.Unavailable.Should().Contain("didn't finish within 1 s");
        Directory.Exists(work).Should().BeFalse();
        Directory.EnumerateFileSystemEntries(root).Should().BeEmpty();
    }

    [Fact]
    public async Task A_full_line_refuses_with_busy_and_leaves_no_folder()
    {
        var queue = new EpubCheckQueue();
        using var held = await queue.EnterAsync(0, TimeSpan.FromSeconds(1), CancellationToken.None);
        var (validator, root) = Validator(Script("java", FakeEpubCheck), Script("ace", FakeAce), queue, queueLength: 0);
        validator.Busy.Should().BeTrue("the slot is taken and no line is allowed");
        var work = Upload(validator, Book());
        var act = () => validator.ValidateAsync(work, CancellationToken.None);
        (await act.Should().ThrowAsync<EpubCheckBusyException>()).Which.RetryAfterSeconds.Should().BeInRange(5, 600);
        Directory.Exists(work).Should().BeFalse();
        Directory.EnumerateFileSystemEntries(root).Should().BeEmpty();
    }

    [Fact]
    public async Task A_missing_checker_is_said_not_passed()
    {
        var (validator, _) = Validator("/nonexistent/java", "/nonexistent/ace");
        var report = await validator.ValidateAsync(Upload(validator, Book()), CancellationToken.None);
        report.Passed.Should().BeFalse();
        report.Unavailable.Should().Contain("Java").And.Contain("Ace").And.Contain("not found");
    }

    // ---- Ace that writes no report (12 Dec 2026, the tester's 503 "Ace wrote no report", passed on the retry) ----

    // Counts its runs beside itself; fails (no report, exit 1, the reason on stderr) on the runs listed in $FAILS.
    private string FlakyAce(string fails) => """
        #!/bin/sh
        here=$(dirname "$0"); n=$(( $(cat "$here/ace-runs" 2>/dev/null || echo 0) + 1 )); echo $n > "$here/ace-runs"
        echo "env ACE_TIMEOUT_INITIAL=$ACE_TIMEOUT_INITIAL args $*" >> "$here/ace-seen"
        case " FAILS " in *" $n "*) echo "error: Timed out after 5000 ms while waiting for the WS endpoint URL to appear in stdout!" >&2; exit 1;; esac
        """.Replace("FAILS", fails) + "\n" + FakeAce[FakeAce.IndexOf("out=\"\"", StringComparison.Ordinal)..];

    private int AceRuns => int.Parse(File.ReadAllText(Path.Combine(_dir, "ace-runs")).Trim());

    [Fact]
    public async Task Ace_that_writes_no_report_once_is_run_again_and_its_report_read()
    {
        var (validator, _) = Validator(Script("java", FakeEpubCheck), Script("ace", FlakyAce("1")));
        var report = await validator.ValidateAsync(Upload(validator, Book()), CancellationToken.None);

        AceRuns.Should().Be(2);
        report.Unavailable.Should().BeNull("the second run wrote its report");
        report.Findings.Should().ContainSingle(f => f.Tool == "ace" && f.Id == "link-name");
    }

    [Fact]
    public async Task Ace_that_writes_no_report_twice_is_said_and_not_run_a_third_time()
    {
        var (validator, root) = Validator(Script("java", FakeEpubCheck), Script("ace", FlakyAce("1 2")));
        var report = await validator.ValidateAsync(Upload(validator, Book()), CancellationToken.None);

        AceRuns.Should().Be(2);
        report.Passed.Should().BeFalse();
        report.Unavailable.Should().Be("Not fully checked: Ace wrote no report (exit 1).");
        Directory.EnumerateFileSystemEntries(root).Should().BeEmpty();
    }

    [Fact]
    public async Task Ace_out_of_time_is_not_run_again()
    {
        File.WriteAllText(Path.Combine(_dir, "ace-runs"), "0");
        var ace = Script("ace", "#!/bin/sh\nhere=$(dirname \"$0\"); echo $(( $(cat \"$here/ace-runs\") + 1 )) > \"$here/ace-runs\"\nsleep 30\n");
        var (validator, _) = Validator(Script("java", FakeEpubCheck), ace, timeoutSeconds: 1);
        var report = await validator.ValidateAsync(Upload(validator, Book()), CancellationToken.None);

        report.TimedOut.Should().Be("ace");
        AceRuns.Should().Be(1, "the same book would run out of time again");
    }

    [Fact]
    public async Task Ace_gets_time_to_start_its_browser_and_is_not_silenced()
    {
        var (validator, _) = Validator(Script("java", FakeEpubCheck), Script("ace", FlakyAce("")));
        await validator.ValidateAsync(Upload(validator, Book()), CancellationToken.None);

        var seen = File.ReadAllText(Path.Combine(_dir, "ace-seen")).Trim();
        seen.Should().StartWith("env ACE_TIMEOUT_INITIAL=30000 args -f -o ", "Ace's own 5 s for Chromium to start is too short beside EPUBCheck");
        seen.Should().NotContain(" -s ", "its reason for failing goes to its output, where the run keeps it");
    }

    [Fact]
    public void A_checkers_output_is_logged_on_one_line_without_colours() =>
        EpubCheckRunner.Tail("\u001b[32minfo\u001b[39m:    Parsing EPUB\n\u001b[31merror\u001b[39m: Timed out\n").Should().Be("info:    Parsing EPUB | error: Timed out");

    // ---- The cap's command line ----

    [Fact]
    public void Each_checker_runs_in_a_scope_with_its_memory_cpu_tasks_and_time_limits()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EpubExport:AceMemoryMB"] = "1500", ["EpubExport:CheckTimeoutSeconds"] = "120",
        }).Build();
        var runner = new EpubCheckRunner(config, NullLogger<EpubCheckRunner>.Instance);
        var ace = runner.ScopeArguments(EpubCheckTool.Ace, "lilia-epubcheck-ace-x", "/bin/ace", new[] { "-o", "out", "book.epub" });
        ace.Should().StartWith(new[] { "--user", "--scope", "--quiet", "--unit=lilia-epubcheck-ace-x" });
        ace.Should().Contain(new[] { "MemoryMax=1500M", "MemorySwapMax=0", "CPUQuota=300%", "TasksMax=512", "RuntimeMaxSec=150" });
        ace.SkipWhile(a => a != "--").Should().Equal("--", "/bin/ace", "-o", "out", "book.epub");
        runner.ScopeArguments(EpubCheckTool.EpubCheck, "u", "/bin/java", Array.Empty<string>()).Should().Contain("MemoryMax=1024M");
    }
}
