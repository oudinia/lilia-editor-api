using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Lilia.Api.Services;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>LaTeX maths to MathML for the EPUB: a <c>&lt;math&gt;</c> element, or null when it can't be converted.</summary>
public interface IEpubV2MathConverter
{
    Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default);

    /// <summary>
    /// The MathML, or why the formula couldn't be read (13 Dec 2026, the public "Hear your formula" tool tells the person
    /// what is wrong): <c>Error</c> is KaTeX's message when the formula is at fault; both null when the converter itself
    /// failed (Node missing, a process stopped), which is nobody's formula's fault. Converters that can't tell say only
    /// what <see cref="ToMathMLAsync"/> says.
    /// </summary>
    async Task<(string? MathML, string? Error)> ToMathMLOrErrorAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default)
        => (await ToMathMLAsync(tex, display, macros, ct), null);
}

/// <summary>
/// One export's maths converter (3 Dec 2026, the big-book timeout): it counts the formulas and the time spent converting
/// them (summed over parallel calls), and keeps each answer for the rest of the export, so a formula the parallel
/// pre-pass converted is not converted again when the book is written. One instance per export: the macros are the
/// document's and don't change within it, so the key is the formula and its mode.
/// </summary>
public sealed class EpubV2TimedMath : IEpubV2MathConverter
{
    private readonly IEpubV2MathConverter _inner;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Tex, bool Display), Task<string?>> _answers = new();
    private long _ticks;
    private int _count;

    public EpubV2TimedMath(IEpubV2MathConverter inner) => _inner = inner;

    public long Milliseconds => (long)TimeSpan.FromTicks(Interlocked.Read(ref _ticks)).TotalMilliseconds;
    /// <summary>Formulas actually converted (an answer reused counts once).</summary>
    public int Count => Volatile.Read(ref _count);

    public async Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default)
    {
        var task = _answers.GetOrAdd((tex, display), k => ConvertAsync(k.Tex, k.Display, macros, ct));
        var answer = await task;
        // A cancelled conversion isn't an answer: the next asker tries again.
        if (task.IsCanceled) _answers.TryRemove(new KeyValuePair<(string, bool), Task<string?>>((tex, display), task));
        return answer;
    }

    private async Task<string?> ConvertAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct)
    {
        await Task.Yield();
        var start = Stopwatch.GetTimestamp();
        try { return await _inner.ToMathMLAsync(tex, display, macros, ct); }
        finally
        {
            Interlocked.Add(ref _ticks, Stopwatch.GetElapsedTime(start).Ticks);
            Interlocked.Increment(ref _count);
        }
    }
}

