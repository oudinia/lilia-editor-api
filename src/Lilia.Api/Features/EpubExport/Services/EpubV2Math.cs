using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>LaTeX maths to MathML for the EPUB: a <c>&lt;math&gt;</c> element, or null when it can't be converted.</summary>
public interface IEpubV2MathConverter
{
    Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default);
}

/// <summary>
/// MathML from KaTeX, the engine the editor shows maths with, run in Node (the audit's choice, 20 Nov 2026: correct
/// MathML for sums, fractions, matrices, <c>\mathbb</c>, <c>cases</c>, <c>aligned</c>, 0.7–8 ms a formula; the C#
/// MathMLGenerator loses brackets and prints <c>\lim</c> raw). The KaTeX used is the one the HTML export already
/// ships (<c>Lilia.Engines.KatexBundle</c>, 0.16.38), so no package is installed for it; the document's macros
/// (<c>MathMacros.ForEditor</c>) are the editor's.
///
/// <para>The Node process starts on the first formula of the first export, never at start-up, and stays for the
/// next ones (one JSON line in, one out). A formula KaTeX refuses, a missing Node or a process that stops answering
/// gives null; the exporter then writes the LaTeX as text inside MathML and warns (the picture fallback is piece 2).
/// KaTeX runs with <c>trust: false</c> and expansion limits, as for untrusted input.</para>
/// </summary>
public sealed class EpubV2KatexMath : IEpubV2MathConverter, IDisposable
{
    private const int TimeoutMs = 10_000;
    private readonly ILogger<EpubV2KatexMath> _logger;
    private readonly string? _configuredNode;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _macroKeys = new(StringComparer.Ordinal);
    private Process? _process;
    private bool _unavailable;
    private long _next;

    public EpubV2KatexMath(ILogger<EpubV2KatexMath> logger, IConfiguration config)
    {
        _logger = logger;
        _configuredNode = config["EpubExport:NodePath"];
    }

    public async Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tex) || _unavailable) return null;
        await _gate.WaitAsync(ct);
        try
        {
            if (!EnsureStarted()) return null;
            var macroJson = JsonSerializer.Serialize(macros.OrderBy(m => m.Key, StringComparer.Ordinal).ToDictionary(m => m.Key, m => m.Value));
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(macroJson)))[..16];
            if (!_macroKeys.Contains(key))
            {
                var set = await AskAsync(new { op = "macros", key, macros = JsonSerializer.Deserialize<JsonElement>(macroJson) }, ct);
                if (set is null) return null;
                _macroKeys.Add(key);
            }
            var answer = await AskAsync(new { op = "render", key, tex, display }, ct);
            if (answer is not { } a || !a.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
            var html = a.TryGetProperty("mathml", out var m) ? m.GetString() : null;
            return html is null ? null : Clean(html, tex, display);
        }
        finally
        {
            _gate.Release();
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
        try
        {
            using var reader = XmlReader.Create(new StringReader(math), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            while (reader.Read()) { }
        }
        catch (XmlException)
        {
            return null;
        }
        return math;
    }

    private async Task<JsonElement?> AskAsync(object request, CancellationToken ct)
    {
        var p = _process!;
        var id = Interlocked.Increment(ref _next);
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
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            Stop(ex.Message);
            return null;
        }
    }

    private bool EnsureStarted()
    {
        if (_process is { HasExited: false }) return true;
        var node = FindNode();
        if (node is null)
        {
            _unavailable = true;
            _logger.LogWarning("[EpubV2] Node was not found (EpubExport:NodePath, PATH, ~/.local/bin): maths are written as LaTeX text");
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
            _process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) _logger.LogInformation("[EpubV2] katex: {Line}", e.Data); };
            _process.BeginErrorReadLine();
            _macroKeys.Clear();
            return true;
        }
        catch (Exception ex)
        {
            _unavailable = true;
            _logger.LogWarning(ex, "[EpubV2] Node could not start: maths are written as LaTeX text");
            return false;
        }
    }

    private void Stop(string why)
    {
        _logger.LogWarning("[EpubV2] the KaTeX process was stopped: {Why}", why);
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        _process?.Dispose();
        _process = null;
    }

    private string? FindNode()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_configuredNode)) candidates.Add(_configuredNode);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir, "node"));
        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrEmpty(home)) candidates.Add(Path.Combine(home, ".local", "bin", "node"));
        candidates.Add("/usr/local/bin/node");
        candidates.Add("/usr/bin/node");
        return candidates.FirstOrDefault(File.Exists);
    }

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
        try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        _process?.Dispose();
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
                var italic = t.Length == 1 && (string?)e.Attribute("mathvariant") is null or "italic";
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
