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

    /// <summary>
    /// The checker that ran out of time (<c>"ace"</c> or <c>"epubcheck"</c>), when that is why the check is
    /// <see cref="Unavailable"/> (4 Dec 2026): not the same as a checker missing from the server, and said differently.
    /// </summary>
    public string? TimedOut { get; init; }

    /// <summary>With <see cref="TimedOut"/> = <c>"ace"</c>: whether EPUBCheck, which did finish, found nothing blocking.</summary>
    public bool EpubCheckPassed { get; init; }

    /// <summary>The chapters Ace read and the book's chapters, when Ace read a sample (a big book; see <see cref="EpubV2Gate.AceSample"/>).</summary>
    public (int Read, int Of)? AceChapters { get; init; }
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

    /// <summary>
    /// The most blocks Ace reads in one book: <c>EpubExport:AceBlockBudget</c>, 2,500 by default (4 Dec 2026). On this
    /// server Ace took 72 s for 2,834 blocks and did not finish 12,044 (War and Peace) in 180 s; past the budget it reads
    /// a sample of the chapters (<see cref="AceSample"/>). 0 reads every chapter.
    /// </summary>
    private int AceBlockBudget => Math.Max(0, _config.GetValue<int?>("EpubExport:AceBlockBudget") ?? 2500);

    /// <summary>Checks the file at <paramref name="epubPath"/>, written by <paramref name="result"/>'s export.
    /// <paramref name="runAce"/> false: EPUBCheck only (the writer's choice after Ace ran out of time on their book).</summary>
    public async Task<EpubV2GateReport> CheckAsync(string epubPath, EpubV2ExportResult result, EpubV2Target target, CancellationToken ct = default,
        bool runAce = true)
    {
        var timings = new Dictionary<string, long>(StringComparer.Ordinal);
        // The same book checked again (a second download, the other button of the same version) is answered from the
        // verdict kept for it (EpubV2CheckCache, 4 Dec 2026): the tester's second export spent 66 s of 69 in the checkers.
        var aceApplies = !target.IsEpub2 && runAce;
        var clock = Stopwatch.StartNew();
        string? key = null;
        try
        {
            key = await Task.Run(() => EpubV2CheckCache.Key(epubPath, target.Slug, aceApplies, aceApplies ? AceBlockBudget : 0,
                aceApplies ? new[] { JavaPath, EpubCheckJar, AcePath } : new[] { JavaPath, EpubCheckJar }), ct);
            if (await EpubV2CheckCache.GetAsync(key) is { } known)
            {
                timings["cached"] = clock.ElapsedMilliseconds;
                _logger.LogInformation("[EpubV2] check of {Blocks} blocks ({Target}): {Verdict}, kept from an earlier check of the same book ({Ms} ms)",
                    result.Blocks, target.Slug, known.Passed ? "passed" : "failed", clock.ElapsedMilliseconds);
                return known with { Timings = timings };
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            _logger.LogInformation("[EpubV2] the book couldn't be read for its check's key ({Error}): checked without", ex.GetType().Name);
        }
        var report = await CheckCoreAsync(epubPath, result, target, timings, runAce, ct);
        if (key is not null) await EpubV2CheckCache.SetAsync(key, report);
        _logger.LogInformation("[EpubV2] check of {Blocks} blocks ({Target}): {Verdict} ({Timings})", result.Blocks, target.Slug,
            report.Unavailable ?? (report.Passed ? "passed" : "failed"), string.Join(", ", timings.Select(t => $"{t.Key} {t.Value} ms")));
        return report with { Timings = timings };
    }

    private async Task<EpubV2GateReport> CheckCoreAsync(string epubPath, EpubV2ExportResult result, EpubV2Target target,
        Dictionary<string, long> timings, bool runAce, CancellationToken ct)
    {
        var tools = new Dictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        if (!File.Exists(JavaPath)) missing.Add("Java (EpubExport:JavaPath)");
        if (!File.Exists(EpubCheckJar)) missing.Add("EPUBCheck (EpubExport:EpubCheckJar)");
        var aceApplies = !target.IsEpub2 && runAce;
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
            (int Read, int Of)? aceChapters = null;
            if (aceApplies)
            {
                var copy = Path.Combine(work, "ace-copy.epub");
                var sample = AceSample(result.Spans, AceBlockBudget);
                IReadOnlySet<string>? skip = null;
                if (sample is not null)
                {
                    var all = result.Spans.Select(x => x.File).ToHashSet(StringComparer.Ordinal);
                    aceChapters = (sample.Count, all.Count);
                    skip = all.Where(f => !sample.Contains(f)).ToHashSet(StringComparer.Ordinal);
                }
                await Task.Run(() => AceCopy(epubPath, copy, skip), ct);
                timings["ace-copy"] = aceClock.ElapsedMilliseconds;
                aceRun = Timed(RunAsync(AcePath, ct, "-f", "-s", "-o", dir, copy), aceClock);
            }
            clock.Restart();
            var (code, output, timedOut) = await RunAsync(JavaPath, ct, "-Xmx512m", "-Xss4m", "-jar", EpubCheckJar, epubPath, "--json", json);
            timings["epubcheck"] = clock.ElapsedMilliseconds;
            if (timedOut || !File.Exists(json))
                return new EpubV2GateReport(false, target.Slug, findings, tools,
                    timedOut ? $"Not checked: EPUBCheck didn't finish within {Timeout.TotalSeconds:0} s for a book this size." : $"Not checked: EPUBCheck wrote no report (exit {code}).")
                { TimedOut = timedOut ? "epubcheck" : null };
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
                if (aceTimedOut)
                    // Ran out of time: said as such (4 Dec 2026), with EPUBCheck's verdict, so the writer can take the book
                    // checked by EPUBCheck only. It was "Ace took too long", shown as "the checker isn't available".
                    return new EpubV2GateReport(false, target.Slug, findings, tools,
                        $"Not fully checked: the accessibility check (Ace) didn't finish within {Timeout.TotalSeconds:0} s for a book this size.")
                    {
                        TimedOut = "ace", EpubCheckPassed = !findings.Any(f => f.Blocks), AceChapters = aceChapters,
                    };
                if (!File.Exists(aceReport))
                    return new EpubV2GateReport(false, target.Slug, findings, tools, $"Not fully checked: Ace wrote no report (exit {aceCode}).");
                tools["ace"] = "Ace";
                using var report = JsonDocument.Parse(await File.ReadAllTextAsync(aceReport, ct));
                if (report.RootElement.TryGetProperty("earl:assertedBy", out var by) && by.TryGetProperty("doap:release", out var rel)
                    && rel.TryGetProperty("doap:revision", out var revision))
                    tools["ace"] = "Ace " + revision.GetString();
                using var book = ZipFile.OpenRead(epubPath);
                WalkAce(report.RootElement, null, findings, result, target, (file, cfi) => CfiLine(book, file, cfi));
                // A sample is named as one in the tools line (X-Lilia-Epub-Check-Tools), never passed off as the whole book.
                if (aceChapters is { } read) tools["ace"] += $" ({read.Read} of {read.Of} chapters: every kind of block in the book)";
            }
            else tools["ace"] = target.IsEpub2 ? "not applicable (Ace checks EPUB 3)" : "not run (EPUBCheck only, as asked)";

            var distinct = findings.DistinctBy(f => (f.Tool, f.Severity, f.Id, f.Message, f.File, f.Line)).ToList();
            await RecordAsync(distinct, target.Slug, ct);
            return new EpubV2GateReport(!distinct.Any(f => f.Blocks), target.Slug, distinct, tools, null) { AceChapters = aceChapters };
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
    internal static void AceCopy(string from, string to, IReadOnlySet<string>? skip = null)
    {
        using var input = ZipFile.OpenRead(from);
        using var output = ZipFile.Open(to, ZipArchiveMode.Create);
        foreach (var entry in input.Entries)
        {
            var e = output.CreateEntry(entry.FullName, entry.FullName == "mimetype" ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
            using var source = entry.Open();
            using var target = e.Open();
            if (skip is { Count: > 0 } && entry.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase))
            {
                using var opfReader = new StreamReader(source, Encoding.UTF8);
                var opf = SpineWithout(opfReader.ReadToEnd(), skip);
                using var opfWriter = new StreamWriter(target, new UTF8Encoding(false));
                opfWriter.Write(opf);
                continue;
            }
            if (!entry.FullName.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) && !entry.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                source.CopyTo(target);
                continue;
            }
            // A chapter Ace won't read (not in its spine) is copied as it is: no time spent on its formulas.
            if (skip is not null && skip.Contains(Path.GetFileName(entry.FullName)))
            {
                source.CopyTo(target);
                continue;
            }
            using var reader = new StreamReader(source, Encoding.UTF8);
            var page = reader.ReadToEnd();
            // The navigation without the chapters Ace skips: Ace checks that the contents follow the spine's order
            // ("epub-toc-order"), and links to chapters missing from its spine read as out of order.
            if (skip is { Count: > 0 } && page.Contains("<nav", StringComparison.Ordinal)) page = NavWithout(page, skip);
            var text = MathElement.Replace(page, m =>
            {
                var lines = m.Groups[2].Value.Count(c => c == '\n');
                return m.Groups[1].Value + "<mtext>math</mtext>" + new string('\n', lines) + m.Groups[3].Value;
            });
            using var writer = new StreamWriter(target, new UTF8Encoding(false));
            writer.Write(text);
        }
    }

    /// <summary>
    /// The chapters Ace reads when the book is over <paramref name="budget"/> blocks (4 Dec 2026, a 12,044-block novel: Ace
    /// ran out of its 180 s on the whole book), or null for all of them.
    ///
    /// <para>The export writes every block of a kind with the same writer, so what Ace can find in one paragraph, list or
    /// table it finds in the others of its kind: the sample covers every kind of block the book has (its block type,
    /// variant and the catalog constructs it wrote), chapter by chapter, the first chapter always, then the chapters that
    /// add the most kinds not yet covered, then chapters spread through the book until the budget is reached. The
    /// navigation and the package are read whole (they are not chapters). The trade-off: a fault in a single block that
    /// no other block of its kind shares (a particular picture's missing description) can sit in a chapter Ace didn't
    /// read; EPUBCheck still reads every chapter, and the answer names the sample (<c>Ace (40 of 365 chapters…)</c>).</para>
    /// </summary>
    internal static IReadOnlySet<string>? AceSample(IReadOnlyList<EpubV2BlockSpan> spans, int budget)
    {
        if (budget <= 0 || spans.Count <= budget) return null;
        var files = spans.GroupBy(x => x.File).Select(g => new
        {
            Name = g.Key,
            Blocks = g.Count(),
            Kinds = g.SelectMany(x => x.Constructs.Select(c => $"{c.Kind} {c.Name}").Append($"block {x.BlockType}/{x.Variant}")).ToHashSet(StringComparer.Ordinal),
        }).ToList();
        if (files.Count <= 1) return null;
        var chosen = new HashSet<string>(StringComparer.Ordinal);
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var used = 0;
        void Take(string name, int blocks, IEnumerable<string> kinds)
        {
            chosen.Add(name);
            used += blocks;
            covered.UnionWith(kinds);
        }
        Take(files[0].Name, files[0].Blocks, files[0].Kinds);
        // Every kind, most new kinds per block first (a chapter with one rare table before a long one with the same table).
        while (true)
        {
            var next = files.Where(f => !chosen.Contains(f.Name))
                .Select(f => (File: f, Gain: f.Kinds.Count(k => !covered.Contains(k))))
                .Where(x => x.Gain > 0)
                .OrderByDescending(x => (double)x.Gain / Math.Max(1, x.File.Blocks)).ThenBy(x => x.File.Blocks)
                .FirstOrDefault();
            if (next.File is null) break;
            Take(next.File.Name, next.File.Blocks, next.File.Kinds);
        }
        // Then spread through the book while the budget lasts.
        var rest = files.Where(f => !chosen.Contains(f.Name)).ToList();
        if (rest.Count > 0 && used < budget)
        {
            var average = Math.Max(1, rest.Sum(f => f.Blocks) / rest.Count);
            var room = Math.Max(1, (budget - used) / average);
            var step = Math.Max(1.0, (double)rest.Count / room);
            for (var i = 0.0; i < rest.Count && used < budget; i += step)
            {
                var f = rest[(int)i];
                if (used + f.Blocks > budget && used > 0) continue;
                Take(f.Name, f.Blocks, f.Kinds);
            }
        }
        return chosen.Count >= files.Count ? null : chosen;
    }

    /// <summary>The package document without the spine items whose file is in <paramref name="skip"/>: Ace reads the spine.
    /// The manifest is kept whole, so links into a skipped chapter still resolve.</summary>
    internal static string SpineWithout(string opf, IReadOnlySet<string> skip)
    {
        var doc = XDocument.Parse(opf, LoadOptions.PreserveWhitespace);
        var items = doc.Descendants().Where(e => e.Name.LocalName == "item")
            .Where(e => e.Attribute("id") is not null && e.Attribute("href") is not null)
            .GroupBy(e => (string)e.Attribute("id")!).ToDictionary(g => g.Key, g => Path.GetFileName(Uri.UnescapeDataString((string)g.First().Attribute("href")!)));
        foreach (var itemref in doc.Descendants().Where(e => e.Name.LocalName == "itemref").ToList())
        {
            var id = (string?)itemref.Attribute("idref");
            if (id is null || !items.TryGetValue(id, out var file)) continue;
            if (skip.Contains(file)) itemref.Remove();
        }
        return doc.Declaration is null ? doc.ToString(SaveOptions.DisableFormatting) : doc.Declaration + doc.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>A navigation page whose links to <paramref name="skip"/>'s chapters are taken out: an item whose links all go
    /// to skipped chapters goes; a skipped link inside an item that keeps others becomes its text.</summary>
    internal static string NavWithout(string xhtml, IReadOnlySet<string> skip)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xhtml, LoadOptions.PreserveWhitespace); }
        catch (XmlException) { return xhtml; }
        bool Skipped(XElement a) => ((string?)a.Attribute("href") ?? "") is var href && href.Length > 0
            && skip.Contains(Path.GetFileName(Uri.UnescapeDataString(href.Split('#')[0])));
        foreach (var li in doc.Descendants().Where(e => e.Name.LocalName == "li").ToList())
        {
            if (li.Parent is null) continue; // under an item already taken out
            var links = li.Descendants().Where(e => e.Name.LocalName == "a").ToList();
            if (links.Count > 0 && links.All(Skipped)) li.Remove();
        }
        foreach (var a in doc.Descendants().Where(e => e.Name.LocalName == "a" && Skipped(e)).ToList())
            a.ReplaceWith(new XElement(a.Name.Namespace + "span", a.Nodes()));
        return (doc.Declaration is null ? "" : doc.Declaration + "\n") + doc.ToString(SaveOptions.DisableFormatting);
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
