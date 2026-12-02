namespace Lilia.Import.Models;

/// <summary>
/// The intermediate representation of a DOCX document after parsing.
/// Contains all extracted elements with their formatting metadata,
/// ready for conversion to Lilia's native format.
/// </summary>
public class ImportDocument
{
    /// <summary>
    /// Path to the source DOCX file.
    /// </summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>
    /// Document title (extracted from document properties or first heading).
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// Why the file couldn't be read at all, or null. A file that failed to open used to import as an empty document
    /// and report success (launch-bot #196, 18 Nov 2026); the import now fails with this.
    /// </summary>
    public string? ParseError { get; set; }

    /// <summary>
    /// The pages the reading service read and charged (Mathpix's num_pages), when it says (11 Nov 2026: a PDF
    /// import's pages are counted against the plan by this, not by an estimate from the file).
    /// </summary>
    public int? PageCount { get; set; }

    /// <summary>
    /// All elements in document order.
    /// </summary>
    public List<ImportElement> Elements { get; set; } = [];

    /// <summary>
    /// Warnings generated during parsing.
    /// </summary>
    public List<ImportWarning> Warnings { get; set; } = [];

    /// <summary>
    /// Document metadata.
    /// </summary>
    public ImportMetadata Metadata { get; set; } = new();

    /// <summary>
    /// Raw output from the import engine (e.g. Mathpix markdown).
    /// Stored for debugging and integration testing without re-calling external APIs.
    /// </summary>
    public string? RawImportData { get; set; }

    /// <summary>
    /// The LaTeX project the reading service made of the file (Mathpix's tex.zip), or null. When set, the import
    /// goes through the LaTeX project import an uploaded Overleaf zip takes, figures included as files, instead of
    /// <see cref="Elements"/> (PDF import via tex.zip, 19 Nov 2026).
    /// </summary>
    public byte[]? LatexProjectZip { get; set; }

    /// <summary>
    /// The project's .tex flattened into one source (<c>LatexProjectExtractor</c>'s InlinedTex), set with
    /// <see cref="LatexProjectZip"/> (PDF import via tex.zip, 19 Nov 2026).
    /// </summary>
    public string? LatexSource { get; set; }

    /// <summary>
    /// Paragraph-level diagnostic trace of the entire document body.
    /// Each entry records what happened to a body element (matched rule, detected type, raw text).
    /// </summary>
    public List<ParagraphTraceEntry> ParagraphTraces { get; set; } = [];

    /// <summary>
    /// Get all elements of a specific type.
    /// </summary>
    public IEnumerable<T> GetElements<T>() where T : ImportElement
    {
        return Elements.OfType<T>();
    }

    /// <summary>
    /// Get count of elements by type.
    /// </summary>
    public Dictionary<ImportElementType, int> GetElementCounts()
    {
        return Elements
            .GroupBy(e => e.Type)
            .ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>
    /// Check if there are any warnings of a specific type.
    /// </summary>
    public bool HasWarnings(ImportWarningType type)
    {
        return Warnings.Any(w => w.Type == type);
    }

    /// <summary>
    /// Get a summary of the imported document.
    /// </summary>
    public string GetSummary()
    {
        var counts = GetElementCounts();
        var parts = counts.Select(kv => $"{kv.Value} {kv.Key}(s)");
        var warningCount = Warnings.Count;
        return $"Imported: {string.Join(", ", parts)}. Warnings: {warningCount}";
    }
}

/// <summary>
/// Metadata extracted from the DOCX document properties.
/// </summary>
public class ImportMetadata
{
    /// <summary>Heading levels the source numbered (HeadingNumbering.Detect): null unknown, 0 none, 1–5.</summary>
    public int? HeadingNumbering { get; set; }

    /// <summary>The title the source shows (a Word file's Title-style paragraph, else its title property); null when none.</summary>
    public string? SourceTitle { get; set; }

    /// <summary>
    /// A Word file's Author and Date paragraphs (pandoc's styles), for the title block; null when it has none. They were
    /// body text, and the PDF printed today's date (launch-bot #195, 18 Nov 2026). Several authors are joined by \and.
    /// </summary>
    public string? SourceAuthor { get; set; }
    public string? SourceDate { get; set; }

    /// <summary>A Word file's page margins, as Lilia stores them ("1in", "2.5cm"); null when the source sets none.</summary>
    public string? MarginTop { get; set; }
    public string? MarginBottom { get; set; }
    public string? MarginLeft { get; set; }
    public string? MarginRight { get; set; }

