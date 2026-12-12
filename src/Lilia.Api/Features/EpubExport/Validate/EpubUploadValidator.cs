using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Core.Security;

namespace Lilia.Api.Features.EpubValidate;

/// <summary>One checker message about an uploaded book, in the export gate's shape (tool, severity, id, message, file, line).</summary>
public sealed record EpubValidationFinding(string Tool, string Severity, string Id, string Message, string? File, int? Line, bool Blocking)
{
    /// <summary>"OEBPS/ch01.xhtml:12", the file alone, or null.</summary>
    public string? Location => File is null ? null : Line is { } l ? $"{File}:{l}" : File;
}

/// <summary>What the validator answers for one book.</summary>
public sealed record EpubValidationReport
{
    /// <summary>Every checker that applies ran, and none found anything blocking.</summary>
    public bool Passed { get; init; }
    public string? EpubVersion { get; init; }
    public IReadOnlyDictionary<string, string> Tools { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<EpubValidationFinding> Findings { get; init; } = Array.Empty<EpubValidationFinding>();
    public int Errors => Findings.Count(f => f.Blocking);
    public int Warnings => Findings.Count(f => !f.Blocking);
    /// <summary>Why the book isn't fully checked (a checker out of time or memory, or missing), else null.</summary>
    public string? Unavailable { get; init; }
    public string? TimedOut { get; init; }
    public string? OverMemory { get; init; }
    /// <summary>Whether Ace read a sample of the chapters (a book over <c>EpubExport:AceBlockBudget</c> blocks).</summary>
    public bool AceSampled { get; init; }
    public int? AceChaptersRead { get; init; }
    public int? AceChaptersOf { get; init; }
    /// <summary>The cap the checkers ran under, in a line.</summary>
    public string? Limits { get; init; }
    /// <summary>Milliseconds per step: inspect, wait (for the slot), epubcheck, ace-copy, ace, total.</summary>
    public IReadOnlyDictionary<string, long> Timings { get; init; } = new Dictionary<string, long>();
}

/// <summary>The machine's check slot is taken and the line is full: try again in <see cref="RetryAfterSeconds"/>.</summary>
public sealed class EpubCheckBusyException(int retryAfterSeconds)
    : Exception($"Another book is being checked. Try again in {retryAfterSeconds} s.")
{
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}

/// <summary>
/// Checks an uploaded .epub with EPUBCheck and DAISY Ace (12 Dec 2026, the EPUB validator, step 1 of 4: worker and
/// upload; plain-language messages, the <c>validate_epub</c> connector tool and the public page come later).
///
/// <list type="number">
/// <item>The upload is in a private folder of its own (mode 700 under the temp folder), deleted when the check ends,
/// whatever the outcome (refusal, error, timeout, cancellation): <see cref="ValidateAsync"/> owns it.</item>
/// <item><see cref="EpubUploadInspector"/> refuses what isn't an EPUB, a zip bomb, or a book under DRM, before any checker starts.</item>
/// <item>One book at a time on the machine, shared with the export's gate (<see cref="EpubCheckQueue.Machine"/>), with a
/// line of at most <c>EpubValidate:QueueLength</c> (3) books; past it the answer is "busy, try again in N s".</item>
/// <item>EPUBCheck reads the file; Ace (EPUB 3 only) reads a copy with the formulas reduced and, past
/// <c>EpubExport:AceBlockBudget</c> blocks, a sample of the chapters (as the export's gate does). Both side by side, each
/// in its capped scope (<see cref="EpubCheckRunner"/>).</item>
/// </list>
///
/// <para>Nothing is recorded: the findings go back to the person and nowhere else (the export's gate counts its findings
/// against the catalog; an uploaded book isn't Lilia's).</para>
/// </summary>
public sealed class EpubUploadValidator
{
    private readonly IConfiguration _config;
    private readonly EpubCheckRunner _runner;
    private readonly ILogger<EpubUploadValidator> _logger;

    public EpubUploadValidator(IConfiguration config, EpubCheckRunner runner, ILogger<EpubUploadValidator> logger)
    {
        _config = config;
        _runner = runner;
        _logger = logger;
    }

    /// <summary>The largest upload: <c>EpubValidate:MaxUploadMegabytes</c>, 30 MB by default.</summary>
    public long MaxUploadBytes => Math.Clamp(_config.GetValue<int?>("EpubValidate:MaxUploadMegabytes") ?? 30, 1, 95) * 1024L * 1024L;

    /// <summary>How many books may wait for the slot: <c>EpubValidate:QueueLength</c>, 3 by default (0: only when free).</summary>
    public int QueueLength => Math.Clamp(_config.GetValue<int?>("EpubValidate:QueueLength") ?? 3, 0, 100);

