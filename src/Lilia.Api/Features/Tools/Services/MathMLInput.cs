using System.Net;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Lilia.Api.Features.Tools.Services;

/// <summary>MathML pasted into "Hear your formula", read: the clean MathML to speak, or the 400's code and message.</summary>
public sealed record MathMLRead(string? MathML, string? Code = null, string? Message = null)
{
    public static MathMLRead Refused(string code, string why) => new(null, code, why);
}

/// <summary>
/// MathML as the input of "Hear your formula" (14 Dec 2026, the owner's test: MathML pasted into the box went to KaTeX
/// and was read tag by tag, "is less than m a t h of x m l n s equals quotation mark …"). Input that starts with a
/// <c>&lt;math&gt;</c> element (an XML declaration first, a prefix such as <c>m:</c> or <c>mml:</c>, and a missing
/// <c>xmlns</c> are all fine) is read here, never by KaTeX, and comes out as new MathML built from the input's allowed
/// parts only.
///
/// <list type="bullet">
/// <item><b>Parsing:</b> <see cref="XmlReader"/> with DTDs prohibited and no resolver, so no entity of the input's own
/// and nothing fetched; a <c>&lt;!DOCTYPE</c> is refused before parsing. HTML's named characters (<c>&amp;nbsp;</c>,
/// <c>&amp;times;</c>) and MathML's invisible ones (<c>&amp;InvisibleTimes;</c>) become numeric references first:
/// MathML copied from Word or MathType carries them.</item>
/// <item><b>Elements:</b> presentation MathML only (<see cref="Elements"/>). Anything else is refused and named
/// ("This MathML has &lt;script&gt;, which isn't allowed."); Content MathML (<c>apply</c>, <c>ci</c>, <c>cn</c>…) gets
/// its own plain message. An <c>annotation-xml</c> is kept only when it holds presentation MathML; any other is dropped
/// with what it holds (it is neither drawn nor spoken).</item>
/// <item><b>Attributes:</b> <see cref="Attributes"/> only; event handlers (<c>on…</c>), links (<c>href</c>, <c>src</c>,
/// <c>xlink:…</c>) are refused and named; any other (<c>style</c>, <c>class</c>, <c>id</c>…) is dropped.</item>
/// <item><b>Shape:</b> one <c>&lt;math&gt;</c> at the top, at most <see cref="MaxDepth"/> levels deep. The size cap is
/// the tool's (<see cref="MathSpeechTool.MaxMathMLChars"/>).</item>
/// </list>
/// The answer's MathML is always in the MathML namespace, unprefixed; comments and processing instructions are gone.
/// </summary>
public static class MathMLInput
{
    public const string Namespace = "http://www.w3.org/1998/Math/MathML";
    public const int MaxDepth = 100;
    private static readonly XNamespace Ns = Namespace;
    private static readonly XNamespace XLink = "http://www.w3.org/1999/xlink";

    /// <summary>Presentation MathML, the elements kept.</summary>
    public static readonly IReadOnlySet<string> Elements = new HashSet<string>(StringComparer.Ordinal)
    {
        "math", "mrow", "mi", "mn", "mo", "mtext", "ms", "mspace", "msub", "msup", "msubsup", "munder", "mover",
        "munderover", "mfrac", "msqrt", "mroot", "mfenced", "menclose", "mtable", "mtr", "mtd", "mlabeledtr", "mstyle",
        "mpadded", "mphantom", "merror", "mmultiscripts", "mprescripts", "none", "semantics", "annotation", "annotation-xml",
    };

    /// <summary>Layout and meaning attributes, the attributes kept (none of them can hold a link, a script or a style).</summary>
    public static readonly IReadOnlySet<string> Attributes = new HashSet<string>(StringComparer.Ordinal)
    {
        "display", "alttext", "mathvariant", "mathsize", "mathcolor", "mathbackground", "dir", "displaystyle", "scriptlevel",
        "fence", "separator", "stretchy", "symmetric", "largeop", "movablelimits", "accent", "accentunder", "lspace",
        "rspace", "minsize", "maxsize", "form", "width", "height", "depth", "voffset", "linethickness", "numalign",
        "denomalign", "bevelled", "columnalign", "rowalign", "columnspacing", "rowspacing", "columnlines", "rowlines",
        "columnwidth", "frame", "framespacing", "equalrows", "equalcolumns", "rowspan", "columnspan", "align", "notation",
        "encoding", "open", "close", "separators", "lquote", "rquote", "intent", "arg", "subscriptshift", "superscriptshift",
    };

    // Content MathML's usual elements: its own message rather than "isn't allowed".
    private static readonly HashSet<string> Content = new(StringComparer.Ordinal)
        { "apply", "ci", "cn", "csymbol", "cs", "bind", "bvar", "share", "cerror", "cbytes", "lambda", "piecewise", "condition" };

