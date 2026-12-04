using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// The document's own definitions a picture needs, and only those (EPUB v2 export, 4 Dec 2026).
///
/// <para><b>Why:</b> the tester's Gutenberg book (Calculus Made Easy) writes 107 of its displays in its own environments
/// (<c>DPalign*</c>, <c>DPgather*</c>), defined in its 526-line preamble with <c>\makeatletter</c> internals. The raw-LaTeX
/// picture was compiled with the whole custom preamble, which doesn't stand alone (stray text left by the import,
/// <c>\hypersetup</c>, <c>\ifthenelse</c> page setup: "Missing \begin{document}"), then without it ("Environment
/// DPalign* undefined"): two failed compiles each, and no picture.</para>
///
/// <para><b>What:</b> the preamble is read as a list of statements (<c>\newcommand</c>, <c>\renewcommand</c>,
/// <c>\providecommand</c>, <c>\DeclareMathOperator</c>, <c>\newenvironment</c>, <c>\def</c>, <c>\let</c>, <c>\newif</c>, the
/// registers, counters, booleans and lengths, <c>\newcolumntype</c>, colours, theorems, <c>\usepackage</c>), each with the
/// names it defines and the names it uses. A picture gets the statements defining what its source uses, then what those
/// use, and so on, in the preamble's order, each inside <c>\makeatletter</c> when it was. Everything else (text, page
/// setup, conditionals at the top level) is left out. A statement is written so it can't fail on a name the picture's
/// packages already have (a <c>\newcommand</c> becomes <c>\providecommand</c> then <c>\renewcommand</c>).</para>
/// </summary>
public sealed class EpubV2PicturePreamble
{
    /// <summary>One statement: its text as written, how it is written for a picture, the names it defines and uses.</summary>
    public sealed record Statement(int Order, string Text, string Output, bool AtLetter, IReadOnlySet<string> Defines, IReadOnlySet<string> Uses, bool Always);

    private static readonly HashSet<string> CommandDefiners = new(StringComparer.Ordinal) { "newcommand", "renewcommand", "providecommand", "DeclareRobustCommand" };
    private static readonly HashSet<string> DocumentCommands = new(StringComparer.Ordinal)
        { "NewDocumentCommand", "RenewDocumentCommand", "ProvideDocumentCommand", "DeclareDocumentCommand" };
    private static readonly HashSet<string> DocumentEnvironments = new(StringComparer.Ordinal)
        { "NewDocumentEnvironment", "RenewDocumentEnvironment", "ProvideDocumentEnvironment", "DeclareDocumentEnvironment" };
    private static readonly HashSet<string> Defs = new(StringComparer.Ordinal) { "def", "gdef", "edef", "xdef" };
    private static readonly HashSet<string> Prefixes = new(StringComparer.Ordinal) { "long", "global", "protected", "outer" };
    private static readonly HashSet<string> Registers = new(StringComparer.Ordinal)
        { "newcount", "newdimen", "newskip", "newmuskip", "newtoks", "newbox", "newlength", "newsavebox" };
    private static readonly HashSet<string> Setters = new(StringComparer.Ordinal)
        { "setlength", "addtolength", "setcounter", "addtocounter", "setboolean", "settowidth", "settoheight", "settodepth" };

    /// <summary>Lengths that change how a table or array is drawn though its source never names them: always set.</summary>
    private static readonly HashSet<string> LayoutLengths = new(StringComparer.Ordinal)
        { @"\arraycolsep", @"\tabcolsep", @"\jot", @"\arraystretch", @"\arrayrulewidth", @"\doublerulesep", @"\extrarowheight", @"\fboxsep", @"\fboxrule" };

    private readonly List<Statement> _statements;
    private readonly Dictionary<string, List<Statement>> _definers = new(StringComparer.Ordinal);

    private EpubV2PicturePreamble(List<Statement> statements)
    {
        _statements = statements;
        foreach (var s in statements)
            foreach (var name in s.Defines)
            {
                if (!_definers.TryGetValue(name, out var list)) _definers[name] = list = new List<Statement>();
                list.Add(s);
            }
    }

    public IReadOnlyList<Statement> Statements => _statements;

