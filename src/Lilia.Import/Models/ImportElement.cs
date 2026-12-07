namespace Lilia.Import.Models;

/// <summary>
/// Base class for all elements extracted from a DOCX document.
/// </summary>
public abstract class ImportElement
{
    /// <summary>
    /// Order of this element in the document (0-based).
    /// </summary>
    public int Order { get; set; }

    /// <summary>
    /// Type of the import element.
    /// </summary>
    public abstract ImportElementType Type { get; }

    /// <summary>
    /// Byte offset into the source where this element begins. Populated
    /// best-effort by LatexParser at emission time; null for formats /
    /// paths where offset tracking isn't available. Drives the "Source"
    /// sub-tab on the import review redesign via
    /// ImportBlockReview.SourceRange.
    /// </summary>
    public int? SourceStart { get; set; }

    /// <summary>
    /// Byte offset where this element ends (exclusive).
    /// </summary>
    public int? SourceEnd { get; set; }

    /// <summary>
    /// The language the element's text is in when the source switched to it (<c>\begin{english}…\end{english}</c> in an
    /// Arabic document): a BCP 47 code, null when it is the document's (4 Dec 2026).
    /// </summary>
    public string? Language { get; set; }

    /// <summary>The language of a phrase switched to inside the element's text (<c>\textenglish{…}</c>), null when none.</summary>
    public string? SpanLanguage { get; set; }
}

/// <summary>
/// A heading element (H1-H9) that will become a Section in Lilia.
/// </summary>
public class ImportHeading : ImportElement
{
    /// <summary>The source numbered this heading (Word list numbering, or a typed "1.2 " prefix). Not
    /// <see cref="Numbered"/>, which is LaTeX's starred / unstarred for this one heading.</summary>
    public bool SourceNumbered { get; set; }

    public override ImportElementType Type => ImportElementType.Heading;

    /// <summary>
    /// Heading level (1-9, where 1 is the highest level).
    /// </summary>
    public int Level { get; set; }

    /// <summary>
    /// Plain text content of the heading.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the heading text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Original style ID from the DOCX (e.g., "Heading1", "Heading2").
    /// </summary>
    public string? StyleId { get; set; }

    /// <summary>The \label{…} that follows a LaTeX sectioning command.</summary>
    public string? Label { get; set; }

    /// <summary>False for a starred sectioning command (<c>\section*</c>).</summary>
    public bool Numbered { get; set; } = true;
}

/// <summary>
/// A paragraph element that will become a Paragraph block in Lilia.
/// </summary>
public class ImportParagraph : ImportElement
{
    public override ImportElementType Type => ImportElementType.Paragraph;

    /// <summary>
    /// Plain text content of the paragraph.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the paragraph text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Style classification of the paragraph.
    /// </summary>
    public ParagraphStyle Style { get; set; } = ParagraphStyle.Normal;

    /// <summary>
    /// Original style ID from the DOCX.
    /// </summary>
    public string? StyleId { get; set; }

    /// <summary>
    /// Indentation level (for lists or nested content).
    /// </summary>
    public int IndentLevel { get; set; }
}

/// <summary>
/// A math equation element (OMML) that will become an Equation block in Lilia.
/// </summary>
public class ImportEquation : ImportElement
{
    public override ImportElementType Type => ImportElementType.Equation;

    /// <summary>
    /// Original OMML XML content.
    /// </summary>
    public string OmmlXml { get; set; } = string.Empty;

    /// <summary>
    /// Converted LaTeX content (if conversion succeeded).
    /// </summary>
    public string? LatexContent { get; set; }

    /// <summary>
    /// Whether the OMML to LaTeX conversion was successful.
    /// </summary>
    public bool ConversionSucceeded { get; set; }

    /// <summary>
    /// Error message if conversion failed.
    /// </summary>
    public string? ConversionError { get; set; }

    /// <summary>
    /// Whether this is an inline equation (within text) or display equation (on its own line).
    /// </summary>
    /// <summary>The \label{…} lifted out of the body, for \ref to find.</summary>
    public string? Label { get; set; }