/// <summary>
/// One export's formulas with spoken descriptions as their <c>alttext</c> (13 Dec 2026, the accessible-maths push): a
/// screen reader that falls back to the alternative text said "backslash frac a b"; it now says "a over b" (ClearSpeak,
/// <see cref="IMathSpeech"/>), in the book's language when the engine has it. The LaTeX stays in the MathML, as KaTeX's
/// <c>annotation encoding="application/x-tex"</c>. A formula the engine can't speak keeps its LaTeX <c>alttext</c>, as
/// before; when the engine failed for a passing reason (timeout, a stopped process), <see cref="Failed"/> says so and the
/// block isn't cached, so the next export asks again. Each formula is spoken once per export; above the export's
/// <see cref="EpubV2TimedMath"/>, so its MathML is converted once too.
/// </summary>
public sealed class EpubV2SpokenMath : IEpubV2MathConverter
{
    private readonly IEpubV2MathConverter _inner;
    private readonly IMathSpeech _speech;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Tex, bool Display), Task<MathSpeechAnswer>> _answers = new();
    private long _ticks;
    private int _spoken;
    private int _unspoken;

    public EpubV2SpokenMath(IEpubV2MathConverter inner, IMathSpeech speech, string locale)
    {
        _inner = inner;
        _speech = speech;
        Locale = locale;
    }

    /// <summary>The engine's locale for this book (en, fr…).</summary>
    public string Locale { get; }
    /// <summary>Time spent speaking (summed over parallel calls), formulas spoken, formulas left with their LaTeX.</summary>
    public long Milliseconds => (long)TimeSpan.FromTicks(Interlocked.Read(ref _ticks)).TotalMilliseconds;
    public int Spoken => Volatile.Read(ref _spoken);
    public int Unspoken => Volatile.Read(ref _unspoken);

    public async Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default)
    {
        var mathml = await _inner.ToMathMLAsync(tex, display, macros, ct);
        if (mathml is null) return null;
        var task = _answers.GetOrAdd((tex, display), _ => SpeakAsync(mathml, ct));
        var answer = await task;
        if (task.IsCanceled || answer.Failed) _answers.TryRemove(new KeyValuePair<(string, bool), Task<MathSpeechAnswer>>((tex, display), task));
        return answer.Text is { } words ? WithAltText(mathml, words) : mathml;
    }

    /// <summary>Whether this formula's speech failed for a passing reason (so the block holding it isn't cached). A failed
    /// answer is taken out of the memo, so a formula asked about and not there failed.</summary>
    public bool Failed(string tex, bool display) =>
        !_answers.TryGetValue((tex, display), out var t) || (t.IsCompletedSuccessfully && t.Result.Failed);

    private async Task<MathSpeechAnswer> SpeakAsync(string mathml, CancellationToken ct)
    {
        await Task.Yield();
        var start = Stopwatch.GetTimestamp();
        try
        {
            var answer = await _speech.SpeakAsync(mathml, Locale, ct);
            if (answer.Text is null) Interlocked.Increment(ref _unspoken);
            else Interlocked.Increment(ref _spoken);
            return answer;
        }
        finally { Interlocked.Add(ref _ticks, Stopwatch.GetElapsedTime(start).Ticks); }
    }

    /// <summary>The <c>&lt;math&gt;</c> with <paramref name="words"/> as its <c>alttext</c> (in place of the LaTeX).</summary>
    public static string WithAltText(string mathml, string words)
    {
        var head = mathml.IndexOf('>');
        if (head < 0) return mathml;
        var open = mathml[..head];
        var attr = $" alttext=\"{EpubV2Xml.Attr(words)}\"";
        // 13 Dec 2026 (Mohammed's A1 rerun): "replaced == open" also held when the words equal the LaTeX ("L", "n"), so a
        // second alttext was appended and the chapter stopped being well-formed XML. Ask whether there is one instead.
        var existing = new System.Text.RegularExpressions.Regex(@"\salttext=""[^""]*""");
        var replaced = existing.IsMatch(open) ? existing.Replace(open, attr.Replace("$", "$$"), 1) : open + attr;
        return replaced + mathml[head..];
    }

    /// <summary>A formula's <c>alttext</c> (unescaped), or null.</summary>
    public static string? AltTextOf(string mathml)
    {
        var head = mathml.IndexOf('>');
        if (head < 0) return null;
        var m = System.Text.RegularExpressions.Regex.Match(mathml[..head], @"\salttext=""(?<v>[^""]*)""");
        return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups["v"].Value) : null;
    }
}

