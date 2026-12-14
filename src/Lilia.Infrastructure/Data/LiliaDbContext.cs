using Lilia.Core.Entities;
using Lilia.Core.Entities.E2E;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Lilia.Core.Entities.Epub;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Infrastructure.Data;

public class LiliaDbContext : DbContext, IDataProtectionKeyContext
{
    public LiliaDbContext(DbContextOptions<LiliaDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<Team> Teams => Set<Team>();
    // TeamMembers DbSet removed when team_members table was
    // retired (RetireTeamMembersTable migration). GroupMembers
    // is the single source of truth now.
    public DbSet<Group> Groups => Set<Group>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<GroupMember> GroupMembers => Set<GroupMember>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<Block> Blocks => Set<Block>();
    // Lilia for Typst, PoC 1 (12 Dec 2026): a Typst document's settings and its blocks (Typst fragments).
    public DbSet<TypstDocument> TypstDocuments => Set<TypstDocument>();
    public DbSet<TypstBlock> TypstBlocks => Set<TypstBlock>();
    public DbSet<BlockGroup> BlockGroups => Set<BlockGroup>();
    public DbSet<BlockGroupMembership> BlockGroupMemberships => Set<BlockGroupMembership>();
    public DbSet<BibliographyEntry> BibliographyEntries => Set<BibliographyEntry>();
    public DbSet<Label> Labels => Set<Label>();
    public DbSet<DocumentLabel> DocumentLabels => Set<DocumentLabel>();
    public DbSet<DocumentHide> DocumentHides => Set<DocumentHide>();
    public DbSet<DocumentCollaborator> DocumentCollaborators => Set<DocumentCollaborator>();

    // Tables as their own entity — owned by an author, referenced by any number
    // of documents. See database/040_tables_entity.sql.
    public DbSet<TableEntity> Tables => Set<TableEntity>();
    public DbSet<DocumentTable> DocumentTables => Set<DocumentTable>();
    public DbSet<TableCollaborator> TableCollaborators => Set<TableCollaborator>();
    public DbSet<DocumentGroup> DocumentGroups => Set<DocumentGroup>();
    public DbSet<DocumentVersion> DocumentVersions => Set<DocumentVersion>();
    // Templates are now documents with is_template = true — no separate table
    public DbSet<Asset> Assets => Set<Asset>();
    public DbSet<UserPreferences> UserPreferences => Set<UserPreferences>();
    public DbSet<UserOnboarding> UserOnboarding => Set<UserOnboarding>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<Formula> Formulas => Set<Formula>();
    public DbSet<Snippet> Snippets => Set<Snippet>();
    public DbSet<SnippetFavorite> SnippetFavorites => Set<SnippetFavorite>();
    public DbSet<DraftBlock> DraftBlocks => Set<DraftBlock>();
    /// <summary>
    /// User-triggered diagnostic bundles from the math editor and
    /// future client surfaces. See <see cref="DiagnosticCapture"/>.
    /// </summary>
    public DbSet<DiagnosticCapture> DiagnosticCaptures => Set<DiagnosticCapture>();

    // Auth tables (Better Auth)
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Passkey> Passkeys => Set<Passkey>();
    public DbSet<Verification> Verifications => Set<Verification>();
    public DbSet<TwoFactor> TwoFactors => Set<TwoFactor>();

    // Organization & billing
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<OrganizationMember> OrganizationMembers => Set<OrganizationMember>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<Purchase> Purchases => Set<Purchase>();
    public DbSet<AiChat> AiChats => Set<AiChat>();
    public DbSet<AiConversation> AiConversations => Set<AiConversation>();
    public DbSet<AiMessage> AiMessages => Set<AiMessage>();

    // Document features
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<CommentReply> CommentReplies => Set<CommentReply>();
    public DbSet<DocumentSnapshot> DocumentSnapshots => Set<DocumentSnapshot>();
    public DbSet<ConversionAudit> ConversionAudits => Set<ConversionAudit>();
    public DbSet<SyncHistory> SyncHistories => Set<SyncHistory>();

    // Audit
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    // LaTeX compilation telemetry
    public DbSet<LaTeXCompilationEvent> LaTeXCompilationEvents => Set<LaTeXCompilationEvent>();

    // Notifications
    public DbSet<Notification> Notifications => Set<Notification>();

    // Pending invites
    public DbSet<DocumentPendingInvite> DocumentPendingInvites => Set<DocumentPendingInvite>();

    // Block Studio
    public DbSet<BlockPreview> BlockPreviews => Set<BlockPreview>();
    public DbSet<StudioSession> StudioSessions => Set<StudioSession>();

    // Feedback
    public DbSet<Feedback> Feedback => Set<Feedback>();

    // Import review
    public DbSet<ImportDefinition> ImportDefinitions => Set<ImportDefinition>();
    public DbSet<ImportReviewSession> ImportReviewSessions => Set<ImportReviewSession>();
    public DbSet<ImportBlockReview> ImportBlockReviews => Set<ImportBlockReview>();

    // Mirror realm (FT-IMP-001 stages 6 + 7) — rev_* tables coexist with
    // the legacy import_block_reviews during migration. Stage 8
    // (idempotent checkout) wires finalize against these.
    public DbSet<RevDocument> RevDocuments => Set<RevDocument>();
    public DbSet<RevBlock> RevBlocks => Set<RevBlock>();
    public DbSet<RevAsset> RevAssets => Set<RevAsset>();
    public DbSet<RevBibliographyEntry> RevBibliographyEntries => Set<RevBibliographyEntry>();
    public DbSet<ImportArchiveStats> ImportArchiveStats => Set<ImportArchiveStats>();
    public DbSet<ImportReviewCollaborator> ImportReviewCollaborators => Set<ImportReviewCollaborator>();
    public DbSet<ImportBlockComment> ImportBlockComments => Set<ImportBlockComment>();
    public DbSet<ImportReviewActivity> ImportReviewActivities => Set<ImportReviewActivity>();
    public DbSet<ImportDiagnostic> ImportDiagnostics => Set<ImportDiagnostic>();
    public DbSet<ImportStructuralFinding> ImportStructuralFindings => Set<ImportStructuralFinding>();
    public DbSet<ImportTelemetryEvent> ImportTelemetryEvents => Set<ImportTelemetryEvent>();

    // Flow editor continuous-sync telemetry — conflicts, push failures,
    // retry exhaustion, offline spans.
    public DbSet<SyncTelemetryEvent> SyncTelemetryEvents => Set<SyncTelemetryEvent>();

    // A person's journey, step by step, and its daily roll-up (30 Nov 2026; Features/Steps).
    public DbSet<UserStep> UserSteps => Set<UserStep>();
    public DbSet<UserStepDay> UserStepDays => Set<UserStepDay>();
    // The actions people took, one row each, kept 90 days (14 Dec 2026, Features/Steps/Activity).
    public DbSet<ActivityEntry> ActivityEvents => Set<ActivityEntry>();

    // Every email sent, one row each (3 Dec 2026; Services/Email/EmailLog.cs).
    public DbSet<EmailLogEntry> EmailLog => Set<EmailLogEntry>();

    public DbSet<LatexInsertionEvent> LatexInsertionEvents => Set<LatexInsertionEvent>();
    public DbSet<BlockValidation> BlockValidations => Set<BlockValidation>();
    public DbSet<BlockShape> BlockShapes => Set<BlockShape>();
    public DbSet<AdminAction> AdminActions => Set<AdminAction>();
    public DbSet<AccountMark> AccountMarks => Set<AccountMark>();
    public DbSet<TwoStepCode> TwoStepCodes => Set<TwoStepCode>();
    public DbSet<TrustedDevice> TrustedDevices => Set<TrustedDevice>();
    public DbSet<DocumentSubmission> DocumentSubmissions => Set<DocumentSubmission>();
    public DbSet<TwoStepSessionPass> TwoStepSessionPasses => Set<TwoStepSessionPass>();
    public DbSet<ConnectedAppApproval> ConnectedAppApprovals => Set<ConnectedAppApproval>();
    public DbSet<DesktopSession> DesktopSessions => Set<DesktopSession>();
    public DbSet<DesktopCode> DesktopCodes => Set<DesktopCode>();
    public DbSet<BlockShapeQueueItem> BlockShapeQueue => Set<BlockShapeQueueItem>();
    public DbSet<ChangelogEntry> ChangelogEntries => Set<ChangelogEntry>();
    public DbSet<AiRequest> AiRequests => Set<AiRequest>();

    // Entitlement / #59 — entity shells registered here; middleware + quota
    // enforcement lands in a follow-up commit once the XeLaTeX Docker deploy
    // is confirmed ACTIVE (DO supersede race, see memory).
    public DbSet<Plan> Plans => Set<Plan>();
    public DbSet<UserPlan> UserPlans => Set<UserPlan>();
    public DbSet<AiCreditLedger> AiCreditLedger => Set<AiCreditLedger>();
    public DbSet<Operation> Operations => Set<Operation>();
    public DbSet<OperationKind> OperationKinds => Set<OperationKind>();
    public DbSet<OperationCredit> OperationCredits => Set<OperationCredit>();
    public DbSet<AskCreditPack> AskCreditPacks => Set<AskCreditPack>();
    public DbSet<ProPass> ProPasses => Set<ProPass>();
    public DbSet<Promotion> Promotions => Set<Promotion>();
    public DbSet<StripeEvent> StripeEvents => Set<StripeEvent>();

    // Bulk import (21 Nov 2026): many PDFs at once, split into chunks read by Mathpix, one document per PDF.
    public DbSet<BulkImportBatch> BulkImportBatches => Set<BulkImportBatch>();
    public DbSet<BulkImportFile> BulkImportFiles => Set<BulkImportFile>();
    public DbSet<BulkImportChunk> BulkImportChunks => Set<BulkImportChunk>();
    public DbSet<BulkImportStagedBlock> BulkImportStagedBlocks => Set<BulkImportStagedBlock>();
    public DbSet<BulkImportStagedAsset> BulkImportStagedAssets => Set<BulkImportStagedAsset>();
    public DbSet<MathpixChunkCache> MathpixChunkCache => Set<MathpixChunkCache>();

    // LaTeX catalog (v1, Phase 1). The parser consults these tables at
    // import time to decide how to handle each token; unknown tokens
    // auto-insert with coverage_level='unsupported' so we accumulate
    // observability on what users throw at us. Seeded via migration.
    public DbSet<LatexPackage> LatexPackages => Set<LatexPackage>();
    public DbSet<LatexToken> LatexTokens => Set<LatexToken>();
    public DbSet<LatexDocumentClass> LatexDocumentClasses => Set<LatexDocumentClass>();
    public DbSet<LatexTokenUsage> LatexTokenUsages => Set<LatexTokenUsage>();
    public DbSet<LatexUnicodeChar> LatexUnicodeChars => Set<LatexUnicodeChar>();
    public DbSet<AiModel> AiModels => Set<AiModel>();
    public DbSet<Tool> Tools => Set<Tool>();
    public DbSet<ToolEvent> ToolEvents => Set<ToolEvent>();
    public DbSet<ToolArtifact> ToolArtifacts => Set<ToolArtifact>();

    // Typst translation catalog — parallel to the LaTeX side. Captures
    // the LaTeX → Typst translation rules we ship in TypstExportService
    // plus the known gaps that force a silent fallback to pdflatex.
    // Joined to import_telemetry_events at report time for coverage.
    public DbSet<TypstTranslationHandler> TypstTranslationHandlers => Set<TypstTranslationHandler>();
    public DbSet<TypstTranslationGap> TypstTranslationGaps => Set<TypstTranslationGap>();

    // EPUB catalog (EPUB phase 1, 20 Nov 2026): EPUB modelled in the database before the code, so import and
    // export can both read it (lilia-docs/reports/2026-11-20-epub-export-audit.md). Read only by the
    // integrity tests until phases 2 and 3. Configured in Configurations/Epub, seeded by its migration.
    public DbSet<EpubSpecVersion> EpubSpecVersions => Set<EpubSpecVersion>();
    public DbSet<EpubConstruct> EpubConstructs => Set<EpubConstruct>();
    public DbSet<EpubConstructSupport> EpubConstructSupport => Set<EpubConstructSupport>();
    public DbSet<EpubBlockMapping> EpubBlockMappings => Set<EpubBlockMapping>();
    public DbSet<EpubInlineMapping> EpubInlineMappings => Set<EpubInlineMapping>();
    public DbSet<EpubMetadataRule> EpubMetadataRules => Set<EpubMetadataRule>();
    // EPUB v2 export, piece 2 (3 Dec 2026): EPUBCheck and Ace findings recorded against the catalog's constructs.
    public DbSet<EpubConstructFinding> EpubConstructFindings => Set<EpubConstructFinding>();

    // E2E scenario database — see lilia-docs/launch-readiness/
    // 2026-05-18-e2e-scenario-db.md for the design.
    // Catalogue layer.
    public DbSet<E2EModule> E2EModules => Set<E2EModule>();
    public DbSet<E2ESurface> E2ESurfaces => Set<E2ESurface>();
    public DbSet<E2EUIElement> E2EUIElements => Set<E2EUIElement>();
    public DbSet<E2ESelectorCandidate> E2ESelectorCandidates => Set<E2ESelectorCandidate>();
    public DbSet<E2EBlockType> E2EBlockTypes => Set<E2EBlockType>();
    public DbSet<E2EBlockAction> E2EBlockActions => Set<E2EBlockAction>();
    public DbSet<E2EEntryPoint> E2EEntryPoints => Set<E2EEntryPoint>();
    // Scenario layer.
    public DbSet<E2EScenario> E2EScenarios => Set<E2EScenario>();
    public DbSet<E2EScenarioVersion> E2EScenarioVersions => Set<E2EScenarioVersion>();
    public DbSet<E2EScenarioStep> E2EScenarioSteps => Set<E2EScenarioStep>();
    public DbSet<E2ETag> E2ETags => Set<E2ETag>();
    public DbSet<E2EScenarioTag> E2EScenarioTags => Set<E2EScenarioTag>();
    public DbSet<E2EScenarioCoverageLink> E2EScenarioCoverageLinks => Set<E2EScenarioCoverageLink>();
    // Run-time layer.
    public DbSet<E2ETestRun> E2ETestRuns => Set<E2ETestRun>();
    public DbSet<E2EScenarioResult> E2EScenarioResults => Set<E2EScenarioResult>();
    public DbSet<E2EUIInteractionEvent> E2EUIInteractionEvents => Set<E2EUIInteractionEvent>();
    public DbSet<E2EScenarioHealthState> E2EScenarioHealthStates => Set<E2EScenarioHealthState>();
    public DbSet<E2EScenarioInsight> E2EScenarioInsights => Set<E2EScenarioInsight>();

    // Companion-app waitlist — collects emails from the mobile
    // read-mode banner so we can email when the native app ships.
    public DbSet<CompanionAppWaitlist> CompanionAppWaitlist => Set<CompanionAppWaitlist>();

    /// <summary>
    /// ASP.NET's data-protection key ring (21 Nov 2026), shared by every machine on this database: see
    /// <see cref="LiliaDataProtection"/>.
    /// </summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // --- Tables as their own entity (database/040_tables_entity.sql) ---
        //
        // Mapped explicitly because this context has no global snake_case
        // convention: every column that differs from its property name says so.
        modelBuilder.Entity<TableEntity>(e =>
        {
            e.ToTable("tables");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.OwnerId).HasColumnName("owner_id").IsRequired();
            e.Property(x => x.Caption).HasColumnName("caption").IsRequired();
            e.Property(x => x.Label).HasColumnName("label").IsRequired();
            e.Property(x => x.Content).HasColumnName("content").HasColumnType("jsonb").IsRequired();
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            e.Property(x => x.CopiedFrom).HasColumnName("copied_from");
            // Soft-deleted tables are gone as far as every query is concerned.
            e.HasQueryFilter(x => x.DeletedAt == null);
            e.HasIndex(x => new { x.OwnerId, x.UpdatedAt });
        });