    public bool IsInline { get; set; }

    /// <summary>
    /// False for a starred environment — <c>align*</c>, <c>equation*</c>.
    ///
    /// <para>The star is carried here rather than in <see cref="LatexContent"/>
    /// because the renderer already treats numbering as a property of the block
    /// and emits the star itself (<c>RenderEquationToLatex</c>). A literal star in
    /// the source would fight that: the author's numbering toggle would stop
    /// working, and <c>equation*</c> would be wrapped in a second equation
    /// environment. So the source holds the environment, and this holds whether
    /// it is numbered — which is also the shape the equation model is settling on,
    /// where <c>align*</c> is never a value.</para>
    /// </summary>
    public bool Numbered { get; set; } = true;
}

/// <summary>
/// A code block element detected by style, font, or shading.
/// </summary>
public class ImportCodeBlock : ImportElement
{
    public override ImportElementType Type => ImportElementType.CodeBlock;

    /// <summary>
    /// Plain text content of the code block.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// How this code block was detected.
    /// </summary>
    public CodeBlockDetectionReason DetectionReason { get; set; }

    /// <summary>
    /// Programming language (if detectable from style or content).
    /// </summary>
    public string? Language { get; set; }

    /// <summary>A listing's caption (<c>caption=</c> in lstlisting's options).</summary>
    public string? Caption { get; set; }

    /// <summary>A listing's label (<c>label=</c>), so <c>\ref</c> to it resolves.</summary>
    public string? Label { get; set; }

    /// <summary>
    /// Original style ID that triggered code detection.
    /// </summary>
    public string? StyleId { get; set; }

    /// <summary>
    /// Font family used (if detected by font).
    /// </summary>
    public string? FontFamily { get; set; }
}

/// <summary>
/// An algorithm float environment (\begin{algorithm}...\end{algorithm})
/// containing a caption + algorithmic body. Emitted as an "algorithm" block
/// in Lilia — NOT a theorem, NOT raw code.
/// </summary>
public class ImportAlgorithm : ImportElement
{
    public override ImportElementType Type => ImportElementType.Algorithm;

    /// <summary>Caption from \caption{...} — the displayed title.</summary>
    public string? Caption { get; set; }

    /// <summary>Label from \label{...} — used by \ref{alg:xyz}.</summary>
    public string? Label { get; set; }

    /// <summary>
    /// The algorithmic body — pseudocode lines with \STATE, \IF, \FOR, etc.
    /// Preserved verbatim so the exporter can emit \begin{algorithmic}
    /// around it again.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>
    /// Structured line tree: each entry has a kind (require, statement, if,
    /// else, endif, for, endfor, while, endwhile, repeat, until, loop,
    /// endloop, return, print, comment) and an optional text field. End
    /// markers (endif, endfor, endwhile, until, endloop) carry no text.
    /// Preserving structure lets the exporter emit correct algorithmic
    /// markup, and lets future UI treat each line as its own editable row.
    /// </summary>
    public List<ImportAlgorithmLine> Lines { get; set; } = new();

    /// <summary>Whether \begin{algorithmic} used [1] to enable line numbering.</summary>
    public bool LineNumbers { get; set; }
}

/// <summary>
/// One line in an algorithmic body. See ImportAlgorithm.Lines for the
/// full taxonomy of "kind" values.
/// </summary>
public class ImportAlgorithmLine
{
    public string Kind { get; set; } = "statement";
    public string Text { get; set; } = string.Empty;
    /// <summary>A <c>\Comment</c> written on the same source line, after the command.</summary>
    public string Comment { get; set; } = string.Empty;
}

/// <summary>
/// A table element that will become a Table block in Lilia.
/// </summary>
public class ImportTable : ImportElement
{
    public override ImportElementType Type => ImportElementType.Table;

    /// <summary>
    /// Table rows, each containing a list of cells.
    /// </summary>
    public List<List<ImportTableCell>> Rows { get; set; } = [];