/// <summary>
/// MathML from KaTeX, the engine the editor shows maths with, run in Node (the audit's choice, 20 Nov 2026: correct
/// MathML for sums, fractions, matrices, <c>\mathbb</c>, <c>cases</c>, <c>aligned</c>, 0.7–8 ms a formula; the C#
/// MathMLGenerator loses brackets and prints <c>\lim</c> raw). The KaTeX used is the one the HTML export already
/// ships (<c>Lilia.Engines.KatexBundle</c>, 0.16.38), so no package is installed for it; the document's macros
/// (<c>MathMacros.ForEditor</c>) are the editor's.
///
/// <para>A small pool of Node processes (3 Dec 2026; one before): <c>EpubExport:MathWorkers</c>, by default half the
/// cores, at most 4. Each starts on the first formula it is given, never at start-up, and stays for the next ones (one
/// JSON line in, one out). A 1,800-block book has about 7,000 formulas at about 1.8 ms each: 12 s through one process,
/// a quarter of that through four. The macros are sent to a process once per macro set (keyed by their hash, worked
/// out once per set rather than per formula). A formula KaTeX refuses, a missing Node or a process that stops
/// answering gives null; the exporter then draws the formula with LaTeX or writes it as text and warns. KaTeX runs with
/// <c>trust: false</c> and expansion limits, as for untrusted input.</para>
/// </summary>
public sealed class EpubV2KatexMath : IEpubV2MathConverter, IDisposable
{
    private const int TimeoutMs = 10_000;
    private readonly ILogger<EpubV2KatexMath> _logger;
    private readonly string? _configuredNode;
    private readonly SemaphoreSlim _free;
    private readonly System.Collections.Concurrent.ConcurrentBag<Worker> _idle = new();
    private readonly List<Worker> _all = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyDictionary<string, string>, MacroSet> _macroSets = new();
    private volatile bool _unavailable;

    public EpubV2KatexMath(ILogger<EpubV2KatexMath> logger, IConfiguration config)
    {
        _logger = logger;
        _configuredNode = config["EpubExport:NodePath"];
        Workers = Math.Clamp(config.GetValue<int?>("EpubExport:MathWorkers") ?? Environment.ProcessorCount / 2, 1, 8);
        if (config.GetValue<int?>("EpubExport:MathWorkers") is null) Workers = Math.Min(Workers, 4);
        _free = new SemaphoreSlim(Workers, Workers);
        for (var i = 0; i < Workers; i++)
        {
            var w = new Worker(this);
            _all.Add(w);
            _idle.Add(w);
        }
    }

    /// <summary>How many formulas can be converted at once (the pool's size).</summary>
    public int Workers { get; }

    private sealed record MacroSet(string Key, JsonElement Macros);

