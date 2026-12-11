using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Entities;
using Lilia.Core.Interfaces;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Lilia.Core.Blocks;
using Lilia.Engines;
using Lilia.Engines.Publishers;
using Lilia.Engines.Themes;

namespace Lilia.Api.Services;

public class LaTeXExportService : ILaTeXExportService
{
    private readonly LiliaDbContext _context;
    private readonly IStorageService _storageService;
    private readonly ILogger<LaTeXExportService> _logger;
    private readonly Lilia.Import.Services.IImportTelemetrySink _telemetry;
    private readonly ILaTeXRenderService? _renderService;

    public LaTeXExportService(
        LiliaDbContext context,
        IStorageService storageService,
        ILogger<LaTeXExportService> logger,
        Lilia.Import.Services.IImportTelemetrySink? telemetry = null,
        ILaTeXRenderService? renderService = null)
    {
        _context = context;
        _storageService = storageService;
        _logger = logger;
        _telemetry = telemetry ?? new Lilia.Import.Services.NoopImportTelemetrySink();
        _renderService = renderService;
    }

    private const string ArxivReadmeNote =
        "\n\n--- arXiv submission ---\n" +
        "This project is arXiv-ready: a precompiled main.bbl is included, so it\n" +
        "compiles with pdflatex alone (no BibTeX run needed):\n\n" +
        "  pdflatex main.tex\n" +
        "  pdflatex main.tex\n\n" +
        "references.bib is kept for reference. Builds on a recent TeX Live; all\n" +
        "packages are standard CTAN. If you change the bibliography, re-run the\n" +
        "full pdflatex -> bibtex -> pdflatex -> pdflatex cycle to refresh main.bbl.\n";

    /// <summary>
    /// The export's class choice (<see cref="LaTeXExportOptions.ClassOverride"/>), set on the
    /// in-memory document so every part of the preamble and the heading map agree on it. Callers
    /// that pass an override pass an untracked document; nothing here is saved.
    /// </summary>
    private static void UseClassForThisExport(Document doc, LaTeXExportOptions options)
    {
        if (LaTeXPreambleBuilder.IsSafeClass(options.ClassOverride))
            doc.LatexDocumentClass = options.ClassOverride!.Trim();
    }

