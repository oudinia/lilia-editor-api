using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Import.Services;

/// <summary>
/// The old "Masters/Doctoral Thesis" class family (<c>\documentclass{Thesis}</c>, Steve Gunn and Sunil Patel's, still
/// handed out by universities as their thesis template): its front-matter commands as what they print. The class file
/// is not in the upload and not in TeX Live, so its commands read as unknown macros: <c>\Declaration{</c>,
/// <c>\acknowledgements{</c> and <c>\abstract{</c> each became a paragraph of their opening, the content split from its
/// heading; <c>\listofnomenclature{lll}{…}</c> a paragraph starting "lll {"; <c>\addtotoc{Abstract}</c> the text
/// "Abstract {" (a new user's thesis, 2 Dec 2026).
///
/// <para>Also the title page such a template draws by hand, when the title is the class's <c>\ttitle</c> (defined by the
/// missing class, or by setters the user deleted): the title between its two rules, and the author after "by".</para>
/// </summary>
internal static class ThesisClass
{
    // A heading, then the argument as body text.
    private static readonly (string Command, string Heading)[] Sections =
    [
        ("Declaration", "Declaration"),
        ("acknowledgements", "Acknowledgements"),
        ("acknowledgments", "Acknowledgements"),
    ];

    // \listofsymbols{ll}{rows}: a heading, then the rows as a table with that column spec (the class sets a longtable).
    private static readonly (string Command, string Heading)[] Lists =
    [
        ("listofsymbols", "Abbreviations"),
        ("listofconstants", "Physical Constants"),
        ("listofnomenclature", "Symbols"),
    ];

    /// <summary>
    /// The class's commands rewritten to the LaTeX the parser reads: a starred chapter (a section in a document without
    /// chapters) for each front-matter page, a tabular for each list, an abstract environment for <c>\abstract{…}</c> and
    /// <c>\addcontentsline</c> for <c>\addtotoc</c>. A command not followed by its arguments is left as written.
    /// </summary>
    public static string Normalise(string body, bool chapters)
    {
        var heading = chapters ? "chapter" : "section";
        foreach (var (command, title) in Sections)
            body = Rewrite(body, command, 1, a => $"\n\n\\{heading}*{{{title}}}\n\n{a[0].Trim()}\n\n");
        foreach (var (command, title) in Lists)
            body = Rewrite(body, command, 2, a => $"\n\n\\{heading}*{{{title}}}\n\\begin{{tabular}}{{{a[0].Trim()}}}\n{a[1].Trim()}\n\\end{{tabular}}\n\n");
        // Not when a second group follows: A&A's structured \abstract{context}{aims}{methods}{results}{conclusions}.
        body = Rewrite(body, "abstract", 1, a => $"\n\n\\begin{{abstract}}\n{a[0].Trim()}\n\\end{{abstract}}\n\n", aloneOnly: true);
        body = Rewrite(body, "addtotoc", 1, a => $"\\addcontentsline{{toc}}{{{heading}}}{{{a[0].Trim()}}}");
        body = Rewrite(body, "btypeout", 1, _ => "");
        return body;
    }

