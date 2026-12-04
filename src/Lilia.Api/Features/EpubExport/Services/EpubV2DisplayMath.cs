using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Lilia.Core.Blocks;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>One line of a displayed formula: its LaTeX (labels, tags and <c>\nonumber</c> taken out), whether LaTeX
/// numbers it, its <c>\label</c> and its <c>\tag</c>.</summary>
public sealed record EpubV2MathRow(string Tex, bool Numbered, string? Label, string? Tag)
{
    /// <summary>A <c>\tag*</c>: its text is printed as it is, without the parentheses (4 Dec 2026).</summary>
    public bool TagBare { get; init; }
}

/// <summary>
/// A displayed formula as LaTeX numbers it (4 Dec 2026, the comparison's fixes 1 and 2): <see cref="Kind"/> is
/// <c>equation</c> (one number), <c>multline</c> (one number for several lines), <c>align</c> or <c>gather</c> (a number
/// per line, each line its own label).
/// </summary>
public sealed record EpubV2Display(string Kind, IReadOnlyList<EpubV2MathRow> Rows, string Tex)
{
    /// <summary>A number per line: align and gather with more than one line (or a part of one, split at its text).</summary>
    public bool PerRow => Kind is "align" or "gather" && (Rows.Count > 1 || RowsAlways);

    /// <summary>A part of a per-row display split at an <c>\intertext</c>: its lines keep their numbers even alone.</summary>
    public bool RowsAlways { get; init; }

    /// <summary>The numbered lines (per-row displays) or the one number (others), in order.</summary>
    public IEnumerable<EpubV2MathRow> NumberedRows => PerRow ? Rows.Where(r => r.Numbered) : Rows.Take(1).Where(r => r.Numbered);
}

/// <summary>
/// Reads displayed maths the way LaTeX numbers it, for the EPUB writer and its outline alike (4 Dec 2026):
/// <list type="bullet">
/// <item>an equation block's source, whole environment or body (<c>\begin{align} … \label{a}\\ … \label{b} \end{align}</c>,
/// as the LaTeX import stores it, or the editor's rows with <c>equationMode: "align"</c>);</item>
/// <item>a display environment written inside a text block (a <c>gather</c> inside a lemma, an <c>equation</c> in a
/// proof), which the inline reader turns into a display instead of printing stripped LaTeX.</item>
/// </list>
/// <para>Each line keeps its label, so every <c>\eqref</c> finds its own line and number. KaTeX knows neither
/// <c>\label</c> nor <c>multline</c>, and its numbered <c>align</c> leaves the numbers to CSS counters, so the formula is
/// written as <c>aligned</c>/<c>gathered</c> and the numbers are added by the writer (<see cref="WithRowNumbers"/>).</para>
/// </summary>
public static class EpubV2DisplayMath
{
    /// <summary>The display environments read in text (and as a whole equation source).</summary>
    public static readonly HashSet<string> Environments = new(StringComparer.Ordinal)
    {
        "equation", "equation*", "align", "align*", "gather", "gather*", "multline", "multline*", "flalign", "flalign*",
        "alignat", "alignat*", "eqnarray", "eqnarray*", "displaymath",
    };

