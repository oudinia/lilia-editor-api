namespace Lilia.Core.Entities;

public class Document
{
    public Guid Id { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public Guid? TeamId { get; set; }
    public string Title { get; set; } = "Untitled";
    /// <summary>The language the PDF is typeset in: a code of Lilia.Engines.DocumentLanguage, or "auto"
    /// (read from the text, English when unsure). Was "en" for every document until 19 Oct.</summary>
    public string Language { get; set; } = "auto";
    public string PaperSize { get; set; } = "a4";

    /// <summary>
    /// Page orientation — "portrait" (default) or "landscape". When
    /// landscape, BuildClassDirective injects the `landscape` document-
    /// class option so the PDF page geometry rotates. Independent of
    /// the paper size: an A4 landscape doc is still A4, just rotated.
    /// </summary>
    public string Orientation { get; set; } = "portrait";

    public string FontFamily { get; set; } = "serif";
    public int FontSize { get; set; } = 12;
    public int Columns { get; set; } = 1;
    public string ColumnSeparator { get; set; } = "none";
    public double ColumnGap { get; set; } = 1.5;
    public bool IsPublic { get; set; }
    public string? ShareLink { get; set; }
    public string? ShareSlug { get; set; }
    // Spec iter 8 — public link extensions. Null expiry means
    // "never". LinkPermission accepts canonical names; "view" is
    // the default and the only one with read-side behavior today
    // — "comment" is reserved for when the commenting layer lands.
    // Constrained on the wire by ShareDocumentDto (iter 8 PR).
    public DateTime? LinkExpiresAt { get; set; }
    public string LinkPermission { get; set; } = "view";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastOpenedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string Status { get; set; } = "draft"; // draft, saved, published
    public DateTime? LastAutoSavedAt { get; set; }

    /// <summary>
    /// FT-SANDBOX-SCOPE: true for a real-but-throwaway "playground" document —
    /// it backs an authed playground (the real editor / sharing / comments run
    /// against it) without polluting real data. Excluded from document lists
    /// and plan quotas; stays loadable + editable by id so the playground
    /// works. Reaped by the FT-SANDBOX-SCOPE cleanup. NOT a global query
    /// filter on purpose — that would hide it from its own editor too.
    /// </summary>
    public bool IsPlayground { get; set; } = false;

    /// <summary>
    /// Which app the document belongs to (12 Dec 2026, Lilia for Typst PoC 1): <see cref="DocumentApps.Latex"/> (every
    /// document until then, the default) or <see cref="DocumentApps.Typst"/>. A Typst document keeps its text in
    /// <c>typst_blocks</c>, not <c>blocks</c>; the LaTeX app's lists and reads leave it out.
    /// </summary>
    public string App { get; set; } = DocumentApps.Latex;

    /// <summary>
    /// Optimistic-concurrency version for the Flow editor's continuous
    /// background sync. Bumped on every block sync; a conditional UPDATE
    /// keyed on it turns a silent cross-device clobber into a detected
    /// 409. See architecture/2026-05-21-flow-editor-save-model.md.
    /// </summary>
    public int Version { get; set; }

    /// <summary>
    /// Which stored version this document currently reflects, or null when it
    /// has been edited since. Set by a restore; never appended to the timeline.
    ///
    /// Treated as a hint, not a fact — <c>VersionService</c> re-checks it
    /// against the document's real content before reporting it, so nothing has
    /// to remember to clear it on edit.
    /// </summary>
    public Guid? CurrentVersionId { get; set; }

    // Layout settings
    public string? MarginTop { get; set; }
    public string? MarginBottom { get; set; }
    public string? MarginLeft { get; set; }
    public string? MarginRight { get; set; }
    public string? HeaderText { get; set; }
    public string? FooterText { get; set; }

    // L/C/R header & footer slots. When ANY of the six is set, the LaTeX
    // preamble emits \lhead/\chead/\rhead (and same for footer). The
    // legacy HeaderText / FooterText above remain as fallbacks: if no
    // L/C/R slot is set but HeaderText is, it's placed in \lhead — so
    // existing docs keep their current rendering.
    public string? HeaderLeft { get; set; }
    public string? HeaderCenter { get; set; }
    public string? HeaderRight { get; set; }
    public string? FooterLeft { get; set; }
    public string? FooterCenter { get; set; }
    public string? FooterRight { get; set; }
    public double? LineSpacing { get; set; }
    public string? ParagraphIndent { get; set; }
    public string? PageNumbering { get; set; } // "arabic", "roman", "none"

    /// <summary>
    /// Which heading levels are numbered: null keeps the class default, 0 numbers none, 1–5
    /// number levels 1 to that one. The table of contents lists the same levels. The author's
    /// choice (13 Oct); a DOCX import sets it from whether the Word headings were numbered.
    /// </summary>
    public int? HeadingNumbering { get; set; }

    /// <summary>
    /// How the PDF is made (the owner, 14 Nov 2026, the launch bot's #101): null is Automatic (Typst for a quick
    /// preview when it can print everything, LaTeX otherwise), "latex" always LaTeX (the document's LatexEngine).
    /// A one-off choice is the preview's switch or Export → PDF, which pass ?engine= and win over this.
    /// </summary>
    public string? PdfEngine { get; set; }

    /// <summary>
    /// How the bottom of a page is filled — the one knob of the pagination
    /// policy an author can sensibly hold an opinion about.
    ///
    /// <list type="bullet">
    /// <item><c>null</c> — leave the document class's own default in place.
    /// This is deliberately NOT "ragged": forcing a policy on every document
    /// would silently re-typeset existing ones.</item>
    /// <item><c>"ragged"</c> — <c>\raggedbottom</c>. Pages may run short rather
    /// than stretching, which removes the mysterious vertical gaps.</item>
    /// <item><c>"flush"</c> — <c>\flushbottom</c>. Every page is filled to the
    /// same height; required by many journal classes.</item>
    /// </list>
    ///
    /// Measured, not assumed (pdflatex, MiKTeX, 2026-07-30) — <c>\@textbottom</c>
    /// after each class loads:
    ///
    /// <list type="bullet">
    /// <item><c>article</c>, <c>report</c> one-column one-side — already
    /// <c>\raggedbottom</c>. Setting "ragged" is a no-op for them.</item>
    /// <item><c>book</c> (two-side by default), any <c>twoside</c>, any
    /// <c>twocolumn</c> — <c>\flushbottom</c>. These are the documents where
    /// the setting actually changes the output, and <c>book</c> is in scope.</item>
    /// </list>
    ///
    /// The widow/club penalties emitted alongside follow from this value rather
    /// than being separately configurable: forbidding widows outright
    /// (penalty 10000) is only safe when the bottom may run short, otherwise
    /// LaTeX has to stretch the page instead and the gaps come back.
    /// </summary>
    public string? PaginationPolicy { get; set; }

    // Template fields — templates are documents with is_template = true
    public bool IsTemplate { get; set; }
    public string? TemplateName { get; set; }
    public string? TemplateDescription { get; set; }
    public string? TemplateCategory { get; set; }
    public string? TemplateThumbnail { get; set; }
    public bool IsPublicTemplate { get; set; }
    public int TemplateUsageCount { get; set; }

    /// <summary>
    /// Marks a sample-content document as one of the curated starter
    /// docs auto-cloned to brand-new accounts on first sign-in. Only
    /// docs with this flag (and owned by the sample-content user) get
    /// cloned by <c>DocumentService.CloneStarterDocumentsAsync</c>.
    /// </summary>
    public bool IsStarter { get; set; }

    // Help content fields — help articles are documents with is_help_content = true
    public bool IsHelpContent { get; set; }
    public string? HelpCategory { get; set; }
    public int HelpOrder { get; set; }
    public string? HelpSlug { get; set; }
    public string? SearchText { get; set; }

    /// <summary>
    /// The blog example this document was opened from ("Open in Lilia", 29 Nov 2026): the example's slug, or null for
    /// every other document. An example copy does not count towards the plan's documents (Free holds 3; a reader of the
    /// blog can still open the example), and an owner holds at most one live copy per example: a unique index on
    /// (owner, slug) for documents out of the Trash. A duplicate of it is an ordinary document (<c>DocumentCopy</c>).
    /// </summary>
    public string? ExampleSlug { get; set; }

    // Validation summary — populated by the validate endpoint, shown as badge in the document list
    public int ValidationErrorCount { get; set; }
    public int ValidationWarningCount { get; set; }
    public DateTime? ValidationCheckedAt { get; set; }

    /// <summary>
    /// The number and page of every label, as the last PDF compile printed them:
    /// JSON, <c>{"tab:results":{"n":"3","p":7}}</c>. Written by the PDF export
    /// the editor's preview calls, from the .aux that compile already produced.
    ///
    /// <para>Only the numbers are kept. Which labels exist, and what points at
    /// them, is still derived from the blocks on every request and cannot go
    /// stale. The numbers can — which is why they carry
    /// <see cref="LabelNumbersAt"/>, and the UI says when they were measured
    /// instead of presenting them as current.</para>
    /// </summary>
    public string? LabelNumbers { get; set; }
    public DateTime? LabelNumbersAt { get; set; }

    // AI one-liner — a one-sentence gist of the document, generated on demand
    // (POST api/documents/{id}/summary) and shown on the My Documents cards.
    public string? AiSummary { get; set; }
    public DateTime? AiSummaryGeneratedAt { get; set; }

    // LaTeX preamble preserved from import, used by the LaTeX exporter so the
    // round-trip produces a document that compiles under the original class.
    // LatexPackages is a JSON array of { name: string, options?: string }.
    public string? LatexDocumentClass { get; set; }
    public string? LatexDocumentClassOptions { get; set; }
    // The publisher profile (venue + stage) the document is written for, e.g. "acm-sigconf-review"
    // (PublisherProfiles, 25 Oct 2026). Setting one sets the class and options; changing the class to
    // another one clears it. Null: no publisher.
    public string? PublisherProfile { get; set; }
    // The publisher class's installed version when the venue was chosen ("2026/08/16 v2.20";
    // PublisherClassVersions, 25 Oct 2026): a later class update is reported, never applied silently.
    public string? PublisherTemplateVersion { get; set; }
    public string? LatexPackages { get; set; }

    /// <summary>
    /// User-authored LaTeX preamble — custom macros and environments
    /// (\newcommand / \renewcommand / \newenvironment / \DeclareMathOperator)
    /// the author defines once and uses throughout the document. Emitted
    /// verbatim into the export preamble after the standard packages (so the
    /// macros can build on them) and before \begin{document}. Free-form text;
    /// the author owns its correctness (a malformed macro fails their compile,
    /// not ours).
    /// </summary>
    public string? CustomPreamble { get; set; }

    /// <summary>
    /// The document theme (Document settings → Look), jsonb:
    /// <c>{ "theme": "index", "paper": "theme"|"white", "pins": { "&lt;headingBlockId&gt;": 0..7 } }</c>.
    /// Null means Classic, today's look, which loads no package. Read through
    /// <c>Lilia.Engines.Themes.DocumentLook</c>; the preamble builder turns it into one line,
    /// <c>\usepackage[theme=…, paper=…]{lilia-theme}</c>, just before the custom preamble.
    /// </summary>
    public string? Look { get; set; }

    /// Multi-column balancing — maps to multicol's auto-balance behaviour in
    /// LaTeX, w:cols w:equalWidth in DOCX, and column-fill:balance in HTML.
    public bool BalancedColumns { get; set; }

    /// Document category unlocks specialised structural-finding rules and
    /// guides LaTeX class selection. Null = generic. Values:
    /// "cv" | "thesis" | "report" | "research" | "business".
    public string? DocumentCategory { get; set; }

    // Per-document AI opt-in. Default false; the user explicitly toggles
    // this on per doc before any AI feature fires. The orchestrator checks
    // this + any future org/user-level gate via a simple AND.
    public bool AiEnabled { get; set; }

    // Compile engine for this document. pdflatex is the default and
    // handles the common case; xelatex / lualatex are auto-selected at
    // import time when the source relies on fontspec / \setmainfont or
    // similar XeTeX-only primitives. Users can later expose this in a
    // settings UI if they want to force a specific engine. CHECK-constrained
    // at the DB layer to the three supported values.
    public string LatexEngine { get; set; } = "pdflatex";

    // Opt-in to the "edit block as LaTeX" surface (v2 round-trip). Default
    // false. When true, BlockWrapper shows a LaTeX tab for supported block
    // types and POST /api/blocks/{id}/from-latex accepts writes. Gated
    // per-doc because the fragment→block reverse parse is lossy for rich
    // types (tables, nested figure content) and we don't want silent
    // corruption — users explicitly opt in.
    public bool ExperimentalLatexEdit { get; set; }

    // Navigation properties
    public virtual User Owner { get; set; } = null!;
    // The team is Teams' (3 Nov 2026, step 5): TeamId, its name asked of ITeamDirectory.
    public virtual ICollection<Block> Blocks { get; set; } = new List<Block>();
    public virtual ICollection<BibliographyEntry> BibliographyEntries { get; set; } = new List<BibliographyEntry>();
    public virtual ICollection<DocumentLabel> DocumentLabels { get; set; } = new List<DocumentLabel>();
    public virtual ICollection<DocumentVersion> Versions { get; set; } = new List<DocumentVersion>();
    public virtual ICollection<Asset> Assets { get; set; } = new List<Asset>();
    public virtual ICollection<DocumentSnapshot> Snapshots { get; set; } = new List<DocumentSnapshot>();
}
