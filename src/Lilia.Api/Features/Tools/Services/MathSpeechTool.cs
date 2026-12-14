using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Lilia.Engines;

namespace Lilia.Api.Features.Tools.Services;

/// <summary>What the tool answers: the words and the MathML, or an HTTP status with a code and a readable message.</summary>
public sealed record MathSpeechToolAnswer(int Status, string? Speech = null, string? MathML = null, string? Code = null, string? Message = null)
{
    public bool Ok => Status == StatusCodes.Status200OK;
    public static MathSpeechToolAnswer Words(string speech, string mathml) => new(StatusCodes.Status200OK, speech, mathml);
    public static MathSpeechToolAnswer Refused(string code, string why) =>
        new(StatusCodes.Status400BadRequest, Code: code, Message: why);
    public static MathSpeechToolAnswer Unavailable(string code, string why) =>
        new(StatusCodes.Status503ServiceUnavailable, Code: code, Message: why);
}

/// <summary>
/// "Hear your formula" (13 Dec 2026, the owner's go: a free public tool on liliaeditor.com, a funnel to the accessible
/// PDF and EPUB): one LaTeX formula in, its MathML and its spoken words (ClearSpeak, English) out. Since 14 Dec 2026 MathML
/// in as well (<see cref="MathMLInput"/>: parsed safely, kept to presentation MathML, never shown to KaTeX). Nothing new under it:
/// KaTeX's MathML from the EPUB export's converter (<see cref="IEpubV2MathConverter"/>, <c>trust: false</c>, expansion
/// limits) and the words from the Speech Rule Engine pool the EPUB alttext and the PDF's <c>/Alt</c> use
/// (<see cref="IMathSpeech"/>). The formula is never stored, and never logged: an error names its kind and length only.
///
/// <para>Guards: at most <see cref="MaxChars"/> characters of LaTeX, <see cref="MaxMathMLChars"/> of MathML; file, shell and package commands refused before KaTeX sees
/// them (<see cref="Forbidden"/>; KaTeX knows none of them anyway); <c>MathSpeechTool:TimeoutSeconds</c> (5) for the
/// whole request; at most <see cref="MaxConcurrent"/> formulas at once, so the tool can't crowd out the exports sharing
/// the pools; <c>MathSpeech:Enabled=false</c> answers 503. The rate limit per address is the controller's.</para>
/// </summary>
public sealed class MathSpeechTool
{
    public const int MaxChars = 2_000;
    /// <summary>MathML's cap (14 Dec 2026): MathML is about ten times LaTeX's length for the same formula (\frac{a}{b} is
    /// 11 characters, its MathML about 110), so ten times LaTeX's; SRE's own limit is 60,000.</summary>
    public const int MaxMathMLChars = 20_000;
    public const int MaxConcurrent = 4;
    public const string Locale = "en";

