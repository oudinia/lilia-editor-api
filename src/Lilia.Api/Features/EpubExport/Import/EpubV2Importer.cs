using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.EpubImport.Contracts;
using Lilia.Api.Services;
using Lilia.Core.Entities.Epub;
using Lilia.Core.Models.Epub;
using Lilia.Core.Security;
using Microsoft.Extensions.Options;

namespace Lilia.Api.Features.EpubImport.Services;

/// <summary>
/// The EPUB import onto the catalog (piece 3 of the EPUB work, 3 Dec 2026; launch-bot #291: an imported book's MathML
/// and bold were flattened, and the review said "Clean parse"). Behind <c>Features:EpubImportV2</c>, off by default:
/// off, <see cref="EpubReviewImporter"/> runs the old Clean Up parser unchanged.
///
/// <para><b>Streaming, block by block</b> (the owner's requirement of 2 Dec, "no full in-memory parsing… import reads
/// chapter by chapter into blocks"): the package document gives the spine; each chapter file is read in spine order with
/// an <see cref="XmlReader"/>, one at a time, through the zip limits (<see cref="SafeZip"/>). The sections and divisions a
/// chapter is made of are walked as a stream; only one block's element (a paragraph, a table, a list) is held as a tree
/// while its reader runs. Pictures are read from the zip when a figure names them. So memory is the blocks made plus
/// one block's XHTML, and time is linear in the book.</para>
///
/// <para><b>Catalog-driven</b>: <see cref="EpubV2ImportRouter"/> picks the row for each element, and the row's
/// <c>template_key</c> picks the reader (<see cref="EpubV2BlockReaders"/>), the reverse of the export's writers.
/// Elements no row names are read as containers or as text, never dropped, and counted in the diagnostics by construct.</para>
///
/// <para>Named HTML entities (<c>&amp;nbsp;</c>, common in EPUB 2) are turned into character references as the page is
/// read (the audit's finding 1: such a chapter was dropped whole).</para>
/// </summary>
public sealed class EpubV2Importer : IEpubV2Importer
{
    private readonly EpubV2CatalogProvider _catalogs;
    private readonly ZipLimitsOptions _limits;
    private readonly ILogger<EpubV2Importer> _logger;

    /// <summary>A picture larger than this stays out of the review (it would be carried in every review row).</summary>
    public const long MaxImageBytes = 10L * 1024 * 1024;

    /// <summary>All pictures of one book together: past it, figures keep their place and caption without the picture,
    /// with a warning (a 15 MB upload may unzip to 300 MB, and pictures travel inside the review's rows).</summary>
    public const long MaxImagesTotalBytes = 60L * 1024 * 1024;

    public EpubV2Importer(EpubV2CatalogProvider catalogs, IOptions<ZipLimitsOptions>? limits, ILogger<EpubV2Importer> logger)
    {
        _catalogs = catalogs;
        _limits = limits?.Value ?? ZipLimitsOptions.Default;
        _logger = logger;
    }

    public async Task<EpubV2ImportResult> ImportAsync(Stream epub, CancellationToken ct = default) =>
        Read(await _catalogs.GetAsync(ct), epub, _limits, ct);