    /// <summary>
    /// Number of columns in the table.
    /// </summary>
    public int ColumnCount => Rows.Count > 0 ? Rows[0].Count : 0;

    /// <summary>
    /// Number of rows in the table.
    /// </summary>
    public int RowCount => Rows.Count;

    /// <summary>
    /// Whether the first row is a header row.
    /// </summary>
    /// <summary>\caption{…} of the table float, as plain text.</summary>
    public string? Caption { get; set; }

    /// <summary>\label{…} of the table float.</summary>
    public string? Label { get; set; }

    public bool HasHeaderRow { get; set; }

    /// <summary>
    /// Layout span: "column" (default, flows in the current column) or "page"
    /// (spans all columns — maps to LaTeX \begin{table*}).
    /// </summary>
    public string Span { get; set; } = "column";

    /// <summary>
    /// A group header row above the header (Lilia's 2g): <c>\multicolumn</c> labels over
    /// columns, each with a trimmed <c>\cmidrule</c>. Start is the 0-based grid column.
    /// </summary>
    public List<(int Start, int Span, string Label)> HeaderGroups { get; set; } = [];

    /// <summary>Body rows (0-based, header excluded) that a <c>\midrule</c> starts a group at.</summary>
    public List<int> RowGroupStarts { get; set; } = [];

    /// <summary>The columns' alignments ("l", "c", "r") when the source chose them (a Markdown separator row); else null.</summary>
    public List<string>? ColumnAlign { get; set; }

