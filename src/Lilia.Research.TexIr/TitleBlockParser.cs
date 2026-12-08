using System.Text.RegularExpressions;

namespace Lilia.Research.TexIr;

// Launch-bot #318 (8 Dec 2026): reads a .tex source into raw spans and title-block elements. It never fails and never
// drops a character: what it can't be sure of stays raw. TeX source is also a program (catcodes, macros, conditionals),
// so a title command is only read as structure when nothing around it can change what it means. Otherwise it stays raw
// and a finding says why; that finding refuses edits of the command, with a clear message, instead of guessing.
internal sealed partial class TitleBlockParser
{
    // The commands read as structure. \titlepage is beamer's \maketitle (see IsTitleCommand).
    private static readonly HashSet<string> NoArgCommands = ["maketitle", "titlepage"];
    private static readonly HashSet<string> CoreCommands = ["title", "author", "date"];

    // Their neighbours in the title block (amsart, revtex, beamer, elsarticle): read the same way, never edited yet.
    private static readonly HashSet<string> ExtraCommands =
    [
        "subtitle", "institute", "affiliation", "altaffiliation", "address", "curraddr", "email", "urladdr",
        "homepage", "thanks", "preprint", "collaboration",
    ];

    private static readonly HashSet<string> SeparatorNames = ["and", "And", "AND"];

    private static readonly HashSet<string> DefCommands = ["def", "gdef", "edef", "xdef"];

    private static readonly HashSet<string> NewCommandCommands =
    [
        "newcommand", "renewcommand", "providecommand", "DeclareRobustCommand", "newrobustcmd", "renewrobustcmd",
        "providerobustcmd",
    ];

    private static readonly HashSet<string> XparseCommands =
    [
        "NewDocumentCommand", "RenewDocumentCommand", "ProvideDocumentCommand", "DeclareDocumentCommand",
        "NewExpandableDocumentCommand", "RenewExpandableDocumentCommand", "ProvideExpandableDocumentCommand",
        "DeclareExpandableDocumentCommand",
    ];

    private static readonly HashSet<string> EnvironmentCommands = ["newenvironment", "renewenvironment"];

    // \providecommand defines a command only if it doesn't exist yet. The kernel defines these before \documentclass, so
    // providing one does nothing (Lilia's own exports carry \providecommand{\thanks}[1]{\footnote{#1}}, 8 Dec 2026).
    private static readonly HashSet<string> ProvideCommands =
        ["providecommand", "providerobustcmd", "ProvideDocumentCommand", "ProvideExpandableDocumentCommand"];

    private static readonly HashSet<string> KernelCommands = ["title", "author", "date", "thanks", "and"];

    private static readonly HashSet<string> XparseEnvironmentCommands =
        ["NewDocumentEnvironment", "RenewDocumentEnvironment", "ProvideDocumentEnvironment", "DeclareDocumentEnvironment"];

    // Redefining one of these changes what the title block means.
    private static readonly Dictionary<string, string[]> RedefinitionBlocks = new()
    {
        ["title"] = ["title"], ["author"] = ["author"], ["date"] = ["date"],
        ["and"] = ["author"], ["And"] = ["author"], ["AND"] = ["author"], ["thanks"] = ["author"],
        ["@title"] = ["title"], ["@author"] = ["author"], ["@date"] = ["date"],
    };

    private static readonly HashSet<string> VerbatimEnvironments =
    [
        "verbatim", "verbatim*", "Verbatim", "Verbatim*", "BVerbatim", "LVerbatim", "lstlisting", "minted", "comment",
        "filecontents", "filecontents*", "spverbatim",
    ];

    // Lower-case \if… names that are macros with arguments (ifthen, etoolbox), not TeX conditionals ending in \fi.
    private static readonly HashSet<string> IfMacros =
    [
        "ifthenelse", "iftoggle", "ifbool", "ifstrequal", "ifstrempty", "ifblank", "ifdefempty", "ifcsdef", "ifcsundef",
        "ifdef", "ifundef", "ifboolexpr", "ifnumcomp", "ifdimcomp", "ifdefstring", "ifcsstring", "ifdefmacro",
        "ifcsmacro", "ifnumequal", "ifnumgreater", "ifnumless", "ifcstrue", "ifcsfalse", "ifdeftoggle", "iflanguage",
        "iff", // the maths arrow ⟺, not a conditional
    ];

