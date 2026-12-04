using System.Text;
using System.Text.RegularExpressions;
using Lilia.Import.Models;

namespace Lilia.Import.Services;

/// <summary>
/// A Project Gutenberg LaTeX book (3 Dec 2026, the tester's import). Such a file wraps the book in the library's
/// boilerplate: a header with the title, author and release, the producers' credits and, at the end, the licence, each
/// in a fixed-width <c>PGtext</c> environment (alltt) that the document's own preamble defines; the chapters come
/// through the book's own macro (<c>\Chapter[short]{long}</c>, built on <c>\chapter*</c>). Imported as any LaTeX, the
/// boilerplate came out as raw-LaTeX blocks in front of the book and the chapters as paragraphs of
/// <c>\Chapter{…}</c>.
///
/// <para>Read here: every <c>PGtext</c> block leaves its place (the empty centre and minipage that framed it too) and
/// the texts become <b>one section at the end</b>, "Project Gutenberg licence", as fixed-width text, so nothing of the
/// licence is lost and the book starts with the book; the header's <c>Title:</c> and <c>Author:</c> lines give the
/// title and author when the source has no <c>\title</c>; and an import note says what moved.</para>
/// </summary>
public static class GutenbergBook
{
    private static readonly Regex PgText = new(@"\\begin\{PGtext\}([\s\S]*?)\\end\{PGtext\}", RegexOptions.Compiled);

    // A frame left empty once its PGtext is gone: center or minipage holding only size switches and space.
    private static readonly Regex EmptyFrame = new(
        @"\\begin\{(center|minipage|flushleft|small|footnotesize)\}(?:\{[^{}]*\})?(?:\s|\\(?:small|footnotesize|scriptsize|tiny|normalsize|centering|noindent|par)(?![A-Za-z]))*\\end\{\1\}",
        RegexOptions.Compiled);

    public const string SectionTitle = "Project Gutenberg licence";

    /// <summary>Whether <paramref name="source"/> is a Project Gutenberg book: its licence environment is used.</summary>
    public static bool Is(string source) => source.Contains(@"\begin{PGtext}", StringComparison.Ordinal);

    /// <summary>
    /// The body with the boilerplate moved to one section at its end. <paramref name="chapters"/>: whether the class has
    /// chapters (the section is a <c>\chapter*</c> then, else a <c>\section*</c>).
    /// </summary>
    public static string Prepare(string body, ImportDocument document, bool chapters)
    {
        body = ProofreadersMacros(body);
        var texts = new List<string>();
        body = PgText.Replace(body, m =>
        {
            var text = Regex.Replace(m.Groups[1].Value.Replace("\r", ""), @"^\n+|\s+$", "");
            if (text.Length > 0) texts.Add(text);
            return "";
        });
        if (texts.Count == 0) return body;
        for (var i = 0; i < 4; i++) body = EmptyFrame.Replace(body, "");

        if (string.IsNullOrWhiteSpace(document.Title) || document.Title == Path.GetFileNameWithoutExtension(document.SourcePath))
        {
            var header = texts[0];
            if (Regex.Match(header, @"(?m)^\s*Title:\s*(.+?)\s*$") is { Success: true } t) document.Title = t.Groups[1].Value;
            if (Regex.Match(header, @"(?m)^\s*Author:\s*(.+?)\s*$") is { Success: true } a && string.IsNullOrWhiteSpace(document.Metadata.Author))
                document.Metadata.Author = a.Groups[1].Value;
        }

        var section = new StringBuilder("\n\n");
        section.Append(chapters ? @"\chapter*{" : @"\section*{").Append(SectionTitle).Append("}\n");
        section.Append(@"\begin{verbatim}").Append('\n').Append(string.Join("\n\n", texts)).Append('\n').Append(@"\end{verbatim}").Append('\n');
        document.Warnings.Add(new ImportWarning(ImportWarningType.FormattingLost,
            $"This is a Project Gutenberg book: its header, credits and licence ({texts.Count} parts) were moved into one section at the end, \"{SectionTitle}\", as fixed-width text."));
        return body.TrimEnd() + section;
    }

