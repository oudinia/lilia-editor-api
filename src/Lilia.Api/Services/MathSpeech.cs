using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Services;

/// <summary>
/// A formula's spoken text, or why there is none. <see cref="Failed"/>: the speech process timed out, stopped or is
/// missing, which is not the formula's fault (an export doesn't keep that answer; the next one asks again).
/// </summary>
public readonly record struct MathSpeechAnswer(string? Text, bool Failed)
{
    public static MathSpeechAnswer None => new(null, false);
    public static MathSpeechAnswer Failure => new(null, true);
}

/// <summary>
/// Spoken descriptions of formulas, in words (13 Dec 2026, the accessible-maths push): MathML in, text out, as a screen
/// reader says it ("a over b", "the fraction with numerator … and denominator …"). Used for the EPUB's <c>alttext</c> and
/// the accessible PDF's <c>/Alt</c> on each formula, which were the LaTeX source ("backslash frac a b").
/// </summary>
public interface IMathSpeech
{
    /// <summary>Whether speech can be made here at all (the engine and Node are installed and haven't failed for good).</summary>
    bool Available { get; }

    /// <summary>The locale speech is made in for a document in <paramref name="language"/> (BCP 47): its own when the
    /// engine has it (en, fr, es, de, it…), else English.</summary>
    string LocaleFor(string? language);

    /// <summary>The spoken text of one formula. Never throws for the engine's sake: no answer is <see cref="MathSpeechAnswer.None"/>
    /// or <see cref="MathSpeechAnswer.Failure"/>, and the caller keeps its LaTeX alternative.</summary>
    Task<MathSpeechAnswer> SpeakAsync(string mathml, string locale, CancellationToken ct = default);
}

/// <summary>
/// Speech Rule Engine (SRE, npm <c>speech-rule-engine</c> 4.1.6, Apache-2.0), ClearSpeak style, run offline in Node.
///
/// <list type="bullet">
/// <item><b>Where:</b> installed user-locally, not embedded (6 MB of rules): <c>MathSpeech:SrePath</c>, by default
/// <c>~/.local/lib/lilia-sre/node_modules/speech-rule-engine</c> (<c>npm i --prefix ~/.local/lib/lilia-sre
/// speech-rule-engine@4.1.6</c>). Node is found as for KaTeX (<c>MathSpeech:NodePath</c>, <c>EpubExport:NodePath</c>,
/// PATH, <c>~/.local/bin</c>). Either missing: <see cref="Available"/> is false, a warning is logged once, and every
/// export keeps its LaTeX alternative text. <c>MathSpeech:Enabled=false</c> turns it off.</item>
/// <item><b>Workers</b>, like the KaTeX pool: <c>MathSpeech:Workers</c> Node processes (by default the cores but
/// two, at most 6: speech is the slow half of a maths export, and the 1,800-block book took 26 s with 4 and the XPath
/// uncompiled, 10 to 12 s with 6, against 3 to 6 s without speech), each started on the first formula it is given and
/// stopped after <see cref="IdleTimeout"/> without work (each holds about 190 MB). One JSON line in, one out.</item>
/// <item><b>Batched:</b> formulas wait in one queue; a free worker takes its share of what is waiting (up to
/// <see cref="BatchSize"/>) in one request, so a book's thousands of formulas aren't thousands of round trips.</item>
/// <item><b>Time limit:</b> a batch has <see cref="BatchBaseMs"/> plus <see cref="PerFormulaMs"/> a formula (a fresh
/// process <see cref="StartMs"/> more, to load the rules). Past it the process is stopped and the batch answers
/// <see cref="MathSpeechAnswer.Failure"/>.</item>
/// <item><b>Cache:</b> answers by locale and MathML, the last <see cref="CacheEntries"/>: a recompile after one edit
/// doesn't speak every formula again.</item>
/// </list>
/// SRE costs about 8 ms a formula with its XPath compiled once (22 ms without; KaTeX about 2): the slow half of a maths
/// export, hence the pool.
/// </summary>
public sealed class SreMathSpeech : IMathSpeech, IDisposable
{
    public const int BatchSize = 32;
    public const int BatchBaseMs = 10_000;
    public const int PerFormulaMs = 500;
    public const int StartMs = 30_000;
    public const int CacheEntries = 20_000;
    /// <summary>MathML longer than this isn't spoken (SRE's time grows fast with size): the LaTeX stays.</summary>
    public const int MaxMathMLChars = 60_000;
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    /// <summary>SRE 4's speech locales (its mathmaps), braille codes aside.</summary>
    public static readonly IReadOnlySet<string> Locales = new HashSet<string>(StringComparer.Ordinal)
        { "en", "fr", "es", "de", "it", "ca", "da", "nb", "nn", "sv", "hi", "ko", "af" };