    public async Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default)
        => (await ToMathMLOrErrorAsync(tex, display, macros, ct)).MathML;

    public async Task<(string? MathML, string? Error)> ToMathMLOrErrorAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tex) || _unavailable) return (null, null);
        var set = _macroSets.GetValue(macros, m =>
        {
            var json = JsonSerializer.Serialize(m.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Value));
            return new MacroSet(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16], JsonSerializer.Deserialize<JsonElement>(json));
        });
        await _free.WaitAsync(ct);
        _idle.TryTake(out var worker);
        try
        {
            // KaTeX reads a normalized copy (array column specs it refuses, 4 Dec 2026), with the document's macros it can't
            // expand itself expanded first (EpubV2UserMacros, the third reader pass); alttext keeps the source.
            var forKatex = macros is EpubV2MathMacros own ? own.User.Expand(tex).Tex : tex;
            return worker is null ? (null, null) : await worker.RenderAsync(EpubV2KatexTex.Normalize(forKatex), tex, display, set, ct);
        }
        finally
        {
            if (worker is not null) _idle.Add(worker);
            _free.Release();
        }
    }

    /// <summary>One Node process; used by one formula at a time (the pool hands it out).</summary>
    private sealed class Worker(EpubV2KatexMath pool)
    {
        private readonly HashSet<string> _macroKeys = new(StringComparer.Ordinal);
        private Process? _process;
        private long _next;

        public async Task<(string? MathML, string? Error)> RenderAsync(string tex, string source, bool display, MacroSet set, CancellationToken ct)
        {
            if (!EnsureStarted()) return (null, null);
            if (!_macroKeys.Contains(set.Key))
            {
                if (await AskAsync(new { op = "macros", key = set.Key, macros = set.Macros }, ct) is null) return (null, null);
                _macroKeys.Add(set.Key);
            }
            var answer = await AskAsync(new { op = "render", key = set.Key, tex, display }, ct);
            if (answer is not { } a) return (null, null);
            if (!a.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
                return (null, a.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } why ? why : "KaTeX could not read it");
            var html = a.TryGetProperty("mathml", out var m) ? m.GetString() : null;
            if (html is null) return (null, null);
            return Clean(html, source, display) is { } math ? (math, null) : (null, "it can't be written as valid MathML");
        }

        private async Task<JsonElement?> AskAsync(object request, CancellationToken ct)
        {
            var p = _process!;
            var id = ++_next;
            var line = JsonSerializer.Serialize(new Dictionary<string, object?> { ["id"] = id, ["q"] = request });
            try
            {
                await p.StandardInput.WriteLineAsync(line.AsMemory(), ct);
                await p.StandardInput.FlushAsync(ct);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeoutMs);
                while (true)
                {
                    var reply = await p.StandardOutput.ReadLineAsync(timeout.Token);
                    if (reply is null) { Stop("the process ended"); return null; }
                    using var doc = JsonDocument.Parse(reply);
                    if (doc.RootElement.TryGetProperty("id", out var rid) && rid.GetInt64() == id) return doc.RootElement.Clone();
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Stop("a formula took over 10 s");
                return null;
            }
            catch (OperationCanceledException)
            {
                // The export was cancelled mid-question: the answer would arrive for nobody and confuse the next one.
                Stop("the export was cancelled");
                throw;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
                Stop(ex.Message);
                return null;
            }
        }

        private bool EnsureStarted()
        {
            if (_process is { HasExited: false }) return true;
            if (pool._unavailable) return false;
            var node = pool.FindNode();
            if (node is null)
            {
                pool._unavailable = true;
                pool._logger.LogWarning("[EpubV2] Node was not found (EpubExport:NodePath, PATH, ~/.local/bin): maths are written as LaTeX text");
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
            start.ArgumentList.Add("--max-old-space-size=256");
            start.ArgumentList.Add(Path.Combine(dir, "katex-mathml.js"));
            start.ArgumentList.Add(Path.Combine(dir, "katex.js"));
            try
            {
                _process = Process.Start(start);
                if (_process is null) return false;
                var logger = pool._logger;
                _process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) logger.LogInformation("[EpubV2] katex: {Line}", e.Data); };
                _process.BeginErrorReadLine();
                _macroKeys.Clear();
                return true;
            }
            catch (Exception ex)
            {
                pool._unavailable = true;
                pool._logger.LogWarning(ex, "[EpubV2] Node could not start: maths are written as LaTeX text");
                return false;
            }
        }

        public void Stop(string why)
        {
            if (why.Length > 0) pool._logger.LogWarning("[EpubV2] a KaTeX process was stopped: {Why}", why);
            try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            _process?.Dispose();
            _process = null;
        }
    }

    /// <summary>
    /// KaTeX's <c>&lt;span class="katex"&gt;&lt;math …&gt;</c> as a bare <c>&lt;math&gt;</c> with the LaTeX as
    /// <c>alttext</c> (and KaTeX's own <c>annotation</c> kept), checked to be well-formed XML.
    /// </summary>
    internal static string? Clean(string html, string tex, bool display)
    {
        var start = html.IndexOf("<math", StringComparison.Ordinal);
        var end = html.LastIndexOf("</math>", StringComparison.Ordinal);
        if (start < 0 || end < start) return null;
        var math = html[start..(end + 7)];
        var head = math.IndexOf('>');
        if (head < 0) return null;
        var attrs = new StringBuilder();
        if (!math[..head].Contains("alttext=", StringComparison.Ordinal)) attrs.Append(" alttext=\"").Append(EpubV2Xml.Attr(tex.Trim())).Append('"');
        if (display && !math[..head].Contains("display=", StringComparison.Ordinal)) attrs.Append(" display=\"block\"");
        math = math[..head] + attrs + math[head..];
        // ℝ, 𝒪, 𝖳 as letters, for readers that ignore mathvariant (4 Dec 2026).
        math = EpubV2MathVariants.Apply(math);
        // Attribute values EPUB's MathML schema refuses (columnspacing="") taken out.
        math = EpubV2MathAttributes.Sanitize(math);
        System.Xml.Linq.XElement root;
        try
        {
            root = System.Xml.Linq.XElement.Parse(math);
        }
        catch (XmlException)
        {
            return null;
        }
        // The structure EPUB's MathML schema wants (4 Dec 2026, arXiv 2505.13991: KaTeX's \mathop{\sum\sum} is an mo
        // holding mo's, RSC-005): repaired where sure, else not MathML at all (a picture or the LaTeX instead).
        if (EpubV2MathSchema.Repair(root, out var changed).Count > 0) return null;
        return changed ? root.ToString(System.Xml.Linq.SaveOptions.DisableFormatting) : math;
    }

    private string? FindNode() => NodeLocator.Find(_configuredNode);

    /// <summary>KaTeX (from the embedded bundle) and the helper script, written once per KaTeX version to a temp folder.</summary>
    private static string HelperDirectory()
    {
        var bundle = Lilia.Engines.KatexBundle.Html;
        var open = bundle.IndexOf("<script>", StringComparison.Ordinal) + "<script>".Length;
        var close = bundle.IndexOf("</script>", open, StringComparison.Ordinal);
        var katex = bundle[open..close];
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(katex + Helper)))[..12].ToLowerInvariant();
        var dir = Path.Combine(Path.GetTempPath(), $"lilia-epub-katex-{hash}");
        if (!File.Exists(Path.Combine(dir, "katex-mathml.js")))
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "katex.js"), katex, new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(dir, "katex-mathml.js"), Helper, new UTF8Encoding(false));
        }
        return dir;
    }

    private const string Helper = """
        'use strict';
        // Lilia EPUB v2: KaTeX's MathML, one JSON request per line on stdin, one answer per line on stdout.
        const fs = require('fs'), vm = require('vm'), readline = require('readline');
        const sandbox = { module: { exports: {} } };
        sandbox.exports = sandbox.module.exports;
        vm.runInNewContext(fs.readFileSync(process.argv[2], 'utf8'), sandbox, { filename: 'katex.js' });
        const katex = sandbox.module.exports.default || sandbox.module.exports;
        const macroSets = new Map();
        const out = o => process.stdout.write(JSON.stringify(o) + '\n');
        readline.createInterface({ input: process.stdin }).on('line', line => {
          let r;
          try { r = JSON.parse(line); } catch (e) { return; }
          const q = r.q || {};
          if (q.op === 'macros') { macroSets.set(q.key, q.macros || {}); out({ id: r.id, ok: true }); return; }
          try {
            const mathml = katex.renderToString(String(q.tex), {
              output: 'mathml', displayMode: !!q.display, throwOnError: true, strict: 'ignore', trust: false,
              maxExpand: 1000, maxSize: 50, macros: Object.assign({}, macroSets.get(q.key) || {}),
            });
            out({ id: r.id, ok: true, mathml });
          } catch (e) {
            out({ id: r.id, ok: false, error: String((e && e.message) || e) });
          }
        });
        """;

    public void Dispose()
    {
        foreach (var w in _all) w.Stop("");
    }
}

