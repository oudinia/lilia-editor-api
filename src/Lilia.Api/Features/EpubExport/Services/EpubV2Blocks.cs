using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Blocks;
using Lilia.Core.Entities;
using Lilia.Core.Entities.Epub;
using Lilia.Engines;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// One block written as an XHTML fragment, independent of every other block: what the fragment cache keeps. What
/// only the document knows (numbers, link targets, ids, images, the bibliography) is left as tokens
/// (<see cref="EpubV2Tokens"/>) and filled in as the fragment is streamed into its chapter.
/// </summary>
public sealed record EpubV2Fragment(
    string Xhtml,
    string Notes,
    IReadOnlyList<string> Properties,
    IReadOnlyList<string> Warnings,
    int? SectionLevel,
    string? SectionOpen,
    string? SectionClose,
    bool HasMath,
    int Images,
    int ImagesWithoutAlt,
    IReadOnlyList<(string Kind, string Name)> Constructs,
    bool Transient = false)
{
    /// <summary>A rough size in characters, for the cache's limit.</summary>
    public int Size => Xhtml.Length + Notes.Length + 64;
}

/// <summary>What a block writer reads and writes: the block, its catalog row, the target, and the fragment's parts.</summary>
public sealed class EpubV2BlockContext
{
    public required EpubV2Catalog Catalog { get; init; }
    public required EpubV2Target Target { get; init; }
    public required EpubBlockMapping Row { get; init; }
    public required string BlockType { get; init; }
    public required JsonElement Content { get; init; }
    public required IEpubV2MathConverter Math { get; init; }
    public required IReadOnlyDictionary<string, string> Macros { get; init; }
    public required LanguageNames Names { get; init; }
    public IReadOnlyDictionary<string, string>? TheoremNames { get; init; }
    /// <summary>The document's theorem kinds (style, counter), from its preamble.</summary>
    public IReadOnlyDictionary<string, EpubV2TheoremKind>? Theorems { get; init; }
    public required EpubV2InlineParser Parser { get; init; }
    /// <summary>Piece 2: pictures from Lilia's LaTeX pipeline (maths fallback, TikZ, raw LaTeX); null: none are made.</summary>
    public EpubV2PictureBudget? Pictures { get; init; }
    public EpubV2SourceDocument? Document { get; init; }

    /// <summary>The book's direction (its language's): a block of the other direction says so with its own <c>dir</c>.</summary>
    public bool BookRtl { get; init; }

    /// <summary>
    /// The direction of the text being written (set by <see cref="DirAttribute"/> for a paragraph, a heading, a list item;
    /// null elsewhere): inside it, a run of the other direction is written in a <c>span dir</c> (4 Dec 2026).
    /// </summary>
    public bool? TextRtl { get; set; }

    public StringBuilder Out { get; } = new();
    public StringBuilder Notes { get; } = new();
    public HashSet<string> Properties { get; } = new(StringComparer.Ordinal);
    public List<string> Warnings { get; } = new();
    public HashSet<string> InlineMarksUsed { get; } = new(StringComparer.Ordinal);
    public int NoteCount { get; set; }
    /// <summary>The numbered display lines written so far in this block (the k of the <c>eqrow</c> and <c>id eqK</c>
    /// tokens), counted as <see cref="EpubV2Outline"/> counts them.</summary>
    public int DisplayRows { get; set; }
    /// <summary>While set, a formula gets an accessible name (a table header cell holding only maths, 4 Dec 2026).</summary>
    public bool LabelMaths { get; set; }
    public bool HasMath { get; set; }
    public int Images { get; set; }
    public int ImagesWithoutAlt { get; set; }
    public int? SectionLevel { get; set; }
    public string? SectionOpen { get; set; }
    public string? SectionClose { get; set; }
    /// <summary>A picture failed for a reason that isn't the block's (busy, timeout): the fragment isn't cached.</summary>
    public bool Transient { get; set; }

    public void Warn(string message) => Warnings.Add(message);

    /// <summary>A formula as a picture (SVG; PNG in EPUB 2), or null with a warning when none could be made.</summary>
    public async Task<EpubV2Picture?> PictureAsync(string tex, bool display)
    {
        if (Pictures is null) return null;
        var result = await Pictures.MathAsync(tex, display, Macros, png: Target.IsEpub2);
        if (result.Transient) Transient = true;
        return result.Picture;
    }

    /// <summary>A TikZ picture or raw LaTeX drawn as SVG; null with the reason when it isn't. <paramref name="batch"/>: an
    /// embed's raw LaTeX, drawn with the book's others in a few compiles (4 Dec 2026).</summary>
    public async Task<(EpubV2Picture? Picture, string? Error)> LatexPictureAsync(string source, bool batch = false)
    {
        if (Pictures is null || Document is null) return (null, "pictures aren't made in this export");
        var result = await Pictures.LatexAsync(Document, source, batch);
        if (result.Transient) Transient = true;
        return (result.Picture, result.Error);
    }

    private Dictionary<string, (string Element, string? Class)>? _slots;

