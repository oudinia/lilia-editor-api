using System.Text.RegularExpressions;
using System.Xml.Linq;
using Lilia.Core.Entities.Epub;

using Lilia.Api.Features.EpubImport.Contracts;

namespace Lilia.Api.Features.EpubImport.Services;

/// <summary>What a block reader uses: the context, the inline reader, and the walker it hands nested content back to.</summary>
public interface IEpubV2Walker
{
    EpubV2ImportContext Ctx { get; }
    EpubV2InlineReader Inline { get; }
    /// <summary>A block of <paramref name="row"/>'s type, from <paramref name="source"/> (its id becomes the anchor).</summary>
    EpubV2ImportedBlock Make(EpubBlockMapping row, Dictionary<string, object?> content, XElement? source = null);
    void Emit(EpubV2ImportedBlock block);
    /// <summary>Reads an element's child nodes as blocks, as a page's body is read (used for content a reader doesn't
    /// take itself: a front-matter section's lists, a figure's stray paragraphs).</summary>
    void Children(IEnumerable<XNode> nodes);
    /// <summary>The last block of the chapter being read (a caption written after its figure joins it).</summary>
    EpubV2ImportedBlock? Last { get; }
    /// <summary>A caption written before its block (the export's code listing caption), waiting for it.</summary>
    string? PendingCaption { get; set; }
    /// <summary>Takes back the chapter's last block (a heading that turns out to be a part of the next block).</summary>
    void RemoveLast();
    /// <summary>Inside a poem (a container whose epub:type or class says poem, verse, stanza or song).</summary>
    bool InPoem { get; }
}

/// <summary>
/// The import's block readers, one per <c>template_key</c> of <c>epub_block_mappings</c>: each is the reverse of the
/// export writer of the same key (<c>EpubV2BlockWriters</c>), and reads what that writer writes (its classes, its slots)
/// as well as what other tools write for the same construct. The row (chosen by <see cref="EpubV2ImportRouter"/>) gives
/// the block type and variant; a reader only knows the shape of the content.
///
/// <para>A row whose template has no reader here becomes a visible paragraph with a warning, never a lost block.</para>
/// </summary>
public static class EpubV2BlockReaders
{
    public static readonly IReadOnlyDictionary<string, Action<XElement, EpubV2BlockRoute, IEpubV2Walker>> ByTemplate =
        new Dictionary<string, Action<XElement, EpubV2BlockRoute, IEpubV2Walker>>(StringComparer.Ordinal)
        {
            ["heading"] = Heading,
            ["paragraph"] = Paragraph,
            ["equation"] = Equation,
            ["figure"] = Figure,
            ["latex-picture"] = Figure,
            ["table"] = Table,
            ["code"] = Code,
            ["list"] = List,
            ["blockquote"] = Blockquote,
            ["verse"] = Verse,
            ["theorem"] = Theorem,
            ["abstract"] = Abstract,
            ["title-page"] = TitlePage,
            ["bibliography"] = Bibliography,
            ["toc"] = (el, route, w) => Contents(route.Row, w, el),
            ["note"] = Note,
            ["algorithm"] = Algorithm,
            ["callout"] = Callout,
            ["section-wrapper"] = SectionWrapper,
            ["aside"] = Aside,
            ["cover"] = Cover,
            ["rule"] = (el, route, w) => w.Emit(w.Make(route.Row, new Dictionary<string, object?>(), el)),
        };

    private static string L(XElement e) => e.Name.LocalName;

    private static IEnumerable<XElement> Kids(XElement e, string name) => e.Elements().Where(x => L(x) == name);