/// <summary>
/// A simple formula as XHTML text, for a target without MathML (EPUB 2.0.1; the catalog's EPUB 2 form of <c>math</c>:
/// "a PNG of the formula with alt text, or Unicode text"). Simple means KaTeX's MathML holds only identifiers, numbers,
/// operators, text, spaces and super- or subscripts of those (<c>x^2</c>, <c>\alpha_i + 1</c>, <c>E = mc^2</c>);
/// anything else (a fraction, a root, a matrix, an accent…) is null, and the formula becomes a picture. Most inline
/// maths in prose is simple, so an EPUB 2 file needs a compile only for the formulas that need one.
/// </summary>
public static class EpubV2MathText
{
    private static readonly System.Xml.Linq.XNamespace M = "http://www.w3.org/1998/Math/MathML";
    private const string Spaced = "=+−-<>≤≥≠≈≡×÷→←↔⇒⇔∈∉⊂⊆⊃∪∩±∓∼≃≅∝";

    public static string? TryXhtml(string? mathml)
    {
        if (string.IsNullOrEmpty(mathml)) return null;
        System.Xml.Linq.XElement root;
        try { root = System.Xml.Linq.XElement.Parse(mathml); }
        catch (System.Xml.XmlException) { return null; }
        var body = root.Element(M + "semantics") is { } sem ? sem.Elements().FirstOrDefault(e => e.Name.LocalName != "annotation") : root;
        if (body is null) return null;
        var sb = new StringBuilder();
        if (!Write(body, sb, 0)) return null;
        var text = sb.ToString().Trim();
        return text.Length == 0 ? null : $"<span class=\"math\">{text}</span>";
    }

