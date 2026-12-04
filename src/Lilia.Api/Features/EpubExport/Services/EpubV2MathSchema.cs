using System.Xml.Linq;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// KaTeX's MathML checked against the element structure of the MathML 3 schema EPUBCheck reads (its
/// <c>mathml3-presentation.rnc</c>), and repaired where the fix is sure (4 Dec 2026, the reader check: arXiv 2505.13991's
/// EPUB 3 was refused, RSC-005 "element mo not allowed here"). KaTeX writes <c>\mathop{\sum\sum}</c> as
/// <c>&lt;mo&gt;&lt;mo&gt;∑&lt;/mo&gt;&lt;mo&gt;∑&lt;/mo&gt;&lt;/mo&gt;</c> and <c>\underset{…}{\sum\sum}</c> as an
/// <c>&lt;mi&gt;</c> holding a <c>&lt;munder&gt;</c>: a token element (mi, mn, mo, mtext, ms) holds only text,
/// <c>mglyph</c> and <c>malignmark</c>.
///
/// <para>What is checked: every element is a MathML 3 presentation element; tokens hold only text and mglyph/malignmark;
/// empty elements are empty; the fixed-arity schemata (mfrac, msub, munderover…) have their number of children; a table
/// holds rows and a row holds cells; semantics is one expression then annotations; no text outside tokens and
/// annotations. Repaired: a token holding elements becomes an <c>mrow</c> (keeping the attributes every element may
/// have); a table's child that isn't a row, and a row's child that isn't a cell, are wrapped in one. Anything else left
/// wrong makes the formula unconvertible (<see cref="EpubV2KatexMath.Clean"/> returns null), so the exporter draws it as a
/// picture or writes its LaTeX, as for a formula KaTeX refuses: never a file EPUBCheck refuses.</para>
/// </summary>
public static class EpubV2MathSchema
{
    public static readonly XNamespace M = "http://www.w3.org/1998/Math/MathML";

    private static readonly HashSet<string> Tokens = new(StringComparer.Ordinal) { "mi", "mn", "mo", "mtext", "ms" };
    private static readonly HashSet<string> Empty = new(StringComparer.Ordinal) { "mspace", "mglyph", "malignmark", "maligngroup", "none", "mprescripts" };
    private static readonly Dictionary<string, int> Arity = new(StringComparer.Ordinal)
    {
        ["mfrac"] = 2, ["mroot"] = 2, ["msub"] = 2, ["msup"] = 2, ["munder"] = 2, ["mover"] = 2, ["msubsup"] = 3, ["munderover"] = 3,
    };
    // Any number of expressions (an inferred mrow); maction needs at least one.
    private static readonly HashSet<string> Rows = new(StringComparer.Ordinal)
    {
        "math", "mrow", "mstyle", "merror", "mpadded", "mphantom", "menclose", "msqrt", "mtd", "mfenced", "maction",
    };
    // What may stand as an expression (a child of a row, a script, a cell).
    private static readonly HashSet<string> Expressions = new(StringComparer.Ordinal)
    {
        "mi", "mn", "mo", "mtext", "ms", "mspace", "maligngroup", "malignmark",
        "mrow", "mstyle", "merror", "mpadded", "mphantom", "menclose", "msqrt", "mfenced", "maction",
        "mfrac", "mroot", "msub", "msup", "msubsup", "munder", "mover", "munderover", "mmultiscripts", "mtable", "semantics",
    };
    // The attributes every MathML element has (the schema's CommonAtt and CommonPresAtt): kept when a token becomes an mrow.
    private static readonly HashSet<string> Common = new(StringComparer.Ordinal) { "id", "xref", "class", "style", "href", "mathcolor", "mathbackground" };

    /// <summary>The structural problems of a <c>&lt;math&gt;</c> element (empty when it is valid), each naming the element.</summary>
    public static List<string> Problems(XElement math)
    {
        var problems = new List<string>();
        if (math.Name != M + "math") problems.Add($"the root is {math.Name.LocalName}, not math");
        Check(math, problems);
        return problems;
    }

    /// <summary>The problems of a MathML string; a string that isn't XML is one problem.</summary>
    public static List<string> Problems(string mathml)
    {
        try { return Problems(XElement.Parse(mathml)); }
        catch (System.Xml.XmlException ex) { return new List<string> { "not XML: " + ex.Message }; }
    }

