namespace Lilia.Core.Entities.Epub;

/// <summary>
/// What a checker said about the EPUB the v2 export wrote, recorded against the catalog: the construct the message
/// names (an element, an <c>epub:type</c>, a role…) and the block mapping row whose output it was found in.
///
/// <para>EPUB v2 export, piece 2 (3 Dec 2026, the owner's "data-driven validation" of 2 Dec: "EPUBCheck and Ace
/// findings are recorded against constructs and stop them being offered"). Each export run with the gate
/// (<c>?check=true</c>) adds its findings here, one row per (construct, block row, version, tool, message), counted.
/// Someone who decides a construct must not be written for a version sets <see cref="Status"/> to <c>avoid</c>; the
/// exporter then treats the construct as absent from that version (its fallback is written instead) without a code
/// change. Findings never mark a construct by themselves: a checker's message can be about our code, not the
/// construct.</para>
/// </summary>
public class EpubConstructFinding
{
    public Guid Id { get; set; }

    /// <summary>sha256 of (construct, block type, variant, version, tool, message id): one row per kind of finding.</summary>
    public string Fingerprint { get; set; } = string.Empty;

    /// <summary>The construct the message names, when one could be told (null: the block row or the file only).</summary>
    public Guid? ConstructId { get; set; }

    /// <summary>The block mapping row the message was found in the output of (null: the package, the navigation).</summary>
    public string? BlockType { get; set; }
    public string? Variant { get; set; }

    /// <summary>The target the file was written for (<c>epub-3.4</c>, <c>epub-2.0.1</c>…).</summary>
    public string VersionSlug { get; set; } = string.Empty;

    /// <summary>CHECK: epubcheck / ace.</summary>
    public string Tool { get; set; } = string.Empty;

    /// <summary>EPUBCheck's message id (<c>RSC-005</c>) or Ace's rule (<c>color-contrast</c>).</summary>
    public string MessageId { get; set; } = string.Empty;

    /// <summary>EPUBCheck: fatal / error / warning / usage / info. Ace: critical / serious / moderate / minor.</summary>
    public string Severity { get; set; } = string.Empty;

    /// <summary>The checker's message, as it last said it (never document text beyond what the checker quotes).</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>Where it was last seen: the file in the book and its line.</summary>
    public string? Location { get; set; }

    public int Count { get; set; } = 1;

    /// <summary>CHECK: open (recorded) / avoid (the exporter doesn't write the construct for this version) / accepted
    /// (looked at, nothing to change).</summary>
    public string Status { get; set; } = "open";

    public string? Notes { get; set; }
    public DateTime FirstSeenAt { get; set; } = DateTime.UtcNow;
    public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;

    public virtual EpubConstruct? Construct { get; set; }
    public virtual EpubSpecVersion? Version { get; set; }
}