    private static bool Write(System.Xml.Linq.XElement e, StringBuilder sb, int depth)
    {
        if (depth > 6 || e.Name.Namespace != M) return false;
        switch (e.Name.LocalName)
        {
            case "math" or "mrow" or "mstyle" when e.Attributes().All(a => a.Name.LocalName is not "mathcolor" and not "mathbackground"):
                foreach (var c in e.Elements()) if (!Write(c, sb, depth + 1)) return false;
                return true;
            case "mi":
            {
                var t = e.Value;
                // A letter beyond the Latin and Greek ones (ℝ, 𝒜 from \mathbb, \mathcal) is a picture: an EPUB 2 reader may
                // have no font for it; a Letterlike one (ℝ, ℕ) reads as text, never slanted.
                if (t.Any(char.IsSurrogate)) return false;
                var italic = t.Length == 1 && (char.IsAsciiLetter(t[0]) || t[0] is >= 'α' and <= 'ω' or >= 'Α' and <= 'Ω')
                             && (string?)e.Attribute("mathvariant") is null or "italic";
                if ((string?)e.Attribute("mathvariant") is { } v && v is not "normal" and not "italic") return false;
                sb.Append(italic ? $"<i>{EpubV2Xml.Text(t)}</i>" : EpubV2Xml.Text(t));
                return true;
            }
            case "mn" or "mtext":
                if ((string?)e.Attribute("mathvariant") is { } mv && mv != "normal") return false;
                sb.Append(EpubV2Xml.Text(e.Value));
                return true;
            case "mo":
            {
                var t = e.Value.Trim();
                if (t.Length == 1 && Spaced.Contains(t[0])) sb.Append(' ').Append(EpubV2Xml.Text(t == "-" ? "−" : t)).Append(' ');
                else if (t is "," or ";") sb.Append(t).Append(' ');
                else sb.Append(EpubV2Xml.Text(t));
                return true;
            }
            case "mspace":
                sb.Append(' ');
                return true;
            case "msup" or "msub" or "msubsup":
            {
                var parts = e.Elements().ToList();
                if (parts.Count != (e.Name.LocalName == "msubsup" ? 3 : 2)) return false;
                // A script of a script (x^{y^z}) reads badly as text: a picture.
                if (parts.Skip(1).Any(p => p.Descendants().Any(d => d.Name.LocalName is "msup" or "msub" or "msubsup"))) return false;
                if (!Write(parts[0], sb, depth + 1)) return false;
                var (sub, sup) = e.Name.LocalName switch { "msub" => (parts[1], null), "msup" => (null, parts[1]), _ => (parts[1], parts[2]) };
                if (sub is not null) { sb.Append("<sub>"); if (!Write(sub, sb, depth + 1)) return false; sb.Append("</sub>"); }
                if (sup is not null) { sb.Append("<sup>"); if (!Write(sup, sb, depth + 1)) return false; sb.Append("</sup>"); }
                return true;
            }
            default:
                return false;
        }
    }
}