    /// <summary>
    /// Where a part of the block goes, from the row's <c>slots</c> (<c>{"notes":"div.table-notes"}</c>): the element
    /// and class, or null when the row doesn't name the part (then it isn't written). Piece 2: table notes, group
    /// headers and row groups, sub-figures.
    /// </summary>
    public (string Element, string? Class)? Slot(string name)
    {
        if (_slots is null)
        {
            _slots = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
            try
            {
                using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(Row.Slots) ? "{}" : Row.Slots);
                if (json.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in json.RootElement.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } spec)
                        {
                            var dot = spec.IndexOf('.');
                            _slots[p.Name] = dot < 0 ? (spec, null) : (spec[..dot], spec[(dot + 1)..].Replace('.', ' '));
                        }
            }
            catch (JsonException) { /* an unreadable slots value names no part */ }
        }
        return _slots.TryGetValue(name, out var slot) ? slot : null;
    }

    /// <summary>Opens a slot's element (through the catalog, so the target's support and fallback apply).</summary>
    public string? OpenSlot((string Element, string? Class) slot, string? id = null, string? extra = null, string? extraClass = null) =>
        OpenNamed(slot.Element, Join(slot.Class, extraClass), id, extra);

    /// <summary>Text from the block's content; a block stored as a bare string (old documents) is its own text.</summary>
    public string Str(string name) =>
        Content.ValueKind == JsonValueKind.String && name is "text" ? Content.GetString() ?? "" : EpubV2Json.Str(Content, name);

    public Task InlineAsync(string? text, StringBuilder? to = null) =>
        new EpubV2InlineWriter(this).WriteAsync(Parser.Parse(text), to ?? Out);

    /// <summary>An opening tag for an element construct with the row's (or given) class, epub:type and role. Returns the
    /// element written (null when the target has neither it nor a fallback: the content is then written bare).</summary>
    public string? OpenTag(StringBuilder sb, Guid? element, string? cssClass = null, Guid? epubType = null, Guid? role = null,
        string? id = null, string? extra = null, string? extraEpubType = null)
    {
        var name = Target.Element(element);
        if (name is null) return null;
        sb.Append('<').Append(name);
        if (!string.IsNullOrEmpty(id)) sb.Append(" id=\"").Append(id).Append('"');
        if (!string.IsNullOrWhiteSpace(cssClass)) sb.Append(" class=\"").Append(EpubV2Xml.Attr(cssClass.Trim())).Append('"');
        var types = new[] { Target.Semantic(epubType), extraEpubType }.Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList();
        if (types.Count > 0) sb.Append(" epub:type=\"").Append(string.Join(' ', types)).Append('"');
        if (Target.Semantic(role) is { } r) sb.Append(" role=\"").Append(r).Append('"');
        if (!string.IsNullOrEmpty(extra)) sb.Append(' ').Append(extra);
        sb.Append('>');
        return name;
    }

    public string? Open(Guid? element, string? cssClass = null, Guid? epubType = null, Guid? role = null, string? id = null, string? extra = null) =>
        OpenTag(Out, element, cssClass, epubType, role, id, extra);

    /// <summary>The row's outer element, with its class, epub:type and role.</summary>
    public string? OpenRow(string? extraClass = null, string? id = null, string? extra = null) =>
        Open(Target.RowElementId(Row), Join(Row.CssClass, extraClass), Row.EpubTypeId, Row.AriaRoleId, id, extra);

    public void Close(string? element)
    {
        if (element is not null) Out.Append("</").Append(element).Append('>');
    }

    /// <summary>An element by name (p, h2, figcaption…) through the catalog, so its support is checked too.</summary>
    public string? OpenNamed(string name, string? cssClass = null, string? id = null, string? extra = null) =>
        Open(Catalog.Find("xhtml-element", name)?.Id, cssClass, null, null, id, extra);

    /// <summary>The block's text as paragraphs (a blank line starts the next one), each with its own direction.</summary>
    public async Task ParagraphsAsync(string text, string? cssClass = null)
    {
        foreach (var para in Regex.Split(text ?? "", @"\r?\n\s*\r?\n").Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            var p = OpenNamed("p", cssClass, extra: DirAttribute(para));
            await InlineAsync(para.Trim());
            Close(p);
            TextRtl = null;
        }
    }

    /// <summary>
    /// A piece of text's own direction (4 Dec 2026, the reader check: in an Arabic book the English paragraphs ran right to
    /// left, full stop on the left): its first strong character's, as the Unicode bidirectional algorithm reads a
    /// paragraph (<c>dir="auto"</c>, written out because EPUB 2's XHTML has only ltr and rtl). Returns the attribute when
    /// it differs from the book's, null otherwise (nothing to say), and sets <see cref="TextRtl"/> for the runs inside.
    /// No <c>lang</c> is guessed from the letters; the block's own (<c>lang</c>, from the import of
    /// <c>\begin{english}</c>, 4 Dec 2026, the third reader pass) is written with it, and its phrases' (<c>spanLang</c>,
    /// <c>\textenglish{…}</c>) on the runs of the other direction (<see cref="SpanLang"/>).
    /// </summary>
    public string? DirAttribute(string? text)
    {
        var rtl = EpubV2Direction.FirstStrong(Parser.Parse(text));
        TextRtl = rtl ?? BookRtl;
        SpanLang = LangAttributes(Language("spanLang"));
        var lang = LangAttributes(Language("lang"));
        var dir = rtl is null || rtl == BookRtl || !Target.Attribute("dir") ? null : rtl.Value ? "dir=\"rtl\"" : "dir=\"ltr\"";
        return dir is null ? lang : lang is null ? dir : dir + " " + lang;
    }

    /// <summary>The <c>lang</c> (and <c>xml:lang</c>) attributes of the text of a run of the other direction, or null.</summary>
    public string? SpanLang { get; private set; }

    private string? Language(string name) =>
        Content.ValueKind == JsonValueKind.Object && EpubV2Json.Str(Content, name) is { Length: > 0 } code
        && Regex.IsMatch(code, @"^[A-Za-z]{2,3}(?:-[A-Za-z0-9]{2,8})*$") ? code : null;

    private string? LangAttributes(string? code)
    {
        if (code is null) return null;
        var parts = new List<string>();
        if (Target.Attribute("lang")) parts.Add($"lang=\"{code}\"");
        if (Target.Attribute("xml:lang")) parts.Add($"xml:lang=\"{code}\"");
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    public static string? Join(params string?[] classes)
    {
        var all = classes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim()).ToList();
        return all.Count == 0 ? null : string.Join(' ', all);
    }

    public EpubV2Fragment ToFragment() => new(
        Out.ToString(), Notes.ToString(), Properties.ToList(), Warnings.ToList(), SectionLevel, SectionOpen, SectionClose,
        HasMath, Images, ImagesWithoutAlt, Target.Written.ToList(), Transient);
}

/// <summary>
/// The block writers, one per <c>template_key</c> of <c>epub_block_mappings</c>. The catalog row picks the writer and
/// names what it writes (elements, epub:type, roles, classes, manifest properties); a writer only knows the shape of
/// its block's content. There is no switch on block types: a block type is routed by its row, so pointing a type at
/// another writer, or changing its element, is a data change.
/// </summary>
public static class EpubV2BlockWriters
{
    public static readonly IReadOnlyDictionary<string, Func<EpubV2BlockContext, Task>> ByTemplate =
        new Dictionary<string, Func<EpubV2BlockContext, Task>>(StringComparer.Ordinal)
        {
            ["heading"] = Heading,
            ["paragraph"] = Paragraph,
            ["equation"] = Equation,
            ["figure"] = Figure,
            ["table"] = Table,
            ["code"] = Code,
            ["list"] = List,
            ["blockquote"] = Blockquote,
            ["verse"] = Verse,
            ["theorem"] = Theorem,
            ["abstract"] = Abstract,
            ["title-page"] = TitlePage,
            ["bibliography"] = Bibliography,
            ["toc"] = _ => Task.CompletedTask,          // the navigation document is placed here by the assembler
            ["note"] = Note,
            ["algorithm"] = Algorithm,
            ["callout"] = Callout,
            ["section-wrapper"] = SectionWrapper,
            ["aside"] = Aside,
            ["cover"] = Cover,
            ["file-break"] = _ => Task.CompletedTask,   // starts a new file and writes nothing
            ["rule"] = Rule,
            ["latex-picture"] = LatexPicture,
        };