    /// <summary>The notes under the table (<c>tablenotes</c>), by mark.</summary>
    public Dictionary<string, string> Notes { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// A cell within an ImportTable.
/// </summary>
public class ImportTableCell
{
    /// <summary>
    /// Plain text content of the cell.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the cell text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Column span (for merged cells).
    /// </summary>
    public int ColSpan { get; set; } = 1;

    /// <summary>
    /// Row span (for merged cells).
    /// </summary>
    public int RowSpan { get; set; } = 1;

    /// <summary>A cell under a vertical merge (w:vMerge continue): it belongs to the cell above and isn't written.</summary>
    public bool MergedAbove { get; set; }

    /// <summary>The <c>\tnote</c> mark the cell carried, if any.</summary>
    public string? NoteMark { get; set; }
}

/// <summary>
/// An image element that will become a Figure block with an Asset in Lilia.
/// </summary>
/// <summary>One panel of a figure: its image, caption and label.</summary>
public class ImportSubfigure
{
    public string? Filename { get; set; }
    public string? Caption { get; set; }
    public string? Label { get; set; }
}

public class ImportImage : ImportElement
{
    public override ImportElementType Type => ImportElementType.Image;

    /// <summary>
    /// Binary image data.
    /// </summary>
    public byte[] Data { get; set; } = [];

    /// <summary>
    /// MIME type of the image (e.g., "image/png", "image/jpeg").
    /// </summary>
    public string MimeType { get; set; } = string.Empty;

    /// <summary>
    /// Original filename (if available).
    /// </summary>
    public string? Filename { get; set; }

    /// <summary>
    /// Alt text / description.
    /// </summary>
    public string? AltText { get; set; }

    /// <summary>
    /// Layout span: "column" (default) or "page" (\begin{figure*}).
    /// </summary>
    public string Span { get; set; } = "column";

    /// <summary>The figure's caption, as LaTeX text (references and maths kept). Null: the alt text is the caption.</summary>
    public string? Caption { get; set; }

    /// <summary>The figure's <c>\label</c>, so references to it resolve.</summary>
    public string? Label { get; set; }

    /// <summary>A description for readers who can't see the figure (ACM's <c>\Description</c>).</summary>
    public string? Description { get; set; }

    /// <summary>The width as a fraction of the line (<c>width=0.8\linewidth</c> → 0.8), when the source gave one.</summary>
    public double? Width { get; set; }

    /// <summary>The panels of a figure made of subfigures (<c>subcaption</c>'s <c>subfigure</c>), in order.</summary>
    public List<ImportSubfigure> Subfigures { get; set; } = [];

    /// <summary>
    /// Width in EMUs (English Metric Units) or null if not specified.
    /// </summary>
    public long? WidthEmu { get; set; }

    /// <summary>
    /// Height in EMUs (English Metric Units) or null if not specified.
    /// </summary>
    public long? HeightEmu { get; set; }

    /// <summary>
    /// Width in pixels (converted from EMUs, 1 inch = 914400 EMUs, 96 DPI).
    /// </summary>
    public double? WidthPixels => WidthEmu.HasValue ? WidthEmu.Value / 914400.0 * 96 : null;

    /// <summary>
    /// Height in pixels (converted from EMUs).
    /// </summary>
    public double? HeightPixels => HeightEmu.HasValue ? HeightEmu.Value / 914400.0 * 96 : null;

    /// <summary>
    /// Relationship ID in the DOCX package.
    /// </summary>
    public string? RelationshipId { get; set; }
}

/// <summary>
/// A list item element (bullet or numbered).
/// </summary>
public class ImportListItem : ImportElement
{
    public override ImportElementType Type => ImportElementType.ListItem;

    /// <summary>
    /// Plain text content of the list item.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the list item text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Nesting level (0 = top level, 1 = sub-item, etc.).
    /// </summary>
    public int Level { get; set; }

    /// <summary>
    /// Whether this is a numbered list item (vs bullet).
    /// </summary>
    /// <summary>
    /// Which list environment the item came from. Items of one list share it,
    /// so they become one list block; null when the source has no lists.
    /// </summary>
    public int? ListGroup { get; set; }

    public bool IsNumbered { get; set; }

    /// <summary>A numbered list's first number when it isn't 1 (\setcounter{enumi}{4} or [start=5]: 5); null otherwise.</summary>
    public int? StartNumber { get; set; }

    /// <summary>The items of a list nested in this one (an itemize inside an item), in order.</summary>
    public List<ImportListItem> Children { get; set; } = [];

    /// <summary>
    /// List number/bullet text (e.g., "1.", "a)", "•").
    /// </summary>
    public string? ListMarker { get; set; }

    /// <summary>An item of a description list: <see cref="ListMarker"/> is its term (\item[term]).</summary>
    public bool IsDescription { get; set; }
}

/// <summary>
/// A header element from the document.
/// </summary>
public class ImportHeader : ImportElement
{
    public override ImportElementType Type => ImportElementType.Header;

    /// <summary>
    /// Header type (default, first, even).
    /// </summary>
    public HeaderFooterType HeaderType { get; set; } = HeaderFooterType.Default;

    /// <summary>
    /// Plain text content of the header.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the header text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];
}

/// <summary>
/// A footer element from the document.
/// </summary>
public class ImportFooter : ImportElement
{
    public override ImportElementType Type => ImportElementType.Footer;

    /// <summary>
    /// Footer type (default, first, even).
    /// </summary>
    public FooterType FooterType { get; set; } = FooterType.Default;

    /// <summary>
    /// Plain text content of the footer.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the footer text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];
}

/// <summary>
/// A footnote element from the document.
/// </summary>
public class ImportFootnote : ImportElement
{
    public override ImportElementType Type => ImportElementType.Footnote;

    /// <summary>
    /// Footnote ID.
    /// </summary>
    public int NoteId { get; set; }

    /// <summary>
    /// Plain text content of the footnote.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the footnote text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];
}

/// <summary>
/// An endnote element from the document.
/// </summary>
public class ImportEndnote : ImportElement
{
    public override ImportElementType Type => ImportElementType.Endnote;

    /// <summary>
    /// Endnote ID.
    /// </summary>
    public int NoteId { get; set; }

    /// <summary>
    /// Plain text content of the endnote.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the endnote text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];
}

/// <summary>
/// Header type in DOCX.
/// </summary>
public enum HeaderFooterType
{
    Default,  // Used for most pages
    First,    // Used for first page only
    Even      // Used for even pages (when different)
}

/// <summary>
/// Footer type in DOCX.
/// </summary>
public enum FooterType
{
    Default,
    First,
    Even
}

/// <summary>
/// A Table of Contents element from the document.
/// </summary>
public class ImportTableOfContents : ImportElement
{
    public override ImportElementType Type => ImportElementType.TableOfContents;

    /// <summary>
    /// Title of the TOC (e.g., "Table of Contents", "Contents").
    /// </summary>
    public string Title { get; set; } = "Table of Contents";

    /// <summary>
    /// Entries in the TOC.
    /// </summary>
    public List<TocEntry> Entries { get; set; } = [];

    /// <summary>
    /// Raw field code text (e.g., "TOC \\o \"1-3\"").
    /// </summary>
    public string? FieldCode { get; set; }
}

/// <summary>
/// An entry in a Table of Contents.
/// </summary>
public class TocEntry
{
    /// <summary>
    /// Text of the entry.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Heading level (1-9).
    /// </summary>
    public int Level { get; set; } = 1;

    /// <summary>
    /// Page number (if available).
    /// </summary>
    public string? PageNumber { get; set; }
}

/// <summary>
/// A comment element from the document.
/// </summary>
public class ImportComment : ImportElement
{
    public override ImportElementType Type => ImportElementType.Comment;

    /// <summary>
    /// Comment ID.
    /// </summary>
    public int CommentId { get; set; }

    /// <summary>
    /// Author of the comment.
    /// </summary>
    public string? Author { get; set; }

    /// <summary>
    /// Date/time the comment was created.
    /// </summary>
    public DateTime? Date { get; set; }

    /// <summary>
    /// Initials of the author.
    /// </summary>
    public string? Initials { get; set; }

    /// <summary>
    /// Plain text content of the comment.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// The text that the comment is anchored to (if extractable).
    /// </summary>
    public string? AnchoredText { get; set; }
}

/// <summary>
/// A tracked change (revision) from the document.
/// </summary>
public class ImportTrackChange : ImportElement
{
    public override ImportElementType Type => ImportElementType.TrackChange;

    /// <summary>
    /// Type of change (insertion or deletion).
    /// </summary>
    public TrackChangeType ChangeType { get; set; }

    /// <summary>
    /// Author who made the change.
    /// </summary>
    public string? Author { get; set; }

    /// <summary>
    /// Date/time the change was made.
    /// </summary>
    public DateTime? Date { get; set; }

    /// <summary>
    /// The changed text content.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Revision ID.
    /// </summary>
    public int RevisionId { get; set; }
}

/// <summary>
/// Type of track change.
/// </summary>
public enum TrackChangeType
{
    Insertion,
    Deletion
}

/// <summary>
/// A page break element that forces content to start on a new page.
/// </summary>
public class ImportPageBreak : ImportElement
{
    public override ImportElementType Type => ImportElementType.PageBreak;
}

/// <summary>
/// An abstract/summary section detected from the document.
/// </summary>
public class ImportAbstract : ImportElement
{
    public override ImportElementType Type => ImportElementType.Abstract;

    /// <summary>
    /// Plain text content of the abstract.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the abstract text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Original style ID from the DOCX.
    /// </summary>
    public string? StyleId { get; set; }
}

/// <summary>
/// A blockquote element detected by style, indentation, or borders.
/// </summary>
public class ImportBlockquote : ImportElement
{
    public override ImportElementType Type => ImportElementType.Blockquote;

    /// <summary>
    /// Plain text content of the blockquote.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the blockquote text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Original style ID from the DOCX.
    /// </summary>
    public string? StyleId { get; set; }

    /// <summary>
    /// How this blockquote was detected.
    /// </summary>
    public BlockquoteDetectionReason DetectionReason { get; set; }

    /// <summary>
    /// The blockquote block's <c>variant</c> ("verse", "epigraph"); null for a
    /// plain quote. A LaTeX <c>verse</c> environment sets "verse", and its
    /// <see cref="Text"/> then holds one line per <c>\\</c>-separated verse line.
    /// </summary>
    public string? Variant { get; set; }
}

/// <summary>
/// A theorem-like environment (theorem, lemma, definition, proof, etc.).
/// </summary>
public class ImportTheorem : ImportElement
{
    public override ImportElementType Type => ImportElementType.Theorem;

    /// <summary>
    /// Plain text content of the theorem body.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the theorem text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Original style ID from the DOCX.
    /// </summary>
    public string? StyleId { get; set; }

    /// <summary>
    /// The specific type of theorem environment.
    /// </summary>
    public TheoremEnvironmentType EnvironmentType { get; set; } = TheoremEnvironmentType.Theorem;

    /// <summary>The source's own environment name when the source declares it (prop, rem, df); null otherwise.</summary>
    public string? EnvironmentName { get; set; }

    /// <summary>
    /// Optional label (e.g., "thm:main-result").
    /// </summary>
    public string? Label { get; set; }

    /// <summary>
    /// Theorem number (e.g., "1", "2.1").
    /// </summary>
    public string? Number { get; set; }

    /// <summary>
    /// Optional title/name (e.g., "Fermat's Last Theorem").
    /// </summary>
    public string? Title { get; set; }

    /// <summary>
    /// How this theorem was detected.
    /// </summary>
    public TheoremDetectionReason DetectionReason { get; set; }
}

/// <summary>
/// A bibliography/reference entry detected from a references section.
/// </summary>
public class ImportBibliographyEntry : ImportElement
{
    public override ImportElementType Type => ImportElementType.BibliographyEntry;

    /// <summary>
    /// Plain text content of the bibliography entry.
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Formatting spans within the entry text.
    /// </summary>
    public List<FormattingSpan> Formatting { get; set; } = [];

    /// <summary>
    /// Original style ID from the DOCX.
    /// </summary>
    public string? StyleId { get; set; }

    /// <summary>
    /// Reference label (e.g., "[1]", "[Smith2020]").
    /// </summary>
    public string? ReferenceLabel { get; set; }

    /// <summary>
    /// How this bibliography entry was detected.
    /// </summary>
    public BibliographyDetectionReason DetectionReason { get; set; }

    /// <summary>
    /// The BibTeX of a .bib the source carries itself (<c>\begin{filecontents}{refs.bib}</c>), all its entries: one
    /// bibliography block of BibTeX, which the PDF prints and the editor reads as the document's references. Null for a
    /// reference written as text.
    /// </summary>
    public string? BibTeX { get; set; }
}

/// <summary>
/// A raw LaTeX passthrough element for advanced LaTeX features.
/// Content is exported as-is without escaping or modification.
/// Used for TikZ diagrams, custom packages, or other LaTeX code not supported by LML.
/// </summary>
public class ImportLatexPassthrough : ImportElement
{
    public override ImportElementType Type => ImportElementType.LatexPassthrough;

    /// <summary>
    /// Raw LaTeX code to be exported without modification.
    /// </summary>
    public string LatexCode { get; set; } = string.Empty;

    /// <summary>
    /// Optional description for preview display.
    /// </summary>
    public string? Description { get; set; }
}

/// <summary>
/// <c>\appendix</c> (or REVTeX's appendix environment): where the appendices start, so their sections number A, B
/// (launch-bot #146, 18 Nov 2026: it was dropped, and they numbered on). The import maps it to the Appendix block
/// (back matter, subType appendix); a consumer that doesn't know it keeps the passthrough's <c>\appendix</c>.
/// </summary>
public class ImportAppendixStart : ImportLatexPassthrough
{
    public ImportAppendixStart()
    {
        LatexCode = @"\appendix";
        Description = "Appendices start";
    }
}

/// <summary>
/// A CV block (<c>personalInfo</c>, <c>cvSection</c>, <c>cvEntry</c>) read from a moderncv source (the launch bot's #112,
/// 15 Nov 2026; <see cref="Lilia.Import.Services.ModernCv"/>). A passthrough too, like <see cref="ImportTikzFigure"/>:
/// <see cref="ImportLatexPassthrough.LatexCode"/> holds the LaTeX it came from, so a consumer that doesn't know CV
/// blocks keeps carrying that. The import paths match this type before the passthrough it derives from.
/// </summary>
public class ImportCvBlock : ImportLatexPassthrough
{
    /// <summary>The editor's block type: personalInfo, cvSection or cvEntry.</summary>
    public string BlockType { get; set; } = "cvEntry";

    /// <summary>The block's content, in the shape the editor and GET /api/blocktypes use.</summary>
    public Dictionary<string, object?> Content { get; set; } = new();
}

/// <summary>
/// A TikZ picture: a figure block with <c>kind: "tikz"</c> (see <see cref="Lilia.Core.Blocks.TikzFigure"/>).
///
/// <para>It is a passthrough too: <see cref="ImportLatexPassthrough.LatexCode"/> holds the whole
/// figure as written, so a consumer that does not know TikZ figures (the convert tool, the DOCX
/// converter) keeps carrying the raw LaTeX as it did before. The LaTeX import paths match this
/// type first and build a figure block from it.</para>
/// </summary>
public class ImportTikzFigure : ImportLatexPassthrough
{
    /// <summary>The picture verbatim: the TikZ environment(s) and anything wrapping them inside the figure.</summary>
    public string Source { get; set; } = string.Empty;

    public string? Caption { get; set; }
    public string? Label { get; set; }

    /// <summary>"here" | "top" | "bottom" | "page" | "auto" (LaTeX's default, [htbp]); null prints [H].</summary>
    public string? Placement { get; set; }

    /// <summary>"left" | "right", or null for centred.</summary>
    public string? Position { get; set; }

    /// <summary>"page" for figure*, else "column".</summary>
    public string Span { get; set; } = "column";

    /// <summary>False for a picture written outside a figure: no float, caption or number.</summary>
    public bool Floating { get; set; } = true;
}

/// <summary>Figure block content for a TikZ picture, built in one place for every import path.</summary>
public static class TikzFigureBlockContent
{
    public static Dictionary<string, object?> From(ImportTikzFigure fig)
    {
        var content = new Dictionary<string, object?>
        {
            ["kind"] = Lilia.Core.Blocks.TikzFigure.Kind,
            ["source"] = fig.Source,
            ["caption"] = fig.Caption ?? "",
            ["label"] = fig.Label ?? "",
        };
        if (!fig.Floating) content["float"] = false;
        if (!string.IsNullOrEmpty(fig.Position)) content["position"] = fig.Position;
        if (!string.IsNullOrEmpty(fig.Placement)) content["placement"] = fig.Placement;
        if (fig.Span == "page") content["span"] = "page";
        return content;
    }
}

/// <summary>
/// Equation block content, built in one place.
///
/// <para>Four import paths turned an <see cref="ImportEquation"/> into block
/// content, each with its own anonymous object, and none of them carried
/// numbering — which is how a starred environment lost its star in all four at
/// once. They go through this now, so the next field an equation grows reaches
/// every path or none.</para>
/// </summary>
public static class EquationBlockContent
{
    /// <summary>
    /// <c>numbered</c> is written only when false. Absent means numbered — that
    /// is how the renderer reads it — so existing blocks keep their meaning and
    /// the payload does not grow a field on every equation to say the default.
    /// </summary>
    public static Dictionary<string, object?> From(ImportEquation eq, string? latexOverride = null)
    {
        var content = new Dictionary<string, object?>
        {
            ["latex"] = latexOverride ?? eq.LatexContent ?? eq.OmmlXml,
            ["equationMode"] = eq.IsInline ? "inline" : "display",
        };
        if (!eq.Numbered) content["numbered"] = false;
        if (!string.IsNullOrWhiteSpace(eq.Label)) content["label"] = eq.Label;
        return content;
    }
}