    /// <summary>The statements the sources need (their closure), in the preamble's order.</summary>
    public IReadOnlyList<Statement> Needed(IEnumerable<string> sources)
    {
        var chosen = new HashSet<Statement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        void Want(IEnumerable<string> names)
        {
            foreach (var n in names)
                if (seen.Add(n)) queue.Enqueue(n);
        }
        void Take(Statement s)
        {
            if (chosen.Add(s)) Want(s.Uses);
        }
        foreach (var source in sources) Want(Names(source, atLetter: false));
        foreach (var s in _statements.Where(s => s.Always)) Take(s);
        while (queue.Count > 0)
            if (_definers.TryGetValue(queue.Dequeue(), out var list))
                foreach (var s in list) Take(s);
        return _statements.Where(chosen.Contains).ToList();
    }

    /// <summary>The definitions the sources need, ready for the picture's preamble.</summary>
    public string For(IEnumerable<string> sources) => Write(Needed(sources));

    /// <summary>The statements as written for a picture, with <c>\makeatletter</c> around those that had it.</summary>
    public static string Write(IEnumerable<Statement> statements)
    {
        var sb = new StringBuilder();
        var at = false;
        foreach (var s in statements)
        {
            if (s.AtLetter != at)
            {
                sb.Append(s.AtLetter ? @"\makeatletter" : @"\makeatother").Append('\n');
                at = s.AtLetter;
            }
            sb.Append(s.Output).Append('\n');
        }
        if (at) sb.Append(@"\makeatother").Append('\n');
        return sb.ToString();
    }