    // The heading around one argument, the argument possibly after size and shape switches or in one wrapper:
    // \subsection*{\centering\normalfont\scshape #1}, \section*{\centering\large\MakeUppercase{#1}} (a proofreaders' team's
    // \Section and chapter heads; they stayed in the text as raw macros, 4 Dec 2026).
    private static readonly Regex HeadingCommand = new(
        @"\\(chapter|section|subsection|subsubsection|paragraph)(\*?)\s*\{\s*(?:\\[A-Za-z]+\*?\s*|%[^\n]*\n\s*)*(?:\\[A-Za-z]+\s*\{\s*#([1-9])\s*\}|#([1-9]))\s*\}",
        RegexOptions.Compiled);

    /// <summary>The argument a heading command takes from its macro (either form of <see cref="HeadingCommand"/>).</summary>
    private static int ArgumentOf(Match m) => int.Parse(m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value);

    /// <summary>
    /// The macros a proofreaders' team's LaTeX book writes for its readers' sake (4 Dec 2026, the tester's retest of a real
    /// one): <c>\DPtypo{as printed}{corrected}</c> is the correction, <c>\DPnote{…}</c> the team's note to itself (it prints
    /// nothing), <c>\TNote{…}</c> the transcriber's note to the reader (a footnote here; it was a raw block),
    /// <c>\phantomsection</c> and <c>\pdfbookmark[n]{…}{…}</c> the PDF's own bookmarks (Lilia's export makes them; they
    /// were paragraphs starting "\phantomsection").
    /// </summary>
    internal static string ProofreadersMacros(string body)
    {
        body = ReplaceCommand(body, "DPtypo", 2, args => args[1]);
        body = ReplaceCommand(body, "DPnote", 1, _ => "");
        body = ReplaceCommand(body, "TNote", 1, args => $@"\footnote{{{args[0].Trim()}}}");
        // \phantomsection first: written against the bookmark (\phantomsection\pdfbookmark{…}{…}), it was glued to the text
        // after it once the bookmark went ("\phantomsectionBefore.", read as an unknown command). A command left right before
        // a removed one keeps a space after it for the same reason.
        body = Regex.Replace(body, @"\\phantomsection(?![A-Za-z@])[ \t]*\n?", m => GluedToCommand(body, m.Index) ? " " : "");
        body = Regex.Replace(body, @"\\pdfbookmark\s*(?:\[[^\]]*\])?\s*\{(?:[^{}]|\{[^{}]*\})*\}\s*\{(?:[^{}]|\{[^{}]*\})*\}[ \t]*\n?",
            m => GluedToCommand(body, m.Index) ? " " : "");
        return body;
    }

    /// <summary><c>\texorpdfstring{TeX}{plain}</c> as its TeX: the plain text is for the PDF's bookmarks only.</summary>
    internal static string TexOrPdfString(string body) =>
        body.Contains(@"\texorpdfstring", StringComparison.Ordinal) ? ReplaceCommand(body, "texorpdfstring", 2, args => args[0]) : body;

    /// <summary>
    /// The uses of a preamble macro that places an image (<c>\newcommand{\Graphic}[2]{\includegraphics[width=#2]{images/#1}}</c>)
    /// expanded to what it places, so the import reads the image; read as an unknown command, its name went and its
    /// arguments stayed as text ("010.png{x}"). Macros of up to three arguments without an optional one.
    /// </summary>
    public static string ExpandImageMacros(string body, string source)
    {
        var preambleEnd = LatexDefinitions.DocumentStart(source);
        if (preambleEnd < 0 || !source[..preambleEnd].Contains(@"\includegraphics", StringComparison.Ordinal)) return body;
        foreach (Match d in Regex.Matches(source[..preambleEnd], @"\\(?:re)?newcommand\*?\s*\{?\\(?<name>[A-Za-z]+)\}?\s*(?:\[(?<n>[0-3])\])?\s*\{"))
        {
            var open = d.Index + d.Length - 1;
            var close = ThesisClass.CloseOf(source, open);
            if (close < 0) continue;
            var definition = source[(open + 1)..close];
            if (!definition.Contains(@"\includegraphics", StringComparison.Ordinal)) continue;
            var n = d.Groups["n"].Success ? int.Parse(d.Groups["n"].Value) : 0;
            body = ReplaceCommand(body, d.Groups["name"].Value, n, args =>
            {
                var expanded = definition;
                for (var k = 0; k < args.Count; k++) expanded = expanded.Replace("#" + (k + 1), args[k]);
                return expanded;
            });
        }
        return body;
    }

    /// <summary>Whether the text right before <paramref name="at"/> ends in a control word (\normalsize), which a letter would extend.</summary>
    private static bool GluedToCommand(string text, int at) => at > 0 && Regex.IsMatch(text[..at], @"\\[A-Za-z@]+$");