/// <summary>
/// Styled maths letters as the Unicode mathematical letters themselves (4 Dec 2026, the comparison's fix 3): KaTeX
/// writes <c>\mathbb{R}</c> as <c>&lt;mi mathvariant="double-struck"&gt;R&lt;/mi&gt;</c>, and MathML Core (Chromium,
/// so Thorium and Readium) ignores <c>mathvariant</c> on anything but "normal": the reader saw R, O, T for ℝ, 𝒪, 𝖳.
/// Pandoc writes the letter itself, which every reader shows. Here too: a letter or digit whose variant has a Unicode
/// form (double-struck, script, fraktur, sans-serif, bold, italic, monospace and their combinations) is written as
/// that character and the <c>mathvariant</c> goes; anything else (Greek in bold, a variant with no form) stays as it was.
/// </summary>
public static class EpubV2MathVariants
{
    // Capital A, small a and digit 0 in each alphabet of the Mathematical Alphanumeric Symbols block (U+1D400).
    private static readonly Dictionary<string, (int Upper, int Lower, int? Digit)> Alphabets = new(StringComparer.Ordinal)
    {
        ["bold"] = (0x1D400, 0x1D41A, 0x1D7CE),
        ["italic"] = (0x1D434, 0x1D44E, null),
        ["bold-italic"] = (0x1D468, 0x1D482, null),
        ["script"] = (0x1D49C, 0x1D4B6, null),
        ["bold-script"] = (0x1D4D0, 0x1D4EA, null),
        ["fraktur"] = (0x1D504, 0x1D51E, null),
        ["double-struck"] = (0x1D538, 0x1D552, 0x1D7D8),
        ["bold-fraktur"] = (0x1D56C, 0x1D586, null),
        ["sans-serif"] = (0x1D5A0, 0x1D5BA, 0x1D7E2),
        ["bold-sans-serif"] = (0x1D5D4, 0x1D5EE, 0x1D7EC),
        ["sans-serif-italic"] = (0x1D608, 0x1D622, null),
        ["sans-serif-bold-italic"] = (0x1D63C, 0x1D656, null),
        ["monospace"] = (0x1D670, 0x1D68A, 0x1D7F6),
    };

    // The letters Unicode had before the block (Letterlike Symbols): the block leaves their places empty.
    private static readonly Dictionary<(string, char), char> Holes = new()
    {
        [("italic", 'h')] = 'ℎ',
        [("script", 'B')] = 'ℬ', [("script", 'E')] = 'ℰ', [("script", 'F')] = 'ℱ', [("script", 'H')] = 'ℋ', [("script", 'I')] = 'ℐ',
        [("script", 'L')] = 'ℒ', [("script", 'M')] = 'ℳ', [("script", 'R')] = 'ℛ', [("script", 'e')] = 'ℯ', [("script", 'g')] = 'ℊ',
        [("script", 'o')] = 'ℴ',
        [("fraktur", 'C')] = 'ℭ', [("fraktur", 'H')] = 'ℌ', [("fraktur", 'I')] = 'ℑ', [("fraktur", 'R')] = 'ℜ', [("fraktur", 'Z')] = 'ℨ',
        [("double-struck", 'C')] = 'ℂ', [("double-struck", 'H')] = 'ℍ', [("double-struck", 'N')] = 'ℕ', [("double-struck", 'P')] = 'ℙ',
        [("double-struck", 'Q')] = 'ℚ', [("double-struck", 'R')] = 'ℝ', [("double-struck", 'Z')] = 'ℤ',
    };