    /// <summary>Reads a book with a given catalog (the tests' entry point).</summary>
    public static EpubV2ImportResult Read(EpubV2Catalog catalog, Stream epub, ZipLimitsOptions? limits = null, CancellationToken ct = default)
    {
        var watch = Stopwatch.StartNew();
        limits ??= ZipLimitsOptions.Default;
        Stream seekable = epub;
        if (!epub.CanSeek)
        {
            seekable = new MemoryStream();
            epub.CopyTo(seekable);
            seekable.Position = 0;
        }
        using var zip = new ZipArchive(seekable, ZipArchiveMode.Read, leaveOpen: true);
        SafeZip.CheckHeaders(zip, limits);
        var budget = new ZipBudget(limits);

        var opfPath = EpubService.FindOpfPath(zip, budget);
        var opfEntry = opfPath is null ? null : zip.GetEntry(opfPath);
        if (opfEntry is null)
            return new EpubV2ImportResult
            {
                Metadata = new EpubMetadata("Unknown"), Blocks = new(), Diagnostics = new(),
                // In plain words (3 Dec 2026): what is missing and where it should be.
                NotABook = opfPath is null
                    ? (zip.GetEntry("META-INF/container.xml") is null
                        ? "it has no META-INF/container.xml, the file that says where an EPUB's package (.opf) is"
                        : "its META-INF/container.xml names no package file (.opf)")
                    : $"its package file {opfPath}, named in META-INF/container.xml, isn't in the book",
            };

        XDocument opf;
        using (var s = SafeZip.OpenBounded(opfEntry, budget))
        using (var r = XmlReader.Create(new EpubV2EntityReader(new StreamReader(s)), Settings()))
            opf = XDocument.Load(r);
        var metadata = EpubService.ExtractMetadata(opf);
        var version = (string?)opf.Root?.Attribute("version") ?? "";
        var opfDir = opfPath!.Contains('/') ? opfPath[..opfPath.LastIndexOf('/')] : "";
        var manifest = opf.Descendants().Where(e => e.Name.LocalName == "item")
            .Select(e => (Id: (string?)e.Attribute("id"), Href: (string?)e.Attribute("href"), Type: (string?)e.Attribute("media-type") ?? ""))
            .Where(i => i.Id is not null && i.Href is not null)
            .GroupBy(i => i.Id!).ToDictionary(g => g.Key, g => g.First());
        var mediaTypes = manifest.Values.GroupBy(i => Resolve(opfDir, i.Href!)).ToDictionary(g => g.Key, g => g.First().Type, StringComparer.Ordinal);
        var spine = opf.Descendants().Where(e => e.Name.LocalName == "itemref")
            .Select(e => (string?)e.Attribute("idref")).Where(id => id is not null && manifest.ContainsKey(id))
            .Select(id => manifest[id!]).ToList();

        var router = new EpubV2ImportRouter(catalog);
        EpubV2ImportContext? ctx = null;
        var imageBytes = new long[1];
        // What the import repaired quietly (4 Dec 2026, the tester's 13 broken books: all imported with no word): one
        // diagnostic per kind, below.
        var repairs = new Repairs();
        // A picture's path is relative to the page that names it: the chapter being read.
        ctx = new EpubV2ImportContext
        {
            Router = router,
            Epub2 = version.StartsWith('2'),
            Image = src => LookUpImage(zip, budget, mediaTypes, ctx!.Chapter, src, imageBytes, repairs),
        };
        var walker = new EpubV2BookWalker(ctx);

        var diagnostics = new List<EpubV2ImportDiagnostic>();
        var chapters = 0;
        long largest = 0;
        foreach (var item in spine)
        {
            ct.ThrowIfCancellationRequested();
            var path = Resolve(opfDir, item.Href!);
            ctx.Chapter = path;
            var entry = zip.GetEntry(path);
            if (entry is null)
            {
                diagnostics.Add(new EpubV2ImportDiagnostic("missing_asset", "warning", "EPUB.MISSING_CHAPTER",
                    $"Spine item not found: {path}", "This chapter is listed in the book but not in the file; its text is not in the import."));
                continue;
            }
            if (!item.Type.Contains("html", StringComparison.OrdinalIgnoreCase) && !path.EndsWith("html", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add(new EpubV2ImportDiagnostic("parse_ambiguity", "warning", "EPUB.CHAPTER_NOT_XHTML",
                    $"A page of the book isn't XHTML ({item.Type}): {path}", "Its content is not in the import."));
                continue;
            }
            chapters++;
            largest = Math.Max(largest, entry.Length);
            try
            {
                using var s = SafeZip.OpenBounded(entry, budget);
                using var reader = XmlReader.Create(new EpubV2EntityReader(new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true)), Settings());
                if (!walker.ReadChapter(reader))
                    diagnostics.Add(new EpubV2ImportDiagnostic("parse_ambiguity", "warning", "EPUB.EMPTY_CHAPTER",
                        $"No <body> found in {path}", "This chapter has no body; nothing was imported from it."));
            }
            catch (UnsafeZipException) { throw; }
            catch (XmlException ex)
            {
                walker.EndChapter();
                diagnostics.Add(new EpubV2ImportDiagnostic("parse_ambiguity", "warning", "EPUB.UNREADABLE_CHAPTER",
                    $"Error parsing {path} (line {ex.LineNumber}): {ex.Message}",
                    "The chapter could not be read past this point; what came before it is in the import."));
            }
        }
        walker.Finish();
        // Its own budget: the chapters are read a second time, which must not count against the book's.
        repairs.Outside += OutsideReferences(zip, new ZipBudget(limits), spine.Select(i => Resolve(opfDir, i.Href!)));
        diagnostics.AddRange(Repaired(zip, opf, opfDir, manifest.Values.Select(i => i.Href!), metadata, repairs));

        return new EpubV2ImportResult
        {
            Metadata = metadata,
            Blocks = walker.Blocks,
            Diagnostics = diagnostics.Concat(ctx.Counted()).Concat(ctx.BlockDiagnostics).ToList(),
            PackageVersion = version,
            Chapters = chapters,
            Formulas = ctx.Formulas,
            FormulasConverted = ctx.FormulasConverted,
            Images = ctx.Images,
            LargestChapterBytes = largest,
            Elapsed = watch.Elapsed,
        };
    }

