using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Engines;
using Lilia.Engines.TexSafety;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Engines.TexSafety;

/// <summary>
/// The proof Zayd asked for before engines started ahead are turned on (#318, 8 Dec 2026): every PDF the same as the
/// on-demand path on real files, through the render service itself, with the engine EngineDetector picks; what two or
/// more compiles at once do; and whether XeLaTeX could be served too.
///
/// <para>A measurement, not a check: it does nothing unless <c>LILIA_READY_PROOF_OUT</c> names the JSON-lines file to
/// write. Run it twice, with <c>LILIA_READY_ENGINES=on</c> and off (both with <c>LILIA_TEX_SANDBOX=bwrap</c>), and
/// compare the two files with <c>tools/research/ready-engines/proof-compare.py</c>. The script beside it,
/// <c>proof-run.sh</c>, does all of that.</para>
/// </summary>
public class ReadyEnginesProofTests
{
    private static readonly string? Out = Environment.GetEnvironmentVariable("LILIA_READY_PROOF_OUT");

    /// <summary>A folder to keep the measured compiles' PDFs in (to see what differs), or null.</summary>
    private static readonly string? Pdfs = Environment.GetEnvironmentVariable("LILIA_READY_PROOF_PDFS");

    /// <summary>The PDF without what depends on the clock and the output folder: the /ID, the dates (and the XMP
    /// packet's, with its clock-made instance id), and the lengths
    /// and byte offsets a date's compressed size moves. Two on-demand compiles of the same .tex in production already
    /// differ there (each runs in its own random folder, at its own time). Streams are compared inflated, everything
    /// else byte for byte.</summary>
    internal static string Normalised(byte[] pdf)
    {
        // Streams inflated first: with object streams the /Info dictionary (and its dates) is compressed (acmart).
        var raw = Encoding.Latin1.GetString(pdf);
        var s = Regex.Replace(raw, @"stream\r?\n(.*?)\r?\nendstream", m =>
        {
            // The cross-reference stream holds byte offsets, which move when a compressed date's length does.
            var obj = raw.LastIndexOf(" obj", m.Index, StringComparison.Ordinal);
            if (obj >= 0 && Regex.IsMatch(raw[obj..m.Index], @"/Type\s*/XRef")) return "stream(xref)endstream";
            return "stream\n" + Inflated(m.Groups[1].Value) + "endstream";
        }, RegexOptions.Singleline);
        // A stream's /Length and the byte offsets after it change with a date's length: compared without them.
        s = Regex.Replace(s, @"/Length \d+", "/Length");
        s = Regex.Replace(s, @"startxref\s+\d+", "startxref");
        s = Regex.Replace(s, @"\d{10} \d{5} [fn]", "xref-entry");
        s = Regex.Replace(s, @"/ID\s*\[\s*<[0-9A-Fa-f]+>\s*<[0-9A-Fa-f]+>\s*\]", "/ID");
        s = Regex.Replace(s, @"/(CreationDate|ModDate)\s*\(D:[^)]*\)", "/$1");
        // The XMP packet (hyperxmp, acmart): its dates, and an instance id made from the clock.
        s = Regex.Replace(s, @"<(xmp:CreateDate|xmp:ModifyDate|xmp:MetadataDate|xmpMM:InstanceID)>[^<]*<", "<$1><");
        s = Regex.Replace(s, @"<rdf:li>\d{4}-\d\d-\d\dT[^<]*<", "<rdf:li><");
        return Convert.ToHexString(SHA256.HashData(Encoding.Latin1.GetBytes(s)))[..16];
    }

    /// <summary>A Flate stream's content, or the bytes as they are when they aren't one.</summary>
    private static string Inflated(string latin1)
    {
        try
        {
            using var z = new System.IO.Compression.ZLibStream(new MemoryStream(Encoding.Latin1.GetBytes(latin1)),
                System.IO.Compression.CompressionMode.Decompress);
            using var o = new MemoryStream();
            z.CopyTo(o);
            return Encoding.Latin1.GetString(o.ToArray());
        }
        catch (Exception) { return latin1; }
    }

    private static readonly object Gate = new();

    private static string Tail(string text) => text.Length <= 1500 ? text : text[^1500..];

    private static void Write(object row)
    {
        lock (Gate) File.AppendAllText(Out!, JsonSerializer.Serialize(row) + "\n");
    }

    private static string Mode => ReadyEngines.Shared is null ? "off" : "on";

    private static (long Served, long Missed, long Failed) Counters() =>
        ReadyEngines.Shared is { } r ? (Interlocked.Read(ref r.Served), Interlocked.Read(ref r.Missed), Interlocked.Read(ref r.Failed)) : (0, 0, 0);

