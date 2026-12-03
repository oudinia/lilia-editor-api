using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>One checker message, placed in the book and, when it can be told, on a block and a catalog construct.</summary>
public sealed record EpubV2Finding(
    string Tool, string Severity, string Id, string Message, string? File, int? Line,
    int? Block, Guid? BlockId, string? BlockType, string? Variant, string? Construct)
{
    /// <summary>Stops the file being offered: an EPUBCheck fatal or error, an Ace critical or serious violation.</summary>
    public bool Blocks => Tool == "epubcheck" ? Severity is "fatal" or "error" : Severity is "critical" or "serious";
}

/// <summary>What the gate found. <see cref="Passed"/> only when every checker that applies ran and none blocks.</summary>
public sealed record EpubV2GateReport(
    bool Passed, string Version, IReadOnlyList<EpubV2Finding> Findings, IReadOnlyDictionary<string, string> Tools, string? Unavailable)
{
    public int Errors => Findings.Count(f => f.Blocks);
    public int Warnings => Findings.Count(f => !f.Blocks);

    /// <summary>Milliseconds per step (<c>wait</c> for the machine's check slot, <c>epubcheck</c>, <c>ace</c>), 3 Dec 2026.</summary>
    public IReadOnlyDictionary<string, long> Timings { get; init; } = new Dictionary<string, long>();
}

/// <summary>
/// EPUBCheck and DAISY Ace as gates on a produced file (EPUB v2 export, piece 2, 3 Dec 2026; #307: "EPUBCheck and Ace
/// must pass before a file is offered; fail loudly rather than ship a broken file").
///
/// <list type="bullet">
/// <item><b>EPUBCheck</b> 5.4.0 (Java): any fatal or error stops the file. Its version follows the package (an OPF 2.0
/// file is checked as EPUB 2.0.1).</item>
/// <item><b>Ace</b> (Node and a headless Chromium): any critical or serious violation stops the file. Ace checks EPUB 3
/// only; for an EPUB 2 file it is reported as not applicable, never as passed.</item>
/// <item>The tools are found by setting (<c>EpubExport:JavaPath</c>, <c>EpubExport:EpubCheckJar</c>,
/// <c>EpubExport:AcePath</c>), else in the user-local install (<c>~/.local/opt/jre</c>,
/// <c>~/.local/opt/epubcheck-5.4.0</c>, <c>~/.local/bin/ace-puppeteer</c>, Ace's headless runner). A missing tool makes the report say so
/// (<see cref="EpubV2GateReport.Unavailable"/>): the file is then not offered as checked.</item>
/// <item>One check at a time on the machine (a JVM and a Chromium are a few hundred MB each, and the server has no swap),
/// each with a timeout; Java's heap is capped.</item>
/// <item>Each message is placed: its file and line give the block (the export's spans), and a name it quotes
/// (<c>"figure"</c>, <c>"biblioentry"</c>) that the block wrote gives the construct. Every finding is recorded in
/// <c>epub_construct_findings</c> (counted per construct, block row, version, tool and message), where a construct can
/// be marked <c>avoid</c> for a version.</item>
/// </list>
/// </summary>
public sealed class EpubV2Gate
{
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static readonly Regex Quoted = new("[\"“']([^\"”']{1,80})[\"”']", RegexOptions.Compiled);
    private static readonly Regex CssId = new(@"#([A-Za-z][\w.\-]*)", RegexOptions.Compiled);

    private readonly IConfiguration _config;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<EpubV2Gate> _logger;

    public EpubV2Gate(IConfiguration config, IServiceScopeFactory scopes, ILogger<EpubV2Gate> logger)
    {
        _config = config;
        _scopes = scopes;
        _logger = logger;
    }

    private static string Home => Environment.GetEnvironmentVariable("HOME") ?? "";
    public string JavaPath => _config["EpubExport:JavaPath"] is { Length: > 0 } p ? p : Path.Combine(Home, ".local/opt/jre/bin/java");
    public string EpubCheckJar => _config["EpubExport:EpubCheckJar"] is { Length: > 0 } p ? p : Path.Combine(Home, ".local/opt/epubcheck-5.4.0/epubcheck.jar");
    // ace-puppeteer: Ace's headless runner. The default "ace" runs in Electron, which needs an X display; the API's
    // service has none (Electron stops with "Missing X server or $DISPLAY").
    public string AcePath => _config["EpubExport:AcePath"] is { Length: > 0 } p ? p : Path.Combine(Home, ".local/bin/ace-puppeteer");
    private TimeSpan Timeout => TimeSpan.FromSeconds(Math.Clamp(_config.GetValue<int?>("EpubExport:CheckTimeoutSeconds") ?? 180, 10, 600));