    internal static XmlReaderSettings Settings() => new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreProcessingInstructions = true,
        CheckCharacters = false,
        MaxCharactersInDocument = 0,
    };

    /// <summary>A path inside the book, relative to <paramref name="baseDir"/>: <c>..</c> and <c>.</c> settled, the
    /// fragment and query dropped, %-escapes decoded.</summary>
    internal static string Resolve(string baseDir, string href)
    {
        var cut = href.IndexOfAny(new[] { '#', '?' });
        if (cut >= 0) href = href[..cut];
        href = Uri.UnescapeDataString(href);
        var parts = new List<string>();
        if (!href.StartsWith('/')) parts.AddRange(baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var p in href.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p == ".") continue;
            if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(p);
        }
        return string.Join('/', parts);
    }

    /// <summary>What a book's pictures needed, counted while it is read.</summary>
    internal sealed class Repairs
    {
        public int Outside, Remote, Empty;
    }

    /// <summary>
    /// One diagnostic per kind of repair the import made without a word before (4 Dec 2026): paths that climb out of the
    /// book, encrypted files, files on the web, empty pictures, no language, no title. Info when nothing is lost,
    /// a warning when something isn't in the import.
    /// </summary>
    internal static IEnumerable<EpubV2ImportDiagnostic> Repaired(ZipArchive zip, XDocument opf, string opfDir, IEnumerable<string> hrefs,
        EpubMetadata metadata, Repairs repairs)
    {
        var list = hrefs.ToList();
        var outside = repairs.Outside + list.Count(h => !IsRemote(h) && Escapes(opfDir, h));
        if (outside > 0)
            yield return new EpubV2ImportDiagnostic("parse_ambiguity", "warning", "EPUB.PATH_OUTSIDE_BOOK",
                $"The book referred to files outside itself (paths with ../ beyond its root), {outside} time(s): they were read inside the book, or left out.",
                "Check the pictures and chapters near those references.");
        if (zip.GetEntry("META-INF/encryption.xml") is not null)
            yield return new EpubV2ImportDiagnostic("parse_ambiguity", "warning", "EPUB.ENCRYPTED_FILES",
                "The book declares encrypted files (META-INF/encryption.xml, DRM or obfuscated fonts): Lilia doesn't decrypt them, so any encrypted font or picture was not used.",
                "If text or pictures are missing, import a copy of the book without DRM.");
        var remote = repairs.Remote + list.Count(IsRemote);
        if (remote > 0)
            yield return new EpubV2ImportDiagnostic("missing_asset", "warning", "EPUB.REMOTE_RESOURCES",
                $"The book refers to {remote} file(s) on the web (pictures, styles or fonts): they were not fetched.",
                "Add those pictures in the editor if they matter.");
        if (repairs.Empty > 0)
            yield return new EpubV2ImportDiagnostic("missing_asset", "warning", "EPUB.EMPTY_IMAGE",
                $"{repairs.Empty} picture(s) in the book were empty files: each is shown as a placeholder, in the editor and in every export.",
                "Add the pictures again in the editor.");
        if (metadata.Language is null)
            yield return new EpubV2ImportDiagnostic("auto_shimmed", "info", "EPUB.NO_LANGUAGE",
                "The book doesn't say its language: Lilia detects it from the text.", "Set the language in the document's settings if it is wrong.");
        if (string.IsNullOrWhiteSpace(metadata.Title) || metadata.Title == "Unknown")
            yield return new EpubV2ImportDiagnostic("auto_shimmed", "info", "EPUB.NO_TITLE",
                "The book has no title: the document is named after the file.", "Rename the document if needed.");
    }

    private static readonly System.Text.RegularExpressions.Regex Reference = new(
        @"\b(?:href|src|xlink:href|poster|data)\s*=\s*[""']([^""']+)[""']", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// References that climb out of the book (4 Dec 2026, the tester's bad-path-traversal.epub had no row for its
    /// <c>../</c> entry): zip entries whose own name holds <c>..</c> or starts at the root, and any link, picture, style or
    /// media source in a chapter (its head included, which the walker skips) whose path goes above the book's root.
    /// </summary>
    internal static int OutsideReferences(ZipArchive zip, ZipBudget budget, IEnumerable<string> chapters)
    {
        var count = zip.Entries.Count(e => e.FullName.StartsWith('/') || e.FullName.Replace('\\', '/').Split('/').Contains(".."));
        foreach (var path in chapters.Distinct(StringComparer.Ordinal))
        {
            if (zip.GetEntry(path) is not { } entry) continue;
            string text;
            try
            {
                using var s = SafeZip.OpenBounded(entry, budget);
                using var reader = new StreamReader(s, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                text = reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException) { continue; }
            var dir = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
            foreach (System.Text.RegularExpressions.Match m in Reference.Matches(text))
            {
                var href = WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
                if (href.Length == 0 || href.StartsWith('#') || href.Contains(':', StringComparison.Ordinal)) continue;
                if (Escapes(dir, href)) count++;
            }
        }
        return count;
    }

    private static bool IsRemote(string href) => Uri.TryCreate(href.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    /// <summary>Whether <paramref name="href"/>, relative to <paramref name="baseDir"/>, climbs above the book's root.</summary>
    internal static bool Escapes(string baseDir, string href)
    {
        if (href.StartsWith('/')) return false;
        var cut = href.IndexOfAny(new[] { '#', '?' });
        if (cut >= 0) href = href[..cut];
        var depth = baseDir.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
        foreach (var p in Uri.UnescapeDataString(href).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (p == "..") { if (--depth < 0) return true; }
            else if (p != ".") depth++;
        }
        return false;
    }

    private static EpubV2ImageLookup LookUpImage(ZipArchive zip, ZipBudget budget, IReadOnlyDictionary<string, string> mediaTypes, string chapter, string src,
        long[] used, Repairs repairs)
    {
        src = src.Trim();
        if (src.Length == 0) return new(null, "An image without a source.");
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return new(src, null);
        if (Uri.TryCreate(src, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https")
        {
            repairs.Remote++;
            return new(null, "A picture on the web, not in the book: it was not fetched.");
        }
        var dir = chapter.Contains('/') ? chapter[..chapter.LastIndexOf('/')] : "";
        var path = Resolve(dir, src);
        var entry = zip.GetEntry(path);
        if (entry is null) return new(null, $"The picture {path} isn't in the book.");
        if (entry.Length == 0)
        {
            repairs.Empty++;
            return new(null, $"The picture {path} is an empty file: it is shown as a placeholder.", Drop: true);
        }
        if (entry.Length > MaxImageBytes) return new(null, $"The picture {path} is over {MaxImageBytes / 1024 / 1024} MB and was left out.");
        var type = mediaTypes.GetValueOrDefault(path) is { Length: > 0 } t && t.StartsWith("image/", StringComparison.Ordinal) ? t
            : Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".svg" => "image/svg+xml",
                ".webp" => "image/webp", ".avif" => "image/avif", _ => "application/octet-stream",
            };
        if (!type.StartsWith("image/", StringComparison.Ordinal)) return new(null, $"{path} isn't a picture.");
        if (used[0] + entry.Length > MaxImagesTotalBytes)
            return new(null, $"The book's pictures are over {MaxImagesTotalBytes / 1024 / 1024} MB in all: {path} was left out.");
        used[0] += entry.Length;
        using var s = SafeZip.OpenBounded(entry, budget);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return new($"data:{type};base64,{Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length)}", null);
    }
}

/// <summary>
/// Walks one chapter at a time as a stream. Containers (the body, the sections headings open, divisions and elements no
/// row names) are followed node by node; a block-level element a row names is read as one small tree and handed to its
/// reader; loose text and inline elements between blocks gather into a paragraph. A chapter's blocks wait until the
/// chapter ends, so its notes (written at the end of the file) reach their references; notes in another file are
/// filled in when the book ends.
/// </summary>
public sealed class EpubV2BookWalker : IEpubV2Walker
{
    private readonly EpubV2ImportContext _ctx;
    private readonly EpubV2InlineReader _inline;
    private readonly List<EpubV2ImportedBlock> _chapter = new();
    private readonly List<XNode> _loose = new();
    private readonly EpubBlockMapping? _paragraph;
    private readonly EpubBlockMapping? _chapterBreak;
    // The containers the stream is inside (a section, a poem's article), innermost last.
    private readonly List<EpubV2ElementInfo> _open = new();

    /// <summary>
    /// The longest text a paragraph block takes (4 Dec 2026, the tester's linear-algebra textbook, whose lists of theorems
    /// came in as paragraphs of 19,000 characters and froze the review and the editor). A longer one is split at line
    /// breaks, else at sentence ends, with a warning on its first part.
    /// </summary>
    public const int MaxBlockChars = 6000;

    private static readonly HashSet<string> PoemTypes = new(StringComparer.Ordinal)
        { "z3998:poem", "z3998:verse", "z3998:song", "z3998:hymn", "z3998:lyrics", "z3998:stanza" };
    private static readonly HashSet<string> PoemClasses = new(StringComparer.OrdinalIgnoreCase) { "poem", "poetry", "verse", "stanza", "song", "lyrics" };

    public bool InPoem => _open.Any(i => i.EpubTypes.Any(PoemTypes.Contains) || i.Classes.Any(PoemClasses.Contains));

    public List<EpubV2ImportedBlock> Blocks { get; } = new();

    private static readonly HashSet<string> Skip = new(StringComparer.Ordinal) { "head", "script", "style", "template", "noscript" };
    // Structural elements with no meaning of their own: read as containers without a diagnostic.
    private static readonly HashSet<string> Neutral = new(StringComparer.Ordinal) { "body", "div", "section", "article", "main", "header", "footer", "hgroup", "center" };

    public EpubV2BookWalker(EpubV2ImportContext ctx)
    {
        _ctx = ctx;
        _inline = new EpubV2InlineReader(ctx);
        _paragraph = ctx.Router.Row("paragraph");
        _chapterBreak = ctx.Router.RowByTemplate("file-break");
    }

    public EpubV2ImportContext Ctx => _ctx;
    public EpubV2InlineReader Inline => _inline;

    public EpubV2ImportedBlock Make(EpubBlockMapping row, Dictionary<string, object?> content, XElement? source = null) => new()
    {
        Type = row.BlockType,
        Content = content,
        Source = $"{row.BlockType}/{row.Variant}",
        StartsFile = row.FileSplit == "starts-file",
        Anchor = (string?)source?.Attribute("id"),
    };

    public void Emit(EpubV2ImportedBlock block)
    {
        // A listing caption whose listing never came: kept as the paragraph it was.
        if (PendingCaption is { } waiting && block.Type != "code" && _paragraph is not null)
        {
            PendingCaption = null;
            _chapter.Add(Make(_paragraph, new Dictionary<string, object?> { ["text"] = waiting }));
        }
        if (block.Type == "paragraph" && block.Content.GetValueOrDefault("text") is string { Length: > MaxBlockChars } giant && _paragraph is not null)
        {
            var parts = SplitText(giant, MaxBlockChars);
            block.Content["text"] = parts[0];
            _ctx.Warn(block, "EPUB.BLOCK_SPLIT", "parse_ambiguity", "warning",
                $"A paragraph of {giant.Length:N0} characters was split into {parts.Count} paragraphs, so the editor stays quick.",
                "Check where it was split.", giant[..Math.Min(200, giant.Length)]);
            _chapter.Add(block);
            foreach (var part in parts.Skip(1)) _chapter.Add(Make(_paragraph, new Dictionary<string, object?> { ["text"] = part }));
            return;
        }
        _chapter.Add(block);
    }

    /// <summary>A long text in parts of at most <paramref name="max"/> characters: at line breaks, else after a sentence,
    /// else at a space; never inside a formula (<c>$…$</c>) or a command's braces when that can be avoided.</summary>
    internal static List<string> SplitText(string text, int max)
    {
        var parts = new List<string>();
        var rest = text;
        while (rest.Length > max)
        {
            var window = rest[..max];
            var cut = Safe(window, window.LastIndexOf('\n'));
            if (cut < max / 3) cut = Math.Max(cut, Safe(window, LastSentenceEnd(window)));
            if (cut < max / 3) cut = Math.Max(cut, Safe(window, window.LastIndexOf(' ')));
            if (cut <= 0) cut = max;
            parts.Add(rest[..cut].TrimEnd());
            rest = rest[cut..].TrimStart();
        }
        if (rest.Length > 0 || parts.Count == 0) parts.Add(rest);
        return parts;

        static int LastSentenceEnd(string s)
        {
            for (var i = s.Length - 2; i > 0; i--)
                if (s[i] is '.' or '!' or '?' && s[i + 1] == ' ') return i + 1;
            return -1;
        }
        // A cut inside $…$ or inside braces moves back before it.
        static int Safe(string s, int at)
        {
            while (at > 0)
            {
                var head = s[..at];
                var dollars = head.Count(c => c == '$') - System.Text.RegularExpressions.Regex.Matches(head, @"\\\$").Count;
                var depth = head.Count(c => c == '{') - head.Count(c => c == '}');
                if (dollars % 2 == 0 && depth <= 0) return at;
                at = s.LastIndexOfAny(new[] { ' ', '\n' }, at - 1);
            }
            return at;
        }
    }

    public EpubV2ImportedBlock? Last => _chapter.Count > 0 ? _chapter[^1] : null;
    public void RemoveLast()
    {
        if (_chapter.Count > 0) _chapter.RemoveAt(_chapter.Count - 1);
    }
    public string? PendingCaption { get; set; }

    /// <summary>Reads one chapter's body; false when it has none.</summary>
    public bool ReadChapter(XmlReader r)
    {
        _open.Clear();
        try
        {
            while (r.Read())
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "body") break;
            if (r.NodeType != XmlNodeType.Element || r.LocalName != "body") return false;
            if (r.IsEmptyElement) return true;
            var depth = r.Depth;
            var advanced = false;
            while (advanced || r.Read())
            {
                advanced = false;
                switch (r.NodeType)
                {
                    case XmlNodeType.Element:
                        advanced = StreamElement(r);
                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                        _loose.Add(new XText(r.Value));
                        break;
                    case XmlNodeType.EndElement:
                        FlushLoose();
                        if (r.Depth == depth) return true;
                        // Only a container's end reaches here: a block's element was read whole.
                        if (_open.Count > 0) _open.RemoveAt(_open.Count - 1);
                        break;
                }
            }
            return true;
        }
        finally
        {
            EndChapter();
        }
    }

    /// <summary>One element met while streaming: followed as a container (false: the reader is still on it), or read
    /// whole and handled (true: the reader is already past it).</summary>
    private bool StreamElement(XmlReader r)
    {
        var info = ReadInfo(r);
        var kind = Classify(info, _loose.Any(n => n is XElement || n is XText t && !string.IsNullOrWhiteSpace(t.Value)));
        switch (kind.Kind)
        {
            case EpubV2WalkKind.Skip:
                r.Skip();
                return true;
            case EpubV2WalkKind.Container:
                FlushLoose();
                if (!r.IsEmptyElement) _open.Add(info);
                return false; // its children follow in the stream; its end flushes what they leave
            case EpubV2WalkKind.Phrasing:
                _loose.Add(XNode.ReadFrom(r));
                return true;
            default:
                FlushLoose();
                var el = (XElement)XNode.ReadFrom(r);
                Leaf(el, kind.Route!);
                return true;
        }
    }

    private enum EpubV2WalkKind { Skip, Container, Phrasing, Leaf }

    private (EpubV2WalkKind Kind, EpubV2BlockRoute? Route) Classify(EpubV2ElementInfo info, bool inText)
    {
        if (Skip.Contains(info.Name))
        {
            if (info.Name != "head") _ctx.Count("EPUB.SKIPPED", $"<{info.Name}>", "parse_ambiguity", "info", $"<{info.Name}> elements were skipped: they hold no document content.");
            return (EpubV2WalkKind.Skip, null);
        }
        var route = _ctx.Router.Route(info, _ctx.Epub2);
        if (route is not null) return (route.Container ? EpubV2WalkKind.Container : EpubV2WalkKind.Leaf, route);
        if (_ctx.Router.IsNavigation(info))
        {
            // The book's contents (epub:type="toc" on a page's section or nav that no row took): Lilia's own table of
            // contents block in its place (4 Dec 2026), once per book; the rest of the navigation is left out.
            if (info.EpubTypes.Contains("toc") && _ctx.Router.RowByTemplate("toc") is { } toc)
            {
                FlushLoose();
                EpubV2BlockReaders.Contents(toc, this, null);
                return (EpubV2WalkKind.Skip, null);
            }
            _ctx.Count("EPUB.NAVIGATION_SKIPPED", $"nav {string.Join(' ', info.EpubTypes)}", "parse_ambiguity", "info",
                "The book's own navigation (landmarks, page list) was skipped: Lilia makes its own contents.");
            return (EpubV2WalkKind.Skip, null);
        }
        if (_ctx.Router.IsDroppedMarker(info))
        {
            _ctx.Count("EPUB.PAGE_MARKER", "page break", "auto_shimmed", "info", "Print page markers were left out: a reflowed Lilia document has no print pages.");
            return (EpubV2WalkKind.Skip, null);
        }
        // A picture or a formula standing alone is a block; inside text it is part of the text.
        if (info.Name is "img" or "math" or "svg" && !inText)
        {
            var inner = info.Name == "svg" ? "img" : info.Name;
            if (_ctx.Router.RouteByInner(inner) is { } byInner) return (EpubV2WalkKind.Leaf, byInner);
        }
        if (EpubV2InlineReader.Phrasing.Contains(info.Name) || _ctx.Router.Inline(info) is not null) return (EpubV2WalkKind.Phrasing, null);
        if (!Neutral.Contains(info.Name))
            _ctx.Count("EPUB.UNMAPPED_ELEMENT", $"<{info.Name}>", "parse_ambiguity", "info",
                $"<{info.Name}> has no block mapping in the EPUB catalog: its content was read as text and blocks.",
                "Check that part of the document.");
        return (EpubV2WalkKind.Container, null);
    }

    private static EpubV2ElementInfo ReadInfo(XmlReader r)
    {
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (r.MoveToFirstAttribute())
        {
            do
            {
                if (r.Prefix == "xmlns" || r.LocalName == "xmlns" && r.Prefix.Length == 0) continue;
                var key = r.NamespaceURI == EpubV2Xhtml.Ops.NamespaceName ? "epub:" + r.LocalName : r.LocalName;
                attrs[key] = r.Value;
            } while (r.MoveToNextAttribute());
            r.MoveToElement();
        }
        return EpubV2Xhtml.Info(r.LocalName, attrs);
    }

    /// <summary>An element read whole: its row's reader, or a visible paragraph when the row's template has none.</summary>
    private void Leaf(XElement el, EpubV2BlockRoute route)
    {
        if (EpubV2BlockReaders.ByTemplate.TryGetValue(route.Template, out var reader))
        {
            reader(el, route, this);
            return;
        }
        var text = _inline.Read(el);
        if (text.Length == 0 || _paragraph is null) return;
        var block = Make(_paragraph, new Dictionary<string, object?> { ["text"] = text }, el);
        block.Confidence = 40;
        _ctx.Warn(block, "EPUB.NO_READER", "parse_ambiguity", "warning",
            $"<{el.Name.LocalName}> maps to the block '{route.Row.BlockType}', which the import can't read yet: its text was kept as a paragraph.",
            "Check this block.", el.ToString());
        Emit(block);
    }

    /// <summary>Child nodes of an element already read, handled as a page's body is.</summary>
    public void Children(IEnumerable<XNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node is XText t) { _loose.Add(new XText(t.Value)); continue; }
            if (node is not XElement e) continue;
            var info = EpubV2Xhtml.Info(e);
            var (kind, route) = Classify(info, _loose.Any(n => n is XElement || n is XText x && !string.IsNullOrWhiteSpace(x.Value)));
            switch (kind)
            {
                case EpubV2WalkKind.Skip: break;
                case EpubV2WalkKind.Phrasing: _loose.Add(e); break;
                case EpubV2WalkKind.Container:
                    FlushLoose();
                    _open.Add(info);
                    try { Children(e.Nodes()); }
                    finally { _open.RemoveAt(_open.Count - 1); }
                    FlushLoose();
                    break;
                default:
                    FlushLoose();
                    Leaf(e, route!);
                    break;
            }
        }
        FlushLoose();
    }

    /// <summary>Loose text and inline elements between blocks, as one paragraph.</summary>
    private void FlushLoose()
    {
        if (_loose.Count == 0) return;
        var nodes = _loose.ToList();
        _loose.Clear();
        if (_paragraph is null) return;
        var text = _inline.Read(nodes);
        if (text.Length == 0) return;
        // A lone formula or picture among the loose nodes is a block of its own.
        var elements = nodes.OfType<XElement>().ToList();
        if (elements.Count == 1 && nodes.OfType<XText>().All(x => string.IsNullOrWhiteSpace(x.Value)) && elements[0].Name.LocalName is "math" or "img")
        {
            var route = _ctx.Router.RouteByInner(elements[0].Name.LocalName);
            if (route is not null && EpubV2BlockReaders.ByTemplate.TryGetValue(route.Template, out var reader)) { reader(elements[0], route, this); return; }
        }
        Emit(Make(_paragraph, new Dictionary<string, object?> { ["text"] = text }));
    }

    /// <summary>The chapter's blocks join the book: a chapter break first, unless the chapter opens with a block whose
    /// row starts a file anyway (a level-1 heading); notes found in the chapter are filled in.</summary>
    public void EndChapter()
    {
        FlushLoose();
        if (PendingCaption is { } waiting && _paragraph is not null)
            _chapter.Add(Make(_paragraph, new Dictionary<string, object?> { ["text"] = waiting }));
        PendingCaption = null;
        if (_chapter.Count == 0) return;
        if (Blocks.Count > 0 && !_chapter[0].StartsFile && _chapterBreak is not null)
            Blocks.Add(Make(_chapterBreak, new Dictionary<string, object?>()));
        foreach (var b in _chapter) FillNotes(b, final: false);
        Blocks.AddRange(_chapter);
        _chapter.Clear();
    }

    /// <summary>The end of the book: notes from other files filled in, labels kept where something points at them.</summary>
    public void Finish()
    {
        EndChapter();
        foreach (var b in Blocks)
        {
            FillNotes(b, final: true);
            if (b.Anchor is { } id && _ctx.Referenced.Contains(id) && !b.Content.ContainsKey("label")) b.Content["label"] = id;
        }
    }

    private void FillNotes(EpubV2ImportedBlock block, bool final)
    {
        var missing = new List<string>();
        foreach (var key in block.Content.Keys.ToList())
            block.Content[key] = Fill(block.Content[key], final, missing);
        foreach (var id in missing)
            _ctx.Warn(block, "EPUB.NOTE_NOT_FOUND", "parse_ambiguity", "warning",
                $"A note reference points at '{id}', which isn't in the book: the reference was removed.", "Add the note's text in the editor.");
    }

    private object? Fill(object? value, bool final, List<string> missing)
    {
        switch (value)
        {
            case string s:
            {
                // A link to a note (an EPUB 2 book's noteref has no epub:type): the note itself, once its text is known.
                if (s.Contains("@ref{", StringComparison.Ordinal) || s.Contains(@"\eqref{", StringComparison.Ordinal))
                    s = System.Text.RegularExpressions.Regex.Replace(s, @"(?:@ref|\\eqref)\{([^{}]+)\}",
                        m => _ctx.Notes.TryGetValue(m.Groups[1].Value, out var note) ? $"\\footnote{{{note}}}" : m.Value);
                if (!s.Contains(EpubV2InlineReader.NoteOpen)) return s;
                // \footnote{marker} in text; a bare marker is a footnote block's whole text.
                return System.Text.RegularExpressions.Regex.Replace(s, $@"(\\footnote\{{)?{EpubV2InlineReader.NoteOpen}([^{EpubV2InlineReader.NoteClose}]*){EpubV2InlineReader.NoteClose}(?(1)\}})", m =>
                {
                    var id = m.Groups[2].Value;
                    var wrapped = m.Groups[1].Success;
                    if (_ctx.Notes.TryGetValue(id, out var text)) return wrapped ? $"\\footnote{{{text}}}" : text;
                    if (!final) return m.Value;
                    missing.Add(id);
                    return "";
                });
            }
            case List<object?> list:
                for (var i = 0; i < list.Count; i++) list[i] = Fill(list[i], final, missing);
                return list;
            case Dictionary<string, object?> dict:
                foreach (var k in dict.Keys.ToList()) dict[k] = Fill(dict[k], final, missing);
                return dict;
            default:
                return value;
        }
    }
}