    /// <summary>Each use of <c>\name{…}…</c> with <paramref name="n"/> braced arguments, read balanced, replaced.</summary>
    private static string ReplaceCommand(string body, string name, int n, Func<List<string>, string> with)
    {
        var sb = new StringBuilder(body.Length);
        var at = 0;
        foreach (Match m in Regex.Matches(body, @"\\" + name + @"(?![A-Za-z@])"))
        {
            if (m.Index < at) continue;
            var i = m.Index + m.Length;
            var args = new List<string>();
            for (var k = 0; k < n; k++)
            {
                while (i < body.Length && char.IsWhiteSpace(body[i])) i++;
                if (i >= body.Length || body[i] != '{') break;
                var close = ThesisClass.CloseOf(body, i);
                if (close < 0) break;
                args.Add(body[(i + 1)..close]);
                i = close + 1;
            }
            if (args.Count != n) continue;
            sb.Append(body, at, m.Index - at).Append(with(args));
            at = i;
        }
        sb.Append(body, at, body.Length - at);
        return sb.ToString();
    }

    /// <summary>
    /// The source's own heading macros, used as the heading they make (3 Dec 2026): <c>\newcommand{\Chapter}[2][]{…
    /// \chapter*{#2}…}</c> makes <c>\Chapter[short]{long}</c> a <c>\chapter*{long}</c>. Only a macro of at most three
    /// arguments whose body puts one kind of heading around one of its arguments; the heading takes the highest-numbered
    /// argument so used (the long title when the short one is optional). Uses with nested braces are read balanced.
    /// </summary>
    public static string ExpandHeadingMacros(string body, string source)
    {
        var preambleEnd = LatexDefinitions.DocumentStart(source);
        if (preambleEnd < 0) return body;
        var defs = Regex.Matches(source[..preambleEnd],
            @"\\(?:re)?newcommand\*?\s*\{?\\(?<name>[A-Za-z]+)\}?\s*(?:\[(?<n>[1-3])\])?\s*(?<opt>\[[^\]]*\])?\s*\{");
        foreach (Match d in defs)
        {
            var open = d.Index + d.Length - 1;
            var close = ThesisClass.CloseOf(source, open);
            if (close < 0) continue;
            var definition = source[(open + 1)..close];
            var heads = HeadingCommand.Matches(definition).ToList();
            if (heads.Count == 0 || heads.Select(h => h.Groups[1].Value + h.Groups[2].Value).Distinct().Count() != 1) continue;
            var n = d.Groups["n"].Success ? int.Parse(d.Groups["n"].Value) : 0;
            var arg = heads.Max(ArgumentOf);
            if (arg > n) continue;
            var hasOptional = d.Groups["opt"].Success;
            var command = "\\" + heads[0].Groups[1].Value + heads[0].Groups[2].Value;
            body = ReplaceUses(body, d.Groups["name"].Value, n, hasOptional, arg, command);
        }
        return body;
    }

    private static string ReplaceUses(string body, string name, int n, bool hasOptional, int arg, string command)
    {
        var sb = new StringBuilder(body.Length);
        var at = 0;
        foreach (Match m in Regex.Matches(body, @"\\" + name + @"(?![A-Za-z@])"))
        {
            if (m.Index < at) continue;
            var i = m.Index + m.Length;
            var args = new List<string>();
            var ok = true;
            for (var k = 1; k <= n && ok; k++)
            {
                while (i < body.Length && char.IsWhiteSpace(body[i])) i++;
                if (k == 1 && hasOptional)
                {
                    if (i < body.Length && body[i] == '[')
                    {
                        var end = body.IndexOf(']', i);
                        if (end < 0) { ok = false; break; }
                        args.Add(body[(i + 1)..end]);
                        i = end + 1;
                    }
                    else args.Add("");
                    continue;
                }
                if (i >= body.Length || body[i] != '{') { ok = false; break; }
                var close = ThesisClass.CloseOf(body, i);
                if (close < 0) { ok = false; break; }
                args.Add(body[(i + 1)..close]);
                i = close + 1;
            }
            if (!ok || args.Count != n) continue;
            sb.Append(body, at, m.Index - at).Append(command).Append('{').Append(args[arg - 1]).Append('}');
            at = i;
        }
        sb.Append(body, at, body.Length - at);
        return sb.ToString();
    }
}