        modelBuilder.Entity<DocumentTable>(e =>
        {
            e.ToTable("document_tables");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.DocumentId).HasColumnName("document_id");
            e.Property(x => x.TableId).HasColumnName("table_id");
            e.Property(x => x.BlockId).HasColumnName("block_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.DocumentId, x.TableId }).IsUnique();
            e.HasOne(x => x.Table).WithMany(t => t!.Documents)
                .HasForeignKey(x => x.TableId).OnDelete(DeleteBehavior.Cascade);
            e.HasQueryFilter(x => x.Table!.DeletedAt == null);
            e.HasOne(x => x.Document).WithMany()
                .HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TableCollaborator>(e =>
        {
            e.ToTable("table_collaborators");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.TableId).HasColumnName("table_id");
            e.Property(x => x.UserId).HasColumnName("user_id").IsRequired();
            e.Property(x => x.RoleId).HasColumnName("role_id");
            e.Property(x => x.InvitedBy).HasColumnName("invited_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.TableId, x.UserId }).IsUnique();
            e.HasOne(x => x.Table).WithMany(t => t!.Collaborators)
                .HasForeignKey(x => x.TableId).OnDelete(DeleteBehavior.Cascade);
            // Match the parent's soft-delete filter: a collaborator on a deleted
            // table should disappear with it, not be filtered out from under a
            // required relationship.
            e.HasQueryFilter(x => x.Table!.DeletedAt == null);
        });

        // --- LaTeX catalog ---
        modelBuilder.Entity<LatexPackage>(e =>
        {
            e.ToTable("latex_packages", t =>
            {
                t.HasCheckConstraint("ck_latex_package_coverage", "coverage_level IN ('full','partial','shimmed','none','unsupported')");
                t.HasCheckConstraint("ck_latex_package_category", "category IN ('math','graphics','bibliography','layout','language','font','cv','presentation','code','table','reference','utility')");
            });
            e.HasKey(x => x.Slug);
            e.Property(x => x.Slug).HasColumnName("slug").HasMaxLength(80);
            e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(200).IsRequired();
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(40).IsRequired();
            e.Property(x => x.CoverageLevel).HasColumnName("coverage_level").HasMaxLength(20).IsRequired();
            e.Property(x => x.CoverageNotes).HasColumnName("coverage_notes");
            // Mirrors latex_document_classes.default_engine. Nullable: most
            // packages run anywhere, and only the exceptions are worth recording.
            e.Property(x => x.RequiresEngine).HasColumnName("requires_engine").HasMaxLength(20);
            e.Property(x => x.CtanUrl).HasColumnName("ctan_url").HasMaxLength(500);
            e.Property(x => x.Version).HasColumnName("version").HasMaxLength(40);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => x.Category).HasDatabaseName("ix_latex_package_category");
            e.HasIndex(x => x.CoverageLevel).HasDatabaseName("ix_latex_package_coverage");
        });

        modelBuilder.Entity<LatexToken>(e =>
        {
            e.ToTable("latex_tokens", t =>
            {
                t.HasCheckConstraint("ck_latex_token_kind", "kind IN ('command','environment','declaration','length','counter')");
                t.HasCheckConstraint("ck_latex_token_coverage", "coverage_level IN ('full','partial','shimmed','none','unsupported')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(120).IsRequired();
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(20).IsRequired();
            e.Property(x => x.PackageSlug).HasColumnName("package_slug").HasMaxLength(80);
            e.Property(x => x.Arity).HasColumnName("arity");
            e.Property(x => x.OptionalArity).HasColumnName("optional_arity");
            e.Property(x => x.ExpectsBody).HasColumnName("expects_body").HasDefaultValue(false);
            e.Property(x => x.SemanticCategory).HasColumnName("semantic_category").HasMaxLength(40);
            e.Property(x => x.MapsToBlockType).HasColumnName("maps_to_block_type").HasMaxLength(40);
            e.Property(x => x.CoverageLevel).HasColumnName("coverage_level").HasMaxLength(20).IsRequired();
            e.Property(x => x.HandlerKind).HasColumnName("handler_kind").HasMaxLength(40);
            e.Property(x => x.Notes).HasColumnName("notes");
            e.Property(x => x.InsertTemplate).HasColumnName("insert_template");
            e.Property(x => x.AliasOf).HasColumnName("alias_of");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
            e.HasOne(x => x.Package).WithMany(p => p.Tokens).HasForeignKey(x => x.PackageSlug).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Alias).WithMany().HasForeignKey(x => x.AliasOf).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.Name, x.Kind, x.PackageSlug }).IsUnique().HasDatabaseName("ux_latex_token_name_kind_pkg");
            e.HasIndex(x => x.Name).HasDatabaseName("ix_latex_token_name");
            e.HasIndex(x => x.CoverageLevel).HasDatabaseName("ix_latex_token_coverage");
            e.HasIndex(x => x.PackageSlug).HasDatabaseName("ix_latex_token_package").HasFilter("package_slug IS NOT NULL");
        });

        modelBuilder.Entity<Tool>(e =>
        {
            e.ToTable("tools", t =>
            {
                t.HasCheckConstraint("ck_tool_input_kind", "input_kind IN ('text','grid','file')");
                t.HasCheckConstraint("ck_tool_output_kind", "output_kind IN ('source','pdf','image')");
            });
            e.HasKey(x => x.Slug);
            e.Property(x => x.Slug).HasColumnName("slug").HasMaxLength(80);
            e.Property(x => x.Title).HasColumnName("title").HasMaxLength(160).IsRequired();
            e.Property(x => x.Tagline).HasColumnName("tagline").HasMaxLength(400).IsRequired();
            e.Property(x => x.SeoDescription).HasColumnName("seo_description").HasMaxLength(400).IsRequired();
            e.Property(x => x.InputKind).HasColumnName("input_kind").HasMaxLength(16).IsRequired().HasDefaultValue("text");
            e.Property(x => x.OutputKind).HasColumnName("output_kind").HasMaxLength(16).IsRequired().HasDefaultValue("source");
            e.Property(x => x.Engine).HasColumnName("engine").HasMaxLength(40).IsRequired();
            e.Property(x => x.FreeLimitPerDay).HasColumnName("free_limit_per_day").HasDefaultValue(0);
            e.Property(x => x.FreeSizeCapBytes).HasColumnName("free_size_cap_bytes").HasDefaultValue(0);
            e.Property(x => x.CrossSellLabel).HasColumnName("cross_sell_label").HasMaxLength(80);
            e.Property(x => x.Enabled).HasColumnName("enabled").HasDefaultValue(true);
            e.Property(x => x.SortOrder).HasColumnName("sort_order").HasDefaultValue(0);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => x.Enabled).HasDatabaseName("ix_tool_enabled");
        });