    private readonly ILogger<SreMathSpeech> _logger;
    private readonly string? _srePath;
    private readonly string? _configuredNode;
    private readonly bool _enabled;
    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>(new UnboundedChannelOptions { SingleReader = false });
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CacheEntries, CompactionPercentage = 0.25 });
    private readonly CancellationTokenSource _stop = new();
    private readonly object _startLock = new();
    private readonly List<Task> _loops = new();
    private volatile bool _unavailable;
    private int _startFailures;

    public SreMathSpeech(ILogger<SreMathSpeech> logger, IConfiguration config)
    {
        _logger = logger;
        _enabled = config.GetValue<bool?>("MathSpeech:Enabled") ?? true;
        var home = Environment.GetEnvironmentVariable("HOME");
        _srePath = config["MathSpeech:SrePath"] is { Length: > 0 } p ? p
            : string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".local", "lib", "lilia-sre", "node_modules", "speech-rule-engine");
        _configuredNode = config["MathSpeech:NodePath"] is { Length: > 0 } n ? n : config["EpubExport:NodePath"];
        Workers = Math.Clamp(config.GetValue<int?>("MathSpeech:Workers") ?? Math.Min(Environment.ProcessorCount - 2, 6), 1, 8);
    }

    /// <summary>How many formulas are spoken at once (the pool's size).</summary>
    public int Workers { get; }

    /// <summary>Formulas spoken by the engine (cache hits aside) and the time they took, summed over the workers.</summary>
    public long Spoken => Interlocked.Read(ref _spoken);
    private long _spoken;

    public bool Available => _enabled && !_unavailable && _installed.Value;

    // Looked for once: the engine's folder and Node (a missing one is reported by the first worker that tries).
    private Lazy<bool> _installed => _installedLazy ??= new Lazy<bool>(() =>
    {
        var node = NodeLocator.Find(_configuredNode);
        var ok = _srePath is not null && Directory.Exists(_srePath) && node is not null;
        if (!ok && _enabled)
            _logger.LogWarning("[MathSpeech] spoken maths is off: Speech Rule Engine ({Sre}) or Node ({Node}) is missing; formulas keep their LaTeX as alternative text",
                _srePath ?? "MathSpeech:SrePath unset", node ?? "not found");
        return ok;
    });
    private Lazy<bool>? _installedLazy;

    public string LocaleFor(string? language)
    {
        var primary = (language ?? "").Trim().ToLowerInvariant().Split('-', '_')[0];
        if (primary == "no") primary = "nb";
        return Locales.Contains(primary) ? primary : "en";
    }

    private sealed record Job(string MathML, string Locale, string Key, TaskCompletionSource<MathSpeechAnswer> Answer);

    public async Task<MathSpeechAnswer> SpeakAsync(string mathml, string locale, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mathml) || mathml.Length > MaxMathMLChars) return MathSpeechAnswer.None;
        if (!Available) return MathSpeechAnswer.Failure;
        locale = Locales.Contains(locale) ? locale : "en";
        var key = locale + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mathml)));
        if (_cache.TryGetValue(key, out string? cached)) return new MathSpeechAnswer(cached, false);
        StartLoops();
        var job = new Job(mathml, locale, key, new TaskCompletionSource<MathSpeechAnswer>(TaskCreationOptions.RunContinuationsAsynchronously));
        await _queue.Writer.WriteAsync(job, ct);
        return await job.Answer.Task.WaitAsync(ct);
    }

    private void StartLoops()
    {
        if (_loops.Count == Workers) return;
        lock (_startLock)
        {
            while (_loops.Count < Workers) _loops.Add(Task.Run(() => LoopAsync(new Worker(this))));
        }
    }

    private async Task LoopAsync(Worker worker)
    {
        var reader = _queue.Reader;
        var batch = new List<Job>(BatchSize);
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                // Idle past IdleTimeout: the process goes (its memory back), and starts again on the next formula.
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                idle.CancelAfter(IdleTimeout);
                if (!await reader.WaitToReadAsync(idle.Token)) return;
            }
            catch (OperationCanceledException)
            {
                worker.Stop("");
                if (_stop.IsCancellationRequested) return;
                continue;
            }
            // This worker's share of what is waiting, so the others get some too.
            var take = Math.Clamp(reader.Count / Workers + 1, 1, BatchSize);
            batch.Clear();
            while (batch.Count < take && reader.TryRead(out var job))
            {
                if (job.Answer.Task.IsCompleted) continue;
                if (_cache.TryGetValue(job.Key, out string? hit)) { job.Answer.TrySetResult(new MathSpeechAnswer(hit, false)); continue; }
                batch.Add(job);
            }
            if (batch.Count == 0) continue;
            IReadOnlyList<string?>? answers;
            try { answers = await worker.SpeakAsync(batch, _stop.Token); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[MathSpeech] a batch of {Count} failed", batch.Count);
                answers = null;
            }
            for (var i = 0; i < batch.Count; i++)
            {
                if (answers is null) { batch[i].Answer.TrySetResult(MathSpeechAnswer.Failure); continue; }
                var text = Clean(i < answers.Count ? answers[i] : null);
                if (text is not null) _cache.Set(batch[i].Key, text, new MemoryCacheEntryOptions { Size = 1 });
                batch[i].Answer.TrySetResult(new MathSpeechAnswer(text, false));
            }
            Interlocked.Add(ref _spoken, batch.Count);
        }
    }

    /// <summary>The engine's text on one line; null when empty.</summary>
    internal static string? Clean(string? speech)
    {
        if (string.IsNullOrWhiteSpace(speech)) return null;
        var text = System.Text.RegularExpressions.Regex.Replace(speech, @"\s+", " ").Trim();
        return text.Length == 0 ? null : text;
    }

    /// <summary>One Node process; one batch at a time (the loop that owns it).</summary>
    private sealed class Worker(SreMathSpeech pool)
    {
        private Process? _process;
        private long _next;
        private bool _fresh;

        public async Task<IReadOnlyList<string?>?> SpeakAsync(List<Job> batch, CancellationToken stop)
        {
            if (!await EnsureStartedAsync(stop)) return null;
            var p = _process!;
            var id = ++_next;
            var line = JsonSerializer.Serialize(new { id, items = batch.Select(j => new { m = j.MathML, l = j.Locale }) });
            var limit = BatchBaseMs + PerFormulaMs * batch.Count + (_fresh ? StartMs : 0);
            _fresh = false;
            try
            {
                await p.StandardInput.WriteLineAsync(line.AsMemory(), stop);
                await p.StandardInput.FlushAsync(stop);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(limit);
                while (true)
                {
                    var reply = await p.StandardOutput.ReadLineAsync(timeout.Token);
                    if (reply is null) { Stop("the process ended"); return null; }
                    if (!reply.StartsWith('{')) continue; // a stray line (a package's console.log): not an answer
                    using var doc = JsonDocument.Parse(reply);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("id", out var rid) || rid.GetInt64() != id) continue;
                    if (!root.TryGetProperty("out", out var outs) || outs.ValueKind != JsonValueKind.Array) return null;
                    return outs.EnumerateArray().Select(o => o.ValueKind == JsonValueKind.String ? o.GetString() : null).ToList();
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                Stop($"a batch of {batch.Count} formulas took over {limit / 1000} s");
                return null;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
                Stop(ex.Message);
                return null;
            }
        }

        private async Task<bool> EnsureStartedAsync(CancellationToken stop)
        {
            if (_process is { HasExited: false }) return true;
            if (pool._unavailable) return false;
            var node = NodeLocator.Find(pool._configuredNode);
            if (node is null || pool._srePath is null || !Directory.Exists(pool._srePath))
            {
                pool.GiveUp($"Node or Speech Rule Engine was not found (node {node ?? "missing"}, SRE {pool._srePath ?? "unset"})");
                return false;
            }
            var dir = HelperDirectory();
            var start = new ProcessStartInfo(node)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardInputEncoding = new UTF8Encoding(false),
                WorkingDirectory = dir,
            };
            start.ArgumentList.Add("--max-old-space-size=384");
            start.ArgumentList.Add(Path.Combine(dir, "sre-speech.js"));
            start.ArgumentList.Add(pool._srePath);
            try
            {
                _process = Process.Start(start);
                if (_process is null) return false;
                var logger = pool._logger;
                _process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) logger.LogInformation("[MathSpeech] sre: {Line}", e.Data); };
                _process.BeginErrorReadLine();
                // The helper says it is ready once the rules of the first locale are loaded.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(StartMs);
                var first = await _process.StandardOutput.ReadLineAsync(timeout.Token);
                while (first is not null && !first.StartsWith('{')) first = await _process.StandardOutput.ReadLineAsync(timeout.Token);
                using var doc = first is null ? null : JsonDocument.Parse(first);
                if (doc is null || !doc.RootElement.TryGetProperty("ready", out var ready) || ready.ValueKind != JsonValueKind.True)
                {
                    var why = doc?.RootElement.TryGetProperty("error", out var e) == true ? e.GetString() : "no ready line";
                    Stop("");
                    if (Interlocked.Increment(ref pool._startFailures) >= 3) pool.GiveUp($"Speech Rule Engine did not start three times ({why})");
                    else pool._logger.LogWarning("[MathSpeech] Speech Rule Engine did not start: {Why}", why);
                    return false;
                }
                Interlocked.Exchange(ref pool._startFailures, 0);
                // The first batch may load another locale's rules: it gets StartMs more.
                _fresh = true;
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                Stop("");
                if (Interlocked.Increment(ref pool._startFailures) >= 3) pool.GiveUp($"Speech Rule Engine could not start ({ex.Message})");
                else pool._logger.LogWarning(ex, "[MathSpeech] Speech Rule Engine could not start");
                return false;
            }
        }

        public void Stop(string why)
        {
            if (why.Length > 0) pool._logger.LogWarning("[MathSpeech] a speech process was stopped: {Why}; those formulas keep their LaTeX alternative", why);
            try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            _process?.Dispose();
            _process = null;
        }
    }

    private void GiveUp(string why)
    {
        if (_unavailable) return;
        _unavailable = true;
        _logger.LogWarning("[MathSpeech] {Why}: formulas keep their LaTeX as alternative text", why);
    }

    /// <summary>The helper script, written once per version of it to a temp folder (as the KaTeX helper is).</summary>
    private static string HelperDirectory()
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Helper)))[..12].ToLowerInvariant();
        var dir = Path.Combine(Path.GetTempPath(), $"lilia-math-speech-{hash}");
        if (!File.Exists(Path.Combine(dir, "sre-speech.js")))
        {
            Directory.CreateDirectory(dir);
            var tmp = Path.Combine(dir, $"sre-speech.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(tmp, Helper, new UTF8Encoding(false));
            File.Move(tmp, Path.Combine(dir, "sre-speech.js"), overwrite: true);
        }
        return dir;
    }

    private const string Helper = """
        'use strict';
        // Lilia: spoken text of MathML with Speech Rule Engine (ClearSpeak), one JSON request per line on stdin, one
        // answer per line on stdout. A request is {id, items: [{m: mathml, l: locale}]}; the answer {id, out: [text|null]}.
        const readline = require('readline');
        const out = o => process.stdout.write(JSON.stringify(o) + '\n');
        const fs = require('fs'), path = require('path');
        const base = process.argv[2];
        let sre;
        try {
          // The package's modules rather than its bundle (13 Dec 2026): the XPath of its rules can then be compiled once
          // and reused. SRE parsed every rule's XPath again on each use: 22 ms a formula, 8 ms with the cache, same words.
          const modular = path.join(base, 'js', 'index.js');
          sre = fs.existsSync(modular) ? require(modular) : require(base);
          try {
            const xu = require(path.join(base, 'js', 'common', 'xpath_util.js'));
            const ext = require(path.join(base, 'js', 'common', 'system_external.js')).SystemExternal.xpath;
            if (xu && xu.xpath && ext && typeof ext.createExpression === 'function') {
              const compiled = new Map();
              xu.xpath.evaluate = (expr, node, resolver, type, res) => {
                let c = compiled.get(expr);
                if (!c) { c = ext.createExpression(expr, resolver); compiled.set(expr, c); }
                return c.evaluate(node, type, res);
              };
            }
          } catch (e) { process.stderr.write('xpath cache off: ' + String((e && e.message) || e) + '\n'); }
        } catch (e) { out({ ready: false, error: String((e && e.message) || e) }); process.exit(0); }
        let current = null;
        async function use(locale) {
          if (current === locale) return;
          await sre.setupEngine({ locale, domain: 'clearspeak', style: 'default', modality: 'speech', markup: 'none' });
          await sre.engineReady();
          current = locale;
        }
        const queue = [];
        let busy = false;
        async function handle(line) {
          let r;
          try { r = JSON.parse(line); } catch (e) { return; }
          const res = [];
          for (const it of (r.items || [])) {
            try {
              await use(String(it.l || 'en'));
              // KaTeX marks upright symbols mathvariant="normal" (∞, Γ, \\mathrm{d}); SRE says "normal infinity". Not here.
              const s = sre.toSpeech(String(it.m).replace(/ mathvariant="normal"/g, ''));
              res.push(typeof s === 'string' ? s : null);
            } catch (e) { res.push(null); }
          }
          out({ id: r.id, out: res });
        }
        async function pump() {
          if (busy) return;
          busy = true;
          while (queue.length) await handle(queue.shift());
          busy = false;
        }
        (async () => {
          try { await use('en'); } catch (e) { out({ ready: false, error: String((e && e.message) || e) }); process.exit(0); }
          out({ ready: true, version: sre.version });
          readline.createInterface({ input: process.stdin }).on('line', line => { queue.push(line); pump(); });
        })();
        """;

    public void Dispose()
    {
        _stop.Cancel();
        _queue.Writer.TryComplete();
        _cache.Dispose();
    }
}

/// <summary>Where Node is: the configured path, then PATH, then <c>~/.local/bin</c> and the usual system places.</summary>
public static class NodeLocator
{
    public static string? Find(string? configured)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured)) candidates.Add(configured);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir, "node"));
        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrEmpty(home)) candidates.Add(Path.Combine(home, ".local", "bin", "node"));
        candidates.Add("/usr/local/bin/node");
        candidates.Add("/usr/bin/node");
        return candidates.FirstOrDefault(File.Exists);
    }
}
