using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lilia.Core.DTOs;

/// <summary>
/// Paginated result wrapper for API responses
/// </summary>
public record PaginatedResult<T>(
    List<T> Items,
    int Page,
    int PageSize,
    int TotalCount,
    int TotalPages
);

public record DocumentListDto(
    Guid Id,
    string Title,
    string OwnerId,
    string? OwnerName,
    Guid? TeamId,
    string? TeamName,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? LastOpenedAt,
    int BlockCount,
    int SectionCount,
    List<OutlineItemDto> Outline,
    List<LabelDto> Labels,
    string? Role = null,
    int ValidationErrorCount = 0,
    int ValidationWarningCount = 0,
    DateTime? ValidationCheckedAt = null,
    string? AiSummary = null,
    // Document theme (Look), the same shape as on the document: { theme, paper, pins, tables? },
    // null when unset (Classic). The card thumbnail is drawn from it (design 2c). Always written.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonElement? Look = null,
    // Read-only over the owner's plan limit after a downgrade (launch redesign 4d): the documents rail shows a lock.
    bool PlanLocked = false,
    // Over one of its owner's per-document caps (8 Dec 2026, #312): read-only but for removing blocks, its PDF
    // watermarked. Null when within them. Always written, null included.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] CapLockDto? CapLock = null
);

/// <summary>
/// A document over one of its owner's per-document caps (the owner, 8 Dec 2026, launch-bot #312: "watermark and lock,
/// not refusal"): which cap (<c>Key</c>, the plan's caps key; <c>What</c>, in words: "blocks", "equations", "figures and
/// tables"), the plan's number and the document's. Read-only with a watermark until blocks are removed; computed from
/// the blocks, never stored.
/// </summary>
public record CapLockDto(string Key, string What, int Cap, int Count);

public record OutlineItemDto(
    string Title,
    int Level
);

public record DocumentDto(
    Guid Id,
    string Title,
    string OwnerId,
    Guid? TeamId,
    string Language,
    string PaperSize,
    string FontFamily,
    int FontSize,
    int Columns,
    string ColumnSeparator,
    double ColumnGap,
    bool IsPublic,
    string? ShareLink,
    string? ShareSlug,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? LastOpenedAt,
    string? MarginTop,
    string? MarginBottom,
    string? MarginLeft,
    string? MarginRight,
    string? HeaderText,
    string? FooterText,
    double? LineSpacing,
    string? ParagraphIndent,
    string? PageNumbering,
    string? LatexDocumentClass,
    string? LatexDocumentClassOptions,
    string? LatexPackages,
    bool BalancedColumns,
    List<BlockDto> Blocks,
    List<BibliographyEntryDto> Bibliography,
    List<LabelDto> Labels,
    bool AiEnabled = false,
    string LatexEngine = "pdflatex",
    bool ExperimentalLatexEdit = false,
    // Documentclass-first read-back (LILIA-131). The editor's stamp + popover
    // need the category in addition to the LaTeX class string.
    string? DocumentCategory = null,
    // Optimistic-concurrency version. The Flow editor carries this into
    // every background sync; a stale value yields 409.
    // See 2026-05-21-flow-editor-save-model.md.
    int Version = 0,
    // User-authored custom preamble (macros / environments) emitted verbatim
    // into the export preamble. See Document.CustomPreamble.
    string? CustomPreamble = null,
    // Page-bottom fill: "ragged" | "flush" | null (keep the class default).
    // See Document.PaginationPolicy.
    string? PaginationPolicy = null,
    // The requesting user's role — "owner", a collaborator role, or
    // "viewer" for group access — as the list already carries. The editor's
    // ⋯ shows only the actions that will succeed (Rename and Trash are the
    // owner's). Null where no user is in view (the public viewer).
    string? Role = null,
    // Whose document this is, for the viewer's "View only · shared by …" chip
    // (view-only handoff, Olivia 26 Sep). Filled for signed-in readers only.
    string? OwnerName = null,
    string? OwnerEmail = null,
    // "portrait" | "landscape", and the six fancyhdr slots (read-back for the
    // settings dialog and for Ask Lilia's get_document_settings).
    string? Orientation = null,
    string? HeaderLeft = null,
    string? HeaderCenter = null,
    string? HeaderRight = null,
    string? FooterLeft = null,
    string? FooterCenter = null,
    string? FooterRight = null,
    // Document theme (Look): { theme, paper, pins, tables? }, null when unset (Classic). Always written,
    // null included, whatever the serializer's null handling.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonElement? Look = null,
    // Non-null when the class sets its own look (publisher, CV): the sentence the editor shows,
    // "IEEEtran sets its own look, so themes are off for this document." Null for beamer.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LookLocked = null,
    // The theme ids this document may use, in catalog order: beamer → ["classic","exposition"],
    // a locked class → ["classic"], any other class → every theme but exposition. A stored
    // look.theme outside this list (left by a class change) prints as Classic.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] IReadOnlyList<string>? LookThemes = null,
    // Numbered heading levels: null = class default, 0 = none, 1–5 = levels 1 to n (Document.HeadingNumbering).
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? HeadingNumbering = null,
    // How the PDF is made: "auto" (Typst when it can print everything, else LaTeX) or "latex" (Document.PdfEngine).
    string PdfEngine = "auto",
    // The language the PDF is typeset in when it is not the setting: with "auto", or when the text is in
    // a script the setting cannot print (DocumentLanguage).
    string? DetectedLanguage = null,
    // The publisher profile id (venue + stage), null when none (PublisherProfiles).
    string? PublisherProfile = null,
    // Read-only for everyone because the owner's plan holds fewer documents than they own after a downgrade
    // (launch redesign 4d, decided 14 Oct 2026): nothing is written to it until the owner makes room or chooses it.
    bool PlanLocked = false,
    // Over one of its owner's per-document caps (8 Dec 2026, #312): read-only but for removing blocks, every compile
    // watermarked, clean exports and the check refused, until it is within them again. Always written, null included.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] CapLockDto? CapLock = null
);