    /// <summary>
    /// Document author (dc:creator).
    /// </summary>
    public string? Author { get; set; }

    /// <summary>
    /// Document subject (dc:subject).
    /// </summary>
    public string? Subject { get; set; }

    /// <summary>
    /// Document description (dc:description).
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Keywords (cp:keywords).
    /// </summary>
    public string? Keywords { get; set; }

    /// <summary>
    /// Created date (dcterms:created).
    /// </summary>
    public DateTime? Created { get; set; }

    /// <summary>
    /// Modified date (dcterms:modified).
    /// </summary>
    public DateTime? Modified { get; set; }

    /// <summary>
    /// Application that created the document (e.g., "Microsoft Office Word", "Google Docs").
    /// </summary>
    public string? Application { get; set; }

    /// <summary>
    /// Application version.
    /// </summary>
    public string? AppVersion { get; set; }

    /// <summary>
    /// Whether this appears to be a Google Docs export.
    /// </summary>
    public bool IsGoogleDocsExport =>
        Application?.Contains("Google", StringComparison.OrdinalIgnoreCase) == true;

    // --- CV-style personal info captured from \name, \email, \phone etc.
    // in the preamble. Kept optional so non-CV imports stay unaffected.

    /// <summary>Combined display name from \name{first}{last}.</summary>
    public string? PersonName { get; set; }

    /// <summary>Primary email from \email{...}.</summary>
    public string? Email { get; set; }

    /// <summary>Phone numbers from \phone[type]{number} — kind is "mobile", "fixed", "fax", etc.</summary>
    public List<(string Kind, string Number)> Phones { get; set; } = new();

    /// <summary>Homepage / personal site URL from \homepage{...}.</summary>
    public string? Homepage { get; set; }

    /// <summary>Photo filename from \photo[h][frame]{file} — captured for a later photo block.</summary>
    public string? PhotoFilename { get; set; }

    /// <summary>Social handles from \social[network]{handle} — linkedin, github, etc.</summary>
    public List<(string Network, string Handle)> Socials { get; set; } = new();

    /// <summary>Free-form extra info from \extrainfo{...}.</summary>
    public string? ExtraInfo { get; set; }

    /// <summary>Where the person is, from moderncv's \address{street}{city}{country} (the non-empty parts, joined).</summary>
    public string? Location { get; set; }

    // ── LaTeX-specific preamble metadata ──────────────────────────────

    /// <summary>
    /// LaTeX \documentclass (e.g. "article", "report", "book", "beamer").
    /// Only populated when parsed from a .tex source.
    /// </summary>
    public string? DocumentClass { get; set; }

    /// <summary>
    /// Options passed to \documentclass[...]{...} after recognised tokens
    /// (font size, paper size, columns) have been split off into the
    /// structured fields below. Only unrecognised / class-specific tokens
    /// remain — e.g. "landscape", "twoside", "manuscript", "acmsmall".
    /// Empty string when every token was recognised.
    ///
    /// LILIA-121 (C1): pre-sync, this field held the verbatim blob
    /// "11pt,a4paper,twocolumn"; post-sync the recognised tokens live on
    /// FontSize / PaperSize / Columns and only the leftovers stay here, so
    /// re-export doesn't double-emit.
    /// </summary>
    public string? DocumentClassOptions { get; set; }

    /// <summary>The \documentclass options as written (DocumentClassOptions has the font size,
    /// paper and columns taken out): which venue a publisher paper was set for.</summary>
    public string? RawClassOptions { get; set; }

    /// <summary>ACM's CCS concepts and rights block as the paper had them (Overleaf import, 25 Oct 2026).</summary>
    public string? AcmCcs { get; set; }
    public string? AcmRights { get; set; }

    /// <summary>amsart's other front matter, as written: \subjclass[…]{…} and \dedicatory{…}, one per line (launch-bot #243).</summary>
    public string? FrontExtra { get; set; }

    /// <summary>
    /// llncs's running heads, \titlerunning{…} and \authorrunning{…}, as written; null when absent. They were printed as
    /// body paragraphs after the abstract (launch-bot #203, 18 Nov 2026).
    /// </summary>
    public string? TitleRunning { get; set; }

