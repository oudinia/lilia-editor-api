namespace Lilia.Research.TexIr;

// Launch-bot #318 (8 Dec 2026): the concrete syntax tree of a title-block command. Every character of the source
// sits in exactly one leaf, in order, so concatenating the leaves gives back the source byte for byte (the rule
// "never guess, never drop"). Structure is only which leaf is what: the command, its optional and main argument,
// and inside \author the people, their \thanks and their affiliation lines.

/// <summary>A node of the title block's syntax tree: a leaf holds text, a group holds nodes.</summary>
public sealed class Node
{
    public Node(string kind, string? text = null)
    {
        Kind = kind;
        Text = text;
    }

    /// <summary>What the node is: cs, ws, opt, arg, open, close, text, person, name, sep, thanks, br, affil.</summary>
    public string Kind { get; }

    /// <summary>The leaf's text, or null for a group.</summary>
    public string? Text { get; }

    public List<Node> Children { get; } = new();

    public bool IsLeaf => Text is not null;

    /// <summary>The exact source this node covers.</summary>
    public string Source => Text ?? string.Concat(Children.Select(c => c.Source));

    public static Node Leaf(string kind, string text) => new(kind, text);

    public static Node Group(string kind, IEnumerable<Node> children)
    {
        var node = new Node(kind);
        node.Children.AddRange(children);
        return node;
    }

    public Node? Child(string kind) => Children.FirstOrDefault(c => c.Kind == kind);
}

/// <summary>A command of the title block (\title, \author, \date, \maketitle and their neighbours) read as structure.</summary>
public sealed partial class TitleElement
{
    internal TitleElement(string id, string command, Node cst, int offset, int startLine, int endLine)
    {
        Id = id;
        Command = command;
        Cst = cst;
        Offset = offset;
        StartLine = startLine;
        EndLine = endLine;
    }

    public string Id { get; }

    /// <summary>The command's name without its backslash: title, author, date, maketitle, affiliation…</summary>
    public string Command { get; }

    public Node Cst { get; }

    /// <summary>Where the command starts in the source (characters).</summary>
    public int Offset { get; }

    /// <summary>First and last source line it covers (1-based).</summary>
    public int StartLine { get; }

    public int EndLine { get; }

    /// <summary>The optional argument's text ([short]), if any.</summary>
    public string? Optional => Cst.Child("opt")?.Child("text")?.Text;

    /// <summary>The main argument's text, without its braces (null for \maketitle).</summary>
    public string? Argument => Cst.Child("arg") is { } arg
        ? string.Concat(arg.Children.Where(c => c.Kind is not ("open" or "close")).Select(c => c.Source))
        : null;

    /// <summary>
    /// TeX text as TeX reads it, for comparing values: a comment drops the rest of its line, its line end and the next
    /// line's leading spaces; the ends are trimmed. The source itself is never changed by this.
    /// </summary>
    public static string? Plain(string? tex) => tex is null ? null : PlainComment().Replace(tex, "").Trim();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<!\\)%[^\n]*(\n[ \t]*)?")]
    private static partial System.Text.RegularExpressions.Regex PlainComment();

    /// <summary>For \author: the people it names, in order.</summary>
    public IReadOnlyList<Person> People => Cst.Child("arg") is { } arg
        ? arg.Children.Where(c => c.Kind == "person").Select(Person.From).ToList()
        : [];
}

/// <summary>One person of an \author argument.</summary>
public sealed record Person(string Name, IReadOnlyList<string> Thanks, IReadOnlyList<string> Affiliations)
{
    internal static Person From(Node person)
    {
        string Join(string kind) => string.Join(" ", person.Children.Where(c => c.Kind == kind).Select(c => TitleElement.Plain(c.Source)!));
        var thanks = person.Children.Where(c => c.Kind == "thanks").Select(t => t.Child("text")?.Text ?? "").ToList();
        var affiliations = person.Children.Where(c => c.Kind == "affil").Select(c => TitleElement.Plain(c.Source)!).Where(a => a.Length > 0).ToList();
        return new Person(Join("name"), thanks, affiliations);
    }
}

/// <summary>Something the reader noticed. A finding that blocks a command refuses edits of that command.</summary>
public sealed record Finding(string Code, int Line, string Message, IReadOnlySet<string> Blocks)
{
    public bool IsBlocking => Blocks.Count > 0;
}

/// <summary>A piece of the document body: raw TeX kept as it is, or a title-block element.</summary>
public sealed record BodyPart(string? Raw, TitleElement? Element)
{
    public string Source => Raw ?? Element!.Cst.Source;
}