    /// <summary>
    /// Test-only entry point that bypasses the DB. Generates the
    /// single-file LaTeX source from in-memory document + blocks. Used
    /// by LatexRoundtripTests to verify parse → blocks → export →
    /// re-parse preserves block structure across the corpus.
    /// </summary>
    public string BuildSingleFileLatex(
        Document doc,
        List<Block> blocks,
        List<BibliographyEntry> bibEntries,
        LaTeXExportOptions options)
    {
        UseClassForThisExport(doc, options);
        bibEntries = WithTextEntries(blocks, bibEntries);
        var files = ApplyCitationBackend(GenerateSingleFile(doc, blocks, bibEntries, options), options);
        var main = files.First(f => f.Path == "main.tex").Content;
        if (LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass) is var cls && PublisherClasses.Is(cls))
            main = PublisherClasses.Finish(main, cls);
        else
            // The .tex download (ExportController) comes through here too: emoji drawn as in GenerateProject (WithEmoji).
            main = EmojiLatex.Apply(main, EmojiLatex.Installed, EmojiLatex.SharedListMapped);
        var bib = files.FirstOrDefault(f => f.Path == "references.bib")?.Content;
        return bib is null ? main : WithBibInside(main, bib);
    }

    /// <summary>
    /// The one-file .tex carries its references.bib (MCP-89): it ended with \bibliography{references}
    /// and shipped no .bib, so every citation printed [?]. filecontents* writes the file on the first
    /// run, before \documentclass; BibTeX (or Overleaf, latexmk) then reads it as from the zip.
    /// </summary>
    internal static string WithBibInside(string main, string bib)
    {
        // A line that would end the environment early is the only thing that can't pass through.
        var safe = System.Text.RegularExpressions.Regex.Replace(bib, @"\\end\{filecontents\*?\}", "");
        var block = "% The bibliography, written to references.bib when this file is compiled.\n"
            + "\\begin{filecontents*}[overwrite]{references.bib}\n" + safe.TrimEnd() + "\n\\end{filecontents*}\n";
        var at = main.IndexOf("\\documentclass", StringComparison.Ordinal);
        if (at < 0) return block + main;
        var lineStart = main.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
        return main[..lineStart] + block + main[lineStart..];
    }

    /// <summary>
    /// The main.tex and references.bib a submission of this document would hold now (one file, the
    /// publisher's class): what the LaTeX diff compares with a kept submission.
    /// </summary>
    public (string MainTex, string? ReferencesBib) SubmissionSource(Document doc, List<Block> blocks, List<BibliographyEntry> bibEntries)
    {
        var options = new LaTeXExportOptions { Structure = "single", Submission = true };
        UseClassForThisExport(doc, options);
        var files = GenerateProject(doc, blocks, bibEntries, options);
        return (files.First(f => f.Path == "main.tex").Content, files.FirstOrDefault(f => f.Path == "references.bib")?.Content);
    }

    /// <summary>
    /// The document's figure images written under <paramref name="dir"/>/figures (the marked-up PDF's compile),
    /// under both names: a submission's (fig1.png) and the draft's, which submissions kept before 26 Oct use.
    /// </summary>
    public async Task WriteFiguresAsync(List<Block> blocks, string dir)
    {
        var figureNames = FigureFile.SubmissionNames(blocks.OrderBy(b => b.SortOrder));
        foreach (var (path, bytes) in await CollectImagesAsync(blocks, strict: false))
        {
            var name = path["figures/".Length..];
            foreach (var file in figureNames.TryGetValue(name, out var to) ? new[] { name, to } : [name])
            {
                // Inside figures/ or not at all: a name from the author's text could climb out (Zayd's review of #665).
                if (FigureFile.ContainedPath(Path.Combine(dir, "figures"), file) is not { } full)
                {
                    _logger.LogWarning("Figure path {File} would leave the figures folder: not written", file);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllBytesAsync(full, bytes);
            }
        }
    }

    /// <summary>
    /// A zip entry name that unpacks inside the project folder: relative, no drive, no backslash, no empty, "." or ".."
    /// segment (zip slip; Zayd's review of #665). Any other character is allowed: a project's own files may have spaces.
    /// </summary>
    internal static bool SafeZipEntry(string path) =>
        !string.IsNullOrWhiteSpace(path) && !Path.IsPathRooted(path) && !path.Contains(':') && !path.Contains('\\')
        && path.Split('/').All(s => s.Length > 0 && s != "." && s != "..");

    /// <summary>The folder of a TAPS ZIP that holds the source (ACM).</summary>
    public const string TapsSourceFolder = "source";

    /// <summary>
    /// TAPS's name for the ZIP, <c>&lt;Proceeding Acronym&gt;-&lt;Paper ID&gt;.zip</c>, from what the author
    /// typed (as TAPS's dashboard shows them), or null when either is missing. Kept to letters, digits,
    /// and <c>' _ -</c>, so it is a safe file name.
    /// </summary>
    public static string? TapsZipName(string? acronym, string? paperId)
    {
        static string Clean(string? s) => System.Text.RegularExpressions.Regex.Replace((s ?? "").Trim(), @"[^A-Za-z0-9'_-]+", "");
        var a = Clean(acronym);
        var p = Clean(paperId);
        return a.Length == 0 || p.Length == 0 ? null : $"{a}-{p}.zip";
    }

    public async Task<Stream> ExportToZipAsync(Guid documentId, LaTeXExportOptions options)
    {
        // Untracked: an export only reads, and a class override must never be saved.
        var doc = await _context.Documents
            .AsNoTracking()
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == documentId);

        if (doc == null)
            throw new ArgumentException("Document not found");
        UseClassForThisExport(doc, options);

        var blocks = doc.Blocks.ToList();
        var bibEntries = doc.BibliographyEntries?.ToList() ?? new List<BibliographyEntry>();

        // A submission is one main.tex (publishers' systems take one file), with the .bbl.
        if (options.Submission)
        {
            options.Structure = "single";
            options.Arxiv = true;
        }

        // A submission's figures are real files or the export stops: a framed "Missing figure" is
        // fine in a draft, never in what a publisher receives (publisher templates step 6).
        var images = options.IncludeImages
            ? await CollectImagesAsync(blocks, strict: options.Submission)
            : [];
        if (options.Submission)
        {
            var figureNames = FigureFile.SubmissionNames(blocks.OrderBy(b => b.SortOrder));
            images = images.Select(i => figureNames.TryGetValue(i.Path["figures/".Length..], out var to) ? ($"figures/{to}", i.Bytes) : i).ToList();
        }

        var projectFiles = GenerateProject(doc, blocks, bibEntries, options);

        // arXiv-ready: compile the project (pdflatex pass 1 → BibTeX) and bundle
        // the resulting main.bbl, so the submission compiles with pdflatex alone
        // (arXiv's safest path) without re-running BibTeX. Falls back gracefully
        // to references.bib-only if compilation is unavailable or fails.
        // arXiv .bbl is BibTeX-based — only meaningful for the natbib backend.
        // biblatex uses Biber (different .bbl + limited arXiv support), so skip.
        if (options.Arxiv && !IsBiblatex(options) && bibEntries.Count > 0 && _renderService != null)
        {
            var texFiles = projectFiles
                .Where(f => f.Path.EndsWith(".tex") || f.Path.EndsWith(".bib") || f.Path.EndsWith(".bst") || f.Path.EndsWith(".sty"))
                .Select(f => (f.Path, f.Content))
                .ToList();
            var bbl = await _renderService.GenerateBblAsync(texFiles);
            if (!string.IsNullOrWhiteSpace(bbl))
            {
                projectFiles.Add(new ProjectFile("main.bbl", bbl));
                _logger.LogInformation("[Export] arXiv-ready: bundled main.bbl ({Len} chars) for document {DocId}", bbl.Length, documentId);
            }
            else
            {
                _logger.LogWarning("[Export] arXiv-ready requested but .bbl generation failed for document {DocId}; shipping references.bib only", documentId);
            }

            // Append an arXiv-readiness note to the README.
            var ri = projectFiles.FindIndex(f => f.Path == "README.txt");
            if (ri >= 0)
                projectFiles[ri] = new ProjectFile("README.txt", projectFiles[ri].Content + ArxivReadmeNote);
        }

        var entries = projectFiles.Select(f => (f.Path, Bytes: Encoding.UTF8.GetBytes(f.Content))).ToList();
        entries.AddRange(images);

        if (options.Submission)
        {
            // Only what compiling needs: no README. The publisher's .bst rides along (from TeX Live,
            // unchanged: NFR-6), and the manifest says what this is, with every file's checksum.
            entries.RemoveAll(e => e.Path == "README.txt");
            var bst = PublisherProfiles.BibliographyStyleFor(doc.PublisherProfile, LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass));
            if (bibEntries.Count > 0 && bst is not null && PublisherClasses.MayShipStyle(bst) && await PublisherStyleFileAsync(bst) is { } bstBytes)
                entries.Add(($"{bst}.bst", bstBytes));
            var main = projectFiles.First(f => f.Path == "main.tex").Content;
            var cls = LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass);
            var installed = PublisherClasses.Is(cls) ? await PublisherClassVersions.InstalledAsync(PublisherClasses.Canonical(cls)!) : null;
            var compliance = PublisherCompliance.Check(doc, blocks, main, installed);
            entries.Add((SubmissionManifest.FileName, SubmissionManifest.Build(doc, cls, entries, compliance, installedClassVersion: installed)));

            // What was sent, kept for the LaTeX diff and the marked-up PDF (never changed afterwards).
            if (options.SubmittedBy is { Length: > 0 } who && _context is not null)
            {
                _context.DocumentSubmissions.Add(new DocumentSubmission
                {
                    Id = Guid.NewGuid(),
                    DocumentId = doc.Id,
                    CreatedBy = who,
                    CreatedAt = DateTime.UtcNow,
                    Profile = doc.PublisherProfile,
                    ClassVersion = installed,
                    MainTex = main,
                    ReferencesBib = projectFiles.FirstOrDefault(f => f.Path == "references.bib")?.Content,
                    MainTexSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(main))),
                });
                await _context.SaveChangesAsync();
            }

            // ACM's TAPS takes a ZIP whose source/ folder holds everything compiling needs ("LaTeX Best
            // Practices": source/ mandatory, pdf/ and supplements/ optional). The manifest goes in with it.
            if (PublisherClasses.Canonical(LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass)) == "acmart")
                entries = entries.Select(e => ($"{TapsSourceFolder}/{e.Path}", e.Bytes)).ToList();
        }

        // Build ZIP
        var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in entries)
            {
                // No entry that would unpack outside the project folder (zip slip): figure paths come from the author's
                // text (Zayd's review of #665).
                if (!SafeZipEntry(path))
                {
                    _logger.LogWarning("Zip entry {Path} would unpack outside the project: left out", path);
                    continue;
                }
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                using var entryStream = entry.Open();
                await entryStream.WriteAsync(bytes);
            }
        }

        ms.Position = 0;
        return ms;
    }

    // A publisher's .bst as TeX Live ships it, read once per process.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]?> _styleFiles = new();

    private static async Task<byte[]?> PublisherStyleFileAsync(string style)
    {
        if (_styleFiles.TryGetValue(style, out var kept)) return kept;
        byte[]? bytes = null;
        var dir = Path.Combine(Path.GetTempPath(), $"lilia-kpse-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var (exit, stdout, _) = await Lilia.Engines.TexSafety.TexProcessRunner.RunAsync("kpsewhich", $"{style}.bst", dir, 20);
            var path = stdout.Trim();
            if (exit == 0 && path.EndsWith($"{style}.bst", StringComparison.Ordinal) && File.Exists(path))
                bytes = await File.ReadAllBytesAsync(path);
        }
        catch { /* no TeX here: the .bbl still lets the project compile */ }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
        return _styleFiles[style] = bytes;
    }

    private List<ProjectFile> GenerateProject(
        Document doc,
        List<Block> blocks,
        List<BibliographyEntry> bibEntries,
        LaTeXExportOptions options)
    {
        bibEntries = WithTextEntries(blocks, bibEntries);
        var files = options.Structure switch
        {
            "multi" when options.MultiFileLayout == "overleaf" =>
                GenerateMultiFileOverleaf(doc, blocks, bibEntries, options),
            "multi" =>
                GenerateMultiFileFlat(doc, blocks, bibEntries, options),
            _ =>
                GenerateSingleFile(doc, blocks, bibEntries, options)
        };
        // A themed project carries its package (lilia-theme.sty, or a deck's beamertheme….sty), so
        // it compiles as downloaded (Overleaf included).
        var themeFiles = files.Where(f => f.Path.EndsWith(".tex", StringComparison.Ordinal))
            .SelectMany(f => ThemeCatalog.FilesUsedBy(f.Content))
            .DistinctBy(f => f.FileName)
            .ToList();
        foreach (var (name, source) in themeFiles)
            files.Add(new ProjectFile(name, source));
        // A publisher's project is plain LaTeX: no Lilia table hooks (NFR-3), and only the packages its
        // publisher accepts, judged by the whole project's use (the body may be in other files).
        if (LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass) is var publisherClass && PublisherClasses.Is(publisherClass))
        {
            var everything = string.Join("\n", files.Where(f => f.Path.EndsWith(".tex", StringComparison.Ordinal)).Select(f => f.Content));
            files = files.Select(f => f.Path.EndsWith(".tex", StringComparison.Ordinal) ? f with { Content = PublisherClasses.Finish(f.Content, publisherClass, everything) } : f).ToList();
        }
        // Emoji are drawn by twemojis, as in Lilia's own PDF (API #577), so the project compiles as downloaded (Overleaf
        // has the package): a raw 🚀 stopped pdflatex there (16 Nov 2026). Not in a publisher's project, which loads only
        // the packages its publisher accepts.
        else
            files = WithEmoji(files);
        // A submission's figure files are named by their number (fig1.png), as publishers ask; the
        // images are written under the same names (ExportToZipAsync, WriteFiguresAsync).
        if (options.Submission && FigureFile.SubmissionNames(blocks.OrderBy(b => b.SortOrder)) is { Count: > 0 } figureNames)
            files = files.Select(f => f.Path.EndsWith(".tex", StringComparison.Ordinal) ? f with { Content = FigureFile.Rename(f.Content, figureNames) } : f).ToList();
        return ApplyCitationBackend(files, options);
    }

    // The class the headings print for: in a class with \chapter a level-1 heading is a chapter
    // (HeadingCommands). Set once per export; the service is scoped, one document at a time.
    private string _headingClass = "article";

    // Whether a long table may be a longtable: not in a multi-column document, where longtable
    // is a hard error (RenderService.SupportsLongtable). Set with the heading class.
    private bool _longtableAllowed = true;

    // The check emitter, which renders every body block of the export too (BlocksToLatex), and
    // the document being exported, set with the heading class.
    private readonly RenderService _check = new(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<RenderService>.Instance);
    private Document? _doc;

    // The accessible PDF's export (LaTeXExportOptions.Tagged): figures carry their alt text.
    private bool _tagged;

    /// <summary>
    /// In an Arabic or Hebrew document, the keys of the Latin-script references, which are set left to right
    /// (DocumentLanguage.RtlLatinReferences; 18 Nov 2026, launch-bot #154). Empty otherwise.
    /// </summary>
    private static string LatinReferencesLine(Document doc, List<BibliographyEntry> bibEntries) =>
        DocumentLanguage.PlanFor(doc, BuildImportedPackageLines(doc), LatexEngine.Pdflatex, false).Spec is { Rtl: true }
            ? DocumentLanguage.LatinReferencesLine(bibEntries.Select(e => (e.CiteKey, DocumentLanguage.ReferenceText(e))))
            : "";

    /// <summary>
    /// References written as text in a bibliography block (<c>@cite[key] Author - Title</c>), as
    /// <c>@misc</c> entries in the .bib beside the document's own. The check printed them; the
    /// export printed nothing and every citation of them was [?] (MCP-04, run 2's MCP-76).
    /// </summary>
    internal static List<BibliographyEntry> WithTextEntries(IEnumerable<Block> blocks, List<BibliographyEntry> bibEntries)
    {
        var known = bibEntries.Select(e => e.CiteKey).ToHashSet(StringComparer.Ordinal);
        var list = blocks.ToList();
        // BibTeX written in the block (MCP-81), then references written as text.
        var bibtex = BibliographyBlocks.BibTeX(list).Where(e => known.Add(e.CiteKey)).ToList();
        var extra = bibtex.Concat(BibliographyBlocks.Text(list)
            .Where(e => known.Add(e.Key))
            .Select(e => new BibliographyEntry
            {
                CiteKey = e.Key,
                EntryType = "misc",
                Data = JsonDocument.Parse(JsonSerializer.Serialize(new { note = e.Text })),
            }))
            .ToList();
        return extra.Count == 0 ? bibEntries : bibEntries.Concat(extra).ToList();
    }

    private void UseHeadingClass(Document doc, LaTeXExportOptions options)
    {
        _doc = doc;
        _headingClass = LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass);
        _longtableAllowed = RenderService.SupportsLongtable(doc);
        _tagged = options.Tagged;
        _teaser = Lilia.Engines.Publishers.TeaserFigure.For(_headingClass, doc.Blocks);
    }

    /// <summary>acmart's teaser, written before \maketitle by the front matter and not in the body (launch-bot #242).</summary>
    private Block? _teaser;

    // ── Single-file structure ──────────────────────────────────────────

    private List<ProjectFile> GenerateSingleFile(
        Document doc,
        List<Block> blocks,
        List<BibliographyEntry> bibEntries,
        LaTeXExportOptions options)
    {
        UseHeadingClass(doc, options);
        var files = new List<ProjectFile>();
        var sb = new StringBuilder();
        var usesNatbib = DocumentUsesNatbib(blocks);

        // The body's blocks, worked out before the preamble: the theme line's Index pins are
        // numbered by the headings the body will actually contain.
        // A book with front matter keeps its abstract in the body, among the front matter (MCP-91).
        var abstractInBody = RenderService.UsesBookDivisions(doc, blocks);
        var mainBlocks = BodyBlocks(doc.Title, blocks, abstractInBody);

        // Preamble embedded in main.tex
        sb.AppendLine(BuildDocumentClassDirective(doc, options));
        sb.AppendLine();
        sb.Append(GeneratePackageLines(doc, options, usesNatbib, mainBlocks));
        sb.AppendLine();

        // Document info, \begin{document}, the title and the abstract (Lilia's, or a publisher class's).
        var abstractBlock = abstractInBody ? null : LeadAbstract(blocks);
        AppendFrontMatter(sb, doc, blocks, options, abstractBlock, inputAbstract: false);

        // Main content — strip a duplicate-title leading heading. LaTeX
        // imports often promote \title{X} into a top-level heading
        // block whose text matches doc.Title; combined with \maketitle
        // above, the user sees the title twice.
        // Balanced-columns body wrapper (multicol). Empty for non-balanced
        // docs — the twocolumn class option handles those upstream.
        var bodyOpener = LaTeXPreambleBuilder.BuildBodyOpener(doc);
        var bodyCloser = LaTeXPreambleBuilder.BuildBodyCloser(doc);
        if (!string.IsNullOrEmpty(bodyOpener))
        {
            sb.AppendLine(bodyOpener);
            sb.AppendLine();
        }
        sb.AppendLine(BlocksToLatex(mainBlocks));
        if (!string.IsNullOrEmpty(bodyCloser))
        {
            sb.AppendLine();
            sb.AppendLine(bodyCloser);
        }

        // Bibliography
        if (bibEntries.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("% Bibliography");
            sb.Append(LatinReferencesLine(doc, bibEntries));
            sb.AppendLine($@"\bibliographystyle{{{PublisherProfiles.BibliographyStyleFor(doc.PublisherProfile, LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass)) ?? BibStyleName(options.BibliographyStyle, usesNatbib)}}}");
            sb.AppendLine(@"\bibliography{references}");
        }

        sb.AppendLine();
        sb.AppendLine(@"\end{document}");

        files.Add(new ProjectFile("main.tex", sb.ToString()));

        if (bibEntries.Count > 0)
            files.Add(new ProjectFile("references.bib", GenerateBibTeXFile(bibEntries)));

        files.Add(new ProjectFile("README.txt", GenerateReadme(doc.Title, hasBibliography: bibEntries.Count > 0, preambleLatex: sb.ToString())));

        return files;
    }

    // ── Multi-file flat structure ──────────────────────────────────────

    private List<ProjectFile> GenerateMultiFileFlat(
        Document doc,
        List<Block> blocks,
        List<BibliographyEntry> bibEntries,
        LaTeXExportOptions options)
    {
        UseHeadingClass(doc, options);
        var files = new List<ProjectFile>();
        var chapters = GroupBlocksByHeading(blocks);
        var chapterFilenames = new List<string>();

        for (var i = 0; i < chapters.Count; i++)
        {
            var filename = $"chapter-{(i + 1).ToString().PadLeft(2, '0')}.tex";
            var content = BlocksToLatex(chapters[i]);
            files.Add(new ProjectFile($"chapters/{filename}", content));
            chapterFilenames.Add(filename);
        }

        // main.tex
        var main = new StringBuilder();
        var usesNatbib = DocumentUsesNatbib(blocks);
        main.AppendLine(BuildDocumentClassDirective(doc, options));
        main.AppendLine();
        main.AppendLine("% Include preamble");
        main.AppendLine(@"\input{preamble}");
        main.AppendLine();
        var abstractBlock = LeadAbstract(blocks);
        AppendFrontMatter(main, doc, blocks, options, abstractBlock, inputAbstract: false);

        // Table of contents for reports/books (never in a publisher class: the venue decides)
        if (options.DocumentClass != "article" && !IsPublisher(doc, options))
        {
            main.AppendLine(@"\tableofcontents");
            main.AppendLine(@"\newpage");
            main.AppendLine();
        }

        // Include chapters
        main.AppendLine("% Chapters");
        foreach (var filename in chapterFilenames)
        {
            var name = filename.Replace(".tex", "");
            main.AppendLine($@"\input{{chapters/{name}}}");
        }

        if (bibEntries.Count > 0)
        {
            main.AppendLine();
            main.AppendLine("% Bibliography");
            main.Append(LatinReferencesLine(doc, bibEntries));
            main.AppendLine($@"\bibliographystyle{{{PublisherProfiles.BibliographyStyleFor(doc.PublisherProfile, LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass)) ?? BibStyleName(options.BibliographyStyle, usesNatbib)}}}");
            main.AppendLine(@"\bibliography{references}");
        }

        main.AppendLine();
        main.AppendLine(@"\end{document}");

        files.Add(new ProjectFile("main.tex", main.ToString()));
        files.Add(new ProjectFile("preamble.tex", GeneratePreambleFile(doc, options, usesNatbib, blocks)));

        if (bibEntries.Count > 0)
            files.Add(new ProjectFile("references.bib", GenerateBibTeXFile(bibEntries)));

        files.Add(new ProjectFile("README.txt", GenerateReadme(doc.Title, true, hasBibliography: bibEntries.Count > 0, preambleLatex: PreambleOf(files))));

        return files;
    }

    // ── Multi-file Overleaf structure ──────────────────────────────────

    private List<ProjectFile> GenerateMultiFileOverleaf(
        Document doc,
        List<Block> blocks,
        List<BibliographyEntry> bibEntries,
        LaTeXExportOptions options)
    {
        UseHeadingClass(doc, options);
        var files = new List<ProjectFile>();
        var chapters = GroupBlocksByHeading(blocks);
        var chapterInputPaths = new List<string>();

        // Abstract as frontmatter
        var abstractBlock = LeadAbstract(blocks);
        if (abstractBlock != null)
        {
            var text = GetContentText(abstractBlock);
            var abstractContent = string.Join("\n", new[]
            {
                @"\begin{abstract}",
                FormatInlineContent(text),
                @"\end{abstract}"
            });
            files.Add(new ProjectFile("frontmatter/abstract.tex", abstractContent));
        }

        // Per-chapter directories
        for (var i = 0; i < chapters.Count; i++)
        {
            var dirName = $"chap{i + 1}";
            var content = BlocksToLatex(chapters[i]);
            files.Add(new ProjectFile($"{dirName}/chapter.tex", content));
            chapterInputPaths.Add($"{dirName}/chapter");
        }

        // main.tex
        var main = new StringBuilder();
        var usesNatbib = DocumentUsesNatbib(blocks);
        main.AppendLine(BuildDocumentClassDirective(doc, options));
        main.AppendLine();
        main.AppendLine("% Include preamble");
        main.AppendLine(@"\input{preamble}");
        main.AppendLine();
        AppendFrontMatter(main, doc, blocks, options, abstractBlock, inputAbstract: true);

        if (options.DocumentClass != "article" && !IsPublisher(doc, options))
        {
            main.AppendLine(@"\tableofcontents");
            main.AppendLine(@"\newpage");
            main.AppendLine();
        }

        main.AppendLine("% Chapters");
        foreach (var inputPath in chapterInputPaths)
        {
            main.AppendLine($@"\input{{{inputPath}}}");
        }

        if (bibEntries.Count > 0)
        {
            main.AppendLine();
            main.AppendLine("% Bibliography");
            main.Append(LatinReferencesLine(doc, bibEntries));
            main.AppendLine($@"\bibliographystyle{{{PublisherProfiles.BibliographyStyleFor(doc.PublisherProfile, LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass)) ?? BibStyleName(options.BibliographyStyle, usesNatbib)}}}");
            main.AppendLine(@"\bibliography{references}");
        }

        main.AppendLine();
        main.AppendLine(@"\end{document}");

        files.Add(new ProjectFile("main.tex", main.ToString()));
        files.Add(new ProjectFile("preamble.tex", GeneratePreambleFile(doc, options, usesNatbib, blocks)));

        if (bibEntries.Count > 0)
            files.Add(new ProjectFile("references.bib", GenerateBibTeXFile(bibEntries)));

        files.Add(new ProjectFile("README.txt", GenerateReadme(doc.Title, true, "overleaf", bibEntries.Count > 0, PreambleOf(files))));

        return files;
    }

    // ── Package/preamble generation ────────────────────────────────────

    // Document-class allow-list, article-known options, and the
    // CleanClassOption helper used to live here. They were consolidated
    // into LaTeXPreambleBuilder under LILIA-120 so the export and
    // live-preview paths stay in lock-step. Keep DefaultPreamblePackages
    // here — it's specific to the imported-package emission path that
    // export owns, not class-directive logic.

    // Packages our default preamble already loads OR packages that conflict
    // with it (typeface-swappers redefining math commands that amsmath owns).
    // We must skip imported packages with these names to avoid LaTeX's
    // "Option clash for package X" or "Command \iint already defined" errors.
    /// <summary>
    /// Test seam. Adding a package to the preamble without adding it here is a
    /// failure that only shows up on documents importing the same package, so
    /// it is worth being able to assert the pair stays in step.
    /// </summary>
    internal static bool IsDefaultPreamblePackageForTest(string package) =>
        DefaultPreamblePackages.Contains(package);

    // Lazy, not a plain field initialiser. Static fields initialise in
    // declaration order, so building this eagerly read RefusedForOtherReasons
    // below while it was still null. Deferring it removes the ordering
    // dependency entirely rather than relying on nobody moving a declaration.
    private static readonly Lazy<HashSet<string>> LazyDefaultPreamblePackages =
        new(BuildDefaultPreamblePackages);

    private static HashSet<string> DefaultPreamblePackages => LazyDefaultPreamblePackages.Value;

    /// <summary>
    /// The packages an imported document must not be allowed to load again.
    /// </summary>
    /// <remarks>
    /// Two different reasons, only one of which can be derived. What we already
    /// load is read straight out of the preamble, so adding a package there is
    /// now a single edit and this set cannot fall behind it. What we refuse for
    /// other reasons has to stay written down, because a preamble that never
    /// mentions those packages cannot tell you about them.
    /// </remarks>
    private static HashSet<string> BuildDefaultPreamblePackages()
    {
        var packages = new HashSet<string>(LaTeXPreamble.LoadedPackageNames, StringComparer.OrdinalIgnoreCase);
        packages.UnionWith(RefusedForOtherReasons);
        return packages;
    }

    private static readonly string[] RefusedForOtherReasons =
    [
        // Emitted conditionally by LaTeXPreambleBuilder when the document sets
        // margins, so it appears in no preamble constant and cannot be derived.
        // A document that sets margins AND imports geometry would otherwise get
        // it twice and abort on an option clash.
        "geometry",
        // Typeface / math-font / symbol packages that redefine commands
        // owned by amsmath (\iint, \iiint, etc.). Letting any of these load
        // alongside our defaults triggers "already defined" aborts.
        "newtxtext", "newtxmath", "mathptmx", "txfonts", "pxfonts",
        "mathpazo", "fourier", "libertine", "palatino", "utopia",
        "charter", "cmbright", "kpfonts", "eulervm",
        "wasysym", "mathabx", "stix", "stix2", "times",
        // MnSymbol (Mathpix's LaTeX preamble loads it) redefines amssymb's symbols: "Command \centerdot already
        // defined" stopped a bulk-imported PDF's compile (21 Nov 2026).
        "MnSymbol",
        // XeTeX / LuaTeX-only font loaders — our pdflatex container can't
        // use them. Load lmodern-based defaults instead.
        "fontspec", "unicode-math", "polyglossia",
        // newspaper (Overleaf newspaper template) requires yfonts.sty (Fraktur)
        // which isn't on the default texlive install. We skip the package and
        // provide no-op shims for its macros in LaTeXPreamble.NewspaperShims.
        "newspaper", "yfonts"
    ];

    /// <summary>
    /// Build the `\documentclass[...]{...}` directive. Thin wrapper over
    /// <see cref="LaTeXPreambleBuilder.BuildClassDirective"/>; kept here
    /// only as a stable entry point for the export call sites. The
    /// builder is the single source of truth — see LILIA-120.
    /// </summary>
    private static string BuildDocumentClassDirective(Document doc, LaTeXExportOptions options)
    {
        return LaTeXPreambleBuilder.BuildClassDirective(
            doc,
            fontSizeOverride: string.IsNullOrEmpty(options.FontSize) ? null : options.FontSize,
            paperSizeOverride: string.IsNullOrEmpty(options.PaperSize) ? null : options.PaperSize,
            fallbackClass: options.DocumentClass);
    }

    /// <summary>
    /// Emit `\usepackage{...}` lines for imported preamble packages that
    /// aren't already in our default preamble. Wraps each in \IfFileExists so
    /// a missing .sty on the container degrades to a no-op instead of aborting
    /// compilation. JSON shape: [{ "name": "...", "options": "..." }].
    /// </summary>
    private static string BuildImportedPackageLines(Document doc)
    {
        if (string.IsNullOrWhiteSpace(doc.LatexPackages)) return string.Empty;
        try
        {
            using var json = JsonDocument.Parse(doc.LatexPackages);
            if (json.RootElement.ValueKind != JsonValueKind.Array) return string.Empty;
            // LILIA-130: emit the comment header only if at least one
            // package actually goes into the body. See RenderService for
            // the same fix; both paths shared the original behavior of
            // emitting the comment unconditionally.
            var body = new StringBuilder();
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pkg in json.RootElement.EnumerateArray())
            {
                var name = pkg.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (DefaultPreamblePackages.Contains(name)) continue; // avoid option clash
                // The citation package is the export's to choose (natbib, or biblatex as an option): an
                // imported biblatex beside it stopped the compile ("\bibhang already defined"; 26 Oct 2026).
                if (LaTeXPreamble.IsCitationPackage(name)) continue;
                // algorithm2e / algpseudocode clash with the algorithm + algorithmic pair Lilia loads for its algorithm
                // blocks: left out, as from the custom preamble (launch-bot #138, 17 Nov 2026: "\listofalgorithms already defined").
                if (LaTeXPreamble.ClashesWithAlgorithmPackages(name)) continue;
                if (!emitted.Add(name)) continue;
                var opts = pkg.TryGetProperty("options", out var o) ? o.GetString() : null;
                var load = string.IsNullOrWhiteSpace(opts)
                    ? $"\\usepackage{{{name}}}"
                    : $"\\usepackage[{opts}]{{{name}}}";
                body.AppendLine($"\\IfFileExists{{{name}.sty}}{{{load}}}{{}}");
            }
            if (body.Length == 0) return string.Empty;
            // xcolor's options first: a source package that loads xcolor itself (todonotes, tikz) came before Lilia's own
            // \usepackage[dvipsnames,svgnames,table]{xcolor} and stopped the compile with "Option clash for package
            // xcolor" (launch-bot #204, 18 Nov 2026).
            return "% Packages preserved from imported preamble (IfFileExists-wrapped)"
                 + Environment.NewLine
                 + @"\PassOptionsToPackage{dvipsnames,svgnames,table}{xcolor}"
                 + Environment.NewLine
                 + body.ToString();
        }
        catch
        {
            return string.Empty;
        }
    }

    private string GeneratePreambleFile(Document doc, LaTeXExportOptions options, bool usesNatbib = false,
        IEnumerable<Block>? bodyBlocks = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("% Preamble file - included by main.tex");
        sb.AppendLine();
        sb.Append(GeneratePackageLines(doc, options, usesNatbib, bodyBlocks));
        return sb.ToString();
    }

    private string GeneratePackageLines(Document doc, LaTeXExportOptions options, bool usesNatbib = false,
        IEnumerable<Block>? bodyBlocks = null)
    {
        var sb = new StringBuilder();

        // Imported packages first — user's class often needs them before our defaults.
        var importedPkgs = BuildImportedPackageLines(doc);
        if (!string.IsNullOrEmpty(importedPkgs))
        {
            sb.Append(importedPkgs);
            sb.AppendLine();
        }

        // natbib — only when the document actually uses \citep/\citet/etc.
        // (paired with the natbib-compatible \bibliographystyle in
        // BibStyleName). Loaded BEFORE the shared packages so it precedes
        // hyperref (the recommended order). Skipped for legacy \cite-only
        // docs so their numeric \bibliographystyle{plain} output is unchanged.
        if (usesNatbib)
        {
            sb.AppendLine("% natbib — author-year / textual citations (\\citet, \\citep, …)");
            sb.AppendLine(@"\usepackage{natbib}");
            sb.AppendLine();
        }

        // Chinese, Japanese or Korean text: compiled with xelatex (MCP-26, EngineDetector reads
        // the xeCJK line), so the file says so for whoever compiles it next.
        var bodyForCjk = bodyBlocks ?? doc.Blocks ?? new List<Block>();
        var hasCjk = CjkText.Contains(doc.Title) || bodyForCjk.Any(b => CjkText.Contains(b.Content.RootElement));

        // The document's language (DocumentLanguage): babel's lines, and the engine its script needs.
        var language = DocumentLanguage.PlanFor(doc, importedPkgs, hasCjk ? LatexEngine.Xelatex : LatexEngine.Pdflatex, hasCjk);
        if (language.Preamble.Length > 0)
        {
            sb.Append(language.Preamble);
            sb.AppendLine();
        }

        // Use the shared preamble — same 31 packages as validation, less the pdflatex encoding
        // stack when the file is for xelatex or lualatex.
        sb.Append(LaTeXPreamble.ForClass(LaTeXPreamble.PackagesFor(language.Engine),
            LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass)));
        sb.AppendLine();

        if (language.Engine != LatexEngine.Pdflatex)
        {
            sb.AppendLine(language.Cjk
                ? "% Chinese / Japanese / Korean text: compile with xelatex."
                : $"% This document's language or letters need {language.Engine.ToCli()}: compile with it.");
            sb.Append(LaTeXPreamble.EngineAddendum(language.Engine, cjk: language.Cjk));
            sb.Append(language.Fonts);
            sb.AppendLine();
        }

        // TikZ / pgfplots / tikz-cd, only when the document has TikZ figures and does not load them itself.
        var tikzPackages = TikzFigure.PackageLines(
            (bodyBlocks ?? doc.Blocks ?? new List<Block>()).Select(b => (b.Type, b.Content.RootElement)),
            doc.LatexPackages, doc.CustomPreamble);
        if (tikzPackages.Length > 0)
        {
            sb.Append(tikzPackages);
            sb.AppendLine();
        }

        // Shims so journal-class-specific commands in imported bodies
        // (\begin{keywords}, \affiliation, etc.) don't abort compilation.
        sb.Append(LaTeXPreamble.JournalShimsFor(LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass)));
        sb.AppendLine();
        sb.Append(MathMacros.PreambleShortcuts);
        sb.Append(LaTeXPreamble.CvShims);
        sb.Append(LaTeXPreamble.BeamerShims);
        sb.Append(LaTeXPreamble.NewspaperShims);
        sb.Append(LaTeXPreamble.CalendarShims);
        sb.AppendLine();

        // Graphics path for figures
        sb.AppendLine(@"\graphicspath{{./figures/}}");
        sb.AppendLine();

        // Listings defaults
        sb.AppendLine(@"\lstset{");
        sb.AppendLine(@"  basicstyle=\ttfamily\small,");
        sb.AppendLine(@"  breaklines=true,");
        sb.AppendLine(@"  frame=single,");
        sb.AppendLine(@"  numbers=left,");
        sb.AppendLine(@"  numberstyle=\tiny,");
        sb.AppendLine(@"}");

        // Shared theorem environments
        sb.AppendLine();
        sb.Append(LaTeXPreamble.TheoremEnvironmentsFor(LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass), DocumentLanguage.TheoremNames(language.Spec), doc.CustomPreamble));

        // Optional domain-specific packages
        if (options.IncludePhysics)
        {
            sb.AppendLine();
            sb.AppendLine("% Physics notation");
            sb.AppendLine(@"\usepackage{physics}");
        }

        // mhchem when the text uses \ce (LaTeXPreamble.MhchemLine), as the check loads it.
        if (!options.IncludeChemistry)
            // Every block, not only the body's: \ce in an abstract (front matter, outside bodyBlocks) left mhchem unloaded,
            // "Undefined control sequence" (the document sweep, chunk 2, M-058, 16 Nov 2026).
            sb.Append(LaTeXPreamble.MhchemLine(
                (doc.Blocks ?? bodyBlocks ?? new List<Block>()).Select(b => b.Content.RootElement.ToString()),
                doc.CustomPreamble, doc.LatexPackages));

        if (options.IncludeChemistry)
        {
            sb.AppendLine();
            sb.AppendLine("% Chemistry formulas");
            sb.AppendLine(@"\usepackage[version=4]{mhchem}");
        }

        // Layout settings (margins, line spacing, paragraph indent, page
        // numbering, header/footer, font family, column gap/separator,
        // multicol package). All routed through the consolidated builder
        // so export and live-render stay in sync — see LILIA-120.
        var layout = LaTeXPreambleBuilder.BuildLayoutPreamble(
            doc,
            // Honour the legacy options.LineSpacing override only when
            // the document itself doesn't set a line-spacing value;
            // otherwise the document's stored setting wins.
            lineSpacingOverride: doc.LineSpacing.HasValue ? null : options.LineSpacing);
        if (!string.IsNullOrWhiteSpace(layout))
        {
            sb.AppendLine();
            sb.Append(layout);
        }

        // The document theme (Document settings → Look): one managed line just before the custom
        // preamble, so the author's settings win. Written as stored for a download (it compiles
        // wherever the theme's fonts are, Overleaf included); a compile here (the PDF export)
        // asks for ThemeUse.Compile and fails on a theme this server cannot print.
        var themeLine = LaTeXPreambleBuilder.BuildThemeLine(
            doc, bodyBlocks ?? doc.Blocks?.OrderBy(b => b.SortOrder), options.LookOverride,
            options.CompileHere ? LaTeXPreambleBuilder.ThemeUse.Compile : LaTeXPreambleBuilder.ThemeUse.Export);
        if (!string.IsNullOrEmpty(themeLine))
        {
            sb.AppendLine();
            sb.Append(themeLine);
        }

        // User-authored custom preamble (macros / environments) — emitted last,
        // after all packages + layout, so the author's \newcommand /
        // \newenvironment / \DeclareMathOperator can build on everything loaded
        // above and override defaults. Verbatim; the author owns its validity.
        if (!string.IsNullOrWhiteSpace(doc.CustomPreamble))
        {
            sb.AppendLine();
            sb.AppendLine("% Custom preamble (author-defined macros)");
            sb.AppendLine(LaTeXPreamble.CustomPreambleForEmit(doc.CustomPreamble));
        }

        return sb.ToString();
    }

    // ── Block rendering ────────────────────────────────────────────────

    /// <summary>
    /// Drop the leading heading block when its text matches the doc
    /// title (case-insensitive, normalized whitespace). Pairs with
    /// the unconditional \title{X}+\maketitle in the preamble — without
    /// this, LaTeX-imported docs render the title twice.
    /// </summary>
    /// <summary>
    /// Emit \title/\author/\date for the export preamble. Sources them from a
    /// Title block if present (its title doubles as the document name), else
    /// the document title with empty author and \today — matching the preview
    /// render path (RenderService.ResolveTitleMeta).
    /// </summary>
    private static bool IsPublisher(Document doc, LaTeXExportOptions options) =>
        PublisherClasses.Is(LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass));

    /// <summary>
    /// "% Document info", <c>\begin{document}</c>, the title and the lead abstract. Lilia's order: title
    /// meta, <c>\maketitle</c>, abstract. A publisher class writes its own (acmart puts the abstract before
    /// <c>\maketitle</c>, elsarticle a frontmatter environment…; 25 Oct 2026). With
    /// <paramref name="inputAbstract"/> (the Overleaf layout) Lilia's order inputs frontmatter/abstract.tex.
    /// </summary>
    private void AppendFrontMatter(StringBuilder sb, Document doc, List<Block> blocks, LaTeXExportOptions options,
        Block? abstractBlock, bool inputAbstract)
    {
        string? AbstractEnv() => abstractBlock is null ? null
            : $"\\begin{{abstract}}\n{FormatInlineContent(GetContentText(abstractBlock))}\n\\end{{abstract}}";
        sb.AppendLine("% Document info");
        // The PDF's title and language in its properties (launch-bot #158), as the render writes them.
        sb.AppendLine(RenderService.PdfProperties(doc, TitleMeta(doc, blocks).Title));
        if (PublisherClasses.Canonical(LaTeXPreambleBuilder.ResolveClassName(doc, options.DocumentClass)) is { } publisher)
        {
            var (title, author, date) = TitleMeta(doc, blocks);
            var (pre, body) = PublisherClasses.FrontMatter(publisher, title, author, AbstractEnv(),
                RenderService.TitleKeywords(doc), FormatTitleMetaLatex, FormatTitleMetaLatex(RenderService.TitleWithoutAnd(title)),
                RenderService.TitleText(doc, "acmCcs"), RenderService.TitleText(doc, "acmRights"),
                RenderService.TitleText(doc, "titleRunning"), RenderService.TitleText(doc, "authorRunning"),
                RenderService.TitleText(doc, "frontExtra"), RenderService.TitleText(doc, "dateMode") == "none" ? null : date);
            if (_teaser is not null)
            {
                if (_teaser.Document is null) _teaser.Document = doc;
                body = Lilia.Engines.Publishers.TeaserFigure.BeforeMaketitle(body,
                    Lilia.Engines.Publishers.TeaserFigure.AsTeaser(_check.RenderBlockToLatex(_teaser, false)));
            }
            sb.Append(pre);
            sb.AppendLine();
            sb.Append(body);
            sb.AppendLine();
            return;
        }
        AppendTitleMeta(sb, doc, blocks);
        sb.AppendLine();
        sb.AppendLine(@"\begin{document}");
        sb.AppendLine();
        // A CV's header is its Personal information block (CvHeader): no name-and-date title above it.
        if (!CvHeader.ReplacesTitle(blocks))
        {
            sb.AppendLine(@"\maketitle");
            sb.AppendLine();
        }
        if (abstractBlock is null) return;
        if (inputAbstract) sb.AppendLine(@"\input{frontmatter/abstract}");
        else sb.AppendLine(AbstractEnv());
        sb.AppendLine();
    }

    /// <summary>The title and author from a Title block if present, else the document title.</summary>
    private static (string Title, string? Author, string? Date) TitleMeta(Document doc, List<Block> blocks)
    {
        string title = doc.Title ?? "";
        string? author = null, date = null;
        var titleBlock = blocks.FirstOrDefault(b => string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase));
        if (titleBlock?.Content != null && titleBlock.Content.RootElement.ValueKind == JsonValueKind.Object)
        {
            var root = titleBlock.Content.RootElement;
            if (root.TryGetProperty("title", out var tp) && !string.IsNullOrWhiteSpace(tp.GetString())) title = tp.GetString()!;
            if (root.TryGetProperty("author", out var ap)) author = ap.GetString();
            if (root.TryGetProperty("date", out var dp)) date = dp.GetString();
        }
        return (title, author, date);
    }

    private static void AppendTitleMeta(StringBuilder sb, Document doc, List<Block> blocks)
    {
        string title = doc.Title ?? "", author = "", date = @"\today";
        var titleBlock = blocks.FirstOrDefault(b =>
            string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase));
        if (titleBlock?.Content != null && titleBlock.Content.RootElement.ValueKind == JsonValueKind.Object)
        {
            var root = titleBlock.Content.RootElement;
            var t = root.TryGetProperty("title", out var tp) ? tp.GetString() : null;
            var a = root.TryGetProperty("author", out var ap) ? ap.GetString() : null;
            var d = root.TryGetProperty("date", out var dp) ? dp.GetString() : null;
            if (!string.IsNullOrWhiteSpace(t)) title = t!;
            if (!string.IsNullOrWhiteSpace(a)) author = a!;
            // Keep \today / free text / LaTeX tokens via FormatTitleMetaLatex
            // (bare EscapeLatex turns \and / \today into \textbackslash{}).
            if (!string.IsNullOrWhiteSpace(d)) date = FormatTitleMetaLatex(d!);
            // An imported \date{} (dateMode "none") prints no date, not today's (launch-bot #143, 17 Nov 2026).
            if (root.TryGetProperty("dateMode", out var dm) && dm.ValueKind == JsonValueKind.String && dm.GetString() == "none") date = "";
        }
        sb.AppendLine($@"\title{{{FormatTitleMetaLatex(RenderService.TitleWithoutAnd(title))}}}");
        sb.AppendLine($@"\author{{{Lilia.Engines.AuthorLatex.For(author, FormatTitleMetaLatex)}}}");
        sb.AppendLine($@"\date{{{date}}}");
    }

    /// <summary>
    /// Escape free text in \title/\author/\date while preserving common
    /// LaTeX title-meta tokens (<c>\and</c>, <c>\\</c>, <c>\today</c>,
    /// <c>\thanks{…}</c>). Shared semantics with RenderService.
    /// </summary>
    internal static string FormatTitleMetaLatex(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var placeholders = new List<string>();
        string Ph(string s)
        {
            placeholders.Add(s);
            return $"\x00TM{placeholders.Count - 1}\x00";
        }

        var result = text;
        // A note may hold a citation (\thanks{… published in~\cite{key}.}, launch-bot #249): one level of braces, and its
        // citations, references, maths and line breaks kept.
        result = Regex.Replace(result, @"\\thanks\{((?:[^{}]|\{[^{}]*\})*)\}",
            m => Ph($@"\thanks{{{Lilia.Engines.LatexText.EscapeNote(m.Groups[1].Value)}}}"));
        result = Regex.Replace(result, @"\\and\b", _ => Ph(@"\and"));
        result = Regex.Replace(result, @"\\today\b", _ => Ph(@"\today"));
        // A citation, reference or link (an author's note: "published in~\cite{key}", launch-bot #249 retest) stays one.
        result = Regex.Replace(result, @"\\(?:no)?cite[a-zA-Z]*\*?(?:\[[^\]]*\])*\{[^{}]*\}|\\(?:ref|eqref|cref|Cref|autoref|url)\{[^{}]*\}|\\href\{[^{}]*\}\{[^{}]*\}",
            m => Ph(m.Value));
        // IEEE's subtitle mark, \textsuperscript{*}, as in RenderService (launch-bot #226, 19 Nov 2026).
        // A note in a title, \footnote{…} as REVTeX and article write it: escaped, it printed as typed (launch-bot #246).
        result = Regex.Replace(result, @"\\footnote\{([^{}]*)\}",
            m => Ph($@"\footnote{{{EscapeLatex(m.Groups[1].Value)}}}"));
        result = Regex.Replace(result, @"\\textsuperscript\{([^{}]*)\}",
            m => Ph($@"\textsuperscript{{{EscapeLatex(m.Groups[1].Value)}}}"));
        result = Regex.Replace(result, @"\\\\", _ => Ph(@"\\"));
        // A character already escaped for LaTeX (an Overleaf title "Notes \#221", launch-bot #221, 22 Nov 2026) stays as it
        // is: escaped again, it printed "\#221".
        result = Regex.Replace(result, @"\\[#$%&_{}]", m => Ph(m.Value));
        // Inline maths in a title stays maths (3 Dec 2026: an amsart note's "A note on $abc$ triples" printed the dollar
        // signs, escaped to \$). After the escaped characters above, so a \$ price is not an opening dollar.
        result = Regex.Replace(result, TitleMaths.Pattern, m => Ph(m.Value));

        result = EscapeLatex(result);
        result = Regex.Replace(result, @"\x00TM(\d+)\x00",
            m => placeholders[int.Parse(m.Groups[1].Value)]);
        return result;
    }

    /// <summary>The blocks the body prints, in order (<see cref="ExportBody.BodyBlocks"/>).</summary>
    public static List<Block> BodyBlocks(string? title, IEnumerable<Block> orderedBlocks, bool abstractInBody = false) =>
        ExportBody.BodyBlocks(title, orderedBlocks, abstractInBody);

    private static Block? LeadAbstract(IEnumerable<Block> blocks) => ExportBody.LeadAbstract(blocks);

    private string BlocksToLatex(List<Block> blocks)
    {
        var rendered = blocks.Select(RenderBlock).ToList();
        // A deck's footnote blocks go inside the slide before them (SlideLatex.AttachFootnotes).
        if (LaTeXPreamble.IsBeamer(_headingClass))
            SlideLatex.AttachFootnotes(blocks.Select(b => b.Type).ToList(), rendered);
        // Composed as the check composes it: book divisions, break attributes, floats in multicols.
        return _doc is null
            ? string.Join("\n\n", rendered.Where(r => !string.IsNullOrEmpty(r)))
            : _check.ComposeBody(_doc, blocks, rendered, pageMap: false).TrimEnd();
    }

    private string RenderBlock(Block block)
    {
        try
        {
            var content = block.Content.RootElement;

            // One emitter (run 2, MCP-76): every body block is rendered by the check emitter, so the
            // export prints what check_document judged; figures too since run 3b (MCP-111: files
            // under figures/ with a placeholder, FigureFile). The export keeps only the bibliography
            // (a .bib, with the text references added: WithTextEntries).
            if (block.Type == "bibliography") return "";
            if (_teaser is not null && block.Id == _teaser.Id) return "";
            if (_doc is not null && block.Document is null) block.Document = _doc;
            var latex = _check.RenderBlockToLatex(block, _longtableAllowed && RenderService.IsLongTable(block));
            if (_tagged && block.Type is "figure" or "image") latex = TaggedPdf.WithAlt(latex, TaggedPdf.AltOf(content));
            return latex.StartsWith("% Unknown block type", StringComparison.Ordinal) ? RenderUnknownBlock(block) : latex;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to render block {BlockId} to LaTeX for export", block.Id);
            return $"% Error rendering block: {block.Id}";
        }
    }

    /// <summary>
    /// Default-case fallback in the export switch — emit a comment
    /// marker so the user sees the block's location and writes a
    /// telemetry row so the dev team sees the silent fallback. Tier 3
    /// of the export defence-in-depth strategy.
    /// </summary>
    private string RenderUnknownBlock(Block block)
    {
        _telemetry.Record(new Lilia.Import.Services.ImportTelemetryRecord
        {
            EventKind = "silent_fallback",
            Severity = "warn",
            SourceFormat = "latex",
            TokenOrEnv = block.Type,
            BlockKindEmitted = "comment",
            SampleText = $"block.id={block.Id}",
        });
        return $"% [Unsupported block type for LaTeX export: {block.Type}]";
    }




    private static string GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";




    private static (int Colspan, int Rowspan) TableCellSpan(JsonElement cell)
    {
        if (cell.ValueKind != JsonValueKind.Object) return (1, 1);
        int cs = cell.TryGetProperty("colspan", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 1;
        int rs = cell.TryGetProperty("rowspan", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : 1;
        return (Math.Max(1, cs), Math.Max(1, rs));
    }


    /// <summary>
    /// Walks the items array recursively, emitting nested
    /// itemize/enumerate environments inside each <c>\item</c>. Nested
    /// lists inherit the parent env unless the item carries childrenOrdered
    /// (an <c>itemize</c> inside an <c>enumerate</c>, API #483).
    /// Indentation is cosmetic.
    /// </summary>
    private void AppendListItems(JsonElement items, string env, int depth, StringBuilder sb, List<string>? enumOptions = null)
    {
        if (items.ValueKind != JsonValueKind.Array) return;
        var indent = new string(' ', depth * 2);
        // enumitem options apply only to the outermost env (depth 0). Nested
        // children inherit defaults — same shape as RenderService.
        if (depth == 0 && enumOptions != null && enumOptions.Count > 0)
        {
            sb.AppendLine($@"{indent}\begin{{{env}}}[{string.Join(", ", enumOptions)}]");
        }
        else
        {
            sb.AppendLine($@"{indent}\begin{{{env}}}");
        }
        var isDescription = env == "description";
        foreach (var item in items.EnumerateArray())
        {
            var itemText = ExtractItemText(item);
            if (isDescription)
            {
                // Description list: emit `\item[<term>] <description>`.
                // The term goes in square brackets (LaTeX renders bold).
                string descriptionText = "";
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("description", out var descProp)
                    && descProp.ValueKind == JsonValueKind.String)
                {
                    descriptionText = descProp.GetString() ?? "";
                }
                sb.AppendLine($@"{indent}\item[{FormatInlineContent(itemText)}] {FormatInlineContent(descriptionText)}");
            }
            else
            {
                sb.AppendLine($@"{indent}\item {FormatInlineContent(itemText)}");
            }
            if (item.ValueKind == JsonValueKind.Object &&
                item.TryGetProperty("children", out var children) &&
                children.ValueKind == JsonValueKind.Array &&
                children.GetArrayLength() > 0)
            {
                // The sub-list's own kind when the item says (API #483), else the parent's env.
                var childEnv = ListItemKind.ChildrenOrderedOrNull(item) is { } ordered ? (ordered ? "enumerate" : "itemize") : env;
                AppendListItems(children, childEnv, depth + 1, sb);
            }
        }
        sb.AppendLine($@"{indent}\end{{{env}}}");
    }


    /// <summary>A caption or theorem title: maths and marks as in a paragraph, on one line (MCP-14/60).</summary>
    private string InlineArgument(string? text) =>
        FormatInlineContent(Regex.Replace(text ?? "", @"\s*\r?\n\s*", " ")).Trim();



    // ── Inline content formatting (placeholder approach) ───────────────

    internal static string FormatInlineContent(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var placeholders = new List<string>();

        string Ph(string latex)
        {
            var idx = placeholders.Count;
            placeholders.Add(latex);
            return $"\x00PH{idx}\x00";
        }

        var result = text;
        // 0. Inline code: `text` → \texttt{text}, before anything else reads the text: the commands below took \cite{key}
        //    inside a code span (a \verb the importer kept as code) and printed [?] (launch-bot #222, 19 Nov 2026).
        //    Not TeX's opening quote: ``a'' and ``b'' became \texttt{a'' and } (launch-bot #141, 17 Nov 2026).
        result = Regex.Replace(result, @"(?<!`)`(?!`)([^`]+)`(?!`)", m => Ph($@"\texttt{{{EscapeLatex(m.Groups[1].Value)}}}"));
        // MCP-16: a price ($5, $10) is not the start of a formula (CurrencyDollar).
        result = Lilia.Engines.CurrencyDollar.Protect(result, Ph);

        // 1a. Display math: $$x^2$$ → pass through as-is. MUST run
        // before single-$ rule so the outer pair isn't mistaken for
        // two adjacent inline-math spans.
        result = Regex.Replace(result, @"\$\$([^$]+)\$\$", m => Ph($"$${m.Groups[1].Value}$$"));

        // 1b. Inline math: $x^2$ → pass through as-is
        // An escaped \$ (a dollar the author typed as text) is neither end of a formula: "costs \$5 and $x=1$" paired the
        // escaped sign with the formula's opening one, set "5 and " as maths and escaped the formula's closing sign, so LaTeX
        // said "Missing $ inserted" and the rest of the block was lost (the document sweep, chunk 2, M-006…M-078, 16 Nov 2026).
        result = Regex.Replace(result, @"(?<!\\)\$([^$]+?)(?<!\\)\$", m => Ph($"${m.Groups[1].Value}$"));

        // 1b'. LaTeX-native math delimiters: \[ ... \] (display) and \( ... \) (inline).
        // Without this the EscapeLatex pass turns the backslashes into
        // \textbackslash{} and the LML superscript regex below mangles
        // every "^…^" pair inside the math — producing things like
        //   \[ x\textsuperscript{2 + y}2 = z\textasciicircum{}2 \]
        // from a paragraph that originally said "\[ x^2 + y^2 = z^2 \]".
        // Treat the whole math span as opaque; if it really is a math
        // expression the user wrote, the LaTeX compiler handles ^ and _
        // correctly. If it isn't, FormatInlineContent isn't the place
        // to disambiguate.
        result = Regex.Replace(result, @"\\\[([\s\S]+?)\\\]", m => Ph($@"\[{m.Groups[1].Value}\]"), RegexOptions.Singleline);
        result = Regex.Replace(result, @"\\\(([\s\S]+?)\\\)", m => Ph($@"\({m.Groups[1].Value}\)"), RegexOptions.Singleline);

        // 1b''. Body date tokens. Preamble `\date{…}` mid-paragraph is a
        // no-op — rewrite to printable `\today` / free text. Bare `\today`
        // / `\and` must also survive EscapeLatex.
        result = Regex.Replace(result, @"\\date\{\\today\}", _ => Ph(@"\today"));
        result = Regex.Replace(result, @"\\date\{([^}]*)\}", m =>
        {
            var inner = (m.Groups[1].Value ?? "").Trim();
            if (string.IsNullOrEmpty(inner) || inner == @"\today") return Ph(@"\today");
            return inner; // free text → escape pass below
        });
        result = Regex.Replace(result, @"\\today\b", _ => Ph(@"\today"));
        result = Regex.Replace(result, @"\\and\b", _ => Ph(@"\and"));

        // 1c. Native LaTeX commands users type directly (\cite, \ref,
        //     \eqref, \url, \href, \label, \footnote). Without these,
        //     EscapeLatex turns "\cite{X}" into "\textbackslash{}cite\{X\}"
        //     which renders as literal text in the PDF instead of a
        //     resolved citation. The placeholder preserves the command
        //     verbatim through the escape pass.
        // Citation family — preserve the EXACT command (cite / citep / citet /
        // citeauthor / citeyear) through the escape pass. Group 1 captures the
        // command so natbib modes aren't flattened back to \cite.
        result = Regex.Replace(result, @"\\(cite(?:p|t|author|year)?)\{([^}]+)\}", m => Ph($@"\{m.Groups[1].Value}{{{m.Groups[2].Value}}}"));
        // Reference family — preserve the exact command, as the cite family does.
        // This used to know \ref and \eqref only, so \cref — what the editor's @
        // picker writes, and cleveref is in the preamble — was escaped to
        // \textbackslash{}cref and printed as raw text. Same set the editor
        // round-trips and the reference index recognises.
        result = Regex.Replace(result, @"\\(ref|eqref|cref|Cref|autoref|pageref|nameref)\{([^}]+)\}",
            m => Ph($@"\{m.Groups[1].Value}{{{m.Groups[2].Value}}}"));
        result = Regex.Replace(result, @"\\url\{([^}]+)\}", m => Ph($@"\url{{{m.Groups[1].Value}}}"));
        // \href two-arg form first, then single-arg fallback (treat as bare link).
        result = Regex.Replace(result, @"\\href\{([^}]+)\}\{([^}]+)\}", m => Ph($@"\href{{{m.Groups[1].Value}}}{{{m.Groups[2].Value}}}"));
        result = Regex.Replace(result, @"\\href\{([^}]+)\}", m => Ph($@"\url{{{m.Groups[1].Value}}}"));
        result = Regex.Replace(result, @"\\label\{([^}]+)\}", m => Ph($@"\label{{{m.Groups[1].Value}}}"));
        result = Regex.Replace(result, @"\\footnote\{([^}]+)\}", m => Ph($@"\footnote{{{m.Groups[1].Value}}}"));

        // 1d. FormatRail-serialised LaTeX commands — `\textcolor{...}{...}`,
        //     `\hl[color]{...}` / `\hl{...}`, and the `{\large …}` size
        //     group form. These are the commands the editor's color /
        //     highlight / size pickers emit when serialising marks.
        //     Without explicit pass-through they get backslash-escaped to
        //     literal text in the export PDF (user reported 2026-05-14).
        result = Regex.Replace(result, @"\\textcolor\{([^{}]+)\}\{([^{}]+)\}",
            m => Ph($@"\textcolor{{{m.Groups[1].Value}}}{{{EscapeLatex(m.Groups[2].Value)}}}"));
        result = Regex.Replace(result, @"\\hl(?:\[([^\]]+)\])?\{([^{}]+)\}",
            m =>
            {
                var color = m.Groups[1].Success ? m.Groups[1].Value : null;
                var inner = EscapeLatex(m.Groups[2].Value);
                return Ph(color != null ? $@"\hl[{color}]{{{inner}}}" : $@"\hl{{{inner}}}");
            });
        result = Regex.Replace(result,
            @"\{\\(tiny|scriptsize|footnotesize|small|normalsize|large|Large|LARGE|huge|Huge)\s+([^{}]+)\}",
            m => Ph($@"{{\{m.Groups[1].Value} {EscapeLatex(m.Groups[2].Value)}}}"));

        // 1e. Comment marker `[%…%]` — pick form by content shape.
        //     Same idiom as RenderService.ProcessLatexText so the export
        //     PDF, the LaTeX preview, and the Typst PDF all render
        //     comments identically (hidden from output). Multi-line uses
        //     \begin{comment}…\end{comment} (requires the `comment`
        //     package, loaded by LaTeXPreamble.Packages); single-line
        //     uses the TeX primitive \iffalse…\fi.
        // Always emit \iffalse…\fi — the comment-package env errors
        // when used mid-paragraph (see RenderService comment).
        result = Regex.Replace(result, @"\[%([\s\S]+?)%\]",
            m => Ph($"\\iffalse {m.Groups[1].Value}\\fi{{}}"));

        // 1h. Vertical-skip commands need `\par` wrappers to actually
        //     produce visible vertical space — mid-paragraph skips are
        //     queued silently otherwise. Mirror of RenderService logic.
        result = Regex.Replace(result, @"\\(smallskip|medskip|bigskip|vfill)\b(?:\{\})?",
            m => Ph($"\\par\\{m.Groups[1].Value}\\par "));
        result = Regex.Replace(result, @"\\vspace\*?\{([^}]+)\}",
            m => Ph($"\\par\\vspace{{{m.Groups[1].Value}}}\\par "));

        // 1f. LML inline marks the editor serialises (smallcaps `^^…^^`,
        //     superscript `^…^`, subscript `%%…%%`, strikethrough
        //     `~~…~~`). Smallcaps before sup so `^^X^^` isn't grabbed by
        //     the sup regex. Strikethrough before the `~` escape would
        //     mangle it.
        result = Regex.Replace(result, @"\^\^([^^]+)\^\^",
            m => Ph($@"\textsc{{{EscapeLatex(m.Groups[1].Value)}}}"));
        result = Regex.Replace(result, @"%%([^%]+)%%",
            m => Ph($@"\textsubscript{{{EscapeLatex(m.Groups[1].Value)}}}"));
        // No spaces and no LaTeX command inside, as Pandoc and the Word reader: raw LaTeX pasted into a paragraph,
        // "mc^2 + \frac12 mv^2", printed mc\textsuperscript{2 + \frac{1}{2}mv}2, and a lone caret paired with the next
        // one across a sentence (the launch bot's #59, 11 Nov 2026). The editor writes a multi-word one word by word.
        result = Regex.Replace(result, @"(?<!\^)\^([^^\s\\]+)\^(?!\^)",
            m => Ph($@"\textsuperscript{{{EscapeLatex(m.Groups[1].Value)}}}"));
        result = Regex.Replace(result, @"~~([^~]+)~~",
            m => Ph($@"\st{{{EscapeLatex(m.Groups[1].Value)}}}"));

        // 1g. Yellow highlight markdown `==…==` → \hl{...}
        result = Regex.Replace(result, @"==([^=]+)==",
            m => Ph($@"\hl{{{EscapeLatex(m.Groups[1].Value)}}}"));


        // 2b. Underline: __text__ → \underline{text}. The editor serialises its
        //     underline mark as __text__ (content-converter.ts) and the preview
        //     renderer maps it (RenderService). Without this rule the italic
        //     _text_ rule below took the inner pair, exporting
        //     "\_\textit{text}\_".
        result = Regex.Replace(result, @"__([^_]+)__", m => Ph($@"\underline{{{EscapeLatex(m.Groups[1].Value)}}}"));

        // 3. Bold: **text** → \textbf{text} (canonical markdown form;
        //    matches what tiptapToBlockContent emits + sanitizeToHtml
        //    on the preview side. Pre-fix the exporter only handled
        //    single `*` for bold which inverted the convention.)
        result = Regex.Replace(result, @"\*\*([^*]+)\*\*", m => Ph($@"\textbf{{{EscapeLatex(m.Groups[1].Value)}}}"));

        // 4. Italic: *text* → \textit{text} (single asterisk is italic
        //    per markdown convention).
        result = Regex.Replace(result, @"(?<!\*)\*([^*]+)\*(?!\*)", m => Ph($@"\textit{{{EscapeLatex(m.Groups[1].Value)}}}"));

        // 5. Italic alias: _text_ → \textit{text} (BlockRenderer accepts
        //    both forms; exporter aligns).
        // Word-boundary underscores only. Without the guards this matched
        // inside identifiers: "the value_of_x" became "the value\textit{of}x",
        // losing both underscores and inventing italics in the middle of a
        // name. CommonMark declines intraword underscores for exactly this
        // reason — snake_case is far more common in a technical paper than
        // _emphasis_ is. Standalone _emphasis_ still italicises.
        result = Regex.Replace(
            result,
            @"(?<![A-Za-z0-9\\])_([^_]+)_(?![A-Za-z0-9])",
            m => Ph($@"\textit{{{EscapeLatex(m.Groups[1].Value)}}}"));

        // 5–6. Lilia's shorthands: Kind~(label), @ref{label}, @cite{key} — the same rules as the
        // compile emitter (Lilia.Engines.CrossRefSyntax), so an export reads like the PDF.
        result = Lilia.Engines.CrossRefSyntax.Resolve(result, Ph);
        // \end{document} typed in text would end the export there (MCP-52): print it instead.
        result = Lilia.Engines.DocumentFence.Neutralize(result, Ph);

        // 7. Escape remaining plain text; a ~ between two characters stays a tie (MCP-67).
        // MCP-09: LaTeX the author typed in prose stays LaTeX, as the check emitter keeps it —
        // commands, control symbols and braces pass; the text between them is still escaped.
        // \emph{…}, \ce{…}, \SI{…}{…} printed as \textbackslash{}emph… in every export.
        result = Regex.Replace(result, @"\\(?:[A-Za-z]+\*?|[%&#_{}$,;:! \\])|[{}]", m => Ph(m.Value));

        result = Lilia.Engines.TieSyntax.Protect(result, Ph);
        result = EscapeLatex(result);

        // 8. Restore placeholders
        // A placeholder can sit inside another's text (a price inside a formula), so restore until
        // none is left; each pass only goes down a level, and nesting is shallow.
        for (var pass = 0; pass < 8 && result.Contains("\x00PH", StringComparison.Ordinal); pass++)
            result = Regex.Replace(result, @"\x00PH(\d+)\x00", m => placeholders[int.Parse(m.Groups[1].Value)]);

        return result;
    }

    // ── LaTeX escaping ─────────────────────────────────────────────────

    internal static string EscapeLatex(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        return LatexText.Escape(text);
    }

    // ── Image filename extraction ──────────────────────────────────────

    internal static string ExtractImageFilename(string src, int index = 0) => FigureFile.Name(src, index);

    // ── BibTeX generation ──────────────────────────────────────────────
    // Serialization moved to BibTeXSerializer so the Typst preview path
    // can reuse the same .bib output alongside main.typ.

    private string GenerateBibTeXFile(List<BibliographyEntry> entries) =>
        BibTeXSerializer.Serialize(entries);

    // ── Chapter splitting ──────────────────────────────────────────────

    private static List<List<Block>> GroupBlocksByHeading(List<Block> blocks)
    {
        var lead = LeadAbstract(blocks);
        var chapters = new List<List<Block>>();
        var currentChapter = new List<Block>();

        foreach (var block in blocks)
        {
            if (block.Type == "heading")
            {
                var level = 1;
                try
                {
                    if (block.Content.RootElement.TryGetProperty("level", out var l))
                        level = l.GetInt32();
                }
                catch { }

                if (level <= 2)
                {
                    if (currentChapter.Count > 0)
                        chapters.Add(currentChapter);
                    currentChapter = new List<Block> { block };
                    continue;
                }
            }

            if (!ReferenceEquals(block, lead) && block.Type != "bibliography")
                currentChapter.Add(block);
        }

        if (currentChapter.Count > 0)
            chapters.Add(currentChapter);

        // If no headings, put all blocks in one chapter
        if (chapters.Count == 0 && blocks.Count > 0)
        {
            chapters.Add(blocks.Where(b => !ReferenceEquals(b, lead) && b.Type != "bibliography").ToList());
        }

        return chapters;
    }

    // ── Image bundling ─────────────────────────────────────────────────

    /// <summary>
    /// The figures' images, at the names the .tex includes them by (<see cref="FigureFile.Name"/>),
    /// subfigures included. They were numbered by their place in the zip while the .tex named them
    /// by their URL, and a subfigure's image was never packed. <paramref name="strict"/> (a
    /// submission): an image that can't be read stops the export, naming it.
    /// </summary>
    private async Task<List<(string Path, byte[] Bytes)>> CollectImagesAsync(List<Block> blocks, bool strict)
    {
        var images = new List<(string Path, byte[] Bytes)>();
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (block, src) in FigureFile.Sources(blocks))
        {
            var filename = FigureFile.Name(src);
            if (!seen.Add(filename)) continue;
            // An image embedded in the block is decoded, not looked up: storage has no such key, so the PDF printed a
            // "Missing figure" frame for it (task 5, 19 Nov 2026). One that isn't a PNG or JPEG of up to 10 MB stays missing.
            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (FigureFile.EmbeddedImage(src) is { } embedded) images.Add(($"figures/{filename}", embedded.Bytes));
                else
                {
                    _logger.LogWarning("Embedded image in block {BlockId} is not a PNG or JPEG of up to 10 MB", block.Id);
                    missing.Add(filename);
                }
                continue;
            }
            try
            {
                // The src may be a storage key or a URL path — extract the storage key
                var storageKey = ExtractStorageKey(src) ?? throw new FileNotFoundException(src);
                await using var imageStream = await _storageService.DownloadAsync(storageKey);
                using var copy = new MemoryStream();
                await imageStream.CopyToAsync(copy);
                // An empty picture is left out (its figure prints the "Missing figure" frame): packed, it
                // stopped pdflatex and the PDF was a 500 (4 Dec 2026).
                if (FigureFile.Unreadable(copy.ToArray(), filename))
                {
                    _logger.LogWarning("Image for block {BlockId} is empty or unreadable ({Bytes} bytes): left out", block.Id, copy.Length);
                    missing.Add(filename);
                    continue;
                }
                images.Add(($"figures/{filename}", copy.ToArray()));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to download image for block {BlockId}", block.Id);
                missing.Add(filename);
            }
        }
        await CollectRawIncludesAsync(blocks, images, missing, seen);
        if (strict && missing.Count > 0) throw new SubmissionFigureException(missing);
        return images;
    }

    /// <summary>
    /// The images raw LaTeX blocks include (<c>\includegraphics{fig_1}</c>), from the document's own files (a zip import stores
    /// each as an asset under its name), at the path the export's <c>\graphicspath{{./figures/}}</c> finds. They were never
    /// packed, so the zip had no fig_1 and Overleaf reported it not found, and nothing said it was missing (launch-bot #236,
    /// 19 Nov 2026). One no file matches is missing, as a figure's is.
    /// </summary>
    private async Task CollectRawIncludesAsync(List<Block> blocks, List<(string Path, byte[] Bytes)> images, List<string> missing, HashSet<string> seen)
    {
        var raw = FigureFile.RawIncludes(blocks).ToList();
        if (raw.Count == 0 || _context is null) return;
        var documentId = blocks[0].DocumentId;
        var assets = await _context.Assets.AsNoTracking().Where(a => a.DocumentId == documentId).ToListAsync();
        foreach (var (block, name) in raw)
        {
            if (FigureFile.MatchRawInclude(name, assets.Select(a => a.FileName)) is not { } match)
            {
                if (seen.Add("raw:" + name)) missing.Add(name);
                continue;
            }
            if (!seen.Add("figures/" + match.Path)) continue;
            var asset = assets.First(a => string.Equals(a.FileName, match.FileName, StringComparison.OrdinalIgnoreCase));
            try
            {
                await using var stream = await _storageService.DownloadAsync(asset.StorageKey);
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                if (FigureFile.Unreadable(copy.ToArray(), match.Path))
                {
                    missing.Add(name);
                    continue;
                }
                images.Add(($"figures/{match.Path}", copy.ToArray()));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read image {Name} of raw block {BlockId}", name, block.Id);
                missing.Add(name);
            }
        }
    }

    private static string? ExtractStorageKey(string src) => FigureFile.StorageKey(src);

    // ── README generation ──────────────────────────────────────────────

    /// <summary>The LaTeX that loads the project's packages: main.tex and preamble.tex as written.</summary>
    private static string PreambleOf(IEnumerable<ProjectFile> files) =>
        string.Join("\n", files.Where(f => f.Path is "main.tex" or "preamble.tex").Select(f => f.Content));

    // \usepackage[options]{a,b} and \RequirePackage, outside comments.
    private static readonly Regex ReadmePackageRe = new(@"\\(?:usepackage|RequirePackage)\s*(?:\[[^\]]*\])?\s*\{([^}]*)\}", RegexOptions.Compiled);
    private static readonly Regex LatexComment = new(@"(?<!\\)%[^\n]*", RegexOptions.Compiled);

    /// <summary>
    /// The packages <paramref name="latex"/> loads, in the order it loads them, each once (11 Dec 2026: the README listed five
    /// fixed names, "amsmath, amssymb, graphicx, hyperref, booktabs", while the exported main.tex loaded 41).
    /// </summary>
    internal static List<string> LoadedPackages(string? latex)
    {
        var names = new List<string>();
        if (string.IsNullOrEmpty(latex)) return names;
        foreach (Match m in ReadmePackageRe.Matches(LatexComment.Replace(latex, "")))
            foreach (var raw in m.Groups[1].Value.Split(','))
                if (raw.Trim() is { Length: > 0 } name && !names.Contains(name, StringComparer.Ordinal)) names.Add(name);
        return names;
    }

    /// <summary>The project's README. <paramref name="hasBibliography"/>: the bibtex step is listed only when the
    /// export has references (2 Dec 2026: the starter article, with none, said to run bibtex).</summary>
    /// <param name="preambleLatex">The LaTeX that loads the project's packages (main.tex, or main.tex and preamble.tex): the
    /// README lists the packages it loads. Without it, the README points at the \usepackage lines instead of naming any.</param>
    internal static string GenerateReadme(string title, bool isMultiFile = false, string? layout = null, bool hasBibliography = true,
        string? preambleLatex = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);
        sb.AppendLine(new string('=', title.Length));
        sb.AppendLine();
        sb.AppendLine("This LaTeX project was generated by Lilia (https://liliaeditor.com)");
        sb.AppendLine();
        sb.AppendLine("## Compilation");
        sb.AppendLine();
        sb.AppendLine("To compile this document, run:");
        sb.AppendLine();
        sb.AppendLine("```");
        sb.AppendLine("pdflatex main.tex");
        if (hasBibliography)
        {
            sb.AppendLine("bibtex main");
            sb.AppendLine("pdflatex main.tex");
        }
        sb.AppendLine("pdflatex main.tex");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Or use latexmk:");
        sb.AppendLine();
        sb.AppendLine("```");
        sb.AppendLine("latexmk -pdf main.tex");
        sb.AppendLine("```");
        sb.AppendLine();

        if (isMultiFile)
        {
            if (layout == "overleaf")
            {
                sb.AppendLine("## Project Structure (Overleaf-compatible)");
                sb.AppendLine();
                sb.AppendLine("```");
                sb.AppendLine(".");
                sb.AppendLine("├── main.tex              # Main document file");
                sb.AppendLine("├── preamble.tex          # Package imports and settings");
                sb.AppendLine("├── references.bib        # Bibliography database");
                sb.AppendLine("├── frontmatter/");
                sb.AppendLine("│   └── abstract.tex      # Abstract (if present)");
                sb.AppendLine("├── chap1/");
                sb.AppendLine("│   └── chapter.tex       # Chapter 1");
                sb.AppendLine("├── chap2/");
                sb.AppendLine("│   └── chapter.tex       # Chapter 2");
                sb.AppendLine("├── figures/              # Image files");
                sb.AppendLine("│   └── *.png/jpg/pdf");
                sb.AppendLine("└── README.txt            # This file");
                sb.AppendLine("```");
                sb.AppendLine();
            }
            else
            {
                sb.AppendLine("## Project Structure");
                sb.AppendLine();
                sb.AppendLine("```");
                sb.AppendLine(".");
                sb.AppendLine("├── main.tex          # Main document file");
                sb.AppendLine("├── preamble.tex      # Package imports and settings");
                sb.AppendLine("├── references.bib    # Bibliography database");
                sb.AppendLine("├── chapters/         # Chapter files");
                sb.AppendLine("│   └── *.tex");
                sb.AppendLine("├── figures/          # Image files");
                sb.AppendLine("│   └── *.png/jpg/pdf");
                sb.AppendLine("└── README.txt        # This file");
                sb.AppendLine("```");
                sb.AppendLine();
            }
        }

        sb.AppendLine("## Requirements");
        sb.AppendLine();
        sb.AppendLine("- TeX distribution (TeX Live, MiKTeX, or MacTeX)");
        var packages = LoadedPackages(preambleLatex);
        var loader = isMultiFile ? "preamble.tex and main.tex" : "main.tex";
        // Some load under a condition (the engine's own fonts, a file that may be absent): listed all the same.
        sb.AppendLine(packages.Count > 0
            ? $"- Packages loaded by {loader} ({packages.Count}): {string.Join(", ", packages)}"
            : $"- The packages in the \\usepackage lines of {loader}");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine("Generated by Lilia - Professional Academic Writing");

        return sb.ToString();
    }

    // ── BibTeX style mapping ───────────────────────────────────────────

    // FT — natbib citation support. When the document uses any natbib
    // command (\citep/\citet/\citeauthor/\citeyear), the bibliography style
    // must be a natbib-compatible .bst or those commands won't compile;
    // otherwise the plain BibTeX styles are kept so legacy \cite-only docs
    // export exactly as before (no behaviour change).

    private bool DocumentUsesNatbib(List<Block> blocks) =>
        blocks.Any(b =>
        {
            var t = GetContentText(b);
            return !string.IsNullOrEmpty(t) && Lilia.Engines.LaTeXPreamble.NatbibCommandRe.IsMatch(t);
        });

    private static string BibStyleName(string style, bool usesNatbib = false)
    {
        if (usesNatbib)
        {
            // Map to the natbib-compatible variant so \citet/\citep render.
            return style switch
            {
                "unsrt" => "unsrtnat",
                "abbrv" => "abbrvnat",
                "IEEEtran" => "IEEEtran",   // natbib-compatible as-is
                "apalike" => "apalike",     // author-year, natbib-compatible
                // "plain", "alpha"/"alphabetic", and the default fall back to
                // plainnat — natbib's standard author-year style.
                _ => "plainnat"
            };
        }
        return style switch
        {
            "alpha" or "alphabetic" => "alpha",
            "unsrt" => "unsrt",
            "IEEEtran" => "IEEEtran",
            "apalike" => "apalike",
            _ => "plain"
        };
    }

    // ── Helpers ────────────────────────────────────────────────────────

    private static string GetText(JsonElement content)
    {
        return content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
    }

    private static string GetContentText(Block block)
    {
        return GetText(block.Content.RootElement);
    }

    private static string ExtractItemText(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.String)
            return item.GetString() ?? "";

        if (item.ValueKind == JsonValueKind.Object)
        {
            if (item.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                return textProp.GetString() ?? "";

            if (item.TryGetProperty("richText", out var richTextProp) && richTextProp.ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var span in richTextProp.EnumerateArray())
                {
                    if (span.TryGetProperty("text", out var spanText) && spanText.ValueKind == JsonValueKind.String)
                        sb.Append(spanText.GetString() ?? "");
                }
                return sb.ToString();
            }
        }

        return "";
    }

    // ── biblatex backend ────────────────────────────────────────────────
    // The project is always generated in the natbib form; when the caller asks
    // for the biblatex backend we transform the generated .tex in place. Mode is
    // stored backend-agnostically (as the natbib command), so this is the only
    // place the two backends diverge.

    private static bool IsBiblatex(LaTeXExportOptions options) =>
        string.Equals(options.CitationBackend, "biblatex", StringComparison.OrdinalIgnoreCase);

    // natbib bibliographystyle → biblatex style. Defaults to author-year
    // (citations are typically \citet/\citep, i.e. author-year intent).
    private static string BiblatexStyle(string style) => style switch
    {
        "IEEEtran" => "ieee",
        "alpha" or "alphabetic" => "alphabetic",
        "unsrt" or "numeric" => "numeric",
        // "plain"/"apalike"/default → author-year, mirroring natbib's
        // plain→plainnat upgrade for the author-year citation commands.
        _ => "authoryear",
    };

    /// <summary>Rewrite one generated .tex file from the natbib form to biblatex.</summary>
    private static string ToBiblatex(string tex, string style)
    {
        // Citation commands. citet/citep first (so the bare-\cite pass doesn't
        // touch them); \citeauthor/\citeyear are valid in biblatex, left as-is.
        tex = Regex.Replace(tex, @"\\citet(\*?)\{", "\\textcite$1{");
        tex = Regex.Replace(tex, @"\\citep(\*?)\{", "\\parencite$1{");
        tex = Regex.Replace(tex, @"\\cite\{", "\\autocite{");

        var pkg = $"\\usepackage[backend=biber,style={style}]{{biblatex}}\n\\addbibresource{{references.bib}}";
        if (Regex.IsMatch(tex, @"\\usepackage\{natbib\}"))
            // Replace natbib (and its preceding comment line) with biblatex.
            tex = Regex.Replace(tex, @"(?:% natbib[^\n]*\n)?\\usepackage\{natbib\}", pkg);
        else if (Regex.IsMatch(tex, @"\\bibliography\{references\}") && !tex.Contains("{biblatex}"))
            // No natbib was loaded (e.g. bare \cite only) — inject biblatex after \documentclass.
            tex = Regex.Replace(tex, @"(\\documentclass[^\n]*\n)", "$1" + pkg + "\n");

        // Bibliography emission: drop \bibliographystyle, swap \bibliography{references}.
        tex = Regex.Replace(tex, @"\\bibliographystyle\{[^}]*\}\s*\n?", "");
        tex = Regex.Replace(tex, @"\\bibliography\{references\}", "\\printbibliography");
        return tex;
    }

    /// <summary>Apply the biblatex transform to every .tex file in the project.</summary>
    private static List<ProjectFile> ApplyCitationBackend(List<ProjectFile> files, LaTeXExportOptions options)
    {
        if (!IsBiblatex(options)) return files;
        var style = BiblatexStyle(options.BibliographyStyle);
        for (int i = 0; i < files.Count; i++)
            if (files[i].Path.EndsWith(".tex"))
                files[i] = files[i] with { Content = ToBiblatex(files[i].Content, style) };
        return files;
    }

    /// <summary>
    /// Each .tex file's emoji drawn (<see cref="EmojiLatex"/>), and the package loaded: by main.tex when it holds the
    /// preamble, else at the end of preamble.tex.
    /// </summary>
    private static List<ProjectFile> WithEmoji(List<ProjectFile> files)
    {
        var known = EmojiLatex.Installed;
        if (known.Count == 0) return files;
        var needed = false;
        var result = files.Select(f =>
        {
            if (!f.Path.EndsWith(".tex", StringComparison.Ordinal) || f.Path == "preamble.tex") return f;
            if (f.Content.Contains(@"\begin{document}", StringComparison.Ordinal))
                return f with { Content = EmojiLatex.Apply(f.Content, known, EmojiLatex.SharedListMapped) };
            var drawn = EmojiLatex.DrawText(f.Content, known, EmojiLatex.SharedListMapped, out var replaced);
            needed |= replaced;
            return replaced ? f with { Content = drawn } : f;
        }).ToList();
        if (!needed) return result;
        var pi = result.FindIndex(f => f.Path == "preamble.tex");
        if (pi >= 0)
        {
            if (!result[pi].Content.Contains(@"\usepackage{twemojis}", StringComparison.Ordinal))
                result[pi] = result[pi] with { Content = result[pi].Content.TrimEnd() + "\n" + EmojiLatex.Package };
            return result;
        }
        // No preamble file: main.tex holds it.
        var mi = result.FindIndex(f => f.Path == "main.tex");
        if (mi >= 0 && !result[mi].Content.Contains(@"\usepackage{twemojis}", StringComparison.Ordinal))
        {
            var main = result[mi].Content;
            var at = main.IndexOf(@"\begin{document}", StringComparison.Ordinal);
            if (at >= 0) result[mi] = result[mi] with { Content = main[..at] + EmojiLatex.Package + main[at..] };
        }
        return result;
    }

    private record ProjectFile(string Path, string Content);
}
