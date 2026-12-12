namespace Lilia.Core.Entities;

/// <summary>The values of <see cref="Document.App"/> (12 Dec 2026, Lilia for Typst PoC 1).</summary>
public static class DocumentApps
{
    /// <summary>The LaTeX app: every document made before Lilia for Typst, and the default.</summary>
    public const string Latex = "latex";

    /// <summary>The Typst app: the document's text is its Typst, cut into <see cref="TypstBlock"/>s.</summary>
    public const string Typst = "typst";
}

/// <summary>
/// A Typst document's own settings (12 Dec 2026, Lilia for Typst PoC 1; design:
/// lilia-docs/reports/2026-12-12-typst-architecture-v2.md, "Data model"). One row per <see cref="Document"/> whose
/// <see cref="Document.App"/> is <c>typst</c>; it goes with the document.
/// </summary>
public class TypstDocument
{
    public Guid DocumentId { get; set; }

    /// <summary>The Typst release the document is compiled with, e.g. "0.15.1".</summary>
    public string TypstVersion { get; set; } = "0.15.1";

    /// <summary>Typst written before the first block (<c>#set</c>, <c>#show</c>, <c>#import</c>); empty for a new document.</summary>
    public string Setup { get; set; } = string.Empty;

    /// <summary>Bumped by every insert, delete or move of a block (content edits bump the block's own rev).</summary>
    public int StructureRev { get; set; }

    public Document? Document { get; set; }
}

/// <summary>
/// One block of a Typst document: a Typst fragment (12 Dec 2026, Lilia for Typst PoC 1). Joined in
/// <see cref="SortKey"/> order, the fragments are the document's <c>.typ</c>.
/// </summary>
public class TypstBlock
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }

    /// <summary>A fractional index: a string between its neighbours', compared byte by byte (collation "C").</summary>
    public string SortKey { get; set; } = string.Empty;

    /// <summary>heading, paragraph, equation, list, code…: a hint for the editor; the source is the truth.</summary>
    public string Kind { get; set; } = "paragraph";

    /// <summary>The Typst fragment.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>SHA-256 of <see cref="Source"/> (UTF-8), lower-case hex.</summary>
    public string SourceHash { get; set; } = string.Empty;

    /// <summary>The block's revision: every committed edit adds one, guarded by the rev the edit started from.</summary>
    public int Rev { get; set; } = 1;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }

    public Document? Document { get; set; }
}