    private static Dictionary<string, object?> C(params (string Key, object? Value)[] fields)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in fields) if (v is not null && !(v is string s && s.Length == 0)) d[k] = v;
        return d;
    }

    /// <summary>A copy without the parts the export adds for display (section numbers, caption labels, equation
    /// numbers, reference numbers, back links): they are made again from the document, not stored.</summary>
    private static XElement Without(XElement e, params string[] classes)
    {
        var copy = new XElement(e);
        foreach (var x in copy.Descendants().Where(d => classes.Any(c => EpubV2Xhtml.HasClass(d, c))).ToList()) x.Remove();
        return copy;
    }

    /// <summary>Paragraph children as text, a blank line between them (how the export splits a block's text).</summary>
    private static string Paragraphs(IEpubV2Walker w, IEnumerable<XElement> ps) =>
        string.Join("\n\n", ps.Select(p => w.Inline.Read(p)).Where(t => t.Length > 0));

    // ── Readers ──────────────────────────────────────────────────

    private static void Heading(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var level = route.HeadingLevel ?? 1;
        var text = w.Inline.ReadLine(Without(el, "secno"));
        if (text.Length == 0) return;
        var row = w.Ctx.Router.Row(route.Row.BlockType, level == 1 ? "level-1" : "") ?? route.Row;
        w.Emit(w.Make(row, C(("text", text), ("level", level)), el));
    }

    private static void Paragraph(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var nodes = el.Nodes().Where(n => n is not XText t || !string.IsNullOrWhiteSpace(t.Value)).ToList();
        // A paragraph holding only a formula is an equation; only a picture, a figure (or a formula, by its alt text).
        if (nodes.Count == 1 && nodes[0] is XElement only)
        {
            if (L(only) == "math" && w.Ctx.Router.RouteByInner("math") is { } eq) { Equation(only, eq, w); return; }
            if (L(only) == "img" && w.Ctx.Router.RouteByInner("img") is { } fig) { Figure(only, fig, w); return; }
            // A paragraph that is only a note's reference is a footnote block (the export's noteref-only paragraph; an
            // EPUB 2 noteref has only its class): the block's text is the note's, filled in when the note is read.
            if (L(only) == "a" && w.Ctx.Router.Row("footnote") is { } note
                && EpubV2InlineReader.Fragment((string?)only.Attribute("href")) is { } noteId
                && (w.Ctx.Router.Inline(EpubV2Xhtml.Info(only)) is { TemplateKey: "noteref" } || EpubV2Xhtml.HasClass(el, "noteref-only") || EpubV2Xhtml.HasClass(only, "noteref")))
            {
                w.Emit(w.Make(note, C(("text", $"{EpubV2InlineReader.NoteOpen}{noteId}{EpubV2InlineReader.NoteClose}")), el));
                return;
            }
        }
        // A caption written as its own paragraph: before a code listing (the export's), or after a figure or table (EPUB 2).
        if (EpubV2Xhtml.HasClass(el, "caption"))
        {
            var caption = Caption(w, el);
            if (EpubV2Xhtml.HasClass(el, "code-caption")) { w.PendingCaption = caption; return; }
            if (w.Last is { Type: "figure" or "table" or "algorithm" } last && !last.Content.ContainsKey("caption") && caption.Length > 0)
            {
                last.Content["caption"] = caption;
                return;
            }
        }
        // A stanza (4 Dec 2026, the tester's Keats): its lines, ended by <br/>, in a poem's container. A verse quote, whose
        // lines the editor and the PDF keep (the export's verse is a blockquote of that variant).
        if (w.InPoem && el.Descendants().Any(d => L(d) == "br") && w.Ctx.Router.Row("blockquote", "verse") is { } verseRow)
        {
            var verse = w.Inline.Read(el);
            if (verse.Length > 0) w.Emit(w.Make(verseRow, C(("text", verse), ("variant", "verse")), el));
            return;
        }
        var text = w.Inline.Read(el);
        if (text.Length == 0) return;
        w.Emit(w.Make(route.Row, C(("text", text)), el));
    }

    /// <summary>The formulas of a table whose every row holds at most one non-empty cell, that cell only a formula; else null.</summary>
    internal static List<XElement>? LayoutMaths(XElement table)
    {
        var formulas = new List<XElement>();
        foreach (var tr in table.Descendants().Where(d => L(d) == "tr"))
        {
            var filled = tr.Elements().Where(c => L(c) is "td" or "th")
                .Select(c => c.Nodes().Where(n => n is XElement || n is XText t && !string.IsNullOrWhiteSpace(t.Value)).ToList())
                .Where(nodes => nodes.Count > 0).ToList();
            if (filled.Count == 0) continue;
            if (filled.Count > 1 || filled[0].Count != 1 || filled[0][0] is not XElement { Name.LocalName: "math" } math) return null;
            formulas.Add(math);
        }
        return formulas;
    }

    private static readonly Regex ContentsTitle = new(
        @"^\s*((table\s+of\s+)?contents|brief\s+contents|detailed\s+contents|table\s+des\s+mati[eè]res|sommaire|[ií]ndice(\s+general)?|contenidos?|inhalt(sverzeichnis)?)\s*[:.]?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The book's own table of contents becomes Lilia's (4 Dec 2026, the tester's Moby-Dick: its contents page came in
    /// as a heading and a list of the chapters' names): one table-of-contents block, which the editor and the exports
    /// fill from the document's headings, and the "Contents" heading before it is dropped. Only one per book: a second
    /// contents list (a part's list of its chapters) is left out, counted.
    /// </summary>
    internal static void Contents(EpubBlockMapping row, IEpubV2Walker w, XElement? source)
    {
        if (w.Last is { Type: "heading" } h && h.Content.GetValueOrDefault("text") is string t && ContentsTitle.IsMatch(t)) w.RemoveLast();
        if (w.Ctx.ContentsMade)
        {
            w.Ctx.Count("EPUB.CONTENTS_LIST", "contents list", "auto_shimmed", "info",
                "A list of links to the book's chapters was left out: the document has its table of contents, which Lilia makes from the headings.");
            return;
        }
        w.Ctx.ContentsMade = true;
        w.Emit(w.Make(row, new Dictionary<string, object?>(), source));
    }

    /// <summary>
    /// A list that is the book's contents: at least three items, nearly all (80 %) only a link to a page of the book (or a
    /// place in one), with no other text; nested lists of the same kind are allowed.
    /// </summary>
    internal static bool IsContentsList(XElement list)
    {
        var items = list.Elements().Where(x => L(x) == "li").ToList();
        if (items.Count < 3) return false;
        var links = items.Count(li =>
        {
            var own = li.Nodes().Where(n => n is not XElement x || L(x) is not ("ul" or "ol")).ToList();
            var anchors = own.OfType<XElement>().SelectMany(x => x.DescendantsAndSelf()).Where(x => L(x) == "a").ToList();
            if (anchors.Count != 1) return false;
            var href = ((string?)anchors[0].Attribute("href") ?? "").Trim();
            if (href.Length == 0 || Regex.IsMatch(href, "^(https?|mailto|ftp):", RegexOptions.IgnoreCase)) return false;
            var all = string.Concat(own.Select(n => n is XElement x ? x.Value : ((XText)n).Value));
            return Regex.Replace(all, @"\s+", "") == Regex.Replace(anchors[0].Value, @"\s+", "");
        });
        return links >= 3 && links * 5 >= items.Count * 4;
    }

    private static readonly Regex Aligned = new(@"^\\begin\{(aligned|align\*?|gathered|gather\*?|split)\}([\s\S]*)\\end\{\1\}$", RegexOptions.Compiled);

    /// <summary>An equation: from its MathML, or from a picture's alt text (an EPUB 2 book's maths picture).</summary>
    private static void Equation(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var math = L(el) == "math" ? el : el.Descendants().FirstOrDefault(d => L(d) == "math");
        string tex;
        var fromPicture = false;
        if (math is not null) tex = w.Inline.Math(math).Tex;
        // EPUB 2: a simple formula written as text (span.math), or the LaTeX kept as code.tex when nothing else could be made.
        else if (el.DescendantsAndSelf().FirstOrDefault(d => L(d) == "code" && EpubV2Xhtml.HasClass(d, "tex")) is { } code) { tex = code.Value.Trim(); w.Ctx.Formulas++; }
        else if (el.DescendantsAndSelf().FirstOrDefault(d => L(d) == "span" && EpubV2Xhtml.HasClass(d, "math")) is { } text) { tex = EpubV2MathMLToLatex.FromText(text); w.Ctx.Formulas++; }
        else if ((L(el) == "img" ? el : el.Descendants().FirstOrDefault(d => L(d) == "img")) is { } img
                 && ((string?)img.Attribute("alt") ?? "").Trim() is { Length: > 0 } alt && EpubV2MathMLToLatex.LooksLikeLatex(alt))
        {
            tex = EpubV2MathMLToLatex.StripDisplaystyle(alt);
            fromPicture = true;
            w.Ctx.MathPictures++;
            w.Ctx.Count("EPUB.MATH_PICTURE", "img", "auto_shimmed", "info", "Pictures of formulas were read as maths from their alt text.", null, alt);
        }
        else
        {
            // The row says equation, but there is no formula: keep the words.
            var words = w.Inline.Read(Without(el, "eq-number"));
            if (words.Length == 0) return;
            var p = w.Make(w.Ctx.Router.Row("paragraph") ?? route.Row, C(("text", words)), el);
            w.Ctx.Warn(p, "EPUB.EQUATION_WITHOUT_MATH", "parse_ambiguity", "warning", "An equation without MathML or a picture of a formula was kept as text.", null, words);
            w.Emit(p);
            return;
        }
        if (tex.Length == 0) return;
        var numbered = el.Descendants().Any(d => EpubV2Xhtml.HasClass(d, "eq-number"));
        var mode = numbered ? "display" : "display*";
        var row = route.Row;
        if (Aligned.Match(tex.Trim()) is { Success: true } m && m.Groups[1].Value is "aligned" or "align" or "align*")
        {
            tex = m.Groups[2].Value.Trim();
            mode = numbered ? "align" : "align*";
            row = w.Ctx.Router.Row(route.Row.BlockType, "align") ?? row;
        }
        else if (route.Row.Variant == "align") mode = numbered ? "align" : "align*";
        var block = w.Make(row, C(("latex", tex), ("equationMode", mode)), L(el) == "math" ? el.Parent ?? el : el);
        if (fromPicture) { block.Confidence = 60; w.Ctx.Warn(block, "EPUB.MATH_FROM_PICTURE", "auto_shimmed", "info", "Read from a picture's alt text: check the formula."); }
        else if (math is not null && EpubV2MathMLToLatex.Read(math).Source == "converted") block.Confidence = 70;
        w.Emit(block);
    }

    /// <summary>The caption's text without the export's label ("Figure 1: ").</summary>
    private static string Caption(IEpubV2Walker w, XElement? caption)
    {
        if (caption is null) return "";
        var hadLabel = caption.Descendants().Any(d => EpubV2Xhtml.HasClass(d, "caption-label"));
        var text = w.Inline.ReadLine(Without(caption, "caption-label"));
        return hadLabel ? Regex.Replace(text, @"^[\s:.—–-]+", "") : text;
    }

    private static void Figure(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var caption = Caption(w, el.Elements().FirstOrDefault(x => L(x) == "figcaption") ?? Kids(el, "p").FirstOrDefault(p => EpubV2Xhtml.HasClass(p, "caption")));
        var subs = el.Elements().Where(x => L(x) == "figure" || EpubV2Xhtml.HasClass(x, "subfigure")).ToList();
        if (subs.Count > 0)
        {
            var list = new List<object?>();
            foreach (var sub in subs)
            {
                var img = sub.Descendants().FirstOrDefault(d => L(d) == "img");
                var subCaption = Regex.Replace(Caption(w, sub.Elements().FirstOrDefault(x => L(x) == "figcaption")), @"^\([a-z]{1,2}\)\s*", "");
                var src = img is null ? null : ImageSrc(w, img, out _);
                list.Add(C(("src", src), ("alt", (string?)img?.Attribute("alt")), ("caption", subCaption)));
            }
            w.Emit(w.Make(route.Row, C(("caption", caption), ("subfigures", list)), el));
            return;
        }
        var image = L(el) == "img" ? el : el.Descendants().FirstOrDefault(d => L(d) is "img" or "image");
        var alt = ((string?)image?.Attribute("alt") ?? "").Trim();
        // A picture of a formula (its alt text LaTeX, no caption): the equation it shows (#291).
        if (image is not null && caption.Length == 0 && alt.Length > 0 && EpubV2MathMLToLatex.LooksLikeLatex(alt)
            && w.Ctx.Router.RouteByInner("math") is { } eq)
        {
            Equation(image, eq, w);
            return;
        }
        if (image is null && el.Descendants().FirstOrDefault(d => L(d) == "svg") is { } svg)
        {
            var svgBlock = w.Make(route.Row, C(("src", "data:image/svg+xml;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(svg.ToString()))),
                ("caption", caption)), el);
            w.Ctx.Images++;
            w.Emit(svgBlock);
            return;
        }
        string? problem = null;
        var srcUrl = image is null ? null : ImageSrc(w, image, out problem);
        var block = w.Make(route.Row, C(("src", srcUrl), ("alt", alt), ("caption", caption)), el);
        if (image is null)
        {
            // A figure without a picture. Holding blocks (a table, a list, paragraphs in a figure): those blocks. Holding only
            // words (the export's placeholder for a picture it couldn't pack): the figure, its picture to add again.
            var rest = el.Nodes().Where(n => n is not XElement x || L(x) != "figcaption" && !EpubV2Xhtml.HasClass(x, "caption")).ToList();
            if (rest.OfType<XElement>().Any(x => !EpubV2InlineReader.Phrasing.Contains(L(x)) && !EpubV2Xhtml.HasClass(x, "lilia-missing-image")))
            {
                w.Children(rest);
                if (caption.Length > 0) w.Emit(w.Make(w.Ctx.Router.Row("paragraph")!, C(("text", caption)), null));
                return;
            }
            w.Ctx.Warn(block, "EPUB.FIGURE_WITHOUT_IMAGE", "missing_asset", "warning", "A figure without a picture: add it again in the editor.");
        }
        else if (problem is not null) w.Ctx.Warn(block, "EPUB.IMAGE_MISSING", "missing_asset", "warning", problem, "Add the picture again in the editor.", (string?)image.Attribute("src"));
        w.Emit(block);
    }

    /// <summary>An image's src as a data: URL from the book (counted), or its src as written with the reason it isn't.</summary>
    private static string? ImageSrc(IEpubV2Walker w, XElement img, out string? problem)
    {
        var src = (string?)img.Attribute("src") ?? (string?)img.Attributes().FirstOrDefault(a => a.Name.LocalName == "href")?.Value ?? "";
        var found = w.Ctx.Image(src);
        problem = found.Problem;
        if (found.DataUrl is not null) w.Ctx.Images++;
        // A picture without a description (4 Dec 2026, the tester's broken books): kept, and said once for the book.
        if (string.IsNullOrWhiteSpace((string?)img.Attribute("alt")) && !EpubV2Xhtml.HasClass(img, "cover"))
            w.Ctx.Count("EPUB.IMAGE_NO_ALT", "img", "auto_shimmed", "info",
                "Pictures without a description (alt text) were kept as they are.", "Add a description in the editor, so the book stays accessible.", src);
        return found.DataUrl ?? (found.Drop || src.Length == 0 ? null : src);
    }

    private static object Cell(IEpubV2Walker w, XElement cell)
    {
        var text = w.Inline.ReadLine(Without(cell, "tnote"));
        var colspan = (int?)cell.Attribute("colspan") ?? 1;
        var rowspan = (int?)cell.Attribute("rowspan") ?? 1;
        if (colspan <= 1 && rowspan <= 1) return text;
        return C(("content", text), ("colspan", colspan > 1 ? colspan : null), ("rowspan", rowspan > 1 ? rowspan : null));
    }

    private static void Table(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var caption = Caption(w, Kids(el, "caption").FirstOrDefault());
        // A table used to lay out display maths (4 Dec 2026, the tester's linear-algebra textbook, tex4ht: 505 tables of
        // one cell holding one formula): its formulas are equations, one per row, not a table of formulas.
        if (string.IsNullOrEmpty(caption) && LayoutMaths(el) is { Count: > 0 } formulas && w.Ctx.Router.RouteByInner("math") is { } eq)
        {
            foreach (var math in formulas) Equation(math, eq, w);
            return;
        }
        var headRows = Kids(el, "thead").SelectMany(t => Kids(t, "tr")).Where(tr => !EpubV2Xhtml.HasClass(tr, "group-head")).ToList();
        var groupRow = Kids(el, "thead").SelectMany(t => Kids(t, "tr")).FirstOrDefault(tr => EpubV2Xhtml.HasClass(tr, "group-head"));
        var bodies = Kids(el, "tbody").ToList();
        var bodyRows = bodies.Count > 0 ? bodies.SelectMany(b => Kids(b, "tr")).ToList() : Kids(el, "tr").ToList();
        bodyRows.AddRange(Kids(el, "tfoot").SelectMany(t => Kids(t, "tr")));
        // No thead: a first row of th cells is the header.
        if (headRows.Count == 0 && bodyRows.Count > 1 && bodyRows[0].Elements().All(c => L(c) == "th")) { headRows.Add(bodyRows[0]); bodyRows.RemoveAt(0); }
        var headers = headRows.FirstOrDefault()?.Elements().Where(c => L(c) is "th" or "td").Select(c => Cell(w, c)).ToList();
        var rows = headRows.Skip(1).Concat(bodyRows)
            .Select(tr => (object?)tr.Elements().Where(c => L(c) is "th" or "td").Select(c => Cell(w, c)).ToList())
            .Where(r => r is List<object> l && l.Count > 0).ToList();
        var content = C(("headers", headers), ("rows", rows), ("caption", caption));
        if (headers is null) content["hasHeader"] = false;
        if (groupRow is not null)
        {
            var groups = new List<object?>();
            var col = 0;
            foreach (var c in groupRow.Elements())
            {
                var span = (int?)c.Attribute("colspan") ?? 1;
                if (L(c) == "th") groups.Add(C(("label", w.Inline.ReadLine(c)), ("start", col), ("span", span)));
                col += span;
            }
            if (groups.Count > 0) content["headerGroups"] = groups;
        }
        if (bodies.Count > 1)
        {
            var starts = new List<object?>();
            var at = headRows.Count > 1 ? headRows.Count - 1 : 0;
            foreach (var b in bodies.Skip(1).Prepend(bodies[0]).Select((b, i) => (b, i)))
            {
                if (b.i > 0) starts.Add(at);
                at += Kids(b.b, "tr").Count();
            }
            content["rowGroups"] = starts;
        }
        w.Emit(w.Make(route.Row, content, el));
    }

    private static void Code(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var inner = el.Elements().FirstOrDefault(x => L(x) == "code");
        var language = ((string?)inner?.Attribute("class") ?? (string?)el.Attribute("class") ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(c => Regex.Match(c, "^(?:language|lang)-(.+)$")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        // Code is kept exactly, line breaks included (br in some books).
        var code = string.Concat((inner ?? el).DescendantNodes().Select(n => n switch
        {
            XText t => t.Value,
            XElement { Name.LocalName: "br" } => "\n",
            _ => "",
        }));
        var caption = w.PendingCaption;
        w.PendingCaption = null;
        w.Emit(w.Make(route.Row, C(("code", code.Trim('\n')), ("language", language), ("caption", caption)), el));
    }

    private static readonly Regex ReferencesTitle = new("^(References|Bibliography|Works Cited|Références|Bibliographie|Referencias|Bibliografía)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static void List(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        // A list whose every item's id is a bibliography anchor (the citation row's href=#bib-{key}): the references of a
        // book that can't say so with epub:type (EPUB 2). Its heading, just before, is the bibliography's title.
        var cite = w.Ctx.Router.Catalog.Inlines.Values.FirstOrDefault(r => r.TemplateKey == "citation");
        var lis = Kids(el, "li").ToList();
        if (cite is not null && lis.Count > 0 && lis.All(li => (string?)li.Attribute("id") is { } id && EpubV2ImportRouter.KeyFromHref(cite, "#" + id) is not null)
            && w.Ctx.Router.Row("bibliography") is { } bibRow)
        {
            string? title = null;
            if (w.Last is { Type: "heading" } h && h.Content.GetValueOrDefault("text") is string t)
            {
                w.RemoveLast();
                if (!ReferencesTitle.IsMatch(t)) title = t;
            }
            var wrapper = new XElement(el.Name.Namespace + "section", title is null ? null : new XElement(el.Name.Namespace + "h2", title), new XElement(el));
            Bibliography(wrapper, new EpubV2BlockRoute(bibRow, false, null), w);
            return;
        }
        if (IsContentsList(el) && w.Ctx.Router.RowByTemplate("toc") is { } tocRow)
        {
            Contents(tocRow, w, el);
            return;
        }
        var description = EpubV2Xhtml.HasClass(el, "description");
        var ordered = route.Row.Variant == "numbered";
        var content = C(("items", Items(w, el, description, 0)));
        if (ordered)
        {
            content["ordered"] = true;
            if ((int?)el.Attribute("start") is > 1 and var s) content["start"] = s;
            if ((string?)el.Attribute("type") is { Length: > 0 } t) content["labelFormat"] = t switch { "i" => "(i)", "I" => "I.", "a" => "(a)", "A" => "A.", _ => null };
            if (content.TryGetValue("labelFormat", out var lf) && lf is null) content.Remove("labelFormat");
        }
        if (description) content["kind"] = "description";
        w.Emit(w.Make(route.Row, content, el));
    }

    private static List<object?> Items(IEpubV2Walker w, XElement list, bool description, int depth)
    {
        var items = new List<object?>();
        foreach (var li in Kids(list, "li"))
        {
            var nested = li.Elements().Where(x => L(x) is "ul" or "ol").ToList();
            var own = li.Nodes().Where(n => n is not XElement x || L(x) is not ("ul" or "ol")).ToList();
            // An item made of paragraphs reads as its paragraphs' text.
            var ps = own.OfType<XElement>().Where(x => L(x) == "p").ToList();
            string text;
            object? desc = null;
            if (description && own.OfType<XElement>().FirstOrDefault(x => EpubV2Xhtml.HasClass(x, "term")) is { } term)
            {
                text = w.Inline.ReadLine(term);
                desc = w.Inline.Read(own.Where(n => n != term));
            }
            else text = ps.Count > 0 && ps.Count == own.OfType<XElement>().Count() ? Paragraphs(w, ps) : w.Inline.Read(own);
            if (nested.Count == 0 || depth >= 8)
            {
                items.Add(desc is null ? text : C(("text", text), ("description", desc)));
                continue;
            }
            var children = nested.SelectMany(n => Items(w, n, false, depth + 1)).ToList();
            var item = C(("text", text), ("children", children), ("description", desc));
            if (nested.All(n => L(n) == "ol")) item["ordered"] = true;
            items.Add(item);
        }
        return items;
    }

    private static (string Text, string? Attribution) QuoteParts(IEpubV2Walker w, XElement el)
    {
        var attribution = el.Elements().FirstOrDefault(x => L(x) == "footer" || EpubV2Xhtml.HasClass(x, "attribution"));
        var who = attribution is null ? null : Regex.Replace(w.Inline.Read(attribution), @"^[—–-]\s*", "");
        var ps = el.Elements().Where(x => x != attribution && L(x) == "p").ToList();
        var text = ps.Count > 0 ? Paragraphs(w, ps) : w.Inline.Read(el.Nodes().Where(n => n != attribution));
        return (text, who);
    }

    private static void Blockquote(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var (text, who) = QuoteParts(w, el);
        w.Emit(w.Make(route.Row, C(("text", text), ("attribution", who)), el));
    }

    private static string Lines(IEpubV2Walker w, XElement el)
    {
        // Each br ends a line.
        var lines = new List<string>();
        var current = new List<XNode>();
        foreach (var n in el.Nodes())
        {
            if (n is XElement { Name.LocalName: "br" }) { lines.Add(w.Inline.Read(current)); current.Clear(); }
            else current.Add(n);
        }
        lines.Add(w.Inline.Read(current));
        return string.Join("\n", lines);
    }

    private static void Verse(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        if (L(el) == "blockquote")
        {
            var attribution = el.Elements().FirstOrDefault(x => L(x) == "footer" || EpubV2Xhtml.HasClass(x, "attribution"));
            var who = attribution is null ? null : Regex.Replace(w.Inline.Read(attribution), @"^[—–-]\s*", "");
            var text = string.Join("\n", el.Elements().Where(x => x != attribution && L(x) == "p").Select(p => Lines(w, p)));
            w.Emit(w.Make(route.Row, C(("text", text), ("variant", "verse"), ("attribution", who)), el));
            return;
        }
        w.Emit(w.Make(route.Row, C(("text", Lines(w, el))), el));
    }

    private static void Theorem(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var head = el.Elements().FirstOrDefault(x => EpubV2Xhtml.HasClass(x, "theorem-head"));
        var proof = route.Row.Variant == "proof";
        var kind = proof ? "proof"
            : EpubV2Xhtml.Info(el).Classes.FirstOrDefault(c => c is not ("theorem" or "group") && !c.StartsWith("lilia", StringComparison.Ordinal)) ?? "theorem";
        string? title = null;
        if (head is not null)
        {
            var name = head.Elements().FirstOrDefault(x => L(x) is "strong" or "em" or "b" or "i");
            var rest = w.Inline.ReadLine(head.Nodes().Where(n => n != name)).Trim();
            var m = Regex.Match(rest, @"^\((.*)\)\.?$");
            if (m.Success) title = m.Groups[1].Value.Trim();
        }
        var body = el.Elements().Where(x => x != head && !EpubV2Xhtml.HasClass(x, "qed") && L(x) == "p").ToList();
        var text = Paragraphs(w, body);
        w.Emit(w.Make(route.Row, C(("theoremType", kind), ("title", title), ("text", text)), el));
        var others = el.Elements().Where(x => x != head && !EpubV2Xhtml.HasClass(x, "qed") && L(x) != "p").ToList();
        if (others.Count > 0) w.Children(others);
    }

    private static void Abstract(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var ps = el.Elements().Where(x => L(x) == "p").ToList();
        w.Emit(w.Make(route.Row, C(("text", Paragraphs(w, ps))), el));
        var others = el.Elements().Where(x => L(x) is not ("p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6")).ToList();
        if (others.Count > 0) w.Children(others);
    }

    private static void TitlePage(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var h = el.Descendants().FirstOrDefault(x => Regex.IsMatch(L(x), "^h[1-6]$"));
        string? Field(string cls) => el.Descendants().FirstOrDefault(x => EpubV2Xhtml.HasClass(x, cls)) is { } f ? w.Inline.ReadLine(f) : null;
        var title = h is null ? "" : w.Inline.ReadLine(h);
        var content = C(("title", title), ("subtitle", Field("subtitle")), ("author", Field("author")), ("affiliation", Field("affiliation")), ("date", Field("date")));
        if (content.Count == 0)
        {
            w.Children(el.Nodes());
            return;
        }
        w.Emit(w.Make(route.Row, content, el));
    }

    private static void Bibliography(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var h = el.Elements().FirstOrDefault(x => Regex.IsMatch(L(x), "^h[1-6]$"));
        var title = h is null ? null : w.Inline.ReadLine(h);
        var cite = w.Ctx.Router.Catalog.Inlines.Values.FirstOrDefault(r => r.TemplateKey == "citation");
        var lines = new List<string>();
        var n = 0;
        foreach (var li in el.Descendants().Where(x => L(x) == "li"))
        {
            n++;
            var id = (string?)li.Attribute("id") ?? "";
            // The entry's key: from its id through the citation row's pattern (href=#bib-{key}), so citations still point at it.
            var key = (cite is null ? null : EpubV2ImportRouter.KeyFromHref(cite, "#" + id)) ?? (id.Length > 0 ? id : $"ref{n}");
            var text = w.Inline.ReadLine(Without(li, "ref-number"));
            lines.Add($"@cite[{key}] {text}");
        }
        var content = C(("text", string.Join("\n", lines)));
        if (title is not null && !ReferencesTitle.IsMatch(title))
            content["title"] = title;
        w.Emit(w.Make(route.Row, content, el));
    }

    /// <summary>A note's text, kept for its reference (<see cref="EpubV2InlineReader.NoteOpen"/>); nothing is placed here.</summary>
    private static void Note(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var id = (string?)el.Attribute("id");
        var copy = new XElement(el);
        // The back link to the reference ("1. "), the export's and most books'.
        var first = copy.Descendants().FirstOrDefault(d => L(d) == "a");
        if (first is not null && (((string?)first.Attribute("role"))?.Contains("doc-backlink") == true
                                  || first.ElementsBeforeSelf().Any() == false && first.Parent?.Nodes().TakeWhile(n => n != first).All(n => n is XText t && string.IsNullOrWhiteSpace(t.Value)) == true))
            first.Remove();
        var ps = copy.Elements().Where(x => L(x) == "p").ToList();
        var text = ps.Count > 0 ? string.Join(" ", ps.Select(p => w.Inline.Read(p))) : w.Inline.Read(copy);
        text = Regex.Replace(text, @"^[\s.:)\]]+", "");
        if (id is null)
        {
            // A note nothing points at: kept as a footnote block where it stands.
            if (w.Ctx.Router.Row("footnote") is { } row && text.Length > 0) w.Emit(w.Make(row, C(("text", $"\\footnote{{{text}}}")), el));
            return;
        }
        w.Ctx.Notes[id] = text;
    }

    private static void Algorithm(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var pre = el.Descendants().FirstOrDefault(x => L(x) == "pre");
        var code = pre?.Value ?? "";
        var caption = Caption(w, el.Elements().FirstOrDefault(x => L(x) == "figcaption" || EpubV2Xhtml.HasClass(x, "caption")));
        w.Emit(w.Make(route.Row, C(("code", code.Trim('\n')), ("caption", caption)), el));
    }

    private static void Callout(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var titleEl = el.Elements().FirstOrDefault(x => EpubV2Xhtml.HasClass(x, "callout-title"));
        var variant = EpubV2Xhtml.Info(el).Classes.Select(c => Regex.Match(c, "^callout-(.+)$")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        var ps = el.Elements().Where(x => x != titleEl && L(x) == "p").ToList();
        w.Emit(w.Make(route.Row, C(("title", titleEl is null ? null : w.Inline.ReadLine(titleEl)), ("variant", variant), ("text", Paragraphs(w, ps))), el));
        var others = el.Elements().Where(x => x != titleEl && L(x) != "p").ToList();
        if (others.Count > 0) w.Children(others);
    }

    private static void Aside(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var titleEl = el.Elements().FirstOrDefault(x => EpubV2Xhtml.HasClass(x, "aside-title"));
        var ps = el.Elements().Where(x => x != titleEl && L(x) == "p").ToList();
        var text = ps.Count > 0 ? Paragraphs(w, ps) : w.Inline.Read(el.Nodes().Where(n => n is not XElement x || L(x) is not ("ul" or "ol" or "table" or "figure")));
        w.Emit(w.Make(route.Row, C(("title", titleEl is null ? null : w.Inline.ReadLine(titleEl)), ("text", text)), el));
        var others = el.Elements().Where(x => x != titleEl && L(x) != "p").ToList();
        if (ps.Count > 0 && others.Count > 0) w.Children(others);
    }

    private static void Cover(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var img = el.Descendants().FirstOrDefault(x => L(x) is "img" or "image");
        if (img is null) { w.Children(el.Nodes()); return; }
        var src = ImageSrc(w, img, out var problem);
        var block = w.Make(route.Row, C(("src", src), ("alt", (string?)img.Attribute("alt"))), el);
        if (problem is not null) w.Ctx.Warn(block, "EPUB.IMAGE_MISSING", "missing_asset", "warning", problem);
        w.Emit(block);
    }

    /// <summary>
    /// Front or back matter (a section with epub:type frontmatter / backmatter): one block with its kind (preface,
    /// dedication… the second epub:type), title and paragraphs, as the export writes it. Lists, tables and the like
    /// inside it are read as blocks after it.
    /// </summary>
    private static void SectionWrapper(XElement el, EpubV2BlockRoute route, IEpubV2Walker w)
    {
        var info = EpubV2Xhtml.Info(el);
        var semantic = w.Ctx.Router.Catalog.Construct(route.Row.EpubTypeId)?.Name;
        var sub = info.EpubTypes.FirstOrDefault(t => t != semantic)
                  ?? info.Classes.Select(c => Regex.Match(c, "^matter-(.+)$")).FirstOrDefault(m => m.Success)?.Groups[1].Value;
        var h = el.Elements().FirstOrDefault(x => Regex.IsMatch(L(x), "^h[1-6]$"));
        var ps = el.Elements().Where(x => L(x) == "p").ToList();
        var others = el.Elements().Where(x => x != h && L(x) != "p").ToList();
        // A front-matter section that is really a whole part of the book (chapters inside): read as its blocks.
        if (others.Any(x => x.Descendants().Any(d => Regex.IsMatch(L(d), "^h[1-6]$"))))
        {
            w.Children(el.Nodes());
            return;
        }
        var title = h is null ? null : w.Inline.ReadLine(h);
        if (title is not null && sub is not null && string.Equals(title, sub, StringComparison.OrdinalIgnoreCase)) title = null;
        var block = w.Make(route.Row, C(("subType", sub), ("title", title), ("text", Paragraphs(w, ps))), el);
        block.Confidence = 75;
        w.Emit(block);
        if (others.Count > 0) w.Children(others);
    }
}