    private static readonly Regex CsLetters = new(@"\\([A-Za-z]+)\*?", RegexOptions.Compiled);
    private static readonly Regex CsAtLetters = new(@"\\([A-Za-z@]+)\*?", RegexOptions.Compiled);
    private static readonly Regex Environments = new(@"\\(?:begin|end)\s*\{([^{}\\]+)\}", RegexOptions.Compiled);
    private static readonly Regex Words = new(@"\{([A-Za-z@*]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// The names a piece of LaTeX uses: its control sequences (<c>\name</c>), its environments (<c>env:name</c>) and every
    /// word in braces (<c>name:word</c>, for counters and booleans, which are named, not called).
    /// </summary>
    internal static IEnumerable<string> Names(string text, bool atLetter)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in (atLetter ? CsAtLetters : CsLetters).Matches(text)) names.Add("\\" + m.Groups[1].Value);
        foreach (Match m in Environments.Matches(text)) names.Add("env:" + m.Groups[1].Value.Trim());
        foreach (Match m in Words.Matches(text)) names.Add("name:" + m.Groups[1].Value);
        return names;
    }

    // ── Reading the preamble ────────────────────────────────────────────

    public static EpubV2PicturePreamble Parse(string? preamble)
    {
        var statements = new List<Statement>();
        if (string.IsNullOrWhiteSpace(preamble)) return new EpubV2PicturePreamble(statements);
        var s = preamble.Replace("\r\n", "\n");
        var r = new PreambleReader(s);
        var atLetter = false;
        var p = 0;
        int? prefixStart = null;
        while (p < s.Length)
        {
            var c = s[p];
            if (c == '%') { p = r.EndOfLine(p); continue; }
            if (c == '{')
            {
                // A group at the top level (\ifthenelse's branches, stray braces) is skipped whole; one never closed ends the reading.
                try { p = r.Group(p, atLetter); }
                catch (ArgumentOutOfRangeException) { break; }
                prefixStart = null;
                continue;
            }
            if (c != '\\') { p++; if (!char.IsWhiteSpace(c)) prefixStart = null; continue; }
            var (name, after) = r.ControlSequence(p, atLetter);
            if (name == "makeatletter") { atLetter = true; p = after; prefixStart = null; continue; }
            if (name == "makeatother") { atLetter = false; p = after; prefixStart = null; continue; }
            if (Prefixes.Contains(name)) { prefixStart ??= p; p = after; continue; }
            var start = prefixStart ?? p;
            prefixStart = null;
            Statement? statement = null;
            int end;
            try
            {
                (statement, end) = Read(r, s, name, start, after, atLetter, statements.Count);
            }
            catch (ArgumentOutOfRangeException)
            {
                // A statement cut short by the end of the preamble: nothing more to read.
                break;
            }
            if (statement is not null) statements.Add(statement);
            p = Math.Max(end, after);
        }
        return new EpubV2PicturePreamble(statements);
    }

    /// <summary>The statement starting with <paramref name="name"/> (null when it isn't one), and where reading goes on.</summary>
    private static (Statement? Statement, int End) Read(PreambleReader r, string s, string name, int start, int after, bool at, int order)
    {
        var p = after;
        Statement Make(int end, string output, IEnumerable<string> defines, bool always = false)
        {
            var text = s[start..end];
            return new Statement(order, text, output, at, defines.ToHashSet(StringComparer.Ordinal), Names(text, at).ToHashSet(StringComparer.Ordinal), always);
        }

        if (CommandDefiners.Contains(name))
        {
            r.Star(ref p);
            var (cmd, q) = r.Argument(p, at);
            var target = Inner(s, cmd, q);
            p = r.Optional(q) ?? q;
            p = r.Optional(p) ?? p;
            var (_, end) = r.Argument(p, at);
            var text = s[start..end];
            if (!IsCommand(target)) return (null, end);
            var output = name switch
            {
                "newcommand" => $@"\providecommand{{{target}}}{{}}" + ReplaceFirst(text, @"\newcommand", @"\renewcommand"),
                "renewcommand" => $@"\providecommand{{{target}}}{{}}" + text,
                _ => text,
            };
            var always = LayoutLengths.Contains(target);
            return (Make(end, output, new[] { target }, always), end);
        }
        if (name == "DeclareMathOperator")
        {
            var star = r.Star(ref p);
            var (cmd, q) = r.Argument(p, at);
            var target = Inner(s, cmd, q);
            var (bodyStart, end) = r.Argument(q, at);
            if (!IsCommand(target)) return (null, end);
            var body = s[bodyStart..end].Trim();
            if (!body.StartsWith('{')) body = "{" + body + "}";
            var output = $@"\providecommand{{{target}}}{{}}\renewcommand{{{target}}}{{\operatorname{(star ? "*" : "")}{body}}}";
            return (Make(end, output, new[] { target }), end);
        }
        if (name is "newenvironment" or "renewenvironment")
        {
            r.Star(ref p);
            var (envStart, q) = r.Argument(p, at);
            var env = Inner(s, envStart, q);
            q = r.Optional(q) ?? q;
            q = r.Optional(q) ?? q;
            var (_, q2) = r.Argument(q, at);
            var (_, end) = r.Argument(q2, at);
            if (!IsEnvironment(env)) return (null, end);
            var text = s[start..end];
            var output = $@"\ifcsname {env}\endcsname\else\newenvironment{{{env}}}{{}}{{}}\fi" +
                (name == "newenvironment" ? ReplaceFirst(text, @"\newenvironment", @"\renewenvironment") : text);
            return (Make(end, output, new[] { "env:" + env, "\\" + env, @"\end" + env }), end);
        }
        if (DocumentCommands.Contains(name))
        {
            var (cmd, q) = r.Argument(p, at);
            var target = Inner(s, cmd, q);
            var (_, q2) = r.Argument(q, at);
            var (_, end) = r.Argument(q2, at);
            if (!IsCommand(target)) return (null, end);
            var text = s[start..end];
            var output = name == "ProvideDocumentCommand" ? text : ReplaceFirst(text, "\\" + name, @"\DeclareDocumentCommand");
            return (Make(end, output, new[] { target }), end);
        }
        if (DocumentEnvironments.Contains(name))
        {
            var (envStart, q) = r.Argument(p, at);
            var env = Inner(s, envStart, q);
            var (_, q2) = r.Argument(q, at);
            var (_, q3) = r.Argument(q2, at);
            var (_, end) = r.Argument(q3, at);
            if (!IsEnvironment(env)) return (null, end);
            var text = s[start..end];
            var output = name == "ProvideDocumentEnvironment" ? text : ReplaceFirst(text, "\\" + name, @"\DeclareDocumentEnvironment");
            return (Make(end, output, new[] { "env:" + env, "\\" + env, @"\end" + env }), end);
        }
        if (Defs.Contains(name))
        {
            p = r.SkipSpace(p);
            if (p >= s.Length || s[p] != '\\') return (null, p);
            var (target, q) = r.ControlSequence(p, at);
            // The parameter text runs to the body's brace.
            while (q < s.Length && s[q] != '{')
            {
                if (s[q] == '%') q = r.EndOfLine(q);
                else if (s[q] == '\\') q = r.ControlSequence(q, at).After;
                else q++;
            }
            if (q >= s.Length) return (null, q);
            var end = r.Group(q, at);
            return (Make(end, s[start..end], new[] { "\\" + target }), end);
        }
        if (name == "let")
        {
            p = r.SkipSpace(p);
            if (p >= s.Length || s[p] != '\\') return (null, p);
            var (target, q) = r.ControlSequence(p, at);
            q = r.SkipSpace(q);
            if (q < s.Length && s[q] == '=') q = r.SkipSpace(q + 1);
            if (q >= s.Length) return (null, q);
            var end = s[q] == '\\' ? r.ControlSequence(q, at).After : q + 1;
            return (Make(end, s[start..end], new[] { "\\" + target }), end);
        }
        if (Registers.Contains(name))
        {
            var (argStart, end) = r.Argument(p, at);
            var target = Inner(s, argStart, end);
            if (!IsCommand(target)) return (null, end);
            var text = s[start..end];
            // LaTeX's \newlength and \newsavebox refuse a name that exists; TeX's registers don't mind.
            var output = name is "newlength" or "newsavebox" ? $@"\ifdefined{target}\else {text}\fi" : text;
            return (Make(end, output, new[] { target }), end);
        }
        if (name == "newif")
        {
            p = r.SkipSpace(p);
            if (p >= s.Length || s[p] != '\\') return (null, p);
            var (target, end) = r.ControlSequence(p, at);
            if (!target.StartsWith("if", StringComparison.Ordinal) || target.Length < 3) return (null, end);
            var stem = target[2..];
            return (Make(end, s[start..end], new[] { "\\" + target, $@"\{stem}true", $@"\{stem}false" }), end);
        }
        if (name is "newcounter")
        {
            var (argStart, q) = r.Argument(p, at);
            var counter = Inner(s, argStart, q);
            var end = r.Optional(q) ?? q;
            if (!Regex.IsMatch(counter, @"^[A-Za-z@]+$")) return (null, end);
            var text = s[start..end];
            return (Make(end, $@"\ifcsname c@{counter}\endcsname\else {text}\fi", new[] { "name:" + counter, $@"\the{counter}", $@"\c@{counter}" }), end);
        }
        if (name is "newboolean" or "provideboolean")
        {
            var (argStart, end) = r.Argument(p, at);
            var flag = Inner(s, argStart, end);
            if (!Regex.IsMatch(flag, @"^[A-Za-z@]+$")) return (null, end);
            var text = s[start..end];
            return (Make(end, $@"\ifcsname if{flag}\endcsname\else {text}\fi", new[] { "name:" + flag }), end);
        }
        if (Setters.Contains(name))
        {
            var (argStart, q) = r.Argument(p, at);
            var target = Inner(s, argStart, q);
            var (_, end) = r.Argument(q, at);
            var key = target.StartsWith('\\') ? target : "name:" + target;
            return (Make(end, s[start..end], new[] { key }, LayoutLengths.Contains(target)), end);
        }
        if (name == "newcolumntype")
        {
            var (_, q) = r.Argument(p, at);
            q = r.Optional(q) ?? q;
            var (_, end) = r.Argument(q, at);
            var text = s[start..end];
            return (Make(end, $@"\ifdefined\newcolumntype {text}\fi", Array.Empty<string>(), always: true), end);
        }
        if (name is "definecolor" or "colorlet" or "newunicodechar" or "DeclareUnicodeCharacter")
        {
            var q = r.Optional(p) ?? p;
            var count = name switch { "definecolor" => 3, _ => 2 };
            var end = q;
            for (var i = 0; i < count; i++) end = r.Argument(end, at).End;
            var text = s[start..end];
            var output = name is "definecolor" or "colorlet" ? $@"\ifdefined\{name} {text}\fi" : text;
            return (Make(end, output, Array.Empty<string>(), always: true), end);
        }
        if (name == "newtheorem")
        {
            r.Star(ref p);
            var (envStart, q) = r.Argument(p, at);
            var env = Inner(s, envStart, q);
            q = r.Optional(q) ?? q;
            var (_, q2) = r.Argument(q, at);
            var end = r.Optional(q2) ?? q2;
            if (!IsEnvironment(env)) return (null, end);
            var text = s[start..end];
            return (Make(end, $@"\ifcsname {env}\endcsname\else {text}\fi", new[] { "env:" + env }), end);
        }
        if (name is "usepackage" or "RequirePackage")
        {
            var q = r.Optional(p);
            var options = q is null ? null : s[(r.SkipSpace(p) + 1)..(q.Value - 1)];
            q ??= p;
            var (namesStart, end) = r.Argument(q.Value, at);
            end = r.Optional(end) ?? end;
            var lines = new StringBuilder();
            foreach (var package in Inner(s, namesStart, r.Argument(q.Value, at).End).Split(',').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                if (Lilia.Api.Services.TikzFigureService.NotForPictures(package)) continue;
                if (!Regex.IsMatch(package, @"^[A-Za-z0-9\-_.]+$")) continue;
                var load = string.IsNullOrWhiteSpace(options) ? $@"\usepackage{{{package}}}" : $@"\usepackage[{options}]{{{package}}}";
                lines.Append($@"\IfFileExists{{{package}.sty}}{{{load}}}{{}}");
            }
            if (lines.Length == 0) return (null, end);
            return (Make(end, lines.ToString(), Array.Empty<string>(), always: true) with { Uses = new HashSet<string>() }, end);
        }
        return (null, after);
    }

    private static bool IsCommand(string name) => Regex.IsMatch(name, @"^\\(?:[A-Za-z@]+|[^A-Za-z@\s])$");
    private static bool IsEnvironment(string name) => Regex.IsMatch(name, @"^[A-Za-z@*]+$");

    /// <summary>An argument's text without its braces, trimmed.</summary>
    private static string Inner(string s, int start, int end)
    {
        var t = s[start..end].Trim();
        if (t.Length >= 2 && t[0] == '{' && t[^1] == '}') t = t[1..^1].Trim();
        return t;
    }

    private static string ReplaceFirst(string text, string what, string with)
    {
        var at = text.IndexOf(what, StringComparison.Ordinal);
        return at < 0 ? text : text[..at] + with + text[(at + what.Length)..];
    }

    /// <summary>TeX's reading of the preamble's structure: control sequences, groups, arguments, comments.</summary>
    private sealed class PreambleReader
    {
        private readonly string _s;
        public PreambleReader(string s) => _s = s;

        public int EndOfLine(int p)
        {
            var nl = _s.IndexOf('\n', p);
            return nl < 0 ? _s.Length : nl + 1;
        }

        public (string Name, int After) ControlSequence(int p, bool at)
        {
            var q = p + 1;
            if (q >= _s.Length) return ("", q);
            if (char.IsAsciiLetter(_s[q]) || (at && _s[q] == '@'))
            {
                while (q < _s.Length && (char.IsAsciiLetter(_s[q]) || (at && _s[q] == '@'))) q++;
                return (_s[(p + 1)..q], q);
            }
            return (_s[q].ToString(), q + 1);
        }

        public int SkipSpace(int p)
        {
            while (p < _s.Length)
            {
                if (char.IsWhiteSpace(_s[p])) p++;
                else if (_s[p] == '%') p = EndOfLine(p);
                else break;
            }
            return p;
        }

        /// <summary>From a <c>{</c> to just after its <c>}</c>.</summary>
        public int Group(int p, bool at)
        {
            var depth = 0;
            for (var q = p; q < _s.Length; q++)
            {
                var c = _s[q];
                if (c == '\\') { q++; continue; }
                if (c == '%') { q = EndOfLine(q) - 1; continue; }
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return q + 1;
            }
            throw new ArgumentOutOfRangeException(nameof(p), "a group that isn't closed");
        }

        /// <summary>One argument: a group, a control sequence or a character. Returns where it starts and ends.</summary>
        public (int Start, int End) Argument(int p, bool at)
        {
            p = SkipSpace(p);
            if (p >= _s.Length) throw new ArgumentOutOfRangeException(nameof(p), "an argument past the end");
            if (_s[p] == '{') return (p, Group(p, at));
            if (_s[p] == '\\') return (p, ControlSequence(p, at).After);
            return (p, p + 1);
        }

        /// <summary>An optional <c>[…]</c> argument: just after it, or null when there is none.</summary>
        public int? Optional(int p)
        {
            var q = SkipSpace(p);
            if (q >= _s.Length || _s[q] != '[') return null;
            var depth = 0;
            for (var i = q + 1; i < _s.Length; i++)
            {
                var c = _s[i];
                if (c == '\\') { i++; continue; }
                if (c == '{') depth++;
                else if (c == '}') depth--;
                else if (c == ']' && depth == 0) return i + 1;
            }
            throw new ArgumentOutOfRangeException(nameof(p), "an optional argument that isn't closed");
        }

        public bool Star(ref int p)
        {
            var q = SkipSpace(p);
            if (q < _s.Length && _s[q] == '*') { p = q + 1; return true; }
            return false;
        }
    }
}