    /// <summary>The first line of a compile's error, without the random folder names.</summary>
    private static string Short(Exception ex) =>
        Regex.Replace(ex.Message.Split('\n')[0], @"lilia-[a-z]+-[0-9a-f]{32}", "lilia-…");

    /// <summary>A compile like the export's: tolerant, the files beside the .tex copied in, a unique comment after
    /// \end{document} so no cache answers it.</summary>
    private static async Task<(string Hash, int Bytes, double Seconds, string? Error)> Compile(
        LaTeXRenderService svc, string latex, string engine, string? folder, string tag)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var (pdf, _, _) = await svc.RenderToPdfTolerantWithProblemsAsync(latex + "\n% proof " + tag + "\n", 120, engine,
                folder is null ? null : dir =>
                {
                    foreach (var f in Directory.EnumerateFiles(folder))
                        if (!f.EndsWith(".tex", StringComparison.Ordinal)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
                    foreach (var f in Directory.EnumerateFiles(folder, "*.tex"))
                        File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true);
                    return Task.CompletedTask;
                });
            if (Pdfs is not null && tag.EndsWith("-3", StringComparison.Ordinal))
            {
                Directory.CreateDirectory(Pdfs);
                await File.WriteAllBytesAsync(Path.Combine(Pdfs, $"{tag}-{engine}-{Mode}.pdf"), pdf);
            }
            return (Normalised(pdf), pdf.Length, sw.Elapsed.TotalSeconds, null);
        }
        catch (Exception ex)
        {
            return ("", 0, sw.Elapsed.TotalSeconds, Short(ex));
        }
    }

    /// <summary>The same steps for a file in both runs: a first compile (it starts the preamble format), the format
    /// built, a second (it starts the engines for that format), a pause an author would make, then the measured one.</summary>
    private static async Task<(string Hash, int Bytes, double Seconds, string? Error, long Served, long Missed, long Failed)> Measured(
        LaTeXRenderService svc, string latex, string engine, string? folder, string tag)
    {
        await Compile(svc, latex, engine, folder, tag + "-1");
        if (DocumentFormats.Shared is { } formats)
            await formats.EnsureAsync(latex, engine, (_, _, _) => Task.FromResult(false), NullLogger.Instance);
        await Compile(svc, latex, engine, folder, tag + "-2");
        await Task.Delay(1500);
        var before = Counters();
        var r = await Compile(svc, latex, engine, folder, tag + "-3");
        var after = Counters();
        return (r.Hash, r.Bytes, r.Seconds, r.Error, after.Served - before.Served, after.Missed - before.Missed, after.Failed - before.Failed);
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task Corpus_through_the_render_service()
    {
        var list = Environment.GetEnvironmentVariable("LILIA_READY_PROOF_FILES");
        if (Out is null || list is null) return;
        var svc = new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance);
        foreach (var line in await File.ReadAllLinesAsync(list))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            // "<path>" (the engine EngineDetector picks, as the preview does) or "<path>|<engine>" (forced).
            var parts = line.Split('|');
            var path = parts[0];
            var latex = await File.ReadAllTextAsync(path);
            var detected = EngineDetector.Detect(latex).ToCli();
            var engine = parts.Length > 1 ? parts[1] : detected;
            var r = await Measured(svc, latex, engine, Path.GetDirectoryName(path), Path.GetFileName(path));
            Write(new
            {
                kind = "file", mode = Mode, file = path, detected, engine, fits = ReadyEngines.Fits(engine, latex),
                hash = r.Hash, bytes = r.Bytes, seconds = Math.Round(r.Seconds, 3), error = r.Error,
                served = r.Served, missed = r.Missed, failed = r.Failed,
            });
        }
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task Compiles_arriving_at_once()
    {
        var tex = Environment.GetEnvironmentVariable("LILIA_READY_PROOF_CONCURRENT");
        if (Out is null || tex is null) return;
        var svc = new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance);
        var latex = await File.ReadAllTextAsync(tex);
        var engine = EngineDetector.Detect(latex).ToCli();
        var solo = await Measured(svc, latex, engine, null, "solo");
        foreach (var n in new[] { 1, 2, 3, 4, 6 })
        {
            await Task.Delay(4000);   // the pool full again
            var before = Counters();
            var waiting = ReadyEngines.Shared?.WaitingCount ?? 0;
            var sw = Stopwatch.StartNew();
            var runs = await Task.WhenAll(Enumerable.Range(0, n).Select(i => Compile(svc, latex, engine, null, $"at-once-{n}-{i}")));
            var wall = sw.Elapsed.TotalSeconds;
            var after = Counters();
            Write(new
            {
                kind = "at-once", mode = Mode, file = tex, engine, n, waiting_before = waiting, wall = Math.Round(wall, 3),
                each = runs.Select(x => Math.Round(x.Seconds, 3)).ToArray(),
                same_as_solo = runs.Count(x => x.Error is null && x.Hash == solo.Hash),
                errors = runs.Where(x => x.Error is not null).Select(x => x.Error).ToArray(),
                served = after.Served - before.Served, missed = after.Missed - before.Missed, failed = after.Failed - before.Failed,
            });
        }
    }

    /// <summary>XeLaTeX through an engine started ahead (not served in production): one pass, the same PDF as an
    /// on-demand pass in another folder?</summary>
    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task XeLaTeX_tried()
    {
        var list = Environment.GetEnvironmentVariable("LILIA_READY_PROOF_XELATEX");
        if (Out is null || list is null) return;
        // Another engine the same way (one pass on demand, one through the pipe), to look into a difference.
        var engine = Environment.GetEnvironmentVariable("LILIA_READY_PROOF_ENGINE") ?? "xelatex";
        var root = Path.Combine(Path.GetTempPath(), $"ready-xe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var ready = new ReadyEngines(root) { PerKey = 1, Serves = new HashSet<string> { "pdflatex", "lualatex", "xelatex" } };
            var i = 0;
            foreach (var path in (await File.ReadAllLinesAsync(list)).Where(l => !string.IsNullOrWhiteSpace(l)))
            {
                var latex = await File.ReadAllTextAsync(path);
                var cold = Path.Combine(root, $"cold-{i}");
                var warm = Path.Combine(root, $"warm-{i}");
                var first = Path.Combine(root, $"first-{i++}");
                foreach (var d in new[] { cold, warm, first }) Directory.CreateDirectory(d);
                await File.WriteAllTextAsync(Path.Combine(cold, "document.tex"), latex);
                var sw = Stopwatch.StartNew();
                var (coldExit, _, _) = await TexProcessRunner.RunAsync(engine,
                    ReadyEngines.PassArguments(null, true, cold, Path.Combine(cold, "document.tex")), cold, 120);
                var coldSeconds = sw.Elapsed.TotalSeconds;
                await ready.TryRunPassAsync(engine, null, true, first, latex, 120);   // starts (or uses) one
                for (var k = 0; k < 100 && ready.WaitingCount == 0; k++) await Task.Delay(100);
                await Task.Delay(1500);
                await File.WriteAllTextAsync(Path.Combine(warm, "document.tex"), latex);
                sw.Restart();
                var served = await ready.TryRunPassAsync(engine, null, true, warm, latex, 120);
                var warmSeconds = sw.Elapsed.TotalSeconds;
                // A second pass each, as a compile with references runs: on demand in the same folder, and through
                // another engine started ahead with the first pass's files moved in.
                var cacheAfterFirst = Directory.Exists(Path.Combine(cold, ".texmf-var"))
                    ? Directory.EnumerateFiles(Path.Combine(cold, ".texmf-var"), "*", SearchOption.AllDirectories).Count() : 0;
                await TexProcessRunner.RunAsync(engine, ReadyEngines.PassArguments(null, true, cold, Path.Combine(cold, "document.tex")), cold, 120);
                for (var k = 0; k < 100 && ready.WaitingCount == 0; k++) await Task.Delay(100);
                await Task.Delay(1500);
                var second = await ready.TryRunPassAsync(engine, null, true, warm, latex, 120);
                var coldPdf = Path.Combine(cold, "document.pdf");
                var warmPdf = Path.Combine(warm, "document.pdf");
                if (Pdfs is not null)
                {
                    Directory.CreateDirectory(Pdfs);
                    foreach (var (pdf, label) in new[] { (coldPdf, "cold"), (warmPdf, "warm") })
                        if (File.Exists(pdf)) File.Copy(pdf, Path.Combine(Pdfs, $"{Path.GetFileNameWithoutExtension(path)}-{engine}-{label}-{i}.pdf"), true);
                }
                Write(new
                {
                    kind = engine, file = path, cold_exit = coldExit, served = served is not null, warm_exit = served?.ExitCode,
                    cold_seconds = Math.Round(coldSeconds, 3), warm_seconds = Math.Round(warmSeconds, 3),
                    warm_out = served is { } s ? Tail(s.Stdout + "\n" + s.Stderr) : null,
                    second_served = second is not null, cache_files_after_first = cacheAfterFirst,
                    cold_hash = File.Exists(coldPdf) ? Normalised(await File.ReadAllBytesAsync(coldPdf)) : "",
                    warm_hash = File.Exists(warmPdf) ? Normalised(await File.ReadAllBytesAsync(warmPdf)) : "",
                });
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