    /// <summary>Each <c>\command{a}{b}…</c> (<paramref name="args"/> groups, spaces and line breaks between) through <paramref name="write"/>.</summary>
    private static string Rewrite(string text, string command, int args, Func<string[], string> write, bool aloneOnly = false)
    {
        var name = "\\" + command;
        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var at = text.IndexOf(name, i, StringComparison.Ordinal);
            if (at < 0) break;
            var after = at + name.Length;
            // The whole name, unescaped (\\Declaration is a line break, then a word).
            if ((after < text.Length && (char.IsAsciiLetter(text[after]) || text[after] == '@')) || Escaped(text, at))
            {
                sb.Append(text, i, after - i);
                i = after;
                continue;
            }
            var values = new string[args];
            var k = after;
            var ok = true;
            for (var n = 0; n < args && ok; n++)
            {
                var open = SkipSpace(text, k);
                var close = open < text.Length && text[open] == '{' ? CloseOf(text, open) : -1;
                if (close < 0) { ok = false; break; }
                values[n] = text[(open + 1)..close];
                k = close + 1;
            }
            if (ok && aloneOnly && Regex.IsMatch(text[k..Math.Min(text.Length, k + 200)], @"^[ \t]*\r?\n?[ \t]*\{")) ok = false;
            if (!ok)
            {
                sb.Append(text, i, after - i);
                i = after;
                continue;
            }
            sb.Append(text, i, at - i).Append(write(values));
            i = k;
        }
        sb.Append(text, i, text.Length - i);
        return sb.ToString();
    }

    private static bool Escaped(string text, int at)
    {
        var backslashes = 0;
        for (var j = at - 1; j >= 0 && text[j] == '\\'; j--) backslashes++;
        return backslashes % 2 == 1;
    }

    private static int SkipSpace(string text, int from)
    {
        while (from < text.Length && char.IsWhiteSpace(text[from])) from++;
        return from;
    }

    /// <summary>The index of the brace closing the group opened at <paramref name="open"/>, escapes skipped; -1 if none.</summary>
    internal static int CloseOf(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>A title or author that is only a control word (<c>\ttitle</c>, <c>\authornames</c>): nothing printable.</summary>
    public static bool IsUnresolved(string? text) =>
        string.IsNullOrWhiteSpace(text) || Regex.IsMatch(text.Trim(), @"^\\[A-Za-z@]+(?:\s*\{\s*\})?$");

    /// <summary>The argument of the first <c>\command{…}</c> in <paramref name="source"/>, or null.</summary>
    public static string? Argument(string source, string command)
    {
        var m = Regex.Match(source, @"\\" + command + @"(?![A-Za-z@])\s*\{");
        if (!m.Success) return null;
        var open = m.Index + m.Length - 1;
        var close = CloseOf(source, open);
        return close < 0 ? null : source[(open + 1)..close];
    }

    private static readonly Regex TitlePage = new(@"\\begin\{titlepage\}([\s\S]*?)\\end\{titlepage\}", RegexOptions.Compiled);
    private static readonly Regex Rule = new(
        @"\\rule\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*\{[^{}]*\}(?:[ \t]*\\\\(?:\s*\[[^\]]*\])?)?|\\hrule\b", RegexOptions.Compiled);
    private static readonly Regex LargeGroup = new(@"\{\s*(?:\{\s*)?\\(?:Huge|huge|LARGE)(?![A-Za-z@])", RegexOptions.Compiled);

    /// <summary>
    /// The title and the author a hand-drawn title page shows, taken out of it so they print once (in Lilia's title
    /// block). The title: what stands between the page's first two rules, or else its first group set \LARGE or bigger.
    /// The author: the line after one that reads "by". Null for what the page doesn't show or wasn't asked for.
    /// </summary>
    public static (string Body, string? Title, string? Author) ReadTitlePage(
        string body, bool wantTitle, bool wantAuthor, Func<string, string> plainText)
    {
        var page = TitlePage.Match(body);
        if (!page.Success || (!wantTitle && !wantAuthor)) return (body, null, null);
        var inner = page.Groups[1].Value;
        string? title = null, author = null;

        if (wantTitle)
        {
            var rules = Rule.Matches(inner);
            if (rules.Count >= 2)
            {
                var between = inner[(rules[0].Index + rules[0].Length)..rules[1].Index];
                var text = plainText(between);
                if (text.Length is > 0 and < 400)
                {
                    title = text;
                    inner = inner.Remove(rules[0].Index, rules[1].Index + rules[1].Length - rules[0].Index);
                }
            }
            if (title is null && LargeGroup.Match(inner) is { Success: true } large && CloseOf(inner, large.Index) is var close and > 0)
            {
                var text = plainText(inner[large.Index..(close + 1)]);
                if (text.Length is > 0 and < 400)
                {
                    title = text;
                    inner = inner.Remove(large.Index, close + 1 - large.Index);
                }
            }
        }

        if (wantAuthor)
        {
            var units = Units(inner);
            for (var u = 0; u < units.Count - 1; u++)
            {
                if (!Regex.IsMatch(plainText(units[u].Text), @"^(?:submitted\s+)?by:?$", RegexOptions.IgnoreCase)) continue;
                var next = units.Skip(u + 1).FirstOrDefault(x => plainText(x.Text).Length > 0);
                if (next.Text is null) break;
                var name = plainText(next.Text);
                if (name.Length >= 200) break;
                author = name;
                // The later span first, so the earlier one's offsets still hold.
                inner = inner.Remove(next.Start, next.Text.Length).Remove(units[u].Start, units[u].Text.Length);
                break;
            }
        }

        if (title is null && author is null) return (body, null, null);
        var start = page.Groups[1].Index;
        return (body[..start] + inner + body[(start + page.Groups[1].Length)..], title, author);
    }

    /// <summary>A title page's pieces: each top-level group, and each line of what stands outside groups.</summary>
    private static List<(int Start, string Text)> Units(string text)
    {
        var units = new List<(int, string)>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            if (text[i] == '{' && CloseOf(text, i) is var close and > 0)
            {
                units.Add((i, text[i..(close + 1)]));
                i = close + 1;
                continue;
            }
            var end = i;
            while (end < text.Length && text[end] != '\n' && !(text[end] == '{' && (end == 0 || text[end - 1] != '\\') && IsGroupStart(text, end)))
            {
                if (text[end] == '\\' && end + 1 < text.Length && text[end + 1] == '{') end++;
                end++;
            }
            if (end == i) end++;
            units.Add((i, text[i..end]));
            i = end;
        }
        return units;
    }

    // A group that starts a unit of its own: not a command's argument.
    private static bool IsGroupStart(string text, int at)
    {
        var j = at - 1;
        while (j >= 0 && text[j] is ' ' or '\t') j--;
        return j < 0 || !(char.IsAsciiLetter(text[j]) || text[j] is ']' or '}' or '@');
    }
}
