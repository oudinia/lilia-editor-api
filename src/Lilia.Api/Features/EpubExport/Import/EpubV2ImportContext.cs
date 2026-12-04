using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Lilia.Core.Entities.Epub;
using Lilia.Api.Features.EpubImport.Contracts;

namespace Lilia.Api.Features.EpubImport.Services;

/// <summary>
/// The import's state while one book is read: the router, what has been counted for the diagnostics, the notes waiting
/// for their text, the ids something links to, and how an image path in the book becomes the image's bytes.
/// </summary>
public sealed class EpubV2ImportContext
{
    public required EpubV2ImportRouter Router { get; init; }
    public required bool Epub2 { get; init; }
    /// <summary>An image's src, relative to the page being read, as a data: URL; null when it isn't in the book.</summary>
    public required Func<string, EpubV2ImageLookup> Image { get; init; }

    public string Chapter { get; set; } = "";

    /// <summary>Notes by id (<c>aside epub:type=footnote id=…</c>), as LML.</summary>
    public Dictionary<string, string> Notes { get; } = new(StringComparer.Ordinal);
    /// <summary>Ids a cross-reference points to: those blocks keep their id as a label.</summary>
    public HashSet<string> Referenced { get; } = new(StringComparer.Ordinal);

    /// <summary>The book's table of contents block was made (from its nav or its own contents page): only one per book.</summary>
    public bool ContentsMade { get; set; }

    public int Formulas { get; set; }
    public int FormulasConverted { get; set; }
    public int MathPictures { get; set; }
    public int Images { get; set; }

    // Counted diagnostics: one row per (code, construct), with how many and a first example.
    private readonly Dictionary<(string Code, string Construct), (EpubV2ImportDiagnostic First, int Count)> _counted = new();
    public List<EpubV2ImportDiagnostic> BlockDiagnostics { get; } = new();

    public void Count(string code, string construct, string category, string severity, string message, string? action = null, string? snippet = null)
    {
        var key = (code, construct);
        if (_counted.TryGetValue(key, out var c)) _counted[key] = (c.First, c.Count + 1);
        else _counted[key] = (new EpubV2ImportDiagnostic(category, severity, code, message, action, null, $"{Chapter} {construct}".Trim(), Short(snippet)), 1);
    }

    public IEnumerable<EpubV2ImportDiagnostic> Counted() => _counted.Select(kv => kv.Value.Count == 1 ? kv.Value.First
        : kv.Value.First with { Message = $"{kv.Value.First.Message} ({kv.Value.Count} times)" });

    public static string? Short(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length <= 200 ? s : s[..197] + "...";
    }

    /// <summary>A warning shown on the block in the review (and its diagnostic row).</summary>
    public void Warn(EpubV2ImportedBlock block, string code, string category, string severity, string message, string? action = null, string? snippet = null)
    {
        block.Warnings.Add(message);
        BlockDiagnostics.Add(new EpubV2ImportDiagnostic(category, severity, code, message, action, block.Id, Chapter, Short(snippet)));
    }
}

/// <param name="Drop">The picture can't be shown at all (an empty file): the figure keeps its place and caption, without a
/// source, so every export draws its placeholder.</param>
public sealed record EpubV2ImageLookup(string? DataUrl, string? Problem, bool Drop = false);

/// <summary>
/// Inline XHTML read into Lilia's inline LML (<c>**bold**</c>, <c>$x^2$</c>, <c>\href{…}{…}</c>, <c>@cite{key}</c>,
/// <c>\footnote{…}</c>) through the inline rows: an element's mark is its row's (<see cref="EpubV2ImportRouter.Inline"/>),
/// and a delimited mark is written with its row's <c>lml_syntax</c>. What no row names keeps its text, counted in the
/// diagnostics. Text is escaped so it stays text (<c>\</c>, <c>$</c>, braces, <c>~</c>, <c>^</c>).
/// </summary>
public sealed class EpubV2InlineReader
{
    public const char NoteOpen = '\uE000', NoteClose = '\uE001';