    /// <summary>
    /// The formula repaired (see the class summary) and its remaining problems. <paramref name="changed"/> says whether
    /// anything was repaired; the caller re-serializes only then, so a valid formula is written exactly as KaTeX wrote it.
    /// </summary>
    public static List<string> Repair(XElement math, out bool changed)
    {
        changed = false;
        foreach (var e in math.DescendantsAndSelf().ToList())
        {
            if (e.Name.Namespace != M) continue;
            var name = e.Name.LocalName;
            if (Tokens.Contains(name) && e.Elements().Any(c => c.Name.LocalName is not ("mglyph" or "malignmark")))
            {
                // A token holding elements: the elements are the content, an mrow groups them. Loose text in it (none from
                // KaTeX) is kept as mtext so nothing printed is lost.
                foreach (var t in e.Nodes().OfType<XText>().Where(t => !string.IsNullOrWhiteSpace(t.Value)).ToList())
                    t.ReplaceWith(new XElement(M + "mtext", t.Value));
                foreach (var a in e.Attributes().Where(a => !a.IsNamespaceDeclaration && !Common.Contains(a.Name.LocalName)).ToList()) a.Remove();
                e.Name = M + "mrow";
                changed = true;
            }
            else if (name == "mtable")
            {
                foreach (var c in e.Elements().Where(c => c.Name != M + "mtr" && c.Name != M + "mlabeledtr").ToList())
                {
                    c.ReplaceWith(c.Name == M + "mtd" ? new XElement(M + "mtr", c) : new XElement(M + "mtr", new XElement(M + "mtd", c)));
                    changed = true;
                }
            }
            else if (name is "mtr" or "mlabeledtr")
            {
                foreach (var c in e.Elements().Where(c => c.Name != M + "mtd").ToList())
                {
                    c.ReplaceWith(new XElement(M + "mtd", c));
                    changed = true;
                }
            }
        }
        return Problems(math);
    }

    private static void Check(XElement e, List<string> problems)
    {
        if (problems.Count > 20) return;
        if (e.Name.Namespace != M) { problems.Add($"{e.Name} is not a MathML element"); return; }
        var name = e.Name.LocalName;
        var children = e.Elements().ToList();
        bool TextOutside() => e.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value));

        if (Tokens.Contains(name))
        {
            foreach (var c in children.Where(c => c.Name.LocalName is not ("mglyph" or "malignmark")))
                problems.Add($"{c.Name.LocalName} inside the token {name}");
            return;
        }
        if (Empty.Contains(name))
        {
            if (children.Count > 0 || TextOutside()) problems.Add($"{name} is not empty");
            return;
        }
        if (name == "annotation")
        {
            if (children.Count > 0) problems.Add("an element inside annotation");
            return;
        }
        if (name == "annotation-xml") return;
        if (TextOutside()) problems.Add($"text directly inside {name}");

        if (Arity.TryGetValue(name, out var n))
        {
            if (children.Count != n) problems.Add($"{name} has {children.Count} children, not {n}");
            ExpectExpressions(name, children, problems);
        }
        else if (Rows.Contains(name))
        {
            if (name == "maction" && children.Count == 0) problems.Add("maction is empty");
            if (name == "math" && children.Count == 1 && children[0].Name == M + "semantics") { }
            else ExpectExpressions(name, children, problems);
        }
        else if (name == "mtable")
        {
            foreach (var c in children.Where(c => c.Name.LocalName is not ("mtr" or "mlabeledtr"))) problems.Add($"{c.Name.LocalName} directly inside mtable");
        }
        else if (name is "mtr" or "mlabeledtr")
        {
            foreach (var c in children.Where(c => c.Name.LocalName != "mtd")) problems.Add($"{c.Name.LocalName} directly inside {name}");
            if (name == "mlabeledtr" && children.Count == 0) problems.Add("mlabeledtr is empty");
        }
        else if (name == "semantics")
        {
            if (children.Count == 0 || !Expressions.Contains(children[0].Name.LocalName)) problems.Add("semantics does not start with an expression");
            foreach (var c in children.Skip(1).Where(c => c.Name.LocalName is not ("annotation" or "annotation-xml")))
                problems.Add($"{c.Name.LocalName} after the first child of semantics");
        }
        else if (name == "mmultiscripts")
        {
            if (children.Count == 0 || !Expressions.Contains(children[0].Name.LocalName)) problems.Add("mmultiscripts has no base");
            foreach (var c in children.Skip(1).Where(c => !Expressions.Contains(c.Name.LocalName) && c.Name.LocalName is not ("none" or "mprescripts")))
                problems.Add($"{c.Name.LocalName} inside mmultiscripts");
        }
        else problems.Add($"{name} is not a MathML 3 presentation element");

        foreach (var c in children) Check(c, problems);
    }

    private static void ExpectExpressions(string parent, List<XElement> children, List<string> problems)
    {
        foreach (var c in children.Where(c => c.Name.Namespace == M && !Expressions.Contains(c.Name.LocalName)))
            problems.Add($"{c.Name.LocalName} directly inside {parent}");
    }
}