    /// <summary>Checks the file at <paramref name="epubPath"/>, written by <paramref name="result"/>'s export.</summary>
    public async Task<EpubV2GateReport> CheckAsync(string epubPath, EpubV2ExportResult result, EpubV2Target target, CancellationToken ct = default)
    {
        var timings = new Dictionary<string, long>(StringComparer.Ordinal);
        var report = await CheckCoreAsync(epubPath, result, target, timings, ct);
        _logger.LogInformation("[EpubV2] check of {Blocks} blocks ({Target}): {Verdict} ({Timings})", result.Blocks, target.Slug,
            report.Unavailable ?? (report.Passed ? "passed" : "failed"), string.Join(", ", timings.Select(t => $"{t.Key} {t.Value} ms")));
        return report with { Timings = timings };
    }

    private async Task<EpubV2GateReport> CheckCoreAsync(string epubPath, EpubV2ExportResult result, EpubV2Target target,
        Dictionary<string, long> timings, CancellationToken ct)
    {
        var tools = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        if (!File.Exists(JavaPath)) missing.Add("Java (EpubExport:JavaPath)");
        if (!File.Exists(EpubCheckJar)) missing.Add("EPUBCheck (EpubExport:EpubCheckJar)");
        var aceApplies = !target.IsEpub2;
        if (aceApplies && !File.Exists(AcePath)) missing.Add("Ace (EpubExport:AcePath)");
        if (missing.Count > 0)
            return new EpubV2GateReport(false, target.Slug, Array.Empty<EpubV2Finding>(), tools, "Not checked: " + string.Join(", ", missing) + " not found on this server.");

        var clock = Stopwatch.StartNew();
        var free = await OneAtATime.WaitAsync(TimeSpan.FromMinutes(2), ct);
        timings["wait"] = clock.ElapsedMilliseconds;
        if (!free)
            return new EpubV2GateReport(false, target.Slug, Array.Empty<EpubV2Finding>(), tools, "Not checked: another EPUB check is running; try again in a minute.");
        var work = Path.Combine(Path.GetTempPath(), $"lilia-epub-check-{Guid.NewGuid():N}");
        Task<(int Code, string Output, bool TimedOut, long Ms)>? aceRun = null;
        try
        {
            Directory.CreateDirectory(work);
            var findings = new List<EpubV2Finding>();

            var json = Path.Combine(work, "epubcheck.json");
            // The two checkers side by side (3 Dec 2026): EPUBCheck about 13 s and Ace about 25 s on a 1,800-block book,
            // one after the other they passed 80 s with the export. Ace reads a copy whose formulas are reduced to their
            // outer <math> (see AceCopy); EPUBCheck reads the file itself.
            var dir = Path.Combine(work, "ace");
            var aceClock = Stopwatch.StartNew();
            if (aceApplies)
            {
                var copy = Path.Combine(work, "ace-copy.epub");
                await Task.Run(() => AceCopy(epubPath, copy), ct);
                timings["ace-copy"] = aceClock.ElapsedMilliseconds;
                aceRun = Timed(RunAsync(AcePath, ct, "-f", "-s", "-o", dir, copy), aceClock);
            }
            clock.Restart();
            var (code, output, timedOut) = await RunAsync(JavaPath, ct, "-Xmx512m", "-Xss4m", "-jar", EpubCheckJar, epubPath, "--json", json);
            timings["epubcheck"] = clock.ElapsedMilliseconds;
            if (timedOut || !File.Exists(json))
                return new EpubV2GateReport(false, target.Slug, findings, tools,
                    timedOut ? "Not checked: EPUBCheck took too long and was stopped." : $"Not checked: EPUBCheck wrote no report (exit {code}).");
            using (var report = JsonDocument.Parse(await File.ReadAllTextAsync(json, ct)))
            {
                tools["epubcheck"] = report.RootElement.TryGetProperty("checker", out var checker) && checker.TryGetProperty("checkerVersion", out var v)
                    ? "EPUBCheck " + v.GetString() : "EPUBCheck";
                foreach (var m in report.RootElement.GetProperty("messages").EnumerateArray())
                {
                    var severity = (m.GetProperty("severity").GetString() ?? "").ToLowerInvariant();
                    if (severity is "usage" or "info" or "suppressed") continue;
                    var id = m.GetProperty("ID").GetString() ?? "";
                    var text = m.GetProperty("message").GetString() ?? "";
                    var locations = m.TryGetProperty("locations", out var locs) ? locs.EnumerateArray().ToList() : new List<JsonElement>();
                    if (locations.Count == 0) locations.Add(default);
                    foreach (var loc in locations.Take(20))
                    {
                        string? file = null;
                        int? line = null;
                        if (loc.ValueKind == JsonValueKind.Object)
                        {
                            file = loc.TryGetProperty("path", out var path) ? path.GetString() : null;
                            line = loc.TryGetProperty("line", out var l) && l.TryGetInt32(out var n) && n > 0 ? n : null;
                        }
                        findings.Add(Place("epubcheck", severity, id, text, file, line, null, result, target));
                    }
                }
            }

            if (aceRun is not null)
            {
                var (aceCode, aceOut, aceTimedOut, aceMs) = await aceRun;
                timings["ace"] = aceMs;
                var aceReport = Path.Combine(dir, "report.json");
                if (aceTimedOut || !File.Exists(aceReport))
                    return new EpubV2GateReport(false, target.Slug, findings, tools,
                        aceTimedOut ? "Not fully checked: Ace took too long and was stopped." : $"Not fully checked: Ace wrote no report (exit {aceCode}).");
                tools["ace"] = "Ace";
                using var report = JsonDocument.Parse(await File.ReadAllTextAsync(aceReport, ct));
                if (report.RootElement.TryGetProperty("earl:assertedBy", out var by) && by.TryGetProperty("doap:release", out var rel)
                    && rel.TryGetProperty("doap:revision", out var revision))
                    tools["ace"] = "Ace " + revision.GetString();
                using var book = ZipFile.OpenRead(epubPath);
                WalkAce(report.RootElement, null, findings, result, target, (file, cfi) => CfiLine(book, file, cfi));
            }
            else tools["ace"] = "not applicable (Ace checks EPUB 3)";

            var distinct = findings.DistinctBy(f => (f.Tool, f.Severity, f.Id, f.Message, f.File, f.Line)).ToList();
            await RecordAsync(distinct, target.Slug, ct);
            return new EpubV2GateReport(!distinct.Any(f => f.Blocks), target.Slug, distinct, tools, null);
        }
        finally
        {
            // A checker still running (the other failed, or an error above) finishes before its folder goes.
            await Settle(aceRun);
            OneAtATime.Release();
            try { Directory.Delete(work, true); } catch { /* a temp folder */ }
        }
    }