    private static readonly HashSet<string> InputCommands = ["input", "include", "subfile", "import", "subimport"];

    private readonly string _s;
    private readonly int[] _lineStarts;
    private readonly List<BodyPart> _body = [];
    private readonly List<TitleElement> _elements = [];
    private readonly List<Finding> _findings = [];
    private readonly Stack<(string Name, int Line)> _conditionals = new();
    private readonly List<string> _inputs = [];
    private readonly HashSet<string> _titlePrinters = [];
    private int _rawStart;

    private TitleBlockParser(string source)
    {
        _s = source;
        var starts = new List<int> { 0 };
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] == '\n') starts.Add(i + 1);
        }
        _lineStarts = starts.ToArray();
    }

    internal sealed record Result(
        List<BodyPart> Body,
        List<TitleElement> Elements,
        List<Finding> Findings,
        string? DocumentClass,
        int? BeginDocument,
        IReadOnlyList<string> Inputs,
        IReadOnlySet<string> TitlePrinters);

    private string? _documentClass;
    private int? _beginDocument;

    public static Result Parse(string source)
    {
        var parser = new TitleBlockParser(source);
        parser.Run();
        return new Result(parser._body, parser._elements, parser._findings, parser._documentClass, parser._beginDocument,
            parser._inputs, parser._titlePrinters);
    }

    private int N => _s.Length;

    private void Run()
    {
        var i = 0;
        while (i < N)
        {
            var c = _s[i];
            if (c == '%')
            {
                i = LineEnd(i);
                continue;
            }
            if (c != '\\')
            {
                i++;
                continue;
            }

            var (name, end) = ReadCs(_s, i);
            if (name.Length == 0)
            {
                i = end;
                continue;
            }

            if (name is "verb" or "lstinline")
            {
                i = SkipInlineVerbatim(end);
            }
            else if (name == "begin")
            {
                i = OnBegin(i, end);
            }
            else if (name == "end" && GroupTextAt(end) == "document")
            {
                // TeX stops reading at \end{document}: what follows is not the document.
                break;
            }
            else if (name is "catcode" or "ExplSyntaxOn")
            {
                OnCatcodeChange(i, name);
                break;
            }
            else if (name == "documentclass")
            {
                _documentClass = ReadDocumentClass(end);
                i = end;
            }
            else if (InputCommands.Contains(name))
            {
                _inputs.Add(GroupTextAt(end) ?? name);
                i = end;
            }
            else if (name == "makecvtitle")
            {
                // moderncv prints \title (its subtitle line) here, with no \maketitle in the file.
                _titlePrinters.Add(name);
                i = end;
            }
            else if (name == "csname")
            {
                i = OnCsname(i, end);
            }
            else if (name == "expandafter")
            {
                i = OnExpandafter(i, end);
            }
            else if (DefCommands.Contains(name) || NewCommandCommands.Contains(name) || XparseCommands.Contains(name)
                     || EnvironmentCommands.Contains(name) || XparseEnvironmentCommands.Contains(name)
                     || name is "let" or "futurelet")
            {
                i = OnDefinition(i, name, end);
            }
            else if (name == "newif")
            {
                // \newif\ifdraft declares a conditional; it doesn't open one.
                var p = SkipSpaces(end);
                i = p < N && _s[p] == '\\' ? ReadCs(_s, p).End : end;
            }
            else if (name == "fi")
            {
                if (_conditionals.Count > 0) _conditionals.Pop();
                i = end;
            }
            else if (name.StartsWith("if", StringComparison.Ordinal) && !IfMacros.Contains(name))
            {
                _conditionals.Push((name, LineOf(i)));
                i = end;
            }
            else if (IsTitleCommand(name))
            {
                i = OnTitleCommand(i, name, end);
            }
            else
            {
                i = end;
            }
        }

        FlushRaw(N);
    }

    // ---- title commands ----------------------------------------------------------------------------------------

    // Some names only mean the title block in some classes (Zayd's review, 8 Dec): \titlepage prints it in beamer only
    // (in article, report and book it opens the titlepage environment), and \address, \curraddr and \urladdr are an
    // affiliation in the AMS classes, REVTeX and elsarticle but the sender's address in letter. Elsewhere they stay raw.
    private static readonly HashSet<string> BeamerOnly = ["titlepage"];
    private static readonly HashSet<string> AffiliationClassOnly = ["address", "curraddr", "urladdr"];

    private bool IsTitleCommand(string name)
    {
        if (!NoArgCommands.Contains(name) && !CoreCommands.Contains(name) && !ExtraCommands.Contains(name)) return false;
        var cls = _documentClass ?? "";
        if (BeamerOnly.Contains(name)) return cls == "beamer";
        if (AffiliationClassOnly.Contains(name))
            return cls.StartsWith("ams", StringComparison.Ordinal) || cls.StartsWith("revtex", StringComparison.Ordinal)
                   || cls == "elsarticle";
        return true;
    }

    private int OnTitleCommand(int start, string name, int end)
    {
        if (_conditionals.Count > 0)
        {
            var (cond, line) = _conditionals.Peek();
            Block(name, "conditional", start,
                $"\\{name} sits inside a TeX conditional (\\{cond} on line {line}): which branch TeX takes isn't known without running it");
            return end;
        }

        var nodes = new List<Node> { Node.Leaf("cs", _s[start..end]) };
        if (NoArgCommands.Contains(name))
        {
            AddElement(start, end, name, nodes);
            return end;
        }

        var p = end;
        var q = SkipArgumentSpace(_s, p);
        if (q < 0)
        {
            Unreadable(name, start);
            return end;
        }
        if (q < N && _s[q] == '[')
        {
            var b = ReadBracket(_s, q);
            if (b < 0)
            {
                Unreadable(name, start);
                return end;
            }
            if (q > p) nodes.Add(Node.Leaf("ws", _s[p..q]));
            nodes.Add(Node.Group("opt", [Node.Leaf("open", "["), Node.Leaf("text", _s[(q + 1)..(b - 1)]), Node.Leaf("close", "]")]));
            p = b;
            q = SkipArgumentSpace(_s, p);
            if (q < 0)
            {
                Unreadable(name, start);
                return end;
            }
        }
        if (q >= N || _s[q] != '{')
        {
            Unreadable(name, start);
            return end;
        }
        var g = ReadGroup(_s, q);
        if (g < 0)
        {
            Unreadable(name, start);
            return end;
        }
        if (q > p) nodes.Add(Node.Leaf("ws", _s[p..q]));
        var inner = _s[(q + 1)..(g - 1)];
        var content = name == "author" ? ParseAuthorContent(inner) : [Node.Leaf("text", inner)];
        nodes.Add(Node.Group("arg", [Node.Leaf("open", "{"), .. content, Node.Leaf("close", "}")]));
        AddElement(start, g, name, nodes);
        return g;
    }

    private void Unreadable(string name, int start) =>
        Block(name, "unreadable", start, $"\\{name}'s argument isn't a braced group this reader can follow");

    private void AddElement(int start, int end, string name, List<Node> nodes)
    {
        FlushRaw(start);
        var element = new TitleElement($"e{_elements.Count + 1}", name, Node.Group("element", nodes), start,
            LineOf(start), LineOf(Math.Max(start, end - 1)));
        _elements.Add(element);
        _body.Add(new BodyPart(null, element));
        _rawStart = end;
    }

    private void FlushRaw(int upTo)
    {
        if (upTo > _rawStart) _body.Add(new BodyPart(_s[_rawStart..upTo], null));
        _rawStart = Math.Max(_rawStart, upTo);
    }

    // ---- \author's people ------------------------------------------------------------------------------------------

    internal static List<Node> ParseAuthorContent(string c)
    {
        var nodes = new List<Node>();
        var depth = 0;
        var segmentStart = 0;
        var j = 0;
        while (j < c.Length)
        {
            var ch = c[j];
            if (ch == '%')
            {
                j = LineEnd(c, j);
                continue;
            }
            if (ch == '{') depth++;
            else if (ch == '}') depth--;
            if (ch != '\\')
            {
                j++;
                continue;
            }
            var (name, end) = ReadCs(c, j);
            if (depth == 0 && SeparatorNames.Contains(name))
            {
                nodes.Add(ParsePerson(c[segmentStart..j]));
                nodes.Add(Node.Leaf("sep", c[j..end]));
                segmentStart = end;
            }
            j = Math.Max(end, j + 1);
        }
        nodes.Add(ParsePerson(c[segmentStart..]));
        return nodes;
    }

    private static Node ParsePerson(string t)
    {
        var nodes = new List<Node>();
        var afterBreak = false;
        var runStart = 0;
        var depth = 0;
        var j = 0;

        void FlushRun(int upTo)
        {
            if (upTo > runStart) nodes.AddRange(SplitWhitespace(t[runStart..upTo], afterBreak ? "affil" : "name"));
        }

        while (j < t.Length)
        {
            var ch = t[j];
            if (ch == '%')
            {
                j = LineEnd(t, j);
                continue;
            }
            if (ch == '{') depth++;
            else if (ch == '}') depth--;
            if (ch != '\\' || depth != 0)
            {
                j = ch == '\\' ? Math.Max(ReadCs(t, j).End, j + 1) : j + 1;
                continue;
            }
            var (name, end) = ReadCs(t, j);
            if (name == "thanks")
            {
                var k = SkipArgumentSpace(t, end);
                var g = k >= 0 && k < t.Length && t[k] == '{' ? ReadGroup(t, k) : -1;
                if (g > 0)
                {
                    FlushRun(j);
                    var thanks = new List<Node> { Node.Leaf("cs", t[j..end]) };
                    if (k > end) thanks.Add(Node.Leaf("ws", t[end..k]));
                    thanks.AddRange([Node.Leaf("open", "{"), Node.Leaf("text", t[(k + 1)..(g - 1)]), Node.Leaf("close", "}")]);
                    nodes.Add(Node.Group("thanks", thanks));
                    runStart = j = g;
                    continue;
                }
            }
            else if (name == "\\")
            {
                FlushRun(j);
                var e = end;
                if (e < t.Length && t[e] == '*') e++;
                var k = SkipArgumentSpace(t, e);
                if (k >= 0 && k < t.Length && t[k] == '[')
                {
                    var b = ReadBracket(t, k);
                    if (b > 0) e = b;
                }
                nodes.Add(Node.Leaf("br", t[j..e]));
                afterBreak = true;
                runStart = j = e;
                continue;
            }
            j = Math.Max(end, j + 1);
        }
        FlushRun(t.Length);
        return Node.Group("person", nodes);
    }

    private static IEnumerable<Node> SplitWhitespace(string run, string kind)
    {
        var a = 0;
        while (a < run.Length && char.IsWhiteSpace(run[a])) a++;
        if (a == run.Length)
        {
            yield return Node.Leaf("ws", run);
            yield break;
        }
        var b = run.Length;
        while (b > a && char.IsWhiteSpace(run[b - 1])) b--;
        if (a > 0) yield return Node.Leaf("ws", run[..a]);
        yield return Node.Leaf(kind, run[a..b]);
        if (b < run.Length) yield return Node.Leaf("ws", run[b..]);
    }

    // ---- what can change the meaning -------------------------------------------------------------------------------

    // After a catcode change nothing later can be read with confidence (14-catcode.tex sets its title with |title), so
    // it blocks every title-block edit, including adding a \title the file may already set in its own syntax.
    private void OnCatcodeChange(int start, string name)
    {
        var line = LineOf(start);
        var what = name == "catcode" ? "\\catcode" : "\\ExplSyntaxOn";
        _findings.Add(new Finding("catcode", line,
            $"line {line}: {what} changes how TeX reads characters, so the rest of the file is kept raw",
            new HashSet<string>(CoreCommands)));
    }

    private int OnCsname(int start, int end)
    {
        var close = _s.IndexOf("\\endcsname", end, StringComparison.Ordinal);
        if (close < 0) return end;
        var built = _s[end..close].Trim();
        if (CoreCommands.Contains(built))
        {
            Block(built, "csname", start, $"\\csname {built}\\endcsname builds \\{built} by expansion");
        }
        return close + "\\endcsname".Length;
    }

    private int OnExpandafter(int start, int end)
    {
        var p = SkipSpaces(end);
        if (p >= N || _s[p] != '\\') return end;
        var (next, nextEnd) = ReadCs(_s, p);
        if (!CoreCommands.Contains(next)) return end;
        Block(next, "expandafter", start, $"\\expandafter\\{next}: its argument is built by expansion");
        return nextEnd;
    }

    private int OnDefinition(int start, string name, int end)
    {
        var line = LineOf(start);
        var p = end;
        if (p < N && _s[p] == '*') p++;
        p = SkipSpaces(p);

        if (EnvironmentCommands.Contains(name) || XparseEnvironmentCommands.Contains(name))
        {
            var q = SkipArgumentSpace(_s, p);
            if (q < 0 || q >= N || _s[q] != '{') return end;
            var g = ReadGroup(_s, q);
            if (g < 0) return end;
            var env = _s[(q + 1)..(g - 1)].Trim();
            p = SkipOptionals(g);
            if (XparseEnvironmentCommands.Contains(name)) p = SkipGroup(p);
            for (var k = 0; k < 2; k++)
            {
                var q2 = SkipArgumentSpace(_s, p);
                if (q2 < 0 || q2 >= N || _s[q2] != '{') return p;
                var g2 = ReadGroup(_s, q2);
                if (g2 < 0) return p;
                CheckBody(_s[q2..g2], $"environment {{{env}}}", line);
                p = g2;
            }
            return p;
        }

        // The macro being defined: \name or {\name}.
        string target;
        if (p < N && _s[p] == '\\')
        {
            (target, p) = ReadCs(_s, p);
        }
        else if (p < N && _s[p] == '{' && !DefCommands.Contains(name))
        {
            var g = ReadGroup(_s, p);
            if (g < 0) return end;
            var inner = _s[(p + 1)..(g - 1)].Trim();
            if (!inner.StartsWith('\\')) return end;
            target = ReadCs(inner, 0).Name;
            p = g;
        }
        else
        {
            return end;
        }

        var doesNothing = !CheckTarget(target, name, line, start);
        if (name is "let" or "futurelet") return p;

        int bodyStart;
        if (DefCommands.Contains(name))
        {
            // Parameter text (#1#2…) runs up to the body's opening brace.
            bodyStart = p;
            while (bodyStart < N && _s[bodyStart] != '{')
            {
                bodyStart = _s[bodyStart] == '\\' ? ReadCs(_s, bodyStart).End : bodyStart + 1;
            }
            if (bodyStart >= N) return p;
        }
        else
        {
            p = SkipOptionals(p);
            if (XparseCommands.Contains(name)) p = SkipGroup(p);
            bodyStart = SkipArgumentSpace(_s, p);
            if (bodyStart < 0 || bodyStart >= N || _s[bodyStart] != '{') return p;
        }
        var bodyEnd = ReadGroup(_s, bodyStart);
        if (bodyEnd < 0) return p;
        var body = _s[bodyStart..bodyEnd];
        if (doesNothing) return bodyEnd; // its body never runs
        CheckBody(body, $"\\{target}", line);
        if (target is "maketitle" or "@maketitle") CheckMaketitle(body, name, target, line, start);
        return bodyEnd;
    }

    /// <summary>Records what a definition of <paramref name="target"/> means for the title block; false if it does nothing.</summary>
    private bool CheckTarget(string target, string how, int line, int start)
    {
        if (ProvideCommands.Contains(how) && KernelCommands.Contains(target))
        {
            _findings.Add(new Finding("provide-noop", line,
                $"line {line}: \\{how} gives \\{target} a meaning only if it has none, and LaTeX already defines it, so it changes nothing",
                new HashSet<string>()));
            return false;
        }
        if (RedefinitionBlocks.TryGetValue(target, out var blocks))
        {
            var message = target.StartsWith('@')
                ? $"line {line}: \\{how}\\{target} sets the title block through LaTeX internals"
                : $"line {line}: \\{how} redefines \\{target}, so what it does is the document's own";
            _findings.Add(new Finding("redefinition", line, message, new HashSet<string>(blocks)));
        }
        else if (target is "maketitle" or "@maketitle" && how is "let" or "futurelet")
        {
            _findings.Add(new Finding("redefinition", line, $"line {line}: \\{how}\\{target} replaces how the title is printed",
                new HashSet<string>(CoreCommands)));
        }
        _ = start;
        return true;
    }

    // A custom \maketitle that never prints \@title (say, a hard-coded title page) makes a \title edit invisible.
    private void CheckMaketitle(string body, string how, string target, int line, int start)
    {
        var missing = CoreCommands.Where(c => !body.Contains("\\@" + c, StringComparison.Ordinal)).ToHashSet();
        var message = missing.Count == 0
            ? $"line {line}: \\{how} redefines \\{target}; it still prints \\@title, \\@author and \\@date"
            : $"line {line}: \\{how} redefines \\{target} and it doesn't print \\@{string.Join(", \\@", missing)}, so an edit there wouldn't show";
        _findings.Add(new Finding("maketitle", line, message, missing));
        _ = start;
    }

    private void CheckBody(string body, string owner, int line)
    {
        var used = TitleUse().Matches(StripComments(body)).Select(m => m.Groups[1].Value).Where(CoreCommands.Contains).Distinct();
        foreach (var command in used)
        {
            _findings.Add(new Finding("in-definition", line,
                $"line {line}: \\{command} is used inside the definition of {owner}, so the title block is set when that runs; kept raw",
                new HashSet<string> { command }));
        }
    }

    private void Block(string command, string code, int start, string why)
    {
        var line = LineOf(start);
        var blocks = CoreCommands.Contains(command) ? new HashSet<string> { command } : new HashSet<string>();
        _findings.Add(new Finding(code, line, $"line {line}: {why}; kept raw", blocks));
    }

    // ---- environments, verbatim, class -----------------------------------------------------------------------------

    private int OnBegin(int start, int end)
    {
        var env = GroupTextAt(end);
        if (env is null) return end;
        if (env == "document")
        {
            _beginDocument ??= start;
            return end;
        }
        if (env == "frontmatter") _titlePrinters.Add(env); // elsarticle prints the title block at \end{frontmatter}
        if (!VerbatimEnvironments.Contains(env)) return end;
        var marker = "\\end{" + env + "}";
        var close = _s.IndexOf(marker, end, StringComparison.Ordinal);
        return close < 0 ? N : close + marker.Length;
    }

    private int SkipInlineVerbatim(int p)
    {
        if (p < N && _s[p] == '*') p++;
        if (p >= N) return p;
        var delimiter = _s[p] == '{' ? '}' : _s[p];
        var close = _s.IndexOf(delimiter, p + 1);
        var lineEnd = LineEnd(p);
        return close < 0 || close > lineEnd ? p + 1 : close + 1;
    }

    private string? ReadDocumentClass(int end)
    {
        var p = SkipOptionals(end);
        var q = SkipArgumentSpace(_s, p);
        if (q < 0 || q >= N || _s[q] != '{') return null;
        var g = ReadGroup(_s, q);
        return g < 0 ? null : _s[(q + 1)..(g - 1)].Trim();
    }

    private string? GroupTextAt(int p)
    {
        var q = SkipSpaces(p);
        if (q >= N || _s[q] != '{') return null;
        var g = ReadGroup(_s, q);
        return g < 0 ? null : _s[(q + 1)..(g - 1)].Trim();
    }

    private int SkipOptionals(int p)
    {
        while (true)
        {
            var q = SkipArgumentSpace(_s, p);
            if (q < 0 || q >= N || _s[q] != '[') return p;
            var b = ReadBracket(_s, q);
            if (b < 0) return p;
            p = b;
        }
    }

    private int SkipGroup(int p)
    {
        var q = SkipArgumentSpace(_s, p);
        if (q < 0 || q >= N || _s[q] != '{') return p;
        var g = ReadGroup(_s, q);
        return g < 0 ? p : g;
    }

    // ---- low-level reading -----------------------------------------------------------------------------------------

    private int SkipSpaces(int p)
    {
        while (p < N && _s[p] is ' ' or '\t') p++;
        return p;
    }

    private int LineEnd(int p) => LineEnd(_s, p);

    private static int LineEnd(string s, int p)
    {
        var nl = s.IndexOf('\n', p);
        return nl < 0 ? s.Length : nl;
    }

    internal int LineOf(int offset)
    {
        var index = Array.BinarySearch(_lineStarts, offset);
        return (index >= 0 ? index : ~index - 1) + 1;
    }

    /// <summary>A control sequence at s[i] == '\\': its name (letters and @, or one other character) and where it ends.</summary>
    internal static (string Name, int End) ReadCs(string s, int i)
    {
        if (i + 1 >= s.Length) return ("", s.Length);
        var j = i + 1;
        if (!IsLetter(s[j])) return (s[j].ToString(), j + 1);
        while (j < s.Length && IsLetter(s[j])) j++;
        return (s[(i + 1)..j], j);
    }

    private static bool IsLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '@';

    /// <summary>
    /// Skips what TeX skips before an undelimited argument: spaces, one line end and comments. Returns -1 at an empty
    /// line, which TeX reads as \par (an error inside \title).
    /// </summary>
    internal static int SkipArgumentSpace(string s, int p)
    {
        var atLineStart = false;
        while (p < s.Length)
        {
            var ch = s[p];
            if (ch is ' ' or '\t')
            {
                p++;
            }
            else if (ch == '\n' || (ch == '\r' && p + 1 < s.Length && s[p + 1] == '\n'))
            {
                if (atLineStart) return -1;
                atLineStart = true;
                p += ch == '\r' ? 2 : 1;
            }
            else if (ch == '%')
            {
                p = LineEnd(s, p);
                if (p < s.Length) p++;
                atLineStart = true;
            }
            else
            {
                break;
            }
        }
        return p;
    }

    /// <summary>From s[p] == '{', the index after its matching '}', or -1.</summary>
    internal static int ReadGroup(string s, int p)
    {
        var depth = 0;
        for (var j = p; j < s.Length; j++)
        {
            switch (s[j])
            {
                case '\\':
                    j++;
                    break;
                case '%':
                    j = LineEnd(s, j);
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    if (--depth == 0) return j + 1;
                    break;
            }
        }
        return -1;
    }

    /// <summary>From s[p] == '[', the index after the ']' that closes it outside braces, or -1.</summary>
    internal static int ReadBracket(string s, int p)
    {
        var depth = 0;
        for (var j = p + 1; j < s.Length; j++)
        {
            switch (s[j])
            {
                case '\\':
                    j++;
                    break;
                case '%':
                    j = LineEnd(s, j);
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    if (--depth < 0) return -1;
                    break;
                case ']':
                    if (depth == 0) return j + 1;
                    break;
            }
        }
        return -1;
    }

    internal static string StripComments(string s) => Comment().Replace(s, "");

    [GeneratedRegex(@"\\(title|author|date|maketitle)(?![A-Za-z@])")]
    internal static partial Regex TitleUse();

    [GeneratedRegex(@"(?<!\\)%[^\n]*")]
    private static partial Regex Comment();
}