    /// <summary>
    /// The theorem-like environments the source declares itself (\newtheorem{prop}{Proposition}), by name, with the kind
    /// its printed name says. Read so \begin{rem}…\end{rem} is a theorem and \begin{prop} keeps its name (launch-bot #230).
    /// </summary>
    public Dictionary<string, TheoremEnvironmentType> DeclaredTheorems { get; set; } = new(StringComparer.Ordinal);
    public string? AuthorRunning { get; set; }

    /// <summary>
    /// 10 / 11 / 12 — extracted from "10pt" / "11pt" / "12pt" in the
    /// \documentclass options. Null when the source didn't request a
    /// specific size; caller should keep the existing default.
    /// </summary>
    public int? FontSize { get; set; }

    /// <summary>
    /// "a4" / "letter" / "a5" / "legal" / "executive" / "b5" — extracted
    /// from "a4paper" / "letterpaper" / etc. Null when the source didn't
    /// request a specific paper size.
    /// </summary>
    public string? PaperSize { get; set; }

    /// <summary>
    /// 1 / 2 — set when "onecolumn" / "twocolumn" appears in the
    /// \documentclass options. Null otherwise (caller keeps its default).
    /// </summary>
    public int? Columns { get; set; }

    /// <summary>
    /// Packages requested via \usepackage — name → optional bracket args.
    /// </summary>
    public List<LatexPackageReference> Packages { get; set; } = [];

    /// <summary>
    /// Raw \date{} content if present.
    /// </summary>
    public string? Date { get; set; }

    /// <summary>
    /// Requested bibliography style (\bibliographystyle{...}).
    /// </summary>
    public string? BibliographyStyle { get; set; }

    /// <summary>
    /// Page-layout options from \usepackage[opts]{geometry} (e.g. "margin=1in,a4paper").
    /// Null if no geometry package was loaded.
    /// </summary>
    public string? GeometryOptions { get; set; }

    /// <summary>
    /// Whether the source loads \usepackage{titlesec} for custom section formatting.
    /// We don't currently apply the customizations on render, but we record the fact
    /// so we can warn the user that section styling won't round-trip exactly.
    /// </summary>
    public bool UsesTitlesec { get; set; }

    /// <summary>
    /// Primary document language extracted from \usepackage[lang]{babel} or
    /// \setdefaultlanguage{lang} (polyglossia). E.g. "english", "french", "spanish".
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// All cite keys referenced via \cite{}, \citep{}, \citet{}, \parencite{} etc.
    /// in any paragraph or paragraph-style element. Lets the editor validate
    /// citations against the bibliography.
    /// </summary>
    public List<string> CitedKeys { get; set; } = [];

    /// <summary>
    /// All labels referenced via \ref{}, \eqref{}, \cref{}, \Cref{}, \autoref{}.
    /// Lets the editor validate cross-references against actual labels.
    /// </summary>
    public List<string> ReferencedLabels { get; set; } = [];

    /// <summary>
    /// Line-spacing setting from \onehalfspacing / \doublespacing / \setstretch{N}
    /// (setspace package). Values: "single", "onehalf", "double", or a numeric stretch
    /// factor like "1.5". Null if no spacing override was found.
    /// </summary>
    public string? LineSpacing { get; set; }

    /// <summary>
    /// Whether the body has \chapter. A class Lilia doesn't know (a university's own thesis class, not uploaded) reads
    /// as a chapter class then, \chapter on top and \section one below; both were level 1 (2 Dec 2026).
    /// </summary>
    public bool UsesChapters { get; set; }

    /// <summary>
    /// Whether the document uses \pagestyle{fancy} (fancyhdr package).
    /// The raw header/footer definitions are stored in FancyhdrSource for passthrough.
    /// </summary>
    public bool UsesFancyhdr { get; set; }

    /// <summary>
    /// Raw fancyhdr setup commands (\fancyhead, \fancyfoot, \fancyhf, \renewcommand\headrulewidth)
    /// preserved for round-trip export. Not rendered in the editor preview.
    /// </summary>
    public string? FancyhdrSource { get; set; }
}

/// <summary>
/// A single \usepackage entry extracted from a LaTeX preamble.
/// </summary>
public class LatexPackageReference
{
    /// <summary>Package name (e.g. "amsmath", "tikz", "hyperref").</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional bracket options, if present (e.g. "utf8" for inputenc).</summary>
    public string? Options { get; set; }
}