        modelBuilder.Entity<ToolArtifact>(e =>
        {
            e.ToTable("tool_artifacts");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.ToolSlug).HasColumnName("tool_slug").HasMaxLength(80).IsRequired();
            e.Property(x => x.UserId).HasColumnName("user_id").HasMaxLength(200);
            e.Property(x => x.AnonId).HasColumnName("anon_id").HasMaxLength(120).IsRequired();
            e.Property(x => x.Input).HasColumnName("input").HasColumnType("jsonb");
            e.Property(x => x.Output).HasColumnName("output");
            e.Property(x => x.OutputFormat).HasColumnName("output_format").HasMaxLength(20).IsRequired();
            e.Property(x => x.OutputBytes).HasColumnName("output_bytes").HasDefaultValue(0);
            e.Property(x => x.Truncated).HasColumnName("truncated").HasDefaultValue(false);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => new { x.ToolSlug, x.CreatedAt }).HasDatabaseName("ix_tool_artifact_slug_created");
            e.HasIndex(x => x.CreatedAt).HasDatabaseName("ix_tool_artifact_created"); // TTL/prune
        });

        modelBuilder.Entity<ToolEvent>(e =>
        {
            e.ToTable("tool_events", t =>
            {
                t.HasCheckConstraint("ck_tool_event", "event IN ('view','use','result','signup','pay')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.ToolSlug).HasColumnName("tool_slug").HasMaxLength(80).IsRequired();
            e.Property(x => x.UserId).HasColumnName("user_id").HasMaxLength(200);
            e.Property(x => x.AnonId).HasColumnName("anon_id").HasMaxLength(120).IsRequired();
            e.Property(x => x.Event).HasColumnName("event").HasMaxLength(16).IsRequired();
            e.Property(x => x.Metadata).HasColumnName("metadata").HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => new { x.ToolSlug, x.AnonId, x.Event, x.CreatedAt }).HasDatabaseName("ix_tool_event_quota");
            e.HasIndex(x => new { x.ToolSlug, x.Event, x.CreatedAt }).HasDatabaseName("ix_tool_event_funnel");
        });

        modelBuilder.Entity<AiModel>(e =>
        {
            e.ToTable("ai_models", t =>
            {
                t.HasCheckConstraint("ck_ai_model_provider", "provider IN ('anthropic','openai','google')");
                t.HasCheckConstraint("ck_ai_model_membership", "min_membership IN ('free','pro','team')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasMaxLength(120);
            e.Property(x => x.Provider).HasColumnName("provider").HasMaxLength(20).IsRequired();
            e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(120).IsRequired();
            e.Property(x => x.TierLabel).HasColumnName("tier_label").HasMaxLength(20).IsRequired().HasDefaultValue("default");
            e.Property(x => x.MinMembership).HasColumnName("min_membership").HasMaxLength(20).IsRequired().HasDefaultValue("pro");
            e.Property(x => x.CreditInPerKTok).HasColumnName("credit_in_per_ktok").HasColumnType("numeric(10,4)").HasDefaultValue(0m);
            e.Property(x => x.CreditOutPerKTok).HasColumnName("credit_out_per_ktok").HasColumnType("numeric(10,4)").HasDefaultValue(0m);
            e.Property(x => x.ContextWindow).HasColumnName("context_window").HasDefaultValue(0);
            e.Property(x => x.MaxOutput).HasColumnName("max_output").HasDefaultValue(0);
            e.Property(x => x.SupportsAttachments).HasColumnName("supports_attachments").HasDefaultValue(false);
            e.Property(x => x.SupportsVision).HasColumnName("supports_vision").HasDefaultValue(false);
            e.Property(x => x.PromptCache).HasColumnName("prompt_cache").HasDefaultValue(false);
            e.Property(x => x.IsDefault).HasColumnName("is_default").HasDefaultValue(false);
            e.Property(x => x.Enabled).HasColumnName("enabled").HasDefaultValue(true);
            e.Property(x => x.SortOrder).HasColumnName("sort_order").HasDefaultValue(0);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => x.Enabled).HasDatabaseName("ix_ai_model_enabled");
            // At most one default model.
            e.HasIndex(x => x.IsDefault).IsUnique().HasFilter("is_default").HasDatabaseName("ux_ai_model_default");
        });

        modelBuilder.Entity<LatexUnicodeChar>(e =>
        {
            e.ToTable("latex_unicode_map", t =>
            {
                t.HasCheckConstraint("ck_latex_unicode_mode", "mode IN ('math','text','either')");
                t.HasCheckConstraint("ck_latex_unicode_coverage", "coverage_level IN ('full','shimmed','none')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Codepoint).HasColumnName("codepoint").IsRequired();
            e.Property(x => x.Character).HasColumnName("character").HasMaxLength(8).IsRequired();
            e.Property(x => x.Replacement).HasColumnName("replacement").HasMaxLength(200).IsRequired();
            e.Property(x => x.Mode).HasColumnName("mode").HasMaxLength(16).IsRequired().HasDefaultValue("math");
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(32).IsRequired().HasDefaultValue("other");
            e.Property(x => x.PackageSlug).HasColumnName("package_slug").HasMaxLength(80);
            e.Property(x => x.CoverageLevel).HasColumnName("coverage_level").HasMaxLength(16).IsRequired().HasDefaultValue("full");
            e.Property(x => x.Notes).HasColumnName("notes");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => x.Codepoint).IsUnique().HasDatabaseName("ux_latex_unicode_codepoint");
            e.HasIndex(x => x.Category).HasDatabaseName("ix_latex_unicode_category");
        });

        modelBuilder.Entity<LatexDocumentClass>(e =>
        {
            e.ToTable("latex_document_classes", t =>
            {
                t.HasCheckConstraint("ck_latex_class_category", "category IN ('cv','article','report','book','presentation','letter','memoir','other')");
                t.HasCheckConstraint("ck_latex_class_coverage", "coverage_level IN ('full','partial','shimmed','none','unsupported')");
                t.HasCheckConstraint("ck_latex_class_engine", "default_engine IS NULL OR default_engine IN ('pdflatex','xelatex','lualatex')");
            });
            e.HasKey(x => x.Slug);
            e.Property(x => x.Slug).HasColumnName("slug").HasMaxLength(80);
            e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(200).IsRequired();
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(40).IsRequired();
            e.Property(x => x.CoverageLevel).HasColumnName("coverage_level").HasMaxLength(20).IsRequired();
            e.Property(x => x.DefaultEngine).HasColumnName("default_engine").HasMaxLength(20);
            e.Property(x => x.RequiredPackages).HasColumnName("required_packages").HasColumnType("jsonb");
            e.Property(x => x.ShimName).HasColumnName("shim_name").HasMaxLength(80);
            e.Property(x => x.AllowedBlocks).HasColumnName("allowed_blocks").HasColumnType("jsonb");
            e.Property(x => x.Notes).HasColumnName("notes");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => x.Category).HasDatabaseName("ix_latex_class_category");
        });

        modelBuilder.Entity<LatexTokenUsage>(e =>
        {
            e.ToTable("latex_token_usage");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.TokenId).HasColumnName("token_id");
            e.Property(x => x.SessionId).HasColumnName("session_id");
            e.Property(x => x.Count).HasColumnName("count").HasDefaultValue(1);
            e.Property(x => x.FirstSeenAt).HasColumnName("first_seen_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.LastSeenAt).HasColumnName("last_seen_at").HasDefaultValueSql("NOW()");
            e.HasOne(x => x.Token).WithMany().HasForeignKey(x => x.TokenId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Session).WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.TokenId, x.SessionId }).IsUnique().HasDatabaseName("ux_latex_token_usage_token_session");
            e.HasIndex(x => x.SessionId).HasDatabaseName("ix_latex_token_usage_session");
            e.HasIndex(x => x.LastSeenAt).HasDatabaseName("ix_latex_token_usage_last_seen");
        });

        // --- Typst translation catalog ---
        modelBuilder.Entity<TypstTranslationHandler>(e =>
        {
            e.ToTable("typst_translation_handlers", t =>
            {
                t.HasCheckConstraint("ck_typst_handler_status",
                    "status IN ('active','deprecated','planned')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.HandlerKey).HasColumnName("handler_key").HasMaxLength(80).IsRequired();
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(40).IsRequired();
            e.Property(x => x.SourcePattern).HasColumnName("source_pattern").IsRequired();
            e.Property(x => x.TypstEmit).HasColumnName("typst_emit").IsRequired();
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(20).IsRequired().HasDefaultValue("active");
            e.Property(x => x.ShippedAt).HasColumnName("shipped_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.ShippedIn).HasColumnName("shipped_in").HasMaxLength(40);
            e.Property(x => x.Notes).HasColumnName("notes");
            e.HasIndex(x => x.HandlerKey).IsUnique().HasDatabaseName("ux_typst_handler_key");
            e.HasIndex(x => new { x.Category, x.Status }).HasDatabaseName("ix_typst_handler_category_status");
        });

        modelBuilder.Entity<TypstTranslationGap>(e =>
        {
            e.ToTable("typst_translation_gaps", t =>
            {
                t.HasCheckConstraint("ck_typst_gap_mitigation",
                    "mitigation_status IN ('none','workaround','scheduled','shipped')");
                t.HasCheckConstraint("ck_typst_gap_severity",
                    "blocking_severity IN ('info','warn','error')");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.GapKey).HasColumnName("gap_key").HasMaxLength(80).IsRequired();
            e.Property(x => x.Category).HasColumnName("category").HasMaxLength(40).IsRequired();
            e.Property(x => x.SamplePattern).HasColumnName("sample_pattern").IsRequired();
            e.Property(x => x.TypstErrorShape).HasColumnName("typst_error_shape").HasMaxLength(120);
            e.Property(x => x.MitigationStatus).HasColumnName("mitigation_status").HasMaxLength(20).IsRequired().HasDefaultValue("none");
            e.Property(x => x.BlockingSeverity).HasColumnName("blocking_severity").HasMaxLength(20).IsRequired().HasDefaultValue("info");
            e.Property(x => x.Notes).HasColumnName("notes");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.HasIndex(x => x.GapKey).IsUnique().HasDatabaseName("ux_typst_gap_key");
            e.HasIndex(x => new { x.MitigationStatus, x.BlockingSeverity }).HasDatabaseName("ix_typst_gap_mitigation_severity");
        });

        // --- Block grouping primitive (LILIA-136) ---
        // M:N between blocks and named groups, scoped to a document and a
        // single "dimension". First dimension is "layout" (multi-column
        // regions). Designed to host other dimensions later (review tags,
        // counter scopes, style presets, source attribution) without
        // schema churn — they all live in the same two tables.
        modelBuilder.Entity<BlockGroup>(e =>
        {
            e.ToTable("block_groups");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.DocumentId).HasColumnName("document_id").IsRequired();
            e.Property(x => x.Dimension).HasColumnName("dimension").HasMaxLength(40).IsRequired();
            e.Property(x => x.Attributes).HasColumnName("attributes").HasColumnType("jsonb").IsRequired();
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(200);
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("NOW()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("NOW()");

            e.HasOne(x => x.Document)
                .WithMany()
                .HasForeignKey(x => x.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.DocumentId).HasDatabaseName("ix_block_group_document");
            e.HasIndex(x => new { x.DocumentId, x.Dimension })
                .HasDatabaseName("ix_block_group_document_dimension");
        });

        modelBuilder.Entity<BlockGroupMembership>(e =>
        {
            e.ToTable("block_group_memberships");
            // Composite key — a block can be in a given group at most once.
            // The "one-group-per-dimension-per-block" rule is enforced at
            // the service layer (cheaper than a trigger; race window is
            // tolerable for a single-writer editor).
            e.HasKey(x => new { x.BlockId, x.GroupId });
            e.Property(x => x.BlockId).HasColumnName("block_id");
            e.Property(x => x.GroupId).HasColumnName("group_id");

            e.HasOne(x => x.Block)
                .WithMany()
                .HasForeignKey(x => x.BlockId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Group)
                .WithMany(g => g.Memberships)
                .HasForeignKey(x => x.GroupId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.BlockId).HasDatabaseName("ix_block_group_member_block");
            e.HasIndex(x => x.GroupId).HasDatabaseName("ix_block_group_member_group");
        });

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(LiliaDbContext).Assembly);
    }
}
