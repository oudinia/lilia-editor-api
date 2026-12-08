namespace Lilia.Core.Exceptions;

/// <summary>
/// Stable, machine-readable error codes used in API responses.
/// Frontend maps these to locale strings — the API never sends translated text.
/// Format: DOMAIN_SPECIFIC_CONDITION (all caps, underscores).
/// </summary>
public static class LiliaErrorCodes
{
    // ── Generic ──────────────────────────────────────────────────────────────
    public const string InternalError          = "INTERNAL_ERROR";
    public const string ValidationFailed       = "VALIDATION_FAILED";
    public const string NotFound               = "NOT_FOUND";
    public const string Forbidden              = "FORBIDDEN";
    public const string Unauthorized           = "UNAUTHORIZED";
    public const string Conflict               = "CONFLICT";
    public const string RateLimited            = "RATE_LIMITED";

    // ── Documents ─────────────────────────────────────────────────────────────
    public const string DocumentNotFound       = "DOCUMENT_NOT_FOUND";
    public const string DocumentAccessDenied   = "DOCUMENT_ACCESS_DENIED";
    public const string DocumentTrashed        = "DOCUMENT_TRASHED";
    /// <summary>"Open in Lilia" (29 Nov 2026): no blog example has this slug.</summary>
    public const string ExampleNotFound        = "EXAMPLE_NOT_FOUND";

    // ── Blocks ───────────────────────────────────────────────────────────────
    public const string BlockNotFound          = "BLOCK_NOT_FOUND";
    public const string BlockTypeMismatch      = "BLOCK_TYPE_MISMATCH";
    public const string InvalidBlockContent    = "INVALID_BLOCK_CONTENT";

    // ── Import ───────────────────────────────────────────────────────────────
    public const string ImportFileTooLarge     = "IMPORT_FILE_TOO_LARGE";
    public const string ImportUnsupportedFormat = "IMPORT_UNSUPPORTED_FORMAT";
    public const string ImportParsingFailed    = "IMPORT_PARSING_FAILED";
    public const string ImportSessionNotFound  = "IMPORT_SESSION_NOT_FOUND";
    public const string ImportSessionFinalized = "IMPORT_SESSION_FINALIZED";
    public const string ImportBlocksUnreviewed = "IMPORT_BLOCKS_UNREVIEWED";

    // ── Export ───────────────────────────────────────────────────────────────
    public const string ExportFailed           = "EXPORT_FAILED";
    public const string ExportLatexError       = "EXPORT_LATEX_ERROR";
    public const string ExportEmptyDocument    = "EXPORT_EMPTY_DOCUMENT";

    // ── External services ─────────────────────────────────────────────────────
    public const string MathpixNotConfigured   = "MATHPIX_NOT_CONFIGURED";
    public const string MathpixAuthFailed      = "MATHPIX_AUTH_FAILED";
    public const string MathpixRateLimited     = "MATHPIX_RATE_LIMITED";
    public const string MathpixTimeout         = "MATHPIX_TIMEOUT";
    public const string MathpixProcessingFailed = "MATHPIX_PROCESSING_FAILED";
    public const string MineruUnavailable      = "MINERU_UNAVAILABLE";
    public const string MineruTimeout          = "MINERU_TIMEOUT";
    public const string StorageUploadFailed    = "STORAGE_UPLOAD_FAILED";
    public const string StorageReadFailed      = "STORAGE_READ_FAILED";
    public const string ExternalServiceError   = "EXTERNAL_SERVICE_ERROR";

    // ── Collaboration ─────────────────────────────────────────────────────────
    public const string CollaboratorNotFound   = "COLLABORATOR_NOT_FOUND";
    public const string CollaboratorAlreadyExists = "COLLABORATOR_ALREADY_EXISTS";
    public const string InvitationExpired      = "INVITATION_EXPIRED";

    // ── Bibliography ─────────────────────────────────────────────────────────
    public const string BibliographyEntryNotFound = "BIBLIOGRAPHY_ENTRY_NOT_FOUND";
    public const string DoiLookupFailed        = "DOI_LOOKUP_FAILED";
    public const string IsbnLookupFailed       = "ISBN_LOOKUP_FAILED";

    // ── Plans ─────────────────────────────────────────────────────────────────
    public const string PlanDocumentLimit      = "PLAN_DOCUMENT_LIMIT";
    public const string PlanImportLimit        = "PLAN_IMPORT_LIMIT";
    /// <summary>PDF import refused: not in the plan, this month's PDF pages used, or the site's (11 Nov 2026).</summary>
    public const string PlanPdfImport          = "PLAN_PDF_IMPORT";
    /// <summary>A Word (.docx) export refused: this month's Word exports on the plan are used (the owner, 4 Dec 2026: Free 3 a month).</summary>
    public const string PlanExportLimit        = "PLAN_EXPORT_LIMIT";
    /// <summary>A per-document cap of the plan (Free: 30 blocks, 5 equations, 3 figures and tables; launch-bot #312): since
    /// 8 Dec 2026, an edit, the check or a clean export of a document over one (imported whole, then read-only with a
    /// watermark until blocks are removed). Its message names the cap and the document's count.</summary>
    public const string PlanDocumentCap        = "PLAN_DOCUMENT_CAP";

    // ── AI ────────────────────────────────────────────────────────────────────
    public const string AiServiceUnavailable   = "AI_SERVICE_UNAVAILABLE";
    public const string AiQuotaExceeded        = "AI_QUOTA_EXCEEDED";
    /// <summary>Ask Lilia is "coming soon" (AI:ComingSoon, the connector-first launch, 10 Nov 2026).</summary>
    public const string AiComingSoon           = "AI_COMING_SOON";
}