    // MathML's named characters that HTML doesn't have (WebUtility knows HTML 4's).
    private static readonly Dictionary<string, int> MathCharacters = new(StringComparer.Ordinal)
    {
        ["InvisibleTimes"] = 0x2062, ["it"] = 0x2062, ["ApplyFunction"] = 0x2061, ["af"] = 0x2061,
        ["InvisibleComma"] = 0x2063, ["ic"] = 0x2063, ["InvisiblePlus"] = 0x2064,
        ["ThinSpace"] = 0x2009, ["MediumSpace"] = 0x205F, ["ThickSpace"] = 0x2005, ["NegativeThinSpace"] = 0x200B,
        ["PlusMinus"] = 0x00B1, ["MinusPlus"] = 0x2213, ["Sum"] = 0x2211, ["Integral"] = 0x222B, ["infin"] = 0x221E,
        ["RightArrow"] = 0x2192, ["LeftArrow"] = 0x2190, ["DifferentialD"] = 0x2146, ["dd"] = 0x2146,
        ["ExponentialE"] = 0x2147, ["ee"] = 0x2147, ["ImaginaryI"] = 0x2148, ["ii"] = 0x2148,
        ["PartialD"] = 0x2202, ["Element"] = 0x2208, ["LessEqual"] = 0x2264, ["GreaterEqual"] = 0x2265,
        ["NotEqual"] = 0x2260, ["Times"] = 0x2A2F, ["CenterDot"] = 0x00B7,
    };
    private static readonly HashSet<string> XmlCharacters = new(StringComparer.Ordinal) { "amp", "lt", "gt", "quot", "apos" };