/// <summary>
/// A page's text with HTML's named entities (<c>&amp;nbsp;</c>, <c>&amp;eacute;</c>, <c>&amp;mdash;</c>) written as
/// character references, which XML reads without a DTD, and a bare <c>&amp;</c> (<c>AT&amp;T</c>) as <c>&amp;amp;</c>.
/// The five XML entities pass through. Read a character at a time over a buffered reader: the page is never held whole.
/// </summary>
public sealed class EpubV2EntityReader : TextReader
{
    private readonly TextReader _inner;
    private readonly Queue<char> _pending = new();

    public EpubV2EntityReader(TextReader inner) => _inner = inner;

    private static readonly HashSet<string> Xml = new(StringComparer.Ordinal) { "amp", "lt", "gt", "quot", "apos" };

    public override int Peek()
    {
        if (_pending.Count == 0 && !Fill()) return -1;
        return _pending.Peek();
    }

    public override int Read()
    {
        if (_pending.Count == 0 && !Fill()) return -1;
        return _pending.Dequeue();
    }

    public override int Read(char[] buffer, int index, int count)
    {
        var n = 0;
        while (n < count)
        {
            if (_pending.Count == 0 && !Fill()) break;
            buffer[index + n++] = _pending.Dequeue();
        }
        return n;
    }