    /// <summary>How long a book waits in the line at most: <c>EpubValidate:QueueWaitSeconds</c>, 120 by default.</summary>
    private TimeSpan QueueWait => TimeSpan.FromSeconds(Math.Clamp(_config.GetValue<int?>("EpubValidate:QueueWaitSeconds") ?? 120, 1, 600));

    /// <summary>Where the private folders go: <c>EpubValidate:TempRoot</c>, else the system's temp folder.</summary>
    public string TempRoot => _config["EpubValidate:TempRoot"] is { Length: > 0 } r ? r : Path.GetTempPath();

    /// <summary>Whether the checkers may run uncapped: <c>EpubValidate:RequireMemoryCap</c> true (the default) refuses to.</summary>
    private bool RequireCap => _config.GetValue<bool?>("EpubValidate:RequireMemoryCap") ?? true;

    private int AceBlockBudget => Math.Max(0, _config.GetValue<int?>("EpubExport:AceBlockBudget") ?? 2500);

    public EpubCheckQueue Queue => _runner.Queue;

    /// <summary>Whether a new book would be refused as busy now.</summary>
    public bool Busy => Queue.IsFull(QueueLength);

    /// <summary>A new private folder for one upload (only this user can read it).</summary>
    public string NewWorkFolder()
    {
        var root = Path.Combine(TempRoot, "lilia-epub-validate");
        Directory.CreateDirectory(root);
        var work = Path.Combine(root, Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(work);
        else Directory.CreateDirectory(work, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return work;
    }

    /// <summary>Removes an upload's folder; never throws.</summary>
    public void Remove(string work)
    {
        try { if (Directory.Exists(work)) Directory.Delete(work, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("[EpubValidate] the upload folder couldn't be removed: {Error}", ex.Message);
        }
    }

    /// <summary>
    /// Checks <c>book.epub</c> in <paramref name="work"/> (from <see cref="NewWorkFolder"/>) and removes the folder,
    /// whatever happens. Throws <see cref="EpubUploadRefusedException"/> (not an EPUB, a zip bomb, DRM) or
    /// <see cref="EpubCheckBusyException"/>; a checker missing, out of time or over its memory is said in the report.
    /// </summary>
    /// <param name="maxWait">
    /// How long to wait in the line at most (else <c>EpubValidate:QueueWaitSeconds</c>): the connector's
    /// <c>validate_epub</c> waits less, then answers busy, so the assistant's call doesn't time out (12 Dec 2026).
    /// </param>
    public async Task<EpubValidationReport> ValidateAsync(string work, CancellationToken ct, TimeSpan? maxWait = null)
    {
        var total = Stopwatch.StartNew();
        var timings = new Dictionary<string, long>(StringComparer.Ordinal);
        Task<EpubCheckRun>? aceRun = null;
        IDisposable? slot = null;
        try
        {
            var epub = Path.Combine(work, "book.epub");
            var clock = Stopwatch.StartNew();
            var inspection = await Task.Run(() => EpubUploadInspector.Inspect(epub, ZipLimitsOptions.Default), ct);
            timings["inspect"] = clock.ElapsedMilliseconds;

            var tools = new Dictionary<string, string>(StringComparer.Ordinal);
            var limits = await _runner.DescribeCapAsync();
            EpubValidationReport Unchecked(string why) => new()
            {
                Passed = false, EpubVersion = inspection.PackageVersion, Tools = tools, Unavailable = why, Limits = limits, Timings = timings,
            };
            var missing = new List<string>();
            if (!File.Exists(_runner.JavaPath)) missing.Add("Java");
            if (!File.Exists(_runner.EpubCheckJar)) missing.Add("EPUBCheck");
            if (inspection.IsEpub3 && !File.Exists(_runner.AcePath)) missing.Add("Ace");
            if (missing.Count > 0) return Unchecked("Not checked: " + string.Join(", ", missing) + " not found on this server.");
            if (RequireCap && !await _runner.CapAvailableAsync())
                return Unchecked("Not checked: the checkers can't be run with a memory cap on this server.");

            clock.Restart();
            slot = await Queue.EnterAsync(QueueLength, maxWait ?? QueueWait, ct);
            timings["wait"] = clock.ElapsedMilliseconds;
            if (slot is null) throw new EpubCheckBusyException(Queue.RetryAfterSeconds);

            // Ace, on EPUB 3: a copy with the formulas reduced, and past the budget a sample of the chapters.
            int? read = null, of = null;
            var aceDir = Path.Combine(work, "ace");
            var aceClock = Stopwatch.StartNew();
            if (inspection.IsEpub3)
            {
                var sample = EpubV2Gate.AceSample(inspection.Blocks, AceBlockBudget);
                IReadOnlySet<string>? skip = null;
                if (sample is not null)
                {
                    var all = inspection.Blocks.Select(x => x.File).ToHashSet(StringComparer.Ordinal);
                    (read, of) = (sample.Count, all.Count);
                    skip = all.Where(f => !sample.Contains(f)).ToHashSet(StringComparer.Ordinal);
                }
                var copy = Path.Combine(work, "ace-copy.epub");
                await Task.Run(() => EpubV2Gate.AceCopy(epub, copy, skip), ct);
                timings["ace-copy"] = aceClock.ElapsedMilliseconds;
                aceRun = _runner.AceWithRetryAsync(copy, aceDir, ct);
            }
            else tools["ace"] = inspection.PackageVersion is null ? "not run (the book's package couldn't be read)" : "not applicable (Ace checks EPUB 3)";

            clock.Restart();
            var json = Path.Combine(work, "epubcheck.json");
            var ec = await _runner.EpubCheckAsync(epub, json, ct);
            timings["epubcheck"] = clock.ElapsedMilliseconds;
            var findings = new List<EpubValidationFinding>();
            if (ec.TimedOut || ec.OverMemory || !File.Exists(json))
                return Unchecked(ec.OverMemory
                        ? $"Not checked: EPUBCheck went over its memory allowance ({_runner.MemoryMegabytes(EpubCheckTool.EpubCheck)} MB) for a book this size."
                        : ec.TimedOut ? $"Not checked: EPUBCheck didn't finish within {_runner.Timeout.TotalSeconds:0} s for a book this size."
                        : $"Not checked: EPUBCheck wrote no report (exit {ec.Code}).")
                    with { TimedOut = ec.TimedOut ? "epubcheck" : null, OverMemory = ec.OverMemory ? "epubcheck" : null };
            using (var report = JsonDocument.Parse(await File.ReadAllTextAsync(json, ct)))
            {
                var (name, messages) = EpubCheckReports.ReadEpubCheck(report.RootElement);
                tools["epubcheck"] = name;
                findings.AddRange(messages.Select(Finding));
            }

            string? unavailable = null, timedOut = null, overMemory = null;
            if (aceRun is not null)
            {
                var ace = await aceRun;
                aceRun = null;
                timings["ace"] = timings["ace-copy"] + ace.Ms;
                var aceReport = Path.Combine(aceDir, "report.json");
                if (ace.TimedOut || ace.OverMemory)
                {
                    (timedOut, overMemory) = (ace.TimedOut ? "ace" : null, ace.OverMemory ? "ace" : null);
                    unavailable = ace.OverMemory
                        ? $"Not fully checked: the accessibility check (Ace) went over its memory allowance ({_runner.MemoryMegabytes(EpubCheckTool.Ace)} MB) for a book this size."
                        : $"Not fully checked: the accessibility check (Ace) didn't finish within {_runner.Timeout.TotalSeconds:0} s for a book this size.";
                }
                else if (!File.Exists(aceReport)) unavailable = $"Not fully checked: Ace wrote no report (exit {ace.Code}).";
                else
                {
                    using var report = JsonDocument.Parse(await File.ReadAllTextAsync(aceReport, ct));
                    using var book = ZipFile.OpenRead(epub);
                    var (name, messages) = EpubCheckReports.ReadAce(report.RootElement, book);
                    tools["ace"] = read is { } r && of is { } o ? $"{name} ({r} of {o} chapters: every kind of block in the book)" : name;
                    findings.AddRange(messages.Select(Finding));
                }
            }

            var distinct = findings.DistinctBy(f => (f.Tool, f.Severity, f.Id, f.Message, f.File, f.Line)).ToList();
            timings["total"] = total.ElapsedMilliseconds;
            _logger.LogInformation("[EpubValidate] EPUB {Version}, {Entries} files, {Blocks} blocks: {Errors} blocking, {Warnings} other{Sample} ({Timings})",
                inspection.PackageVersion ?? "?", inspection.Entries, inspection.Blocks.Count, distinct.Count(f => f.Blocking), distinct.Count(f => !f.Blocking),
                read is not null ? $", Ace read {read} of {of} chapters" : "", string.Join(", ", timings.Select(t => $"{t.Key} {t.Value} ms")));
            return new EpubValidationReport
            {
                Passed = unavailable is null && !distinct.Any(f => f.Blocking),
                EpubVersion = inspection.PackageVersion, Tools = tools, Findings = distinct,
                Unavailable = unavailable, TimedOut = timedOut, OverMemory = overMemory,
                AceSampled = read is not null, AceChaptersRead = read, AceChaptersOf = of,
                Limits = limits, Timings = timings,
            };
        }
        finally
        {
            // A checker still running (EPUBCheck failed first, or the request was cancelled) ends before its folder goes.
            await EpubV2Gate.Settle(aceRun);
            slot?.Dispose();
            Remove(work);
        }
    }

    private static EpubValidationFinding Finding(EpubCheckMessage m) =>
        new(m.Tool, m.Severity, m.Id, m.Message.Length > 900 ? m.Message[..897] + "..." : m.Message, m.File, m.Line, m.Blocks);
}