    /// <summary>The variant row a block uses, from its content (heading level 1, numbered list, proof, align, verse).</summary>
    public static string Variant(string blockType, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object) return "";
        switch (blockType)
        {
            case BlockTypes.Heading:
                return Math.Clamp(EpubV2Json.Int(content, "level", 1), 1, 6) == 1 ? "level-1" : "";
            case BlockTypes.List:
                return ListKind.Of(content) switch { ListKind.Numbered => "numbered", ListKind.Description => "description", _ => "" };
            case BlockTypes.Theorem:
                return EpubV2Json.Str(content, "theoremType").Equals("proof", StringComparison.OrdinalIgnoreCase) ? "proof" : "";
            case BlockTypes.Equation:
                var (mode, _) = EquationContent.ReadMode(content);
                return mode is "align" or "gather" || EquationContent.HasTopLevelAlignment(EquationContent.ReadMathSource(content)) ? "align" : "";
            case BlockTypes.Blockquote or BlockTypes.Quote:
                return EpubV2Json.Str(content, "variant").Equals("verse", StringComparison.OrdinalIgnoreCase) ? "verse" : "";
            default:
                return "";
        }
    }

    private static string SelfId => EpubV2Tokens.T("self");

    private static async Task Heading(EpubV2BlockContext ctx)
    {
        var level = Math.Clamp(EpubV2Json.Int(ctx.Content, "level", 1), 1, 6);
        // The section the heading opens: written by the assembler, which closes it at the next heading of its level.
        var open = new StringBuilder();
        var section = ctx.OpenTag(open, ctx.Target.RowElementId(ctx.Row), ctx.Row.CssClass, ctx.Row.EpubTypeId, ctx.Row.AriaRoleId);
        if (section is not null)
        {
            ctx.SectionLevel = level;
            ctx.SectionOpen = open.ToString();
            ctx.SectionClose = $"</{section}>";
        }
        var headingText = HeadingAnchor.WithoutTypedNumber(ctx.Str("text"));
        var h = ctx.OpenNamed($"h{level}", id: SelfId, extra: ctx.DirAttribute(headingText));
        ctx.Out.Append(EpubV2Tokens.T("secno"));
        await ctx.InlineAsync(headingText);
        ctx.Close(h);
        ctx.TextRtl = null;
    }

    private static async Task Paragraph(EpubV2BlockContext ctx)
    {
        var text = ctx.Str("text");
        if (string.IsNullOrWhiteSpace(text) && ctx.Content.ValueKind == JsonValueKind.Object
            && ctx.Content.TryGetProperty("richText", out var rich) && rich.ValueKind == JsonValueKind.Array)
            text = RichTextAsLml(rich);
        if (string.IsNullOrWhiteSpace(text)) return;
        foreach (var para in Regex.Split(text, @"\r?\n\s*\r?\n").Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            // A paragraph that is only a picture (what an import left of a figure macro): a figure, not a paragraph.
            var nodes = ctx.Parser.Parse(para.Trim());
            if (nodes.Any(n => n is EpubV2InlineGraphic) && nodes.All(n => n is EpubV2InlineGraphic || n is EpubV2InlineText t && string.IsNullOrWhiteSpace(t.Text)))
            {
                var f = ctx.OpenNamed("figure", "inline-figure");
                await ctx.InlineAsync(para.Trim());
                ctx.Close(f);
                continue;
            }
            var p = ctx.OpenRow(extra: ctx.DirAttribute(para));
            await ctx.InlineAsync(para.Trim());
            ctx.Close(p);
            ctx.TextRtl = null;
        }
    }

    /// <summary>Stored spans ({text, bold, italic, link…}) as the LML marks the parser reads.</summary>
    private static string RichTextAsLml(JsonElement spans)
    {
        var sb = new StringBuilder();
        foreach (var span in spans.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
        {
            var t = EpubV2Json.Str(span, "text");
            if (EpubV2Json.Str(span, "equation") is { Length: > 0 } eq) t = "$" + eq + "$";
            if (EpubV2Json.IsTrue(span, "code")) t = "`" + t + "`";
            if (EpubV2Json.IsTrue(span, "bold")) t = "**" + t + "**";
            if (EpubV2Json.IsTrue(span, "italic")) t = "*" + t + "*";
            if (EpubV2Json.IsTrue(span, "underline")) t = "__" + t + "__";
            if (EpubV2Json.IsTrue(span, "strikethrough")) t = "~~" + t + "~~";
            if (EpubV2Json.Str(span, "link") is { Length: > 0 } link) t = $@"\href{{{link}}}{{{t}}}";
            sb.Append(t);
        }
        return sb.ToString();
    }

    private static readonly Regex NotForKatex = new(@"\\label\s*\{[^{}]*\}|\\nonumber\b|\\notag\b", RegexOptions.Compiled);

    /// <summary>
    /// An equation block. Its source is read as LaTeX numbers it (<see cref="EpubV2DisplayMath"/>, 4 Dec 2026): a whole
    /// <c>\begin{align}…\end{align}</c> with a <c>\label</c> per line gets a number per line and an id per line, as an
    /// align block of rows does; before, it got one number and its labels printed as text ("[eq:flux]").
    /// </summary>
    private static async Task Equation(EpubV2BlockContext ctx)
    {
        var (mode, numbered) = EquationContent.ReadMode(ctx.Content);
        var source = EquationContent.ReadMathSource(ctx.Content);
        if (string.IsNullOrWhiteSpace(source)) source = ctx.Str("text");
        if (string.IsNullOrWhiteSpace(source)) return;
        if (mode == "inline")
        {
            source = NotForKatex.Replace(source, "").Trim();
            if (string.IsNullOrWhiteSpace(source)) return;
            var p = ctx.OpenNamed("p");
            await new EpubV2InlineWriter(ctx).WriteMathAsync(source, false, ctx.Out);
            ctx.Close(p);
            return;
        }
        var display = EpubV2DisplayMath.Read(source, mode, numbered);
        if (string.IsNullOrWhiteSpace(display.Tex)) return;
        var div = ctx.OpenRow(id: SelfId, extraClass: EpubV2BlockContext.Join(display.PerRow ? "equation-rows" : null,
            EpubV2DisplayMath.HasIntertext(display) ? "equation-split" : null));
        await new EpubV2InlineWriter(ctx).WriteDisplayAsync(display, ctx.Out, inText: false);
        ctx.Close(div);
        // Only when MathML was written: a formula drawn as a picture makes no MathML page.
        if (ctx.HasMath) foreach (var p in ctx.Row.ManifestProperties) if (ctx.Target.ManifestProperty(p)) ctx.Properties.Add(p);
    }

    private static async Task Figure(EpubV2BlockContext ctx)
    {
        var src = ctx.Str("src");
        var alt = ctx.Str("alt").Trim();
        var caption = ctx.Str("caption");
        var captionPlain = EpubV2InlineParser.Plain(ctx.Parser.Parse(caption));
        var fig = ctx.OpenRow(id: SelfId);
        var subfigures = ctx.Content.ValueKind == JsonValueKind.Object && ctx.Content.TryGetProperty("subfigures", out var subs)
                         && subs.ValueKind == JsonValueKind.Array && subs.GetArrayLength() > 0 ? subs : (JsonElement?)null;
        if (subfigures is { } list && ctx.Slot("subfigures") is { } subSlot)
        {
            // Sub-figures (piece 2): each its own figure inside the figure, with its picture and "(a) caption", and
            // an id its label's cross-references link to (the outline numbers it 1a, 1b…).
            var k = 0;
            foreach (var sub in list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object))
            {
                var letter = TableLayout.MarkFor(k);
                k++;
                var subCaption = EpubV2Json.Str(sub, "caption");
                var subAlt = EpubV2Json.Str(sub, "alt").Trim();
                if (subAlt.Length == 0) subAlt = EpubV2InlineParser.Plain(ctx.Parser.Parse(subCaption));
                if (subAlt.Length == 0) subAlt = captionPlain.Length > 0 ? $"{captionPlain} ({letter})" : alt;
                var sf = ctx.OpenSlot(subSlot, id: EpubV2Tokens.T("id", $"sub{k}"));
                var subSrc = EpubV2Json.Str(sub, "src");
                if (subSrc.Length > 0)
                {
                    ctx.Images++;
                    if (subAlt.Length == 0) { ctx.ImagesWithoutAlt++; ctx.Warn("a sub-figure has no alt text and no caption"); }
                    ctx.Out.Append(EpubV2Tokens.T("img", JsonSerializer.Serialize(new { src = subSrc, alt = subAlt })));
                }
                else
                {
                    ctx.Warn("a sub-figure has no image");
                    var p = ctx.OpenNamed("span", "lilia-missing-image");
                    ctx.Out.Append(EpubV2Xml.Text($"[({letter})]"));
                    ctx.Close(p);
                }
                var capSlot = ctx.Slot("subcaption");
                var fc = capSlot is { } cs ? ctx.OpenSlot(sf == "figure" ? cs : ("p", (string?)null), extraClass: "subcaption") : null;
                ctx.Out.Append(EpubV2Xml.Text($"({letter})"));
                if (!string.IsNullOrWhiteSpace(subCaption))
                {
                    ctx.Out.Append(' ');
                    await ctx.InlineAsync(subCaption);
                }
                ctx.Close(fc);
                ctx.Close(sf);
            }
        }
        else if (TikzFigure.IsTikz(ctx.Content))
        {
            // A TikZ figure (piece 2): drawn by the TikZ figures' own compile, as the editor and the PDF draw it.
            var (picture, error) = await ctx.LatexPictureAsync(TikzFigure.Source(ctx.Content));
            WritePicture(ctx, picture, error, alt, captionPlain, "TikZ figure");
        }
        else if (!string.IsNullOrWhiteSpace(src) || (ctx.Content.ValueKind == JsonValueKind.Object && ctx.Content.TryGetProperty("image", out _)))
        {
            if (string.IsNullOrWhiteSpace(src) && ctx.Content.TryGetProperty("image", out var img) && img.ValueKind == JsonValueKind.Object)
            {
                var data = EpubV2Json.Str(img, "data");
                var mime = EpubV2Json.Str(img, "mimeType");
                src = data.StartsWith("data:", StringComparison.Ordinal) ? data : $"data:{(mime.Length > 0 ? mime : "image/png")};base64,{data}";
            }
            ctx.Images++;
            if (alt.Length == 0)
            {
                // Never a silent empty alt (the audit): the caption describes the picture when there is one.
                if (captionPlain.Length > 0) alt = captionPlain;
                else { ctx.ImagesWithoutAlt++; ctx.Warn("a figure has no alt text and no caption"); }
            }
            ctx.Out.Append(EpubV2Tokens.T("img", JsonSerializer.Serialize(new { src, alt })));
        }
        else
        {
            ctx.Warn("a figure has no image");
            var p = ctx.OpenNamed("p", "lilia-missing-image");
            ctx.Out.Append(EpubV2Xml.Text(alt.Length > 0 ? $"[{alt}]" : captionPlain.Length > 0 ? $"[{captionPlain}]" : $"[{ctx.Names.Figure}]"));
            ctx.Close(p);
        }
        await FigureCaption(ctx, fig, caption, ctx.Names.Figure);
        ctx.Close(fig);
    }

    private static async Task FigureCaption(EpubV2BlockContext ctx, string? outer, string caption, string? label)
    {
        if (string.IsNullOrWhiteSpace(caption)) return;
        var fc = ctx.OpenNamed(outer == "figure" ? "figcaption" : "p", "caption");
        if (label is not null)
            ctx.Out.Append("<span class=\"caption-label\">").Append(EpubV2Tokens.T("caption", label)).Append("</span>")
                .Append(EpubV2Xml.Text(ctx.Names.CaptionSeparator));
        await ctx.InlineAsync(caption);
        ctx.Close(fc);
    }

    /// <summary>A drawn picture as an image (its alt: the block's, else its caption, else a warning), or a visible
    /// placeholder saying why it isn't there.</summary>
    private static void WritePicture(EpubV2BlockContext ctx, EpubV2Picture? picture, string? error, string alt, string captionPlain, string what)
    {
        if (picture is null)
        {
            ctx.Warn($"a {what} could not be drawn for the EPUB: {Short(error)}");
            // A clean placeholder (4 Dec 2026): what the picture shows when known, else "Figure"; never the tool's name.
            var p = ctx.OpenNamed("p", "lilia-missing-image");
            ctx.Out.Append(EpubV2Xml.Text(alt.Length > 0 ? $"[{alt}]" : captionPlain.Length > 0 ? $"[{captionPlain}]" : $"[{ctx.Names.Figure}]"));
            ctx.Close(p);
            return;
        }
        ctx.Images++;
        if (alt.Length == 0) alt = captionPlain;
        if (alt.Length == 0) { ctx.ImagesWithoutAlt++; ctx.Warn($"a {what} has no alt text and no caption"); }
        // At the size it prints in the PDF (its labels as large as the text), never wider than the page.
        var style = picture.WidthEm is { } em ? $"width:{em.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}em" : null;
        ctx.Out.Append(EpubV2Tokens.T("img", JsonSerializer.Serialize(new { src = picture.DataUri, alt, cls = "drawn", style })));
    }

    private static string Short(string? s) => s is null ? "" : s.Length <= 120 ? s : s[..117] + "...";

    private static readonly Regex FloatWrapper = new(@"\\(?:begin|end)\{(?:figure|table)\*?\}(?:\[[^\]]*\])?|\\centering\b|\\label\s*\{[^{}]*\}", RegexOptions.Compiled);

    /// <summary>
    /// An embed block's raw LaTeX (piece 2): drawn as a picture by the TikZ figures' compile (a standalone page cropped
    /// to what it draws), with its caption. A float around it (<c>\begin{figure}</c>) can't stand alone, so its wrapper
    /// is taken off and its <c>\caption</c> becomes the caption. A Typst embed is a placeholder (no Typst picture route).
    /// </summary>
    private static async Task LatexPicture(EpubV2BlockContext ctx)
    {
        var code = ctx.Str("code");
        if (code.Length == 0) code = ctx.Str("latex");
        var engine = ctx.Str("engine");
        var caption = ctx.Str("caption");
        var alt = ctx.Str("alt").Trim();
        var fig = ctx.OpenRow(EpubV2BlockContext.Join("embed"), SelfId);
        if (engine.Length > 0 && !engine.Equals("latex", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Warn($"embed: a {engine} embed isn't drawn in the EPUB");
            var p = ctx.OpenNamed("p", "lilia-unsupported");
            ctx.Out.Append(EpubV2Xml.Text($"[{engine} code: not available in the EPUB edition]"));
            ctx.Close(p);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(caption) && FindCaption(code) is { } own) caption = own.Text;
            var body = FindCaption(code) is { } c ? code.Remove(c.Start, c.Length) : code;
            body = FloatWrapper.Replace(body, "").Trim();
            if (body.Length == 0)
            {
                ctx.Warn("embed: the block has no LaTeX to draw");
                ctx.Close(fig);
                return;
            }
            // Raw LaTeX that is one display of maths (a proofreaders' DPalign* with \lintertext, 4 Dec 2026, the reader
            // check: Calculus Made Easy has 190): written as the maths it is (MathML, or the formula's picture or text as
            // for an equation), its text between lines as text, instead of a whole-block picture or a placeholder.
            if (EpubV2DisplayMath.FromEmbed(body) is { } maths)
            {
                await new EpubV2InlineWriter(ctx).WriteDisplayAsync(maths, ctx.Out, inText: true);
                await FigureCaption(ctx, fig, caption, null);
                ctx.Close(fig);
                return;
            }
            var (picture, error) = await ctx.LatexPictureAsync(body, batch: true);
            WritePicture(ctx, picture, error, alt, EpubV2InlineParser.Plain(ctx.Parser.Parse(caption)), "LaTeX picture");
        }
        await FigureCaption(ctx, fig, caption, null);
        ctx.Close(fig);
    }

    /// <summary>The first <c>\caption{…}</c> (or <c>\captionof{figure}{…}</c>) in raw LaTeX: its text and where it is.</summary>
    private static (string Text, int Start, int Length)? FindCaption(string code)
    {
        var m = Regex.Match(code, @"\\caption(?:of\s*\{[^{}]*\})?\s*(?:\[[^\]]*\])?\s*\{");
        if (!m.Success) return null;
        var depth = 1;
        for (var i = m.Index + m.Length; i < code.Length; i++)
        {
            if (code[i] == '\\') { i++; continue; }
            if (code[i] == '{') depth++;
            else if (code[i] == '}' && --depth == 0)
                return (code[(m.Index + m.Length)..i], m.Index, i + 1 - m.Index);
        }
        return null;
    }

    private static bool OnlyMaths(IReadOnlyList<EpubV2InlineNode> nodes) =>
        nodes.Any(n => n is EpubV2InlineMath) && nodes.All(n => n is EpubV2InlineMath || n is EpubV2InlineText t && string.IsNullOrWhiteSpace(t.Text));

    private static int Span(JsonElement cell, string name) =>
        cell.ValueKind == JsonValueKind.Object && cell.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) && n > 1 ? n : 1;

    /// <summary>A cell under another's span: not written.</summary>
    private static bool IsCovered(JsonElement cell) =>
        cell.ValueKind == JsonValueKind.Object && (EpubV2Json.IsTrue(cell, "covered") || EpubV2Json.IsTrue(cell, "merged"));

    /// <summary>How a table's warnings name it: its caption when it has one.</summary>
    private static string TableName(EpubV2BlockContext ctx)
    {
        var caption = EpubV2InlineParser.Plain(ctx.Parser.Parse(ctx.Str("caption")));
        return caption.Length == 0 ? "table" : $"table \"{Short(caption)}\"";
    }

    /// <summary>
    /// A table: caption, header, body, merged cells; and (piece 2, threeparttable's parts, each where the row's slots
    /// say) group headers over the header (<c>headerGroups</c>, <c>th scope=colgroup</c>), row groups (a body per group),
    /// and notes: a mark on the cell linking to its note, the notes under the table (<see cref="TableLayout"/>, as the
    /// PDF reads them).
    /// </summary>
    private static async Task Table(EpubV2BlockContext ctx)
    {
        var content = ctx.Content;
        if (content.ValueKind != JsonValueKind.Object) return;
        var headersArray = content.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Array && h.GetArrayLength() > 0 ? h : (JsonElement?)null;
        bool Blank(JsonElement cell) => EpubV2InlineParser.IsBlank(ctx.Parser.Parse(TableColumnFormat.CellText(cell)));
        bool AllBlank(JsonElement row) => row.EnumerateArray().All(c => IsCovered(c) || Blank(c));
        var name = TableName(ctx);
        // A header row whose cells are all empty (headers: ["", ""]) is not a header: no column has a name to give. It
        // was dropped and the first row of data promoted to headers, which the editor and the PDF don't do (they show
        // an empty header row over the data). Now the rows are all data, under no header, and the author is told
        // (3 Dec 2026, the tester's known-bad document).
        var headers = headersArray is { } ha && !AllBlank(ha) ? ha : (JsonElement?)null;
        if (headersArray is not null && headers is null)
            ctx.Warn($"{name}: the header row is empty, so the table has no column headers; name its columns so readers can tell them apart");
        var rows = content.TryGetProperty("rows", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Array).ToList() : new List<JsonElement>();
        // As the Word export reads it: without a headers array, the first row is the header unless hasHeader is false
        // (and unless it is empty: then it is a row of empty data cells, as above).
        var firstRowIsHeader = headersArray is null && !EpubV2Json.IsFalse(content, "hasHeader") && rows.Count > 1;
        if (firstRowIsHeader && AllBlank(rows[0]))
        {
            firstRowIsHeader = false;
            ctx.Warn($"{name}: the first row, read as the header, is empty, so the table has no column headers; name its columns so readers can tell them apart");
        }
        // Rows by their stored index (-1: the headers array), as TableLayout marks them.
        var head = headers is { } hd ? new List<(int, JsonElement)> { (-1, hd) } : firstRowIsHeader ? new List<(int, JsonElement)> { (0, rows[0]) } : new();
        var body = rows.Select((row, i) => (i, row)).Skip(firstRowIsHeader ? 1 : 0).ToList();
        int Width(JsonElement row) => row.EnumerateArray().Sum(c => c.ValueKind == JsonValueKind.Object && (EpubV2Json.IsTrue(c, "covered") || EpubV2Json.IsTrue(c, "merged")) ? 0 : Span(c, "colspan"));
        var columns = head.Concat(body).Select(x => Width(x.Item2)).DefaultIfEmpty(0).Max();
        var layout = TableLayout.Read(content, columns, head.Count > 0);
        var markSlot = ctx.Slot("noteMark");
        var notesSlot = ctx.Slot("notes");
        var notesWritten = notesSlot is not null && layout.HasNotes;

        var table = ctx.OpenRow(id: SelfId);
        var caption = ctx.Str("caption");
        if (!string.IsNullOrWhiteSpace(caption) && table == "table")
        {
            var c = ctx.OpenNamed("caption");
            ctx.Out.Append("<span class=\"caption-label\">").Append(EpubV2Tokens.T("caption", ctx.Names.Table)).Append("</span>")
                .Append(EpubV2Xml.Text(ctx.Names.CaptionSeparator));
            await ctx.InlineAsync(caption);
            ctx.Close(c);
        }
        var emptyHeaderColumns = new List<int>();
        async Task Row((int Index, JsonElement Cells) row, bool header)
        {
            var tr = ctx.OpenNamed("tr");
            var col = 0;
            foreach (var cell in row.Cells.EnumerateArray())
            {
                var at = col++;
                if (IsCovered(cell)) continue;
                // An empty header cell (the corner above a column of row names, say) is a plain cell: a th with no
                // text names nothing (axe's "empty-table-header"), and a td there is the usual way to write it.
                var th = header && !Blank(cell);
                if (header && !th) emptyHeaderColumns.Add(at + 1);
                var spans = (Span(cell, "colspan") is var cs and > 1 ? $"colspan=\"{cs}\"" : "")
                            + (Span(cell, "rowspan") is var rs and > 1 ? $" rowspan=\"{rs}\"" : "");
                var scope = th ? (spans.Length > 0 ? spans + " scope=\"col\"" : "scope=\"col\"") : spans;
                var td = ctx.OpenNamed(th ? "th" : "td", extra: scope.Trim().Length > 0 ? scope.Trim() : null);
                // A header cell of maths alone ($\Delta x$) has no text a checker can read (axe takes MathML as embedded
                // content: Ace's "empty-table-header"), so its formulas carry their spoken text as a name.
                ctx.LabelMaths = th && OnlyMaths(ctx.Parser.Parse(TableColumnFormat.CellText(cell)));
                await ctx.InlineAsync(TableColumnFormat.CellText(cell));
                ctx.LabelMaths = false;
                if (notesWritten && markSlot is { } ms && layout.MarkAt(row.Index, at) is { } mark)
                {
                    var sup = ctx.OpenSlot(ms);
                    var a = ctx.OpenNamed("a", extra: $"href=\"#{EpubV2Tokens.T("id", "tn-" + mark)}\"");
                    ctx.Out.Append(EpubV2Xml.Text(mark));
                    ctx.Close(a);
                    ctx.Close(sup);
                }
                ctx.Close(td);
            }
            ctx.Close(tr);
        }
        if (head.Count > 0)
        {
            var g = ctx.OpenNamed("thead");
            if (layout.Groups.Count > 0 && ctx.Slot("headerGroups") is { } groupSlot)
            {
                var tr = ctx.OpenSlot(groupSlot);
                var col = 0;
                foreach (var grp in layout.Groups)
                {
                    for (; col < grp.Start; col++) { var gap = ctx.OpenNamed("td"); ctx.Close(gap); }
                    var named = !EpubV2InlineParser.IsBlank(ctx.Parser.Parse(grp.Label));
                    var th = ctx.OpenNamed(named ? "th" : "td", extra: named ? $"colspan=\"{grp.Span}\" scope=\"colgroup\"" : $"colspan=\"{grp.Span}\"");
                    await ctx.InlineAsync(grp.Label);
                    ctx.Close(th);
                    col += grp.Span;
                }
                for (; col < columns; col++) { var gap = ctx.OpenNamed("td"); ctx.Close(gap); }
                ctx.Close(tr);
            }
            foreach (var row in head) await Row(row, header: true);
            ctx.Close(g);
            if (emptyHeaderColumns.Count > 0)
                ctx.Warn($"{name}: {(emptyHeaderColumns.Count == 1 ? "column" : "columns")} {string.Join(", ", emptyHeaderColumns)} " +
                         $"{(emptyHeaderColumns.Count == 1 ? "has" : "have")} no header, written as a plain cell; name {(emptyHeaderColumns.Count == 1 ? "it" : "them")} so readers can tell the columns apart");
        }
        if (body.Count > 0)
        {
            // Row groups: a new body where a group starts, when the row's slots name them.
            var grouped = ctx.Slot("rowGroups") is not null;
            string? tbody = null;
            foreach (var row in body)
            {
                if (tbody is null || grouped && layout.StartsGroup(row.i))
                {
                    ctx.Close(tbody);
                    tbody = ctx.OpenNamed("tbody");
                }
                await Row(row, header: false);
            }
            ctx.Close(tbody);
        }
        else
        {
            // An empty table is still a valid one: a body with one empty row.
            ctx.Out.Append("<tbody><tr><td></td></tr></tbody>");
        }
        ctx.Close(table);
        if (notesWritten && notesSlot is { } ns)
        {
            var notes = ctx.OpenSlot(ns);
            var noteSlot = ctx.Slot("note") ?? ("p", null);
            foreach (var note in layout.Notes)
            {
                var p = ctx.OpenSlot(noteSlot, id: EpubV2Tokens.T("id", "tn-" + note.Mark));
                var sup = ctx.OpenNamed("sup");
                ctx.Out.Append(EpubV2Xml.Text(note.Mark));
                ctx.Close(sup);
                ctx.Out.Append(' ');
                await ctx.InlineAsync(note.Text);
                ctx.Close(p);
            }
            ctx.Close(notes);
        }
    }

    private static async Task Code(EpubV2BlockContext ctx)
    {
        var code = ctx.Str("code");
        if (string.IsNullOrEmpty(code)) code = ctx.Str("text");
        var language = Regex.Replace(ctx.Str("language"), "[^A-Za-z0-9_+-]", "");
        var caption = ctx.Str("caption");
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var p = ctx.OpenNamed("p", "caption code-caption");
            ctx.Out.Append("<span class=\"caption-label\">").Append(EpubV2Tokens.T("caption", "Listing")).Append("</span>").Append(EpubV2Xml.Text(ctx.Names.CaptionSeparator));
            await ctx.InlineAsync(caption);
            ctx.Close(p);
        }
        var pre = ctx.OpenRow(id: SelfId);
        var translate = ctx.Target.Attribute("translate") ? "translate=\"no\"" : null;
        var inner = ctx.Open(ctx.Row.InnerElementId, language.Length > 0 ? "language-" + language : null, extra: translate);
        ctx.Out.Append(EpubV2Xml.Text(code));
        ctx.Close(inner);
        ctx.Close(pre);
    }

    private static async Task List(EpubV2BlockContext ctx)
    {
        if (ctx.Content.ValueKind != JsonValueKind.Object || !ctx.Content.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return;
        var ordered = ListKind.Of(ctx.Content) == ListKind.Numbered;
        var extra = new List<string>();
        // XHTML 1.1 (EPUB 2) has neither start nor type on ol.
        if (ordered && !ctx.Target.IsEpub2 && EpubV2Json.Int(ctx.Content, "start", 1) is var start and > 1) extra.Add($"start=\"{start}\"");
        if (ordered && !ctx.Target.IsEpub2 && ListType(EpubV2Json.Str(ctx.Content, "labelFormat")) is { } type) extra.Add($"type=\"{type}\"");
        await ListBody(ctx, ctx.Row, items, ordered, ListKind.Of(ctx.Content) == ListKind.Description, extra.Count > 0 ? string.Join(' ', extra) : null, depth: 0);
    }

    private static string? ListType(string labelFormat)
    {
        var f = labelFormat.Trim();
        if (f.Length == 0) return null;
        if (f.Contains("roman", StringComparison.OrdinalIgnoreCase) || f.Contains('i') && !f.Contains('a')) return char.IsUpper(f.FirstOrDefault(char.IsLetter)) ? "I" : "i";
        if (f.Contains("alph", StringComparison.OrdinalIgnoreCase) || f.Contains('a') || f.Contains('A')) return f.Contains('A') || f.Contains("Alph") ? "A" : "a";
        return null;
    }

    private static async Task ListBody(EpubV2BlockContext ctx, EpubBlockMapping row, JsonElement items, bool ordered, bool description, string? extra, int depth)
    {
        if (depth > 8) return;
        var list = ctx.Open(row.ElementId, EpubV2BlockContext.Join(row.CssClass, description ? "description" : null), row.EpubTypeId, row.AriaRoleId, extra: extra);
        foreach (var item in items.EnumerateArray())
        {
            var text = ListItemKind.Text(item);
            var li = ctx.Open(row.InnerElementId, extra: ctx.DirAttribute(text));
            if (description && item.ValueKind == JsonValueKind.Object && EpubV2Json.Str(item, "description") is { Length: > 0 } desc)
            {
                ctx.Out.Append("<span class=\"term\">");
                await ctx.InlineAsync(text);
                ctx.Out.Append("</span> ");
                await ctx.InlineAsync(desc);
            }
            else await ctx.InlineAsync(text);
            ctx.TextRtl = null;
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("children", out var children)
                && children.ValueKind == JsonValueKind.Array && children.GetArrayLength() > 0)
            {
                var childOrdered = ListItemKind.ChildrenOrdered(item, ordered);
                var childRow = ctx.Catalog.Mapping(BlockTypes.List, childOrdered ? "numbered" : "") ?? row;
                await ListBody(ctx, childRow, children, childOrdered, false, null, depth + 1);
            }
            ctx.Close(li);
        }
        if (items.GetArrayLength() == 0 && list is not null)
        {
            var li = ctx.Open(row.InnerElementId);
            ctx.Close(li);
        }
        ctx.Close(list);
    }

    private static async Task Blockquote(EpubV2BlockContext ctx)
    {
        var q = ctx.OpenRow(id: SelfId);
        await ctx.ParagraphsAsync(ctx.Str("text"));
        await Attribution(ctx);
        ctx.Close(q);
    }

    private static async Task Attribution(EpubV2BlockContext ctx)
    {
        var attribution = ctx.Str("attribution");
        if (string.IsNullOrWhiteSpace(attribution)) return;
        var f = ctx.OpenNamed("footer", "attribution") ?? ctx.OpenNamed("p", "attribution");
        ctx.Out.Append("— ");
        await ctx.InlineAsync(attribution);
        ctx.Close(f);
    }

    private static async Task Verse(EpubV2BlockContext ctx)
    {
        var outer = ctx.OpenRow(id: SelfId);
        // A verse row whose element is a block quotation holds its lines in a paragraph.
        var p = outer is "blockquote" ? ctx.OpenNamed("p", "verse-lines") : null;
        var lines = ctx.Str("text").Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0) ctx.Out.Append(ctx.Target.ElementNamed("br") is { } br ? $"<{br}/>" : " ");
            await ctx.InlineAsync(lines[i]);
        }
        ctx.Close(p);
        if (outer is "blockquote") await Attribution(ctx);
        ctx.Close(outer);
    }

    /// <summary>
    /// A theorem, lemma, definition or proof, as amsthm prints it (4 Dec 2026, the comparison's fix 7): a run-in head
    /// ("<b>Theorem 2.1</b> (Gelfand). <i>For every…</i>") at the start of the first paragraph, the body in italic for
    /// the plain style and upright for the definition and remark styles (the style the document's preamble gives the
    /// kind, <see cref="EpubV2Theorems"/>; Lilia's own kinds are plain, as in the PDF). A remark's head and a proof's
    /// are italic. Before, the head was a paragraph of its own and every body upright.
    /// </summary>
    private static async Task Theorem(EpubV2BlockContext ctx)
    {
        var kind = ctx.Str("theoremType");
        if (string.IsNullOrWhiteSpace(kind)) kind = "theorem";
        var proof = kind.Equals("proof", StringComparison.OrdinalIgnoreCase);
        var name = ctx.TheoremNames?.GetValueOrDefault(kind.ToLowerInvariant().TrimEnd('*'))
                   ?? (ctx.Str("name") is { Length: > 0 } custom ? custom : char.ToUpperInvariant(kind[0]) + kind[1..].TrimEnd('*'));
        var style = EpubV2Theorems.StyleOf(ctx.Theorems, kind);
        var div = ctx.OpenRow(id: SelfId, extraClass: EpubV2BlockContext.Join(proof ? null : Regex.Replace(kind.ToLowerInvariant(), "[^a-z0-9-]", ""), "thm-" + style));
        var head = new StringBuilder("<span class=\"theorem-head\">");
        var italicHead = style is "remark" or "proof";
        head.Append(italicHead ? "<em>" : "<strong>").Append(EpubV2Xml.Text(name));
        if (!proof) head.Append(EpubV2Tokens.T("num", " "));
        head.Append(italicHead ? "</em>" : "</strong>");
        var title = ctx.Str("title");
        if (!string.IsNullOrWhiteSpace(title))
        {
            head.Append(" (<span class=\"theorem-note\">");
            await ctx.InlineAsync(title, head);
            head.Append("</span>)");
        }
        head.Append(".</span> ");
        var paragraphs = Regex.Split(ctx.Str("text") ?? "", @"\r?\n\s*\r?\n").Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        if (paragraphs.Count == 0) paragraphs.Add("");
        for (var i = 0; i < paragraphs.Count; i++)
        {
            var p = ctx.OpenNamed("p");
            if (i == 0) ctx.Out.Append(head);
            await ctx.InlineAsync(paragraphs[i].Trim());
            ctx.Close(p);
        }
        if (proof) ctx.Out.Append("<p class=\"qed\">∎</p>");
        ctx.Close(div);
    }

    private static async Task Abstract(EpubV2BlockContext ctx)
    {
        var s = ctx.OpenRow(id: SelfId);
        var h = ctx.OpenNamed("h2");
        ctx.Out.Append(EpubV2Xml.Text(ctx.Names.Abstract));
        ctx.Close(h);
        await ctx.ParagraphsAsync(ctx.Str("text"));
        ctx.Close(s);
    }

    private static async Task TitlePage(EpubV2BlockContext ctx)
    {
        var s = ctx.OpenRow(id: SelfId);
        var title = ctx.Str("title");
        var h = ctx.Open(ctx.Row.InnerElementId, "title");
        if (string.IsNullOrWhiteSpace(title)) ctx.Out.Append(EpubV2Tokens.T("doctitle"));
        else await ctx.InlineAsync(title);
        ctx.Close(h);
        foreach (var (field, css) in new[] { ("subtitle", "subtitle"), ("author", "author"), ("affiliation", "affiliation") })
        {
            var value = ctx.Str(field);
            if (string.IsNullOrWhiteSpace(value)) continue;
            var p = ctx.OpenNamed("p", css);
            await ctx.InlineAsync(Regex.Replace(value, @"\s*\\and\b\s*", ", "));
            ctx.Close(p);
        }
        var date = Lilia.Api.Services.DocumentExportService.TitleDate(ctx.Content);
        if (!string.IsNullOrWhiteSpace(date) && !date.Contains(@"\today", StringComparison.Ordinal))
        {
            var p = ctx.OpenNamed("p", "date");
            await ctx.InlineAsync(date);
            ctx.Close(p);
        }
        ctx.Close(s);
    }

    private static Task Bibliography(EpubV2BlockContext ctx)
    {
        var s = ctx.OpenRow(id: SelfId);
        var h = ctx.OpenNamed("h2");
        ctx.Out.Append(EpubV2Xml.Text(BibliographyTitle(ctx.Str("title"), ctx.Names)));
        ctx.Close(h);
        // The entries are the document's (its bibliography table and the block's own lines), written by the assembler.
        ctx.Out.Append(EpubV2Tokens.T("bib"));
        ctx.Close(s);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The references' heading (12 Dec 2026, Hassan's retest): a French book's read "References" while its Contents page read
    /// "Références". The block's stored title is the editor's or the importer's default, "References", whatever the
    /// document's language; a stock title in any language is the document's own word, as the Contents page, the PDF
    /// (babel's \refname) and the Word export print it. A title of the author's own ("Works Cited") is kept.
    /// </summary>
    internal static string BibliographyTitle(string? title, LanguageNames names) =>
        string.IsNullOrWhiteSpace(title) || StockReferenceTitles.Contains(title.Trim()) ? names.References : title.Trim();

    private static readonly HashSet<string> StockReferenceTitles = new(
        DocumentLanguage.NamesByLanguage.Values.Select(n => n.References)
            .Concat(new[] { LanguageNames.English.References, "Bibliography", "Bibliographie", "Bibliografía", "Bibliografia", "Literaturverzeichnis", "Référence", "Reference" }),
        StringComparer.OrdinalIgnoreCase);

    private static async Task Note(EpubV2BlockContext ctx)
    {
        // A footnote block is a \footnote where it stands in the PDF: its mark here, its text at the end of the file.
        var p = ctx.OpenNamed("p", "noteref-only");
        await new EpubV2InlineWriter(ctx).WriteNoteAsync(ctx.Parser.Parse(ctx.Str("text")), ctx.Out);
        ctx.Close(p);
    }

    private static async Task Algorithm(EpubV2BlockContext ctx)
    {
        var fig = ctx.OpenRow(id: SelfId);
        var pre = ctx.Open(ctx.Row.InnerElementId, "algorithm-lines");
        ctx.Out.Append(EpubV2Xml.Text(AlgorithmText.ForWord(ctx.Content)));
        ctx.Close(pre);
        var caption = ctx.Str("caption");
        if (string.IsNullOrWhiteSpace(caption)) caption = ctx.Str("title");
        if (!string.IsNullOrWhiteSpace(caption))
        {
            var fc = ctx.OpenNamed(fig == "figure" ? "figcaption" : "p", "caption");
            ctx.Out.Append("<span class=\"caption-label\">").Append(EpubV2Tokens.T("caption", "Algorithm")).Append("</span>").Append(EpubV2Xml.Text(ctx.Names.CaptionSeparator));
            await ctx.InlineAsync(caption);
            ctx.Close(fc);
        }
        ctx.Close(fig);
    }

    private static async Task Callout(EpubV2BlockContext ctx)
    {
        var kind = ctx.Str("variant");
        if (kind.Length == 0) kind = ctx.Str("calloutType");
        kind = Regex.Replace(kind.ToLowerInvariant(), "[^a-z0-9-]", "");
        var a = ctx.OpenRow(kind.Length > 0 ? "callout-" + kind : null, SelfId);
        var title = ctx.Str("title");
        if (!string.IsNullOrWhiteSpace(title))
        {
            var p = ctx.OpenNamed("p", "callout-title");
            await ctx.InlineAsync(title);
            ctx.Close(p);
        }
        await ctx.ParagraphsAsync(ctx.Str("text"));
        ctx.Close(a);
    }

    private static async Task SectionWrapper(EpubV2BlockContext ctx)
    {
        var sub = ctx.Str("subType");
        if (sub.Length == 0) sub = ctx.Str("kind");
        sub = sub.Trim().ToLowerInvariant() is "acknowledgements" ? "acknowledgments" : sub.Trim().ToLowerInvariant();
        // A preface, dedication, appendix… says so with its own epub:type and paired role when the catalog has them.
        var subConstruct = sub.Length > 0 ? ctx.Catalog.Find("structural-semantic", sub) : null;
        var extraType = subConstruct is not null ? ctx.Target.Semantic(subConstruct.Id) : null;
        var role = subConstruct?.PairedAriaRole is { } pr ? ctx.Catalog.Find("aria-role", pr)?.Id : ctx.Row.AriaRoleId;
        var s = ctx.OpenTag(ctx.Out, ctx.Row.ElementId, EpubV2BlockContext.Join(ctx.Row.CssClass, sub.Length > 0 ? "matter-" + Regex.Replace(sub, "[^a-z0-9-]", "") : null),
            ctx.Row.EpubTypeId, role, SelfId, extraEpubType: extraType);
        var title = ctx.Str("title");
        if (string.IsNullOrWhiteSpace(title) && sub.Length > 0 && sub != "dedication") title = char.ToUpperInvariant(sub[0]) + sub[1..];
        if (!string.IsNullOrWhiteSpace(title))
        {
            var h = ctx.OpenNamed("h2");
            await ctx.InlineAsync(title);
            ctx.Close(h);
        }
        var text = ctx.Str("text");
        if (text.Length == 0) text = ctx.Str("content");
        await ctx.ParagraphsAsync(text);
        ctx.Close(s);
    }

    private static async Task Aside(EpubV2BlockContext ctx)
    {
        var a = ctx.OpenRow(id: SelfId);
        var title = ctx.Str("title");
        if (!string.IsNullOrWhiteSpace(title))
        {
            var p = ctx.OpenNamed("p", "aside-title");
            await ctx.InlineAsync(title);
            ctx.Close(p);
        }
        await ctx.ParagraphsAsync(ctx.Str("text"));
        ctx.Close(a);
    }

    private static Task Cover(EpubV2BlockContext ctx)
    {
        var src = ctx.Str("src");
        if (src.Length == 0) src = ctx.Str("image");
        var alt = ctx.Str("alt");
        if (alt.Length == 0) alt = "Cover";
        var s = ctx.OpenRow(id: SelfId);
        if (src.Length > 0)
        {
            ctx.Images++;
            // The cover-image property belongs to the picture's manifest item, not to the page.
            var props = ctx.Row.ManifestProperties.Where(p => ctx.Target.ManifestProperty(p)).ToList();
            var role = ctx.Catalog.Construct(ctx.Row.EpubTypeId)?.PairedAriaRole is { } pr ? ctx.Target.SemanticNamed("aria-role", pr) : null;
            ctx.Out.Append(EpubV2Tokens.T("img", JsonSerializer.Serialize(new { src, alt, props, role, cover = true })));
        }
        ctx.Close(s);
        return Task.CompletedTask;
    }

    private static Task Rule(EpubV2BlockContext ctx)
    {
        if (ctx.Target.Element(ctx.Row.ElementId) is { } hr) ctx.Out.Append('<').Append(hr).Append("/>");
        return Task.CompletedTask;
    }
}