    private static async Task<(int Code, string Output, bool TimedOut, long Ms)> Timed(Task<(int Code, string Output, bool TimedOut)> run, Stopwatch clock)
    {
        var (code, output, timedOut) = await run;
        return (code, output, timedOut, clock.ElapsedMilliseconds);
    }

    /// <summary>Waits for a checker whose report won't be read (the other one failed), so its folder can be removed.</summary>
    private static async Task Settle(Task? run)
    {
        if (run is null) return;
        try { await run; } catch { /* its result isn't used */ }
    }

    private static readonly Regex MathElement = new(@"(<math\b[^>]*>)(.*?)(</math>)", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// The book as Ace reads it (3 Dec 2026, the big-book timeout): every <c>&lt;math&gt;</c> keeps its own tag (its
    /// <c>alttext</c>, <c>display</c>, any role or label) and its line, but its inside becomes one <c>&lt;mtext&gt;</c>.
    /// Ace's rules look at the <c>math</c> element (its name and role), not at KaTeX's layout inside it, and axe walking
    /// 7,000 formulas' layout cost 45 s of a 70 s check; EPUBCheck still validates the MathML itself, in the real file.
    /// Lines and element paths outside the formulas stay the same, so a finding's file, line and CFI still place it.
    /// </summary>
    internal static void AceCopy(string from, string to)
    {
        using var input = ZipFile.OpenRead(from);
        using var output = ZipFile.Open(to, ZipArchiveMode.Create);
        foreach (var entry in input.Entries)
        {
            var e = output.CreateEntry(entry.FullName, entry.FullName == "mimetype" ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
            using var source = entry.Open();
            using var target = e.Open();
            if (!entry.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) && !entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                source.CopyTo(target);
                continue;
            }
            using var reader = new StreamReader(source, Encoding.UTF8);
            var text = MathElement.Replace(reader.ReadToEnd(), m =>
            {
                var lines = m.Groups[2].Value.Count(c => c == '\n');
                return m.Groups[1].Value + "<mtext>math</mtext>" + new string('\n', lines) + m.Groups[3].Value;
            });
            using var writer = new StreamWriter(target, new UTF8Encoding(false));
            writer.Write(text);
        }
    }

    private void WalkAce(JsonElement e, string? file, List<EpubV2Finding> findings, EpubV2ExportResult result, EpubV2Target target,
        Func<string?, string, int?> cfiLine)
    {
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in e.EnumerateArray()) WalkAce(x, file, findings, result, target, cfiLine);
            return;
        }
        if (e.ValueKind != JsonValueKind.Object) return;
        if (e.TryGetProperty("earl:testSubject", out var subject) && subject.TryGetProperty("url", out var url)) file = url.GetString()?.TrimStart('/');
        if (e.TryGetProperty("earl:test", out var test) && test.TryGetProperty("earl:impact", out var impact)
            && e.TryGetProperty("earl:result", out var res) && res.TryGetProperty("earl:outcome", out var outcome) && outcome.GetString() == "fail")
        {
            var rule = test.TryGetProperty("dct:title", out var t) ? t.GetString() ?? "?" : "?";
            var text = res.TryGetProperty("dct:description", out var d) ? d.GetString() ?? rule : rule;
            string? cssId = null;
            if (res.TryGetProperty("earl:pointer", out var pointer) && pointer.TryGetProperty("css", out var css) && css.ValueKind == JsonValueKind.Array)
                cssId = css.EnumerateArray().Select(x => x.GetString() ?? "").Select(x => CssId.Matches(x).LastOrDefault()?.Groups[1].Value).FirstOrDefault(x => x is not null);
            // Ace's CSS pointer names an id only when the element or an ancestor has one, and a paragraph has none, so an
            // Ace finding was never placed on its block ("Show in the editor" had nowhere to go; 3 Dec 2026). Its CFI
            // gives the element: its line in the file places it, as EPUBCheck's line does.
            int? line = null;
            if (res.TryGetProperty("earl:pointer", out var at) && at.TryGetProperty("cfi", out var cfis) && cfis.ValueKind == JsonValueKind.Array
                && cfis.EnumerateArray().Select(x => x.GetString()).FirstOrDefault(x => !string.IsNullOrEmpty(x)) is { } cfi)
                line = cfiLine(file, cfi);
            findings.Add(Place("ace", (impact.GetString() ?? "").ToLowerInvariant(), rule, text, file, line, cssId, result, target));
        }
        foreach (var p in e.EnumerateObject())
            if (p.Name != "earl:testSubject") WalkAce(p.Value, file, findings, result, target, cfiLine);
    }

    /// <summary>The line of the element an EPUB CFI path points at in a content document of the book, or null.</summary>
    private static int? CfiLine(ZipArchive book, string? file, string cfi)
    {
        if (file is null) return null;
        var name = Path.GetFileName(file);
        var entry = book.Entries.FirstOrDefault(en => en.FullName == file || Path.GetFileName(en.FullName) == name);
        if (entry is null) return null;
        try
        {
            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            return CfiLine(reader.ReadToEnd(), cfi);
        }
        catch (Exception ex) when (ex is XmlException or IOException or InvalidDataException) { return null; }
    }

    /// <summary>
    /// The line of the element <paramref name="cfi"/> (a path like <c>/4/2/6/2</c>, from the document's root element:
    /// each even step is the n/2-th child element) points at in <paramref name="xhtml"/>. An odd step (text) or an
    /// assertion ends the walk at the element reached.
    /// </summary>
    internal static int? CfiLine(string xhtml, string cfi)
    {
        var doc = XDocument.Parse(xhtml, LoadOptions.SetLineInfo);
        XElement? at = doc.Root;
        // epubcfi(/6/4!/4/2/1:3): the part inside the content document is after the last "!".
        var path = cfi.Trim();
        if (path.StartsWith("epubcfi(", StringComparison.Ordinal)) path = path[8..].TrimEnd(')');
        if (path.LastIndexOf('!') is var bang and >= 0) path = path[(bang + 1)..];
        foreach (var step in Regex.Replace(path, @"\[[^\]]*\]|:\d+$", "").Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (at is null || !int.TryParse(step, out var n) || n % 2 == 1) break;
            at = at.Elements().ElementAtOrDefault(n / 2 - 1);
        }
        return at is IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : null;
    }

    /// <summary>
    /// The block a message is about (its file and line inside a block's lines, or an id the block wrote), and the
    /// construct (a name the message quotes that the block, or for the package the export, wrote).
    /// </summary>
    internal static EpubV2Finding Place(string tool, string severity, string id, string message, string? file, int? line, string? elementId,
        EpubV2ExportResult result, EpubV2Target target)
    {
        var name = file is null ? null : Path.GetFileName(file);
        EpubV2BlockSpan? span = null;
        if (name is not null)
        {
            var inFile = result.Spans.Where(s => s.File == name).ToList();
            if (elementId is not null) span = inFile.FirstOrDefault(s => s.Ids.Contains(elementId));
            if (span is null && line is { } l) span = inFile.Where(s => s.FirstLine <= l && l <= s.LastLine).OrderBy(s => s.LastLine - s.FirstLine).FirstOrDefault();
        }
        var quoted = Quoted.Matches(message).Select(m => m.Groups[1].Value.Trim()).Where(q => q.Length > 0).ToList();
        IEnumerable<(string Kind, string Name)> candidates = span?.Constructs ?? (IEnumerable<(string, string)>)result.Constructs;
        var construct = candidates.Where(c => quoted.Any(q => q == c.Name || q.EndsWith(":" + c.Name, StringComparison.Ordinal)))
            .Select(c => $"{c.Kind} {c.Name}").FirstOrDefault();
        // A name the catalog knows though this block didn't record it (an element EPUB 2 doesn't have, say).
        construct ??= quoted.Select(q => target.Catalog.Find("xhtml-element", q) ?? target.Catalog.Find("structural-semantic", q) ?? target.Catalog.Find("aria-role", q))
            .Where(c => c is not null).Select(c => $"{c!.Kind} {c.Name}").FirstOrDefault();
        return new EpubV2Finding(tool, severity, id, message.Length > 900 ? message[..897] + "..." : message, file, line,
            span?.Block, span?.BlockId, span?.BlockType, span?.Variant, construct);
    }

    /// <summary>Counts the findings in <c>epub_construct_findings</c>, one row per kind; best effort (never fails the export).</summary>
    private async Task RecordAsync(IReadOnlyList<EpubV2Finding> findings, string version, CancellationToken ct)
    {
        if (findings.Count == 0) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
            var constructs = await db.EpubConstructs.AsNoTracking().Select(c => new { c.Id, c.Kind, c.Name }).ToListAsync(ct);
            var byName = constructs.ToDictionary(c => $"{c.Kind} {c.Name}", c => c.Id);
            foreach (var g in findings.GroupBy(f => (f.Construct, f.BlockType, f.Variant, f.Tool, f.Id)))
            {
                var f = g.First();
                Guid? constructId = f.Construct is not null && byName.TryGetValue(f.Construct, out var cid) ? cid : null;
                var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    $"{constructId}|{f.BlockType}|{f.Variant}|{version}|{f.Tool}|{f.Id}"))).ToLowerInvariant();
                var location = f.File is null ? null : f.Line is { } l ? $"{f.File}:{l}" : f.File;
                var count = g.Count();
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO epub_construct_findings (fingerprint, construct_id, block_type, variant, version_slug, tool, message_id, severity, message, location, count)
                    VALUES ({fingerprint}, {constructId}, {f.BlockType}, {f.Variant}, {version}, {f.Tool}, {f.Id}, {f.Severity}, {f.Message}, {location}, {count})
                    ON CONFLICT (fingerprint) DO UPDATE SET count = epub_construct_findings.count + EXCLUDED.count, severity = EXCLUDED.severity,
                        message = EXCLUDED.message, location = EXCLUDED.location, last_seen_at = NOW()
                    """, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[EpubV2] the checkers' findings could not be recorded");
        }
    }

    private async Task<(int Code, string Output, bool TimedOut)> RunAsync(string file, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // The checkers need nothing of the API's settings: no keys or connection strings in their environment.
        foreach (var key in psi.Environment.Keys.ToList())
            if (key is not ("PATH" or "HOME" or "LANG" or "TMPDIR" or "JAVA_HOME" or "USER")) psi.Environment.Remove(key);
        if (Path.GetDirectoryName(file) is { Length: > 0 } dir)
            psi.Environment["PATH"] = dir + Path.PathSeparator + (psi.Environment.TryGetValue("PATH", out var path) ? path : "/usr/bin:/bin");
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            await p.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* gone */ }
            if (ct.IsCancellationRequested) throw;
            _logger.LogWarning("[EpubV2] {Tool} was stopped after {Seconds} s", Path.GetFileName(file), Timeout.TotalSeconds);
            return (-1, "", true);
        }
        return (p.ExitCode, (await stdout) + (await stderr), false);
    }
}
