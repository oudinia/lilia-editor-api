using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Research.TexIr;

// Launch-bot #318 (8 Dec 2026): a .tex file as raw spans plus title-block elements. Reading is total (any bytes), the
// text always serialises back byte for byte, and edits change only title lines. A file that isn't UTF-8 is kept whole as
// opaque bytes rather than decoded with a guessed encoding. Every edit is checked by reading the result back: if the
// reader doesn't see exactly the intended change, the edit is refused.

/// <summary>A .tex source read as structure: the title block, with everything else kept raw.</summary>
public sealed partial class TexIrDocument
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

    // Classes that give each person their own \author (with \affiliation or \address), rather than \and.
    private static readonly Regex OneAuthorPerCommandClass = OneAuthorPerCommand();

    private TexIrDocument(string source, bool hasBom, TitleBlockParser.Result parsed)
    {
        Source = source;
        HasBom = hasBom;
        Body = parsed.Body;
        Elements = parsed.Elements;
        Findings = parsed.Findings;
        DocumentClass = parsed.DocumentClass;
        BeginDocument = parsed.BeginDocument;
        Inputs = parsed.Inputs;
        TitlePrinters = parsed.TitlePrinters;
        NewLine = CountOf(source, "\r\n") * 2 > CountOf(source, "\n") ? "\r\n" : "\n";
    }

    private TexIrDocument(byte[] opaque, string reason)
    {
        OpaqueBytes = opaque;
        OpaqueReason = reason;
        Source = "";
        Body = [];
        Elements = [];
        Findings = [new Finding("opaque", 0, $"kept whole as bytes: {reason}", new HashSet<string> { "title", "author", "date" })];
        Inputs = [];
        TitlePrinters = new HashSet<string>();
        NewLine = "\n";
    }

    /// <summary>The source text (empty for an opaque file).</summary>
    public string Source { get; }

    public bool HasBom { get; }

    /// <summary>The original bytes when the file isn't UTF-8; nothing is read from it then.</summary>
    public byte[]? OpaqueBytes { get; }

    public string? OpaqueReason { get; }

    public bool IsOpaque => OpaqueBytes is not null;

    public IReadOnlyList<BodyPart> Body { get; }

    public IReadOnlyList<TitleElement> Elements { get; }

    public IReadOnlyList<Finding> Findings { get; }

    public string? DocumentClass { get; }

    public int? BeginDocument { get; }

    public IReadOnlyList<string> Inputs { get; }

    /// <summary>Class-specific places that print the title block without \maketitle: frontmatter, makecvtitle.</summary>
    public IReadOnlySet<string> TitlePrinters { get; }

    /// <summary>The line ending the file mostly uses, for inserted lines.</summary>
    public string NewLine { get; }

    // ---- reading and writing -----------------------------------------------------------------------------------

    public static TexIrDocument FromBytes(byte[] bytes)
    {
        var hasBom = bytes.AsSpan().StartsWith(Bom);
        string text;
        try
        {
            text = StrictUtf8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
        }
        catch (DecoderFallbackException)
        {
            return new TexIrDocument(bytes, "not valid UTF-8 (the encoding isn't guessed)");
        }
        return FromText(text, hasBom);
    }

    public static TexIrDocument FromText(string text, bool hasBom = false)
    {
        if (!IsWellFormedUtf16(text)) throw new ArgumentException("The text has a lone surrogate.", nameof(text));
        return new TexIrDocument(text, hasBom, TitleBlockParser.Parse(text));
    }

    internal static TexIrDocument FromOpaque(byte[] bytes, string reason) => new(bytes, reason);

    public byte[] ToBytes()
    {
        if (OpaqueBytes is not null) return OpaqueBytes.ToArray();
        var text = StrictUtf8.GetBytes(Serialize());
        return HasBom ? [.. Bom, .. text] : text;
    }

    /// <summary>The body put back together: raw spans and the elements' syntax trees, in order.</summary>
    public string Serialize() => string.Concat(Body.Select(p => p.Source));

    // ---- what the title block says -------------------------------------------------------------------------------

    public IEnumerable<TitleElement> OfCommand(string command) => Elements.Where(e => e.Command == command);

    /// <summary>The title's text (the last \title, as LaTeX keeps the last one).</summary>
    public string? Title => TitleElement.Plain(OfCommand("title").LastOrDefault()?.Argument);

    public string? ShortTitle => OfCommand("title").LastOrDefault()?.Optional;

    /// <summary>
    /// The people, in order. In classes that give each person their own \author (amsart, REVTeX), the \affiliation and
    /// \address lines right after it are that person's affiliations.
    /// </summary>
    public IReadOnlyList<Person> Authors => OfCommand("author").SelectMany(author =>
    {
        var people = author.People.Where(p => p.Name.Length > 0).ToList();
        var extra = AuthorGroup(author).Where(e => e.Command is "affiliation" or "address")
            .Select(e => TitleElement.Plain(e.Argument)!).Where(a => a.Length > 0).ToList();
        if (people.Count > 0 && extra.Count > 0)
        {
            people[^1] = people[^1] with { Affiliations = [.. people[^1].Affiliations, .. extra] };
        }
        return people;
    }).ToList();

    public string? Date => TitleElement.Plain(OfCommand("date").LastOrDefault()?.Argument);

    public IEnumerable<Finding> BlockingFor(string command) => Findings.Where(f => f.Blocks.Contains(command));

    // ---- edits -------------------------------------------------------------------------------------------------------

    /// <summary>Sets the title's text (TeX, without braces). Changes only the \title line, or adds one.</summary>
    public EditResult SetTitle(string tex)
    {
        if (Refuse("title") is { } refused) return refused;
        if (NotPrinted("title") is { } unseen) return EditResult.Refused(unseen);
        if (ValidateFragment(tex, "title") is { } invalid) return EditResult.Refused(invalid);

        var titles = OfCommand("title").ToList();
        if (titles.Count > 1)
        {
            return EditResult.Refused(
                $"\\title is set {titles.Count} times (lines {string.Join(", ", titles.Select(t => t.StartLine))}); which one the author means isn't guessed");
        }

        string edited;
        if (titles.Count == 1)
        {
            var (start, end) = ArgumentRange(titles[0]);
            edited = Source[..start] + tex + Source[end..];
        }
        else
        {
            if (Inputs.Count > 0)
            {
                return EditResult.Refused(
                    $"there's no \\title here, and the file reads other files ({string.Join(", ", Inputs)}) that may set one");
            }
            if (BeginDocumentSharesItsLine() is { } shared) return EditResult.Refused(shared);
            if (TitleInsertionPoint() is not { } at) return EditResult.Refused("there's no \\title and no \\begin{document} to put one before");
            edited = Source[..at] + "\\title{" + tex + "}" + NewLine + Source[at..];
        }

        return Verify(edited, "title",
            d => d.OfCommand("title").Count() == 1 && d.Title == tex && BeforeMaketitle(d, d.OfCommand("title").Single()));
    }

    /// <summary>Adds a person to the title block: \and in a shared \author, or a new \author line, as the class does.</summary>
    public EditResult AddAuthor(string name, string? affiliation = null)
    {
        if (Refuse("author") is { } refused) return refused;
        if (NotPrinted("author") is { } unseen) return EditResult.Refused(unseen);
        if (ValidateFragment(name, "name") is { } invalidName) return EditResult.Refused(invalidName);
        if (Regex.IsMatch(name, @"\\(and|And|AND)(?![A-Za-z@])|\\\\"))
        {
            return EditResult.Refused("one person at a time: the name has \\and or \\\\ in it");
        }
        if (affiliation is not null && ValidateFragment(affiliation, "affiliation") is { } invalidAffiliation)
        {
            return EditResult.Refused(invalidAffiliation);
        }

        // acmart stops the compile ("No country present for an affiliation") unless \affiliation holds \institution and
        // \country; a country isn't guessed from plain text (seen on 6 acmart repros, 8 Dec 2026).
        if (affiliation is not null && DocumentClass == "acmart"
            && !(affiliation.Contains("\\institution{", StringComparison.Ordinal) && affiliation.Contains("\\country{", StringComparison.Ordinal)))
        {
            return EditResult.Refused("acmart needs the affiliation as \\institution{…} with a \\country{…}: plain text stops the compile, and the country isn't guessed");
        }

        var authors = OfCommand("author").ToList();
        var onePerCommand = authors.Count >= 2 || (DocumentClass is { } cls && OneAuthorPerCommandClass.IsMatch(cls));
        var affiliationCommand = DocumentClass is { } c && c.StartsWith("ams", StringComparison.Ordinal) ? "address" : "affiliation";
        string edited;

        if (authors.Count == 1 && !onePerCommand)
        {
            // Inside the one \author: " \and Name \\ Affiliation", on a new line if the block already spans lines.
            var (_, end) = ArgumentRange(authors[0]);
            var argument = authors[0].Argument ?? "";
            var separator = argument.Contains('\n') ? NewLine + LineIndent(argument) : " ";
            var person = affiliation is null ? name : name + " \\\\ " + affiliation;
            var trimmedEnd = end;
            while (trimmedEnd > 0 && char.IsWhiteSpace(Source[trimmedEnd - 1]) && trimmedEnd > ArgumentRange(authors[0]).Start) trimmedEnd--;
            edited = Source[..trimmedEnd] + separator + "\\and " + person + Source[trimmedEnd..];
        }
        else
        {
            var lines = "\\author{" + (onePerCommand || affiliation is null ? name : name + " \\\\ " + affiliation) + "}";
            if (onePerCommand && affiliation is not null) lines += NewLine + "\\" + affiliationCommand + "{" + affiliation + "}";

            int at;
            if (authors.Count > 0)
            {
                at = EndOfLine(EndOfAuthorGroup(authors[^1]));
            }
            else if (OfCommand("title").LastOrDefault() is { } title)
            {
                at = EndOfLine(title.Offset + title.Cst.Source.Length);
            }
            else if (Inputs.Count == 0 && BeginDocumentSharesItsLine() is { } shared)
            {
                return EditResult.Refused(shared);
            }
            else if (TitleInsertionPoint() is { } point && Inputs.Count == 0)
            {
                // At the very start of the file there's no line end before the point to insert after.
                if (point == 0) return Verify(lines + NewLine + Source, "author", Added(name));
                at = point - NewLine.Length;
            }
            else
            {
                return EditResult.Refused("there's no \\title or \\author to put the person next to");
            }
            edited = at >= Source.Length
                ? Source + NewLine + lines
                : Source[..at] + NewLine + lines + Source[at..];
        }

        return Verify(edited, "author", Added(name));
    }

    private Func<TexIrDocument, bool> Added(string name)
    {
        var before = Authors.Count;
        return d => d.Authors.Count == before + 1 && d.Authors[^1].Name == name.Trim()
            && BeforeMaketitle(d, d.OfCommand("author").Last(a => a.People.Any(p => p.Name == name.Trim())));
    }

    // Zayd's review on #781 (8 Dec 2026): an edit nothing prints would report success and change nothing on the page, and
    // adding \maketitle would change the layout (a title block in a letter or a CV). So both are refused. The title block
    // prints at \maketitle or beamer's \titlepage (the parser only reads \titlepage as structure in beamer), or where a class known to print it does so: elsarticle's frontmatter (title
    // and authors), moderncv's \makecvtitle (its \title line; people are \name there, not \author).
    private string? NotPrinted(string command)
    {
        if (Elements.Any(e => e.Command is "maketitle" or "titlepage")) return null;
        if (DocumentClass == "elsarticle" && TitlePrinters.Contains("frontmatter")) return null;
        if (DocumentClass == "moderncv" && TitlePrinters.Contains("makecvtitle") && command == "title") return null;
        var where = Inputs.Count > 0 ? " in this file" : "";
        var what = command == "title" ? "a title" : "an author";
        return $"this document doesn't print a title block (no \\maketitle{where}), so {what} added here wouldn't show; adding one would change its layout";
    }

    // A new line goes before the \begin{document} line; if other TeX shares that line, inserting would change it.
    private string? BeginDocumentSharesItsLine()
    {
        if (BeginDocument is not { } begin || (DocumentClass?.StartsWith("revtex", StringComparison.Ordinal) ?? false)) return null;
        var lineStart = Source.LastIndexOf('\n', Math.Max(0, begin - 1)) + 1;
        if (begin == 0 || string.IsNullOrWhiteSpace(Source[lineStart..begin])) return null;
        return "\\begin{document} shares its line with other TeX, so a new line can't go before it without changing that line";
    }

    // LaTeX prints the title block at \maketitle: a title or person added after it would never show.
    private static bool BeforeMaketitle(TexIrDocument d, TitleElement element) =>
        d.Elements.FirstOrDefault(e => e.Command is "maketitle" or "titlepage") is not { } print || element.Offset < print.Offset;

    private EditResult? Refuse(string command)
    {
        if (IsOpaque) return EditResult.Refused($"the file is kept whole as bytes ({OpaqueReason}), so it isn't edited");
        var blocking = BlockingFor(command).ToList();
        return blocking.Count == 0
            ? null
            : EditResult.Refused($"\\{command} can't be edited safely: " + string.Join("; ", blocking.Select(f => f.Message)));
    }

    /// <summary>Reads the edited text back and keeps the edit only if the reader sees exactly what was meant.</summary>
    private EditResult Verify(string edited, string command, Func<TexIrDocument, bool> meant)
    {
        var result = FromText(edited, HasBom);
        if (!meant(result) || result.BlockingFor(command).Any() || result.Serialize() != edited)
        {
            return EditResult.Refused($"the edited file doesn't read back as intended, so the \\{command} edit was not made");
        }
        return EditResult.Done(result);
    }

    private static string? ValidateFragment(string tex, string what)
    {
        if (string.IsNullOrWhiteSpace(tex)) return $"the {what} is empty";
        var depth = 0;
        for (var i = 0; i < tex.Length; i++)
        {
            var ch = tex[i];
            if (ch == '\\')
            {
                i++;
                continue;
            }
            if (ch == '%') return $"the {what} has an unescaped %, which would hide the rest of the line from TeX (write \\%)";
            if (ch == '{') depth++;
            if (ch == '}' && --depth < 0) return $"the {what} closes a brace it never opened";
        }
        if (depth != 0) return $"the {what} has an unclosed brace";
        if (Regex.IsMatch(tex, @"\n[ \t]*\r?\n")) return $"the {what} has an empty line, which TeX reads as a new paragraph (an error there)";
        if (Regex.IsMatch(tex, @"\\(begin|end)\{document\}|\\(catcode|def|gdef|edef|xdef|let|csname|makeatletter|ExplSyntaxOn)(?![A-Za-z@])"))
        {
            return $"the {what} has TeX that changes how the file is read (a definition, a catcode or \\begin/\\end{{document}})";
        }
        return null;
    }

    // ---- positions -------------------------------------------------------------------------------------------------

    /// <summary>The source range of an element's main argument, between its braces.</summary>
    private static (int Start, int End) ArgumentRange(TitleElement element)
    {
        var offset = element.Offset;
        foreach (var child in element.Cst.Children)
        {
            if (child.Kind == "arg")
            {
                var inner = child.Source.Length - 2;
                return (offset + 1, offset + 1 + inner);
            }
            offset += child.Source.Length;
        }
        throw new InvalidOperationException($"\\{element.Command} has no argument.");
    }

    /// <summary>Where a new \title line goes: the start of the \begin{document} line (after it for REVTeX).</summary>
    private int? TitleInsertionPoint()
    {
        if (BeginDocument is not { } begin) return null;
        if (DocumentClass is { } cls && cls.StartsWith("revtex", StringComparison.Ordinal))
        {
            var nl = Source.IndexOf('\n', begin);
            return nl < 0 ? Source.Length : nl + 1;
        }
        var lineStart = Source.LastIndexOf('\n', Math.Max(0, begin - 1));
        return lineStart < 0 ? 0 : lineStart + 1;
    }

    /// <summary>The lines that belong to a person's \author: the \affiliation, \address, \email… lines right after it.</summary>
    private List<TitleElement> AuthorGroup(TitleElement author)
    {
        var group = new List<TitleElement>();
        var index = Body.ToList().FindIndex(p => p.Element == author);
        for (var i = index + 1; i < Body.Count; i++)
        {
            var part = Body[i];
            if (part.Raw is { } raw)
            {
                // A person's lines end at text or at an empty line (amsart and REVTeX put one between people).
                if (!string.IsNullOrWhiteSpace(raw) || Regex.IsMatch(raw, @"\n[ \t]*\r?\n")) break;
                continue;
            }
            if (part.Element!.Command is not ("affiliation" or "altaffiliation" or "address" or "curraddr" or "email"
                or "urladdr" or "homepage" or "thanks")) break;
            group.Add(part.Element);
        }
        return group;
    }

    /// <summary>Where a person's group ends: after their \author and its lines.</summary>
    private int EndOfAuthorGroup(TitleElement author)
    {
        var last = AuthorGroup(author).LastOrDefault() ?? author;
        return last.Offset + last.Cst.Source.Length;
    }

    /// <summary>The index of the line end (before \r\n or \n) at or after the given offset.</summary>
    private int EndOfLine(int offset)
    {
        var nl = Source.IndexOf('\n', Math.Min(offset, Source.Length));
        if (nl < 0) return Source.Length;
        return nl > 0 && Source[nl - 1] == '\r' ? nl - 1 : nl;
    }

    private static string LineIndent(string text)
    {
        var lastLine = text[(text.LastIndexOf('\n') + 1)..];
        var indent = lastLine.Length - lastLine.TrimStart(' ', '\t').Length;
        if (lastLine.Trim().Length == 0)
        {
            // The argument ends on its own line ("…\n}"): take the indent of the line before.
            var lines = text.Split('\n').Where(l => l.Trim().Length > 0).ToList();
            if (lines.Count > 0) return lines[^1][..(lines[^1].Length - lines[^1].TrimStart(' ', '\t').Length)];
        }
        return lastLine[..indent];
    }

    private static int CountOf(string s, string what)
    {
        var count = 0;
        for (var i = s.IndexOf(what, StringComparison.Ordinal); i >= 0; i = s.IndexOf(what, i + what.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    private static bool IsWellFormedUtf16(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false;
                i++;
            }
            else if (char.IsLowSurrogate(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    [GeneratedRegex(@"^(revtex|aastex|elsarticle|acmart|ams(art|book|proc)|aps)")]
    private static partial Regex OneAuthorPerCommand();
}

/// <summary>An edit's outcome: the edited document, or the reason it was refused.</summary>
public sealed record EditResult(TexIrDocument? Document, string? Refusal)
{
    public bool Ok => Document is not null;

    public static EditResult Done(TexIrDocument document) => new(document, null);

    public static EditResult Refused(string why) => new(null, why);
}