/// <summary>
/// Renders one block to its fragment: picks its row (type and variant), runs the row's writer, and keeps the result in
/// the fragment cache under the block's content, the catalog version, the target and the document's rendering context.
/// </summary>
public sealed class EpubV2BlockRenderer
{
    /// <summary>Bump when a writer changes what it writes for the same block, so cached fragments are not reused. 2026-12-04.2: raw-LaTeX pictures
    /// drawn in batches with the definitions they need; formula pictures with Lilia's Unicode list; a refused picture's reason by line.
    /// 2026-12-04.3 (the reader check): MathML repaired to EPUB's schema, array specs and \intertext for KaTeX, wrapping LaTeX
    /// text, a dir per paragraph, page and layout commands silent, pictures in text, maths embeds as maths.
    /// 2026-12-04.4 (the second pass): MathML attributes checked per element, \tag* with braces as the line's label, page
    /// labels as link targets and page references to them, pick macros for KaTeX.
    /// 2026-12-04.5 (the third pass): the document's own maths macros KaTeX can't expand (optional arguments, skipped
    /// parameters, layout) expanded before it, references in maths, a page range once, labels elsewhere as plain text, a
    /// block's and a phrase's language as lang.
    /// 2026-12-12.1 (the tester's French EPUB): siunitx units from the table the Word export shares (\celsius as °C, not
    /// "celsius"), numbers and angles as siunitx sets them, and degrees in formulas as the degree sign.
    /// 2026-12-12.2 (the tester's science EPUB): accents ({\"U}ber, \c{c}), LaTeX's letter commands (\ss, \o) and \newblock
    /// read as text; the references written through this reader.
    /// 2026-12-12.3 (Hassan's retest): the references' stock heading ("References") in the document's language.
    /// 2026-12-13.1 (the accessible-maths push): a formula's alttext is its spoken description (Speech Rule Engine,
    /// ClearSpeak), not its LaTeX; the LaTeX stays as the MathML's annotation.
    /// 2026-12-13.2 (Mohammed's A1 rerun, API #825): fragments written by 12-13.1 hold a second alttext when the words
    /// equal the LaTeX ("L", "n"); #825 fixed the writer, and this version makes every cached fragment be written again.</summary>
    public const string WriterVersion = "2026-12-13.2";