    private static readonly System.Text.RegularExpressions.Regex Styled = new(
        @"<(?<el>mi|mn)(?<before>[^>]*?)\smathvariant=""(?<v>[a-z-]+)""(?<after>[^>]*)>(?<text>[A-Za-z0-9]+)</\k<el>>",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The letter in <paramref name="variant"/>'s alphabet, or null when Unicode has no such character.</summary>
    public static string? Letter(string variant, char c)
    {
        if (!Alphabets.TryGetValue(variant, out var a)) return null;
        if (Holes.TryGetValue((variant, c), out var hole)) return hole.ToString();
        int? code = c is >= 'A' and <= 'Z' ? a.Upper + (c - 'A') : c is >= 'a' and <= 'z' ? a.Lower + (c - 'a') : c is >= '0' and <= '9' && a.Digit is { } d ? d + (c - '0') : null;
        return code is { } cp ? char.ConvertFromUtf32(cp) : null;
    }

    public static string Apply(string mathml)
    {
        if (!mathml.Contains("mathvariant=", StringComparison.Ordinal)) return mathml;
        return Styled.Replace(mathml, m =>
        {
            var variant = m.Groups["v"].Value;
            var sb = new StringBuilder();
            foreach (var c in m.Groups["text"].Value)
            {
                if (Letter(variant, c) is not { } letter) return m.Value;
                sb.Append(letter);
            }
            var el = m.Groups["el"].Value;
            return $"<{el}{m.Groups["before"].Value}{m.Groups["after"].Value}>{sb}</{el}>";
        });
    }
}

/// <summary>
/// KaTeX's MathML attributes kept to what EPUB's MathML schema accepts (4 Dec 2026, the tester's Gutenberg book:
/// EPUBCheck RSC-005, blocking, "value of attribute columnspacing is invalid"). KaTeX writes <c>columnspacing=""</c> for
/// an <c>aligned</c> of one column; the schema (EPUBCheck's mathml3-common.rnc) wants a list of one or more lengths. A
/// list attribute whose value isn't a valid list (empty, a unitless or malformed length, an unknown keyword) is taken
/// out: the reader then uses its default, which is what an empty value meant. <c>mpadded</c>'s own lengths
/// (<c>+0.5em</c>) follow another rule and are left alone.
/// </summary>
public static class EpubV2MathAttributes
{
    private static readonly System.Text.RegularExpressions.Regex Length = new(
        @"^((-?[0-9]*([0-9]\.?|\.[0-9])[0-9]*(e[mx]|in|cm|mm|p[xtc]|%)?)|(negative)?((very){0,2}thi(n|ck)|medium)mathspace)$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    // The attribute, and what each of its space-separated tokens may be.
    private static readonly Dictionary<string, Func<string, bool>> Lists = new(StringComparer.Ordinal)
    {
        ["columnspacing"] = t => Length.IsMatch(t),
        ["rowspacing"] = t => Length.IsMatch(t),
        ["framespacing"] = t => Length.IsMatch(t),
        ["columnalign"] = t => t is "left" or "center" or "right",
        ["rowalign"] = t => t is "top" or "bottom" or "center" or "baseline" or "axis",
        ["columnlines"] = t => t is "none" or "solid" or "dashed",
        ["rowlines"] = t => t is "none" or "solid" or "dashed",
    };

    // One length: on every element but mpadded (whose width/height/depth take signs and pseudo-units).
    private static readonly HashSet<string> Lengths = new(StringComparer.Ordinal) { "lspace", "rspace", "minsize", "maxsize", "mathsize", "width", "height", "depth" };

    private static readonly System.Text.RegularExpressions.Regex Tag = new(@"<(?<el>m[a-z]+)\b(?<attrs>[^>]*)>", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex Attr = new(@"\s(?<name>[a-z]+)\s*=\s*""(?<value>[^""]*)""", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string Sanitize(string mathml) => Tag.Replace(mathml, tag =>
    {
        var el = tag.Groups["el"].Value;
        var attrs = Attr.Replace(tag.Groups["attrs"].Value, a =>
        {
            var name = a.Groups["name"].Value;
            var tokens = a.Groups["value"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (Lists.TryGetValue(name, out var ok)) return tokens.Length > 0 && tokens.All(ok) ? a.Value : "";
            // mathsize also takes the keywords small, normal, big; width on mtable may be a percentage or "auto".
            if (Lengths.Contains(name) && el != "mpadded")
                return tokens.Length == 1 && (Length.IsMatch(tokens[0]) || name == "mathsize" && tokens[0] is "small" or "normal" or "big"
                       || el == "mtable" && name == "width" && tokens[0] == "auto") ? a.Value : "";
            return a.Value;
        });
        return $"<{el}{attrs}>";
    });
}