    private static readonly Regex WholeEnvironment = new(
        @"^\\begin\{(?<env>equation|align|gather|multline|flalign|alignat|eqnarray|displaymath)(?<star>\*?)\}(?:\s*\{(?<cols>\d+)\})?(?<body>.*)\\end\{\k<env>\k<star>\}$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex Label = new(@"\\label\s*\{(?<k>[^{}]*)\}", RegexOptions.Compiled);
    // One level of braces inside the tag (\tag*{[\textsc{a}]}, 4 Dec 2026, the reader check: the regex stopped at the inner
    // brace, the tag went to KaTeX, whose tagged layout (mtd width="50%") EPUBCheck refuses).
    private static readonly Regex Tag = new(@"\\tag(?<star>\*?)\s*\{(?<t>(?:[^{}]|\{[^{}]*\})*)\}", RegexOptions.Compiled);
    // Page-break hints print nothing, and inside aligned LaTeX itself refuses them (the pictures' compile failed on them).
    private static readonly Regex DisplayBreak = new(@"\\(?:displaybreak|allowdisplaybreaks)(?![A-Za-z])(?:\s*\[\d\])?", RegexOptions.Compiled);
    private static readonly Regex NoNumber = new(@"\\(?:nonumber|notag)\b", RegexOptions.Compiled);

    /// <summary>
    /// A display from its source and the block's mode: a source that is one whole environment is read as that
    /// environment (its star decides the numbering); otherwise the mode says (<c>align</c>, <c>gather</c>,
    /// <c>multline</c>; a display with a top-level <c>&amp;</c> numbers its lines as align does).
    /// </summary>
    public static EpubV2Display Read(string source, string mode = "display", bool numbered = true)
    {
        source = DisplayBreak.Replace(source ?? "", "").Trim();
        string kind;
        var body = source;
        string? cols = null;
        if (WholeEnvironment.Match(source) is { Success: true } m)
        {
            body = m.Groups["body"].Value;
            numbered = numbered && m.Groups["star"].Value.Length == 0 && m.Groups["env"].Value != "displaymath";
            cols = m.Groups["cols"].Success ? m.Groups["cols"].Value : null;
            kind = m.Groups["env"].Value switch
            {
                "align" or "flalign" or "alignat" or "eqnarray" => "align",
                "gather" => "gather",
                "multline" => "multline",
                _ => "equation",
            };
        }
        else
        {
            kind = mode switch
            {
                "align" => "align",
                "gather" => "gather",
                "multline" => "multline",
                _ => EquationContent.HasTopLevelAlignment(source) ? "align" : "equation",
            };
        }

        var rows = new List<EpubV2MathRow>();
        string tex;
        if (kind is "align" or "gather")
        {
            foreach (var (latex, rowNumbered) in EquationContent.SplitRows(body))
            {
                var (clean, label, tag, bare) = Strip(latex);
                rows.Add(new EpubV2MathRow(clean, tag is not null || numbered && rowNumbered, label, tag) { TagBare = bare });
            }
            if (rows.Count == 0) rows.Add(new EpubV2MathRow("", false, null, null));
            var joined = string.Join(@"\\", rows.Select(r => r.Tex));
            tex = rows.Count == 1 && kind == "gather" ? rows[0].Tex
                : kind == "gather" ? @"\begin{gathered}" + joined + @"\end{gathered}"
                : cols is not null ? $@"\begin{{alignedat}}{{{cols}}}" + joined + @"\end{alignedat}"
                : @"\begin{aligned}" + joined + @"\end{aligned}";
        }
        else
        {
            var (clean, label, tag, bare) = Strip(body);
            var hasNoNumber = NoNumber.IsMatch(clean);
            clean = NoNumber.Replace(clean, "").Trim();
            rows.Add(new EpubV2MathRow(clean, tag is not null || numbered && !hasNoNumber, label, tag) { TagBare = bare });
            // KaTeX has no multline: its lines centred, one under the other, with the one number.
            tex = kind == "multline" ? @"\begin{gathered}" + Regex.Replace(clean, @"\\\\\s*$", "") + @"\end{gathered}"
                : Lilia.Api.Services.DocumentExportService.AsWordDisplay(clean);
        }
        return new EpubV2Display(kind, rows, tex);
    }

    /// <summary>The LaTeX without its labels and tags, the first label, the tag as text, and whether it is a <c>\tag*</c>.</summary>
    private static (string Tex, string? Label, string? Tag, bool Bare) Strip(string latex)
    {
        var label = Label.Match(latex) is { Success: true } l ? l.Groups["k"].Value.Trim() : null;
        var t = Tag.Match(latex);
        var tag = t.Success ? TagText(t.Groups["t"].Value) : null;
        var clean = Tag.Replace(Label.Replace(latex, ""), "").Trim();
        return (clean, string.IsNullOrEmpty(label) ? null : label, string.IsNullOrEmpty(tag) ? null : tag, t.Success && t.Groups["star"].Length > 0);
    }

    /// <summary>A tag's text as it prints: <c>[\textsc{a}]</c> is "[A]" (small capitals as capitals), <c>\text{x}</c> is "x".</summary>
    public static string TagText(string tag)
    {
        tag = Regex.Replace(tag, @"\\textsc\s*\{([^{}]*)\}", m => m.Groups[1].Value.ToUpperInvariant());
        tag = Regex.Replace(tag, @"\\(?:text|textrm|textup|textnormal|mathrm|textit|textbf|emph|mbox|hbox)\s*\{([^{}]*)\}", "$1");
        return Regex.Replace(tag, @"\\[A-Za-z]+\s*|[{}$]", "").Trim();
    }

    /// <summary>
    /// The display environments written in a piece of text, in order: where each starts and ends, and the display.
    /// <c>\[…\]</c> and <c>$$…$$</c> are not here (unnumbered; the inline reader writes them as before).
    /// </summary>
    public static IEnumerable<(int Start, int End, EpubV2Display Display)> InText(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains(@"\begin{", StringComparison.Ordinal)) yield break;
        var i = 0;
        while ((i = text.IndexOf(@"\begin{", i, StringComparison.Ordinal)) >= 0)
        {
            if (i > 0 && text[i - 1] == '\\') { i += 7; continue; }
            if (EnvironmentAt(text, i) is { } found)
            {
                yield return found;
                i = found.End;
            }
            else i += 7;
        }
    }