    /// <summary>
    /// A <c>&lt;br/&gt;</c> and a no-break space while a text is read, settled by <see cref="Tidy"/> (4 Dec 2026, the tester's
    /// Keats). A <c>br</c> was written <c>\newline</c>, which the editor showed as those letters in every line of verse; it is
    /// now a line break in the text (<c>\n</c>), the editor's own (a hard break). A no-break space was always a tie (<c>~</c>):
    /// standing alone (an empty table cell's <c>&amp;nbsp;</c>) the editor printed a tilde, two in a row (<c>C~~Core</c>) read
    /// as strikethrough, and a heading showed <c>Mr.~Leigh Hunt</c>. Now a tie only between two characters, else a space;
    /// and in one-line text (a heading) a space.
    /// </summary>
    public const char LineBreak = '\uE002', NoBreakSpace = '\uE003';

    private readonly EpubV2ImportContext _ctx;

    public EpubV2InlineReader(EpubV2ImportContext ctx) => _ctx = ctx;

    /// <summary>The LaTeX spelling of a delimited mark, used when its delimiters would be misread (a mark inside a
    /// word, or one whose text starts with its own delimiter). The export's parser reads both.</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["bold"] = "textbf", ["italic"] = "emph", ["underline"] = "underline", ["strike"] = "sout", ["code"] = "texttt",
        ["superscript"] = "textsuperscript", ["subscript"] = "textsubscript", ["highlight"] = "hl",
    };

    /// <summary>A piece of LML; a delimited mark also keeps its key, text and LaTeX form, so touching marks of one kind
    /// merge (<c>*m*</c><c>*c*</c> would read as <c>*m**c*</c>) and a mark inside a word takes its LaTeX form.</summary>
    private sealed record Piece(string Lml, string? Alias = null, string? Key = null, string? Body = null, string? Open = null, string? Close = null, string? Command = null);

    public static readonly HashSet<string> Phrasing = new(StringComparer.Ordinal)
    {
        "a", "abbr", "b", "bdi", "bdo", "big", "br", "cite", "code", "data", "del", "dfn", "em", "font", "i", "img", "ins", "kbd",
        "label", "mark", "math", "nobr", "q", "rp", "rt", "ruby", "s", "samp", "small", "span", "strike", "strong", "sub", "sup",
        "time", "tt", "u", "var", "wbr",
    };

    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal) { "script", "style", "template", "noscript" };

    public static string Local(XElement e) => e.Name.LocalName;

    /// <summary>The LML of an element's content (or of a list of nodes), whitespace collapsed, trimmed.</summary>
    public string Read(XElement el) => Tidy(Join(Pieces(el.Nodes())));

    public string Read(IEnumerable<XNode> nodes) => Tidy(Join(Pieces(nodes)));

    /// <summary>Text that is one line (a heading): a line break or a no-break space is a space.</summary>
    public string ReadLine(XElement el) => Tidy(Join(Pieces(el.Nodes())), oneLine: true);

    public string ReadLine(IEnumerable<XNode> nodes) => Tidy(Join(Pieces(nodes)), oneLine: true);

    private static string Tidy(string s, bool oneLine = false)
    {
        s = Regex.Replace(s, @"[ \t\r\n\u000C]+", " ");
        if (s.IndexOf(NoBreakSpace) >= 0)
        {
            var text = s;
            s = Regex.Replace(text, NoBreakSpace + "+", m =>
            {
                var before = m.Index > 0 ? text[m.Index - 1] : ' ';
                var after = m.Index + m.Length < text.Length ? text[m.Index + m.Length] : ' ';
                return oneLine || before is ' ' or LineBreak or '~' || after is ' ' or LineBreak or '~' ? " " : "~";
            });
            s = Regex.Replace(s, " {2,}", " ");
        }
        if (s.IndexOf(LineBreak) >= 0)
            s = oneLine ? Regex.Replace(s.Replace(LineBreak, ' '), " {2,}", " ") : Regex.Replace(s, " ?" + LineBreak + " ?", "\n");
        s = s.Trim();
        // [@cite{a}, @cite{b}] (the export's bracketed citation) reads back as one citation.
        s = Regex.Replace(s, @"\[(@cite\{[^{}]*\}(?:\s*[,;]\s*@cite\{[^{}]*\})*)\]",
            m => "@cite{" + string.Join(",", Regex.Matches(m.Groups[1].Value, @"@cite\{([^{}]*)\}").Select(x => x.Groups[1].Value)) + "}");
        return s;
    }

    private static string Join(List<Piece> pieces)
    {
        for (var i = pieces.Count - 1; i > 0; i--)
        {
            var (a, b) = (pieces[i - 1], pieces[i]);
            if (a.Key is null || a.Key != b.Key || a.Open is null) continue;
            var body = a.Body + b.Body;
            pieces[i - 1] = a with { Lml = a.Open + body + a.Close, Body = body, Alias = a.Command is null ? null : $"\\{a.Command}{{{InCommand(body)}}}" };
            pieces.RemoveAt(i);
        }
        var sb = new StringBuilder();
        for (var i = 0; i < pieces.Count; i++)
        {
            var p = pieces[i];
            if (p.Alias is not null)
            {
                var prev = sb.Length > 0 ? sb[^1] : ' ';
                var next = i + 1 < pieces.Count && pieces[i + 1].Lml.Length > 0 ? pieces[i + 1].Lml[0] : ' ';
                // Inside a word a Markdown-like delimiter (* _ `) isn't read as a mark (2*3*4 is arithmetic): the LaTeX form is.
                // x^2^ and H%%2%%O are written inside words on purpose, and read so.
                var markdownLike = p.Lml.Length > 0 && p.Lml[0] is '*' or '_' or '`';
                sb.Append(markdownLike && (char.IsLetterOrDigit(prev) || char.IsLetterOrDigit(next)) ? p.Alias : p.Lml);
            }
            else sb.Append(p.Lml);
        }
        return sb.ToString();
    }

    private List<Piece> Pieces(IEnumerable<XNode> nodes)
    {
        var list = new List<Piece>();
        foreach (var node in nodes)
        {
            switch (node)
            {
                case XText t:
                    list.Add(new Piece(Escape(t.Value)));
                    break;
                case XElement e:
                    list.AddRange(Element(e));
                    break;
            }
        }
        return list;
    }

    /// <summary>Text as LML that reads back as the same text.</summary>
    /// <summary>
    /// A mark's text inside its LaTeX command (<c>\underline{…}</c>), where the export reads it as LaTeX: <c>_ &amp; # %</c>
    /// outside maths escaped (4 Dec 2026, the tester's linear-algebra book: an underlined blank, "\underline{_}", stopped the
    /// PDF with "Missing $ inserted").
    /// </summary>
    internal static string InCommand(string body) =>
        string.Concat(System.Text.RegularExpressions.Regex.Split(body, @"(\$[^$]*\$)")
            .Select(part => part.StartsWith('$') && part.EndsWith('$') && part.Length > 1 ? part
                : System.Text.RegularExpressions.Regex.Replace(part, @"(?<!\\)([_&#%])", @"\$1")));

    public static string Escape(string text)
    {
        // A blank to fill in ("U is __________"): two underscores open an underline in Lilia's text, so the run came out as
        // "\underline{_}" and stopped the PDF (the tester's linear-algebra book, 4 Dec 2026). Each underscore of a run escaped.
        if (text.Contains("__", StringComparison.Ordinal))
            text = System.Text.RegularExpressions.Regex.Replace(text, "_{2,}", m => new string('\uE00F', m.Length));
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\textbackslash{}"); break;
                case '$': sb.Append(@"\$"); break;
                case '{': sb.Append(@"\{"); break;
                case '}': sb.Append(@"\}"); break;
                case '~': sb.Append(@"\textasciitilde{}"); break;
                case '\uE00F': sb.Append(@"\_"); break;
                case '^': sb.Append(@"\textasciicircum{}"); break;
                case '\u00A0': sb.Append(NoBreakSpace); break;
                case NoteOpen or NoteClose or LineBreak or NoBreakSpace: break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private IEnumerable<Piece> Element(XElement e)
    {
        var name = Local(e);
        if (Skipped.Contains(name)) yield break;
        var info = EpubV2Xhtml.Info(e);
        if (name == "br") { yield return new Piece(LineBreak.ToString()); yield break; }
        if (_ctx.Router.IsDroppedMarker(info))
        {
            _ctx.Count("EPUB.PAGE_MARKER", "page break", "auto_shimmed", "info",
                "Print page markers were left out: a reflowed Lilia document has no print pages.");
            yield break;
        }
        if (name == "img")
        {
            yield return new Piece(InlineImage(e));
            yield break;
        }
        // The export's last resort for a formula it could neither write as MathML nor draw: its LaTeX as code.tex.
        if (name == "code" && EpubV2Xhtml.HasClass(e, "tex"))
        {
            _ctx.Formulas++;
            yield return new Piece($"${e.Value.Trim()}$");
            yield break;
        }
        if (EpubV2Xhtml.HasClass(e, "lilia-missing-image")) yield break; // the export's placeholder for a picture it couldn't pack
        var row = _ctx.Router.Inline(info);
        if (row is null)
        {
            if (name is not ("span" or "font" or "small" or "big" or "bdi" or "bdo" or "wbr" or "time" or "data" or "label" or "nobr"))
                _ctx.Count("EPUB.UNMAPPED_INLINE", $"<{name}>", "auto_shimmed", "info",
                    $"<{name}> has no inline mapping in the EPUB catalog: its text was kept, without formatting.", null, e.Value);
            if (name == "q") { yield return new Piece("“"); foreach (var p in Pieces(e.Nodes())) yield return p; yield return new Piece("”"); }
            else foreach (var p in Pieces(e.Nodes())) yield return p;
            yield break;
        }
        foreach (var p in Mark(e, info, row)) yield return p;
    }

    private IEnumerable<Piece> Mark(XElement e, EpubV2ElementInfo info, EpubInlineMapping row)
    {
        switch (row.TemplateKey)
        {
            case "inline-mark":
            {
                var delims = EpubV2ImportRouter.Delimiters(row);
                var literal = (row.LmlSyntax ?? "").Contains("code", StringComparison.Ordinal);
                var inner = literal ? Escape(Regex.Replace(e.Value, @"\s+", " ")) : Join(Pieces(e.Nodes()));
                var (lead, body, trail) = SplitSpace(inner);
                if (body.Length == 0) { yield return new Piece(lead + trail); yield break; }
                if (lead.Length > 0) yield return new Piece(lead);
                var alias = Aliases.TryGetValue(row.MarkKey, out var cmd) ? $"\\{cmd}{{{body}}}" : null;
                if (delims is { } d && !body.StartsWith(d.Open[0]) && !body.EndsWith(d.Close[^1]) && !body.Contains(d.Close, StringComparison.Ordinal))
                    yield return new Piece(d.Open + body + d.Close, alias, row.MarkKey, body, d.Open, d.Close, cmd);
                else yield return new Piece(alias ?? body);
                if (trail.Length > 0) yield return new Piece(trail);
                yield break;
            }
            case "inline-math" when Local(e) != "math":
            {
                // A formula written as text (EPUB 2's span class="math"): its letters, scripts and symbols as LaTeX.
                var tex = EpubV2MathMLToLatex.FromText(e);
                _ctx.Formulas++;
                if (tex.Length > 0) yield return new Piece($"${tex}$");
                yield break;
            }
            case "inline-math":
            {
                var (tex, display) = Math(e);
                if (tex.Length == 0) yield break;
                yield return new Piece(display ? $"$${tex}$$" : $"${tex}$");
                yield break;
            }
            case "noteref":
            {
                var id = Fragment((string?)e.Attribute("href"));
                if (id is null) { foreach (var p in Pieces(e.Nodes())) yield return p; yield break; }
                yield return new Piece($"\\footnote{{{NoteOpen}{id}{NoteClose}}}");
                yield break;
            }
            case "citation":
            {
                var href = (string?)e.Attribute("href") ?? "";
                if (EpubV2ImportRouter.KeyFromHref(row, href) is { } key) { yield return new Piece($"@cite{{{key}}}"); yield break; }
                foreach (var p in Pieces(e.Nodes())) yield return p;
                yield break;
            }
            case "cross-reference":
            {
                foreach (var p in Xref(e, row)) yield return p;
                yield break;
            }
            case "link":
            {
                var href = ((string?)e.Attribute("href") ?? "").Trim();
                if (href.Length == 0) { foreach (var p in Pieces(e.Nodes())) yield return p; yield break; }
                if (!Uri.TryCreate(href, UriKind.Absolute, out var uri) || uri.Scheme is "file")
                {
                    // A link inside the book is a cross-reference, through the cross-reference row.
                    if (_ctx.Router.Catalog.Inlines.Values.FirstOrDefault(r => r.TemplateKey == "cross-reference") is { } xref)
                    {
                        foreach (var p in Xref(e, xref)) yield return p;
                        yield break;
                    }
                }
                var text = Join(Pieces(e.Nodes())).Trim();
                if (uri is null || uri.Scheme is not ("http" or "https" or "mailto"))
                {
                    _ctx.Count("EPUB.LINK_KEPT_AS_TEXT", "a[href]", "parse_ambiguity", "info",
                        "Links that aren't http, https or mailto were kept as their text.", null, href);
                    yield return new Piece(text);
                    yield break;
                }
                var url = uri.AbsoluteUri.Replace("{", "%7B").Replace("}", "%7D");
                yield return new Piece(text.Length == 0 || text == href ? $"\\url{{{url}}}" : $"\\href{{{url}}}{{{text}}}");
                yield break;
            }
            default:
                _ctx.Count("EPUB.UNMAPPED_INLINE", $"{row.MarkKey}", "auto_shimmed", "info",
                    $"The inline mark '{row.MarkKey}' has no reader in the import yet (template {row.TemplateKey}): its text was kept.");
                foreach (var p in Pieces(e.Nodes())) yield return p;
                yield break;
        }
    }

    private IEnumerable<Piece> Xref(XElement e, EpubInlineMapping row)
    {
        var href = (string?)e.Attribute("href") ?? "";
        var key = EpubV2ImportRouter.KeyFromHref(row, href);
        var text = Join(Pieces(e.Nodes())).Trim();
        // A link into the bibliography (EPUB 2 has no role to say so): a citation, through the citation row's pattern.
        if (_ctx.Router.Catalog.Inlines.Values.FirstOrDefault(r => r.TemplateKey == "citation") is { } citeRow
            && EpubV2ImportRouter.KeyFromHref(citeRow, href) is { } citeKey)
        {
            yield return new Piece($"@cite{{{citeKey}}}");
            yield break;
        }
        // The export writes the target's number as the link's text ("1", "(2)", "Equation (1)"): that is what @ref prints.
        var plain = Regex.Replace(text, @"[\s~]+", " ");
        if (key is not null && Regex.IsMatch(plain, @"^(?=.*\d)(?:\p{L}[\p{L}.]*\s+)?[\(\[]?[0-9A-Za-z]{1,4}(?:[.\-][0-9A-Za-z]{1,4}){0,4}[\)\]]?$"))
        {
            _ctx.Referenced.Add(key);
            text = plain;
            var kind = Regex.Match(text, @"^(\p{L}[\p{L}.]*)\s+");
            var paren = Regex.IsMatch(text, @"\(\s*[0-9A-Za-z.\-]+\s*\)$");
            var reference = paren ? $"\\eqref{{{key}}}" : $"@ref{{{key}}}";
            yield return new Piece(kind.Success ? $"{kind.Groups[1].Value} {reference}" : reference);
            yield break;
        }
        // Any other internal link: its words stay, the link doesn't (Lilia links only to labelled blocks).
        if (key is not null)
            _ctx.Count("EPUB.INTERNAL_LINK", "a[href^=#]", "auto_shimmed", "info",
                "Links inside the book whose text isn't a number were kept as their text.", null, text);
        yield return new Piece(text);
    }

    private static (string Lead, string Body, string Trail) SplitSpace(string s)
    {
        var start = 0;
        while (start < s.Length && char.IsWhiteSpace(s[start])) start++;
        var end = s.Length;
        while (end > start && char.IsWhiteSpace(s[end - 1])) end--;
        return (s[..start].Length > 0 ? " " : "", s[start..end], s[end..].Length > 0 ? " " : "");
    }

    public static string? Fragment(string? href)
    {
        if (string.IsNullOrEmpty(href)) return null;
        var hash = href.IndexOf('#');
        return hash < 0 || hash == href.Length - 1 ? null : Uri.UnescapeDataString(href[(hash + 1)..]);
    }

    /// <summary>A <c>math</c> element's LaTeX (counted, and reported when the MathML needed converting).</summary>
    public (string Tex, bool Display) Math(XElement math)
    {
        _ctx.Formulas++;
        var result = EpubV2MathMLToLatex.Read(math);
        if (result.Source == "converted")
        {
            _ctx.FormulasConverted++;
            _ctx.Count("EPUB.MATHML_CONVERTED", "math", "auto_shimmed", "info",
                "Formulas without their LaTeX in the book were converted from MathML: check them.", null, result.Latex);
        }
        foreach (var u in result.Unsupported)
            _ctx.Count("EPUB.MATHML_UNSUPPORTED", u, "parse_ambiguity", "warning",
                $"MathML <{u}> isn't converted to LaTeX: the formula keeps only its text there.", "Check the formula, and correct it in the editor.", result.Latex);
        var display = (string?)math.Attribute("display") == "block" || (string?)math.Attribute("mode") == "display";
        return (result.Latex.Trim(), display);
    }

    /// <summary>An image inside text: its alt text as inline maths when it is LaTeX (a maths picture), else as text.</summary>
    private string InlineImage(XElement img)
    {
        var alt = ((string?)img.Attribute("alt") ?? "").Trim();
        if (alt.Length > 0 && EpubV2MathMLToLatex.LooksLikeLatex(alt))
        {
            _ctx.MathPictures++;
            _ctx.Count("EPUB.MATH_PICTURE", "img", "auto_shimmed", "info",
                "Pictures of formulas were read as maths from their alt text.", null, alt);
            return $"${EpubV2MathMLToLatex.StripDisplaystyle(alt)}$";
        }
        _ctx.Count("EPUB.INLINE_IMAGE", "img", "parse_ambiguity", "warning",
            "Pictures inside a line of text can't stay there in Lilia: their alt text was kept instead.",
            "Add the picture as a figure if it matters.", alt);
        return alt.Length > 0 ? $"[{Escape(alt)}]" : "";
    }
}

/// <summary>Small XHTML helpers: an element's classes, epub:type and role.</summary>
public static class EpubV2Xhtml
{
    public static readonly XNamespace Ops = "http://www.idpf.org/2007/ops";

    public static EpubV2ElementInfo Info(XElement e)
    {
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in e.Attributes())
        {
            if (a.IsNamespaceDeclaration) continue;
            var key = a.Name.Namespace == Ops ? "epub:" + a.Name.LocalName : a.Name.LocalName;
            attrs[key] = a.Value;
        }
        return Info(e.Name.LocalName, attrs);
    }

    public static EpubV2ElementInfo Info(string name, Dictionary<string, string> attrs)
    {
        static HashSet<string> Tokens(string? v) => (v ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        return new EpubV2ElementInfo(name, Tokens(attrs.GetValueOrDefault("class")), Tokens(attrs.GetValueOrDefault("epub:type")),
            attrs.GetValueOrDefault("role")?.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(), attrs);
    }

    public static bool HasClass(XElement e, string cls) =>
        ((string?)e.Attribute("class") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls, StringComparer.Ordinal);
}