    // A <math> element first, after an optional BOM, XML declaration, comments and DOCTYPE (refused later, but MathML).
    private static readonly Regex Start = new(
        @"^﻿?\s*(?:<\?xml\b[^>]{0,300}\?>\s*)?(?:<!--.{0,2000}?-->\s*){0,5}(?:<!(?i:DOCTYPE)\b[^\[>]{0,500}(?:\[.{0,5000}?\])?\s*>\s*)?(?:<!--.{0,2000}?-->\s*){0,5}<(?:[A-Za-z_][\w.-]{0,40}:)?math(?=[\s/>])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    private static readonly Regex Doctype = new(@"<!(?i:DOCTYPE|ENTITY)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex NamedCharacter = new(@"&([A-Za-z][A-Za-z0-9]{0,40});", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Whether the input is MathML (a <c>&lt;math&gt;</c> element first) rather than LaTeX.</summary>
    public static bool Looks(string? input)
    {
        if (string.IsNullOrEmpty(input)) return false;
        try { return Start.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>The input as clean presentation MathML, or why not. Never throws for the input's sake.</summary>
    public static MathMLRead Read(string input)
    {
        input = input.Trim().TrimStart('\uFEFF').TrimStart(); // an XML declaration must come first, and a BOM isn't text
        if (Doctype.IsMatch(input))
            return MathMLRead.Refused("not-allowed",
                "This MathML has a <!DOCTYPE>, which isn't allowed. Paste the <math> element alone, from <math> to </math>.");

        string? unknown = null;
        var text = NamedCharacter.Replace(input, m =>
        {
            var name = m.Groups[1].Value;
            if (XmlCharacters.Contains(name)) return m.Value;
            if (MathCharacters.TryGetValue(name, out var code)) return $"&#x{code:X};";
            var decoded = WebUtility.HtmlDecode(m.Value);
            if (decoded != m.Value) return string.Concat(decoded.EnumerateRunes().Select(r => $"&#x{r.Value:X};"));
            unknown ??= m.Value;
            return m.Value;
        });
        if (unknown is not null)
            return MathMLRead.Refused("invalid-mathml",
                $"This MathML couldn't be read: {unknown} is a named character this tool doesn't know. Type the character itself, or its number, such as &#x2062;.");

        XElement root;
        try
        {
            root = Parse(text);
        }
        catch (XmlException ex)
        {
            return MathMLRead.Refused("invalid-mathml", $"This MathML couldn't be read: {Reason(ex)}");
        }

        if (root.Name.LocalName != "math" || !IsMathML(root))
            return MathMLRead.Refused("invalid-mathml", "This MathML couldn't be read: it must be one <math> element, from <math> to </math>.");

        if (Problem(root) is { } problem) return problem;
        return new MathMLRead(Copy(root)!.ToString(SaveOptions.DisableFormatting));
    }

    /// <summary>The input as XML: no DTD, nothing resolved, the MathML prefixes known (internal for the tests).</summary>
    internal static XElement Parse(string text)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1_024,
            MaxCharactersInDocument = 8 * MathSpeechTool.MaxMathMLChars,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        // No xmlns means MathML, and the usual prefixes mean MathML even undeclared.
        var names = new NameTable();
        var spaces = new XmlNamespaceManager(names);
        spaces.AddNamespace(string.Empty, Namespace);
        spaces.AddNamespace("m", Namespace);
        spaces.AddNamespace("mml", Namespace);
        using var reader = XmlReader.Create(new StringReader(text), settings, new XmlParserContext(names, spaces, null, XmlSpace.None));
        return XDocument.Load(reader).Root ?? throw new XmlException("there is no element");
    }

    /// <summary>The XML reader's reason, as the rest of a sentence.</summary>
    private static string Reason(XmlException ex)
    {
        var text = Regex.Replace(ex.Message, @"\s+", " ").Trim();
        if (text.Length > 300) text = text[..300] + "…";
        if (text.Length > 0) text = char.ToLowerInvariant(text[0]) + text[1..];
        return text.EndsWith('.') || text.EndsWith('…') ? text : text + ".";
    }

    private static bool IsMathML(XElement e) => e.Name.Namespace == Ns || e.Name.Namespace == XNamespace.None;

    // An annotation-xml holding presentation MathML is kept; any other is dropped with its content.
    private static bool KeptAnnotation(XElement e) =>
        (string?)e.Attribute("encoding") is { } enc
        && (enc.Equals("MathML-Presentation", StringComparison.OrdinalIgnoreCase)
            || enc.Equals("application/mathml-presentation+xml", StringComparison.OrdinalIgnoreCase));

    private static bool InDroppedAnnotation(XElement e) =>
        e.Ancestors().Any(a => a.Name.LocalName == "annotation-xml" && IsMathML(a) && !KeptAnnotation(a));

    /// <summary>The first thing in the input that refuses it, in document order, or null.</summary>
    private static MathMLRead? Problem(XElement root)
    {
        foreach (var e in root.DescendantsAndSelf())
        {
            if (e.Ancestors().Skip(MaxDepth - 1).Any())
                return MathMLRead.Refused("invalid-mathml", $"This MathML couldn't be read: it is nested over {MaxDepth} levels deep.");
            var name = e.Name.LocalName;
            var dropped = InDroppedAnnotation(e);
            foreach (var a in e.Attributes())
            {
                if (a.IsNamespaceDeclaration) continue;
                var attr = a.Name.LocalName;
                if (a.Name.Namespace == XLink || attr.StartsWith("on", StringComparison.OrdinalIgnoreCase)
                    || attr.Equals("href", StringComparison.OrdinalIgnoreCase) || attr.Equals("src", StringComparison.OrdinalIgnoreCase))
                    return MathMLRead.Refused("not-allowed", $"This MathML has an {Qualified(a)} attribute, which isn't allowed. Links and scripts can't be read aloud.");
            }
            if (!IsMathML(e) || !Elements.Contains(name))
            {
                // What a dropped annotation holds (Content MathML beside the presentation, another format) goes with it,
                // unless it is a script, a frame or another active thing: that refuses the whole input.
                if (dropped && !Active.Contains(name)) continue;
                if (IsMathML(e) && Content.Contains(name))
                    return MathMLRead.Refused("invalid-mathml",
                        $"This is Content MathML (<{name}>), which this tool can't read. Paste presentation MathML, with mi, mn, mo, mfrac or msup, as Word, MathType and KaTeX give it.");
                return MathMLRead.Refused("not-allowed",
                    $"This MathML has <{name}>, which isn't allowed. The tool reads presentation MathML: mi, mn, mo, mfrac, msup, mtable and the like.");
            }
        }
        return null;
    }

    // Elements that refuse the input wherever they are, an annotation included.
    private static readonly HashSet<string> Active = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet", "a", "img", "image", "svg", "use",
        "foreignObject", "link", "meta", "base", "form", "input", "button", "textarea", "select", "html", "body", "head",
        "audio", "video", "source", "track", "animate", "set", "handler", "listener", "maction", "mglyph",
    };

    private static string Qualified(XAttribute a) =>
        a.Name.Namespace == XLink ? "xlink:" + a.Name.LocalName : a.Name.LocalName;

    /// <summary>A new element in the MathML namespace with the source's allowed attributes, text and children.</summary>
    private static XElement? Copy(XElement source)
    {
        if (source.Name.LocalName == "annotation-xml" && !KeptAnnotation(source)) return null;
        var copy = new XElement(Ns + source.Name.LocalName);
        if (source.Parent is null) copy.Add(new XAttribute("xmlns", Namespace)); // first, as KaTeX writes it
        foreach (var a in source.Attributes())
            if (!a.IsNamespaceDeclaration && a.Name.Namespace == XNamespace.None && Attributes.Contains(a.Name.LocalName))
                copy.SetAttributeValue(a.Name.LocalName, a.Value);
        foreach (var node in source.Nodes())
        {
            if (node is XText t) copy.Add(new XText(t.Value)); // CDATA becomes text
            else if (node is XElement child && Copy(child) is { } kept) copy.Add(kept);
        }
        return copy;
    }
}