    /// <summary>A display environment starting at <paramref name="at"/> (its <c>\begin</c>), up to its matching <c>\end</c>.</summary>
    public static (int Start, int End, EpubV2Display Display)? EnvironmentAt(string text, int at)
    {
        var nameStart = at + 7;
        var close = text.IndexOf('}', nameStart);
        if (close < 0) return null;
        var env = text[nameStart..close];
        if (!Environments.Contains(env)) return null;
        var begin = @"\begin{" + env + "}";
        var end = @"\end{" + env + "}";
        var depth = 0;
        var j = at;
        while (j < text.Length)
        {
            var nextBegin = text.IndexOf(begin, j, StringComparison.Ordinal);
            var nextEnd = text.IndexOf(end, j, StringComparison.Ordinal);
            if (nextEnd < 0) return null;
            if (nextBegin >= 0 && nextBegin < nextEnd) { depth++; j = nextBegin + begin.Length; continue; }
            depth--;
            j = nextEnd + end.Length;
            if (depth == 0) return (at, j, Read(text[at..j]));
        }
        return null;
    }

    private static readonly Regex EmbedDisplay = new(
        @"^\\begin\{(?:DP)?(?<env>align|gather|equation|multline|flalign|alignat|eqnarray)(?<star>\*?)\}(?:\[[^\]]*\])?(?<body>.*)\\end\{(?:DP)?\k<env>\k<star>\}$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// An embed's raw LaTeX read as one display of maths, unnumbered (the outline counts no numbers in an embed), when it is
    /// one display environment: amsmath's, or a proofreaders' copy of one (<c>DPalign*</c>, <c>DPgather*</c>, whose
    /// <c>\lintertext</c> and <c>\rintertext</c> are <c>\intertext</c>). Null otherwise (a picture, a table, text…).
    /// </summary>
    public static EpubV2Display? FromEmbed(string code)
    {
        if (EmbedDisplay.Match(code.Trim()) is not { Success: true } m) return null;
        var body = Regex.Replace(m.Groups["body"].Value, @"\\[lr]intertext(?![A-Za-z])", @"\intertext");
        // Anything but maths inside (a picture, a table, a float) isn't a display.
        if (Regex.IsMatch(body, @"\\(?:includegraphics|begin\{(?:tikzpicture|tabular|figure|table|picture)\})")) return null;
        var env = m.Groups["env"].Value + m.Groups["star"].Value;
        return Read(@"\begin{" + env + "}" + body + @"\end{" + env + "}", "display", numbered: false);
    }

    private static readonly Regex IntertextCommand = new(@"\\(?:short)?intertext\s*(?=\{)", RegexOptions.Compiled);
    private static readonly Regex AlignedOpen = new(@"^\\begin\{alignedat\}\{(?<cols>\d+)\}", RegexOptions.Compiled);

    /// <summary>Whether a display holds an <c>\intertext</c> (text between its lines, which KaTeX doesn't know).</summary>
    public static bool HasIntertext(EpubV2Display d) => IntertextCommand.IsMatch(d.Tex);

    /// <summary>
    /// A display split at its <c>\intertext{…}</c> (and <c>\shortintertext</c>) into formulas and the text between them
    /// (4 Dec 2026, the reader check: the Calculus book's <c>aligned</c> with <c>\intertext</c> stayed raw LaTeX, cut off in
    /// Calibre). KaTeX has no <c>\intertext</c>; LaTeX prints the text as a paragraph between the lines, so the export does
    /// too: each formula part is a display of its own, the text between them. A per-row display's parts keep their lines
    /// (with each line's number, label and tag) in order, so the numbers the outline counted stay the same; any other
    /// display is split inside its alignment environment, each part closed and reopened.
    /// </summary>
    public static List<(string? Text, EpubV2Display? Display)> Segments(EpubV2Display d)
    {
        var parts = new List<(string? Text, EpubV2Display? Display)>();
        if (d.PerRow)
        {
            var cols = AlignedOpen.Match(d.Tex) is { Success: true } a ? a.Groups["cols"].Value : null;
            var rows = new List<EpubV2MathRow>();
            void Flush()
            {
                if (rows.Count == 0) return;
                var joined = string.Join(@"\\", rows.Select(r => r.Tex));
                var tex = rows.Count == 1 && d.Kind == "gather" ? rows[0].Tex
                    : d.Kind == "gather" ? @"\begin{gathered}" + joined + @"\end{gathered}"
                    : cols is not null ? $@"\begin{{alignedat}}{{{cols}}}" + joined + @"\end{alignedat}"
                    : @"\begin{aligned}" + joined + @"\end{aligned}";
                parts.Add((null, new EpubV2Display(d.Kind, rows.ToList(), tex) { RowsAlways = true }));
                rows.Clear();
            }
            foreach (var row in d.Rows)
            {
                var pieces = SplitIntertext(row.Tex);
                var mathPieces = pieces.Count(p => !p.IsText);
                var seen = 0;
                foreach (var (isText, value) in pieces)
                {
                    if (isText) { Flush(); parts.Add((value, null)); continue; }
                    // The row's number, label and tag go with its last formula piece (LaTeX ends the line there).
                    seen++;
                    rows.Add(seen == mathPieces ? row with { Tex = value } : new EpubV2MathRow(value, false, null, null));
                }
            }
            Flush();
            return parts;
        }
        foreach (var (isText, value) in SplitIntertext(d.Tex))
            parts.Add(isText ? (value, null) : (null, new EpubV2Display("equation", new[] { new EpubV2MathRow(value, false, null, null) }, value)));
        return parts;
    }

    /// <summary>
    /// LaTeX split at each <c>\intertext{…}</c>: formula pieces and text pieces, in order, empty pieces left out. An
    /// <c>\intertext</c> inside an environment (an <c>aligned</c>) closes it before the text and opens it again after;
    /// the <c>\\</c> before the text is dropped.
    /// </summary>
    public static List<(bool IsText, string Value)> SplitIntertext(string tex)
    {
        var parts = new List<(bool, string)>();
        var guard = 0;
        while (guard++ < 100 && IntertextCommand.Match(tex) is { Success: true } m)
        {
            if (EpubV2KatexTex.Group(tex, m.Index + m.Length) is not { } text) break;
            var before = tex[..m.Index];
            var after = tex[text.End..];
            // The innermost environment open at the \intertext.
            var open = new Stack<(string Name, string Header)>();
            foreach (Match e in Regex.Matches(before, @"\\(?<k>begin|end)\{(?<n>[^{}]+)\}(?<a>\{\d+\})?"))
            {
                if (e.Groups["k"].Value == "begin") open.Push((e.Groups["n"].Value, @"\begin{" + e.Groups["n"].Value + "}" + e.Groups["a"].Value));
                else if (open.Count > 0) open.Pop();
            }
            var head = Regex.Replace(before, @"(\\\\\s*)+$", "").TrimEnd();
            head = Regex.Replace(head, @"\\\\\s*$", "").TrimEnd();
            if (open.Count > 0)
            {
                var (name, header) = open.Peek();
                head += @"\end{" + name + "}";
                after = header + after;
            }
            if (!IsEmptyMath(head)) parts.Add((false, head));
            if (!string.IsNullOrWhiteSpace(text.Body)) parts.Add((true, text.Body.Trim()));
            tex = after;
        }
        if (!IsEmptyMath(tex)) parts.Add((false, tex.Trim()));
        return parts;
    }

    /// <summary>A formula piece with nothing to show: blank, or an environment holding only spaces and line breaks.</summary>
    private static bool IsEmptyMath(string tex) =>
        string.IsNullOrWhiteSpace(Regex.Replace(tex, @"\\(?:begin|end)\{[^{}]+\}(?:\{\d+\})?|\\\\|\\(?:nonumber|notag)\b", ""));

    /// <summary>
    /// KaTeX's MathML of a per-row display (an <c>aligned</c> or <c>gathered</c> table) with each line's number added as
    /// a last cell (an empty cell on an unnumbered line, so the columns stay aligned) and an id on each numbered line,
    /// so a reference lands on its line. <paramref name="number"/> and <paramref name="id"/> give, for the k-th numbered
    /// line (1-based), the text and id to write (tokens, filled when the chapter is written). Null when the MathML has
    /// no table with one row per line: the caller then writes the numbers beside the formula.
    /// </summary>
    public static string? WithRowNumbers(string mathml, EpubV2Display display, Func<int, string> number, Func<int, string> id)
    {
        XElement root;
        try { root = XElement.Parse(mathml); }
        catch (System.Xml.XmlException) { return null; }
        XNamespace m = "http://www.w3.org/1998/Math/MathML";
        // The table the formula is: math > semantics > (mrow >)* mtable, nothing beside it.
        var node = root;
        XElement? table = null;
        for (var depth = 0; depth < 6 && table is null; depth++)
        {
            var children = node.Elements().Where(e => e.Name.LocalName != "annotation" && e.Name.LocalName != "annotation-xml").ToList();
            if (children.Count != 1) return null;
            node = children[0];
            if (node.Name == m + "mtable") table = node;
            else if (node.Name.LocalName is not ("semantics" or "mrow" or "mstyle")) return null;
        }
        if (table is null) return null;
        var rows = table.Elements(m + "mtr").ToList();
        if (rows.Count != display.Rows.Count) return null;
        var k = 0;
        var marks = new List<(string Placeholder, string Value)>();
        for (var r = 0; r < rows.Count; r++)
        {
            var cell = new XElement(m + "mtd");
            if (display.Rows[r].Numbered)
            {
                k++;
                var idMark = $"@@lilia-id-{k}@@";
                var numberMark = $"@@lilia-no-{k}@@";
                marks.Add((idMark, id(k)));
                marks.Add((numberMark, number(k)));
                rows[r].SetAttributeValue("id", idMark);
                cell.Add(new XElement(m + "mspace", new XAttribute("width", "2em")), new XElement(m + "mtext", numberMark));
            }
            rows[r].Add(cell);
        }
        var columns = table.Attribute("columnalign")?.Value;
        if (columns is not null) table.SetAttributeValue("columnalign", columns + " right");
        var sb = new StringBuilder(root.ToString(SaveOptions.DisableFormatting));
        foreach (var (placeholder, value) in marks) sb.Replace(placeholder, value);
        return sb.ToString();
    }
}