// CreateDocumentDto moved to Lilia.Api.Models.Documents.CreateDocumentDto as
// part of LILIA-121 (documentclass-first). The DTO now carries the document
// class + universal class options (paper size, font size, columns, sides,
// title page, orientation) so the create dialog can publish a fully-formed
// preamble in a single round-trip. See:
//   src/Lilia.Api/Models/Documents/CreateDocumentDto.cs
//   lilia-docs/teams/2026-05-06-documentclass-first/01-shared-contract.md

public record UpdateDocumentDto(
    string? Title,
    string? Language,
    string? PaperSize,
    string? FontFamily,
    int? FontSize,
    int? Columns,
    string? ColumnSeparator,
    double? ColumnGap,
    string? LatexDocumentClass,
    string? LatexDocumentClassOptions,
    string? LatexPackages,
    bool? BalancedColumns,
    string? MarginTop,
    string? MarginBottom,
    string? MarginLeft,
    string? MarginRight,
    string? HeaderText,
    string? FooterText,
    double? LineSpacing,
    string? ParagraphIndent,
    string? PageNumbering,
    bool? AiEnabled,
    string? LatexEngine,
    bool? ExperimentalLatexEdit,
    // Documentclass-first popover fields (LILIA-131). Mirror CreateDocumentDto's
    // flat shape so the editor's DocumentStamp popover can persist class +
    // category + the three options that aren't structured columns (sides,
    // titlePage, orientation — encoded into LatexDocumentClassOptions).
    string? DocumentClass,
    string? DocumentCategory,
    string? Sides,
    bool? TitlePage,
    string? Orientation,
    // User-authored custom preamble (macros / environments). See
    // Document.CustomPreamble.
    string? CustomPreamble = null,
    // Page-bottom fill: "ragged" | "flush". Null leaves the current value
    // alone (consistent with every other field on this DTO), which means the
    // policy cannot be cleared back to "class default" through this route —
    // add an explicit sentinel if that turns out to be wanted.
    string? PaginationPolicy = null,
    // L/C/R header and footer slots (fancyhdr). Null leaves a slot alone; an
    // empty string clears it. They were on the entity and read by the LaTeX
    // preamble builder but missing from this DTO, so the Document Settings
    // dialog's six slot inputs were silently dropped on save.
    string? HeaderLeft = null,
    string? HeaderCenter = null,
    string? HeaderRight = null,
    string? FooterLeft = null,
    string? FooterCenter = null,
    string? FooterRight = null,
    // Document theme: { "theme": "classic"|"cerulean"|"index"|…, "paper": "theme"|"white",
    // "pins": { "<headingBlockId>": 0..7 }, "tables": { "style": "ruled"|"banded"|"header",
    // "density": "normal"|"compact", "caption": "above"|"below" } (tables and each key optional) }.
    // Null leaves it alone; theme "classic" without tables clears it.
    // Validated (400 listing the valid values) by DocumentLook.Validate.
    JsonElement? Look = null,
    // Numbered heading levels: null leaves it alone, -1 returns to the class default, 0 numbers none,
    // 1–5 number levels 1 to n.
    int? HeadingNumbering = null,
    // How the PDF is made: "auto" or "latex"; null leaves it alone, and anything else is ignored.
    string? PdfEngine = null,
    // A publisher profile id (GET /api/publishers): sets the class and its options. "" clears the
    // profile (the class stays as it is). Unknown ids are refused (400).
    string? PublisherProfile = null
);

public record TrashDocumentDto(
    Guid Id,
    string Title,
    string OwnerId,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime DeletedAt,
    int DaysUntilPurge
);

public record ShareDocumentDto(
    bool IsPublic,
    // Iter 8 — both optional so existing callers keep working.
    // Null Permission falls back to the doc's current value (or
    // "view" on first enable). Null ExpiresAt means "no change" —
    // omitting the field doesn't clear an existing expiry. Send
    // ClearExpiry=true to revert to "never".
    string? Permission = null,
    DateTime? ExpiresAt = null,
    bool ClearExpiry = false
);

// PUT /documents/{id}/team payload. Null TeamId means detach. The
// plain UpdateDocumentDto path can't carry team attachment because
// it never had a TeamId field (and adding one re-introduces the
// JSON "absent vs explicit null" problem). A dedicated DTO and
// endpoint sidesteps that and matches the spec verbs Attach/Detach.
public record SetDocumentTeamDto(
    Guid? TeamId
);

public record DocumentShareResultDto(
    string ShareLink,
    string? ShareSlug,
    bool IsPublic,
    DateTime? LinkExpiresAt = null,
    string LinkPermission = "view"
);