    /// <summary>Commands that read or write files, run programs, load packages or reach out (links): not maths.</summary>
    internal static readonly Regex Forbidden = new(
        @"\\(input|include|includeonly|includegraphics|InputIfFileExists|IfFileExists|write18|write|immediate|openin|openout|read|readline|closein|closeout|newread|newwrite|special|directlua|latelua|ShellEscape|usepackage|RequirePackage|documentclass|catcode|csname|endcsname|jobname|href|url|htmlClass|htmlId|htmlStyle|htmlData)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // One pair of maths delimiters around the whole input, as people paste them from a .tex file.
    private static readonly (string Open, string Close)[] Delimiters = [("$$", "$$"), ("\\[", "\\]"), ("\\(", "\\)"), ("$", "$")];

    private readonly IEpubV2MathConverter _katex;
    private readonly IMathSpeech _speech;
    private readonly ILogger<MathSpeechTool> _logger;
    private readonly bool _enabled;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _gate = new(MaxConcurrent, MaxConcurrent);
    private static readonly IReadOnlyDictionary<string, string> Macros = MathMacros.ForEditor(null);

    public MathSpeechTool(IEpubV2MathConverter katex, IMathSpeech speech, ILogger<MathSpeechTool> logger, IConfiguration config)
    {
        _katex = katex;
        _speech = speech;
        _logger = logger;
        _enabled = config.GetValue<bool?>("MathSpeech:Enabled") ?? true;
        _timeout = TimeSpan.FromSeconds(Math.Clamp(config.GetValue<double?>("MathSpeechTool:TimeoutSeconds") ?? 5, 0.5, 60));
    }

    /// <summary>The words and MathML for one formula, LaTeX or MathML (<see cref="MathMLInput.Looks"/> tells them apart).</summary>
    public async Task<MathSpeechToolAnswer> HearAsync(string? latex, CancellationToken aborted)
    {
        if (!_enabled)
            return MathSpeechToolAnswer.Unavailable("disabled", "Reading formulas aloud is switched off on Lilia's server for now. Please try again later.");
        var input = latex ?? "";
        string? given = null; // the input's MathML, cleaned; null for LaTeX
        var tex = "";
        if (MathMLInput.Looks(input))
        {
            if (input.Length > MaxMathMLChars)
                return MathSpeechToolAnswer.Refused("too-long", $"This MathML is too long: at most {MaxMathMLChars:N0} characters, one formula at a time.");
            var read = MathMLInput.Read(input);
            if (read.MathML is null)
            {
                _logger.LogInformation("[MathSpeechTool] MathML of {Length} characters refused ({Code})", input.Length, read.Code);
                return MathSpeechToolAnswer.Refused(read.Code!, read.Message!);
            }
            given = read.MathML;
        }
        else
        {
            if (input.Length > MaxChars)
                return MathSpeechToolAnswer.Refused("too-long", $"This formula is too long: at most {MaxChars:N0} characters, one formula at a time.");
            tex = Unwrap(input);
            if (tex.Length == 0) return MathSpeechToolAnswer.Refused("empty", "Paste a LaTeX formula or MathML first, for example \\frac{a}{b}.");
            if (Forbidden.Match(tex) is { Success: true } bad)
                return MathSpeechToolAnswer.Refused("not-allowed", $"This formula couldn't be read: {bad.Value} isn't allowed here. Paste the formula itself, without file or package commands.");
        }
        if (!_speech.Available)
            return MathSpeechToolAnswer.Unavailable("unavailable", "The service is busy, try again in a moment.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        timeout.CancelAfter(_timeout);
        var entered = false;
        try
        {
            entered = await _gate.WaitAsync(_timeout, timeout.Token);
            if (!entered) return Busy("queue");
            var (mathml, error) = given is not null ? (given, null) : await _katex.ToMathMLOrErrorAsync(tex, display: true, Macros, timeout.Token);
            if (mathml is null)
            {
                if (error is null) return Busy("katex");
                _logger.LogInformation("[MathSpeechTool] a formula of {Length} characters couldn't be read by KaTeX", tex.Length);
                return MathSpeechToolAnswer.Refused("invalid-latex", InvalidMessage(error));
            }
            mathml = BareOperatorNames(mathml);
            var spoken = await _speech.SpeakAsync(mathml, Locale, timeout.Token);
            if (spoken.Failed) return Busy("speech");
            if (spoken.Text is not { Length: > 0 } words)
                return MathSpeechToolAnswer.Refused("unspeakable", "This formula couldn't be read: it has nothing that can be said in words.");
            return MathSpeechToolAnswer.Words(words, WithWords(mathml, words));
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            return Busy("timeout");
        }
        finally
        {
            if (entered) _gate.Release();
        }
    }

    private MathSpeechToolAnswer Busy(string why)
    {
        _logger.LogWarning("[MathSpeechTool] no answer ({Why})", why);
        return MathSpeechToolAnswer.Unavailable("busy", "The service is busy, try again in a moment.");
    }

    /// <summary>
    /// The input without surrounding whitespace, one pair of maths delimiters ($…$, $$…$$, \[…\], \(…\)), then one
    /// outer <c>equation</c>, <c>equation*</c> or <c>displaymath</c> with its <c>\label{…}</c>, <c>\nonumber</c> and
    /// <c>\notag</c> (14 Dec 2026, Mohammed's test: KaTeX draws a numbered equation as a one-row table, which SRE read as
    /// "1 lines Line 1: blank E equals m c squared blank blank"; KaTeX doesn't know <c>\label</c> at all). align and gather
    /// stay: they are several lines, and their words say so (KaTeX has no multline: its 400 says so).
    /// </summary>
    internal static string Unwrap(string latex)
    {
        var t = latex.Trim();
        foreach (var (open, close) in Delimiters)
        {
            if (t.Length >= open.Length + close.Length && t.StartsWith(open, StringComparison.Ordinal) && t.EndsWith(close, StringComparison.Ordinal))
            {
                t = t[open.Length..^close.Length].Trim();
                break;
            }
        }
        if (SingleEquation.Match(t) is { Success: true } eq && !eq.Groups["body"].Value.Contains(@"\end{" + eq.Groups["env"].Value + "}", StringComparison.Ordinal))
            t = NumberingCommands.Replace(eq.Groups["body"].Value, " ").Trim();
        return t;
    }

    // One equation, equation* or displaymath around the whole formula (a second one inside is checked by Unwrap).
    private static readonly Regex SingleEquation = new(
        @"^\\begin\s*\{(?<env>equation\*?|displaymath)\}(?<body>.*)\\end\s*\{\k<env>\}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    // What numbers or names an equation, not part of the maths: \label{eq:1}, \nonumber, \notag.
    private static readonly Regex NumberingCommands = new(
        @"\\label\s*\{[^{}]*\}|\\(?:nonumber|notag)(?![A-Za-z])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The 400's message for a formula KaTeX refused: for the common mistakes a plain sentence first (14 Dec 2026, for
    /// people who don't read LaTeX errors), then KaTeX's own reason for those who do.
    /// </summary>
    internal static string InvalidMessage(string error) =>
        Plain(error) is { } plain
            ? $"This formula couldn't be read. {plain} Details: {Readable(error)}"
            : "This formula couldn't be read: " + Readable(error);

    // KaTeX 0.16's messages for the usual slips, and the words for them. Anything else keeps KaTeX's reason alone.
    private static readonly (Regex Error, Func<Match, string> Say)[] PlainReasons =
    [
        (new(@"(Expected '\}', got 'EOF'|expected '\}' at end of input)"), _ => "A { has no matching }."),
        (new(@"Expected 'EOF', got '\}'"), _ => "A } has no matching {."),
        (new(@"Expected '\\right', got 'EOF'"), _ => @"A \left has no matching \right."),
        (new(@"Expected 'EOF', got '\\right'"), _ => @"A \right has no matching \left."),
        (new(@"Expected & or \\\\ or \\cr or \\end at end of input"), _ => @"A \begin{…} has no matching \end{…}."),
        (new(@"Expected 'EOF', got '\\end'"), _ => @"An \end{…} has no matching \begin{…}."),
        (new(@"Mismatch: (\\begin\{[^}]*\}) matched by (\\end\{[^}]*\})"), m => $"{m.Groups[1].Value} is closed by {m.Groups[2].Value}: the names must match."),
        (new(@"Expected group after '([\^_])'"), m => $"A {m.Groups[1].Value} has nothing after it."),
        (new(@"Double (subscript|superscript)"), m => m.Groups[1].Value == "subscript"
            ? "Two _ in a row need braces: write a_{12}, or {a_1}_2."
            : "Two ^ in a row need braces: write {a^2}^3."),
        (new(@"Expected 'EOF', got '&'"), _ => @"An & works only inside a matrix or table, such as \begin{pmatrix} … \end{pmatrix}."),
        (new(@"Undefined control sequence: (\\[A-Za-z]+)"), m => $"{m.Groups[1].Value} isn't a command this tool knows."),
        (new(@"No such environment: ([A-Za-z]+\*?)"), m => $"The {m.Groups[1].Value} environment isn't one this tool knows."),
    ];

    /// <summary>A plain sentence for a common KaTeX error, or null.</summary>
    internal static string? Plain(string error)
    {
        foreach (var (pattern, say) in PlainReasons)
            if (pattern.Match(error) is { Success: true } m) return say(m);
        return null;
    }

    /// <summary>KaTeX's message for a person: without its "KaTeX parse error:" prefix, on one line, ending with a full stop.</summary>
    internal static string Readable(string error)
    {
        var text = Regex.Replace(error, @"^\s*(KaTeX )?parse error:\s*", "", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        if (text.Length > 300) text = text[..300] + "…";
        if (text.Length > 0) text = char.ToLowerInvariant(text[0]) + text[1..];
        return text.EndsWith('.') || text.EndsWith('…') ? text : text + ".";
    }

    // Operator names KaTeX writes as <mi>name</mi><mo>U+2061</mo> in an mrow (\lim, \max, \det …; \limsup is "lim sup").
    private static readonly HashSet<string> OperatorNames = new(StringComparer.Ordinal)
        { "lim", "max", "min", "sup", "inf", "lim sup", "lim inf", "liminf", "limsup", "det", "gcd", "Pr" };
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.Compiled); // KaTeX's "lim sup" has a thin space (U+2009)
    private static readonly HashSet<string> Scripted = new(StringComparer.Ordinal) { "munder", "munderover", "msub", "msubsup" };
    // Parents whose children have places (base, script, numerator…): an extra child there would change the maths.
    private static readonly HashSet<string> Positional = new(StringComparer.Ordinal)
        { "msub", "msup", "msubsup", "munder", "mover", "munderover", "mfrac", "mroot", "mmultiscripts", "semantics" };

    /// <summary>
    /// KaTeX's <c>\lim_{x \to 0}</c> is <c>&lt;munder&gt;&lt;mrow&gt;&lt;mi&gt;lim&lt;/mi&gt;&lt;mo&gt;U+2061&lt;/mo&gt;&lt;/mrow&gt;…&lt;/munder&gt;</c>.
    /// The function application inside the base hides the operator from NVDA with MathCAT: "quantity lim of with x right
    /// arrow 0 below …" (Mohammed, 14 Dec 2026). Here the base becomes the bare
    /// <c>&lt;mi&gt;lim&lt;/mi&gt;</c> and the U+2061 follows the munder (in a new mrow when the munder holds a place in its
    /// parent), for munder, munderover, msub and msubsup over <see cref="OperatorNames"/>. Only this tool's MathML: the
    /// exports' shared <c>EpubV2Math.Clean</c> is unchanged for now. SRE 4.1.6's ClearSpeak says the same words either way
    /// ("lim over x right arrow 0 of …", checked with bare mi and mo bases, 14 Dec 2026): this is for the MathML the
    /// person copies and their screen reader reads.
    /// </summary>
    internal static string BareOperatorNames(string mathml)
    {
        XElement root;
        try { root = XElement.Parse(mathml, LoadOptions.PreserveWhitespace); }
        catch (XmlException) { return mathml; }
        var changed = false;
        foreach (var scripted in root.Descendants().Where(e => Scripted.Contains(e.Name.LocalName)).ToList())
        {
            if (scripted.Elements().FirstOrDefault() is not { } baseRow || baseRow.Name.LocalName != "mrow") continue;
            var parts = baseRow.Elements().ToList();
            if (parts.Count != 2 || parts[0].Name.LocalName != "mi" || !OperatorNames.Contains(Spaces.Replace(parts[0].Value.Trim(), " "))
                || parts[1].Name.LocalName != "mo" || parts[1].Value.Trim() != "\u2061") continue;
            var name = parts[0];
            var apply = parts[1];
            name.Remove();
            apply.Remove();
            baseRow.ReplaceWith(name);
            if (scripted.Parent is { } parent && !Positional.Contains(parent.Name.LocalName))
            {
                scripted.AddAfterSelf(apply);
            }
            else if (scripted.Parent is not null)
            {
                var row = new XElement(scripted.Name.Namespace + "mrow");
                scripted.AddBeforeSelf(row);
                scripted.Remove();
                row.Add(scripted, apply);
            }
            changed = true;
        }
        return changed ? root.ToString(SaveOptions.DisableFormatting) : mathml;
    }

    /// <summary>The <c>&lt;math&gt;</c> with the words as its <c>alttext</c> (KaTeX's carries the LaTeX; the LaTeX stays as
    /// its <c>annotation</c>), so a page that pastes it gives screen readers the words.</summary>
    internal static string WithWords(string mathml, string words)
    {
        try
        {
            var root = XElement.Parse(mathml);
            root.SetAttributeValue("alttext", words);
            return root.ToString(SaveOptions.DisableFormatting);
        }
        catch (XmlException)
        {
            return mathml;
        }
    }
}