    public override int Read(Span<char> buffer)
    {
        var n = 0;
        while (n < buffer.Length)
        {
            if (_pending.Count == 0 && !Fill()) break;
            buffer[n++] = _pending.Dequeue();
        }
        return n;
    }

    private bool Fill()
    {
        var c = _inner.Read();
        if (c < 0) return false;
        if (c != '&')
        {
            _pending.Enqueue((char)c);
            return true;
        }
        var name = new StringBuilder();
        int next;
        while ((next = _inner.Peek()) >= 0 && name.Length < 40 && (char.IsAsciiLetterOrDigit((char)next) || name.Length == 0 && next == '#' || name.Length > 0 && name[0] == '#' && (next == 'x' || next == 'X')))
            name.Append((char)_inner.Read());
        if (_inner.Peek() == ';' && name.Length > 0)
        {
            _inner.Read();
            var n = name.ToString();
            if (n[0] == '#' || Xml.Contains(n)) { Enqueue($"&{n};"); return true; }
            var decoded = WebUtility.HtmlDecode($"&{n};");
            if (decoded != $"&{n};")
            {
                foreach (var rune in decoded.EnumerateRunes()) Enqueue($"&#{rune.Value};");
                return true;
            }
            Enqueue($"&amp;{n};");
            return true;
        }
        Enqueue("&amp;" + name);
        return true;
    }

    private void Enqueue(string s)
    {
        foreach (var ch in s) _pending.Enqueue(ch);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}