    private readonly EpubV2Catalog _catalog;
    private readonly EpubV2Target _target;
    private readonly IEpubV2MathConverter _math;
    private readonly IEpubV2FragmentCache _cache;
    private readonly EpubV2InlineParser _parser;
    private readonly IReadOnlyDictionary<string, string> _macros;
    private readonly LanguageNames _names;
    private readonly IReadOnlyDictionary<string, string>? _theoremNames;
    private readonly string _contextKey;
    private readonly EpubV2PictureBudget? _pictures;
    private readonly EpubV2SourceDocument? _document;
    private readonly IReadOnlyDictionary<string, EpubV2TheoremKind> _theorems;
    private readonly bool _bookRtl;

    public EpubV2Target Target => _target;
    public int Hits { get; private set; }
    public int Misses { get; private set; }

    public EpubV2BlockRenderer(EpubV2Catalog catalog, EpubV2Target target, IEpubV2MathConverter math, IEpubV2FragmentCache cache,
        IReadOnlyDictionary<string, string> macros, LanguageNames names, IReadOnlyDictionary<string, string>? theoremNames,
        EpubV2PictureBudget? pictures = null, EpubV2SourceDocument? document = null, bool bookRtl = false, string? speechLocale = null)
    {
        _bookRtl = bookRtl;
        _pictures = pictures;
        _document = document;
        _theorems = EpubV2Theorems.Read(document?.CustomPreamble);
        _catalog = catalog;
        _target = target;
        _math = math;
        _cache = cache;
        _parser = new EpubV2InlineParser(catalog, document?.CustomPreamble);
        _macros = macros;
        _names = names;
        _theoremNames = theoremNames;
        var context = JsonSerializer.Serialize(new
        {
            WriterVersion, catalog = catalog.Version, target = target.Slug, names, theoremNames, bookRtl,
            // 13 Dec 2026: formulas' alttext in words, in this locale (null: the LaTeX).
            speech = speechLocale,
            macros = macros.OrderBy(m => m.Key, StringComparer.Ordinal).Select(m => m.Key + "=" + m.Value),
            // What a picture is compiled with (piece 2): another preamble or engine draws it again.
            pictures = pictures is not null,
            setup = document is null ? null : new { document.CustomPreamble, document.LatexEngine, document.LatexPackages, document.LatexDocumentClass, document.Look },
        });
        _contextKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(context)))[..24];
    }

    /// <summary>The row a block is written by: its type and variant; a block stored as a bare string reads as a paragraph.</summary>
    public EpubBlockMapping? RowFor(string type, JsonElement content) =>
        content.ValueKind == JsonValueKind.String ? _catalog.Mapping(BlockTypes.Paragraph, "") : _catalog.Mapping(type, EpubV2BlockWriters.Variant(type, content));

    public string CacheKey(string type, JsonElement content, string? contentHash)
    {
        var body = contentHash ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content.GetRawText())));
        return $"epubv2:{_contextKey}:{type}:{body}";
    }

    public async Task<EpubV2Fragment> RenderAsync(string type, JsonElement content, string? contentHash)
    {
        var key = CacheKey(type, content, contentHash);
        // Memory first, then Redis (piece 6): a read that can't reach Redis answers "not there" and the block is written.
        if (await _cache.GetAsync(key) is { } cached)
        {
            Hits++;
            foreach (var c in cached.Constructs) _target.Written.Add(c);
            return cached;
        }
        Misses++;
        var fragment = await RenderUncachedAsync(type, content);
        // A picture that failed for a passing reason (busy, timeout, the export's ceiling) is tried again next time.
        if (!fragment.Transient) await _cache.SetAsync(key, fragment);
        return fragment;
    }

    private async Task<EpubV2Fragment> RenderUncachedAsync(string type, JsonElement content)
    {
        var row = RowFor(type, content);
        // A fresh target per block records exactly the constructs this fragment writes (kept with it in the cache).
        var target = EpubV2Target.Resolve(_catalog, _target.Slug, out _)!;
        if (row is null)
        {
            var unknown = Context(target, _catalog.Mapping(BlockTypes.Paragraph, "")!, type, content);
            Placeholder(unknown, $"the block type '{type}' has no EPUB mapping");
            return Finish(unknown);
        }
        var ctx = Context(target, row, type, content);
        try
        {
            if (_target.Drops(row)) return Finish(ctx);
            if (row.Disposition == "unsupported" || row.TemplateKey is null || !EpubV2BlockWriters.ByTemplate.TryGetValue(row.TemplateKey, out var writer))
            {
                Placeholder(ctx, row.Reason ?? $"no writer for '{row.TemplateKey}'");
                return Finish(ctx);
            }
            await writer(ctx);
            return Finish(ctx);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // One block never sinks the book: a visible placeholder and a warning instead (the audit's finding 4).
            var failed = Context(target, row, type, content);
            Placeholder(failed, $"the block could not be written ({ex.GetType().Name})");
            return Finish(failed);
        }
    }

    private static readonly JsonElement EmptyContent = JsonDocument.Parse("{}").RootElement.Clone();

    /// <summary>
    /// LaTeX text written as inline XHTML by the reader the body's paragraphs go through (12 Dec 2026, the tester's science
    /// EPUB: a reference's <c>\newblock</c> and <c>\emph{The {\TeX}book}</c> read "newblock" and "emphThe TeXbook"). For the
    /// references, which the assembler writes: a note is written in brackets where it stands (a list item has no note area),
    /// and nothing is cached (the entries aren't blocks).
    /// </summary>
    public async Task<EpubV2Fragment> InlineAsync(string latex)
    {
        var row = _catalog.Mapping(BlockTypes.Paragraph, "")!;
        var target = EpubV2Target.Resolve(_catalog, _target.Slug, out _)!;
        var ctx = Context(target, row, BlockTypes.Bibliography, EmptyContent);
        try
        {
            await new EpubV2InlineWriter(ctx).WriteAsync(_parser.Parse(latex), ctx.Out, inNote: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.Out.Clear();
            ctx.Out.Append(EpubV2Xml.Text(EpubV2InlineParser.Plain(_parser.Parse(latex))));
            ctx.Warn($"bibliography: a reference could not be written as formatted text ({ex.GetType().Name})");
        }
        return Finish(ctx);
    }

    private EpubV2BlockContext Context(EpubV2Target target, EpubBlockMapping row, string type, JsonElement content) => new()
    {
        Catalog = _catalog, Target = target, Row = row, BlockType = type, Content = content, Math = _math, Macros = _macros,
        Names = _names, TheoremNames = _theoremNames, Parser = _parser, Pictures = _pictures, Document = _document,
        Theorems = _theorems, BookRtl = _bookRtl,
    };

    private static void Placeholder(EpubV2BlockContext ctx, string reason)
    {
        ctx.Warn($"{ctx.BlockType}: {reason}");
        var p = ctx.OpenNamed("p", "lilia-unsupported");
        ctx.Out.Append(EpubV2Xml.Text($"[{ctx.BlockType}: not available in the EPUB edition]"));
        ctx.Close(p);
    }

    private EpubV2Fragment Finish(EpubV2BlockContext ctx)
    {
        foreach (var c in ctx.Target.Written) _target.Written.Add(c);
        return ctx.ToFragment();
    }
}
