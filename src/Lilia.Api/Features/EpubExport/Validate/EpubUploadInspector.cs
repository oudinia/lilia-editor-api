using System.IO.Compression;
using System.Xml;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Core.Security;

namespace Lilia.Api.Features.EpubValidate;

/// <summary>Why an uploaded file isn't checked: a code for the page, a sentence for the person, and the HTTP status.</summary>
public sealed class EpubUploadRefusedException(string code, string message, int status = StatusCodes.Status400BadRequest) : Exception(message)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
}

/// <summary>What the inspection learned about a book before the checkers run.</summary>
public sealed record EpubUploadInspection(
    string? PackageVersion, string? PackagePath, int Entries, long UnpackedBytes, IReadOnlyList<EpubV2BlockSpan> Blocks)
{
    /// <summary>EPUB 3 (Ace applies); an EPUB 2 book (or one whose package can't be read) is checked by EPUBCheck only.</summary>
    public bool IsEpub3 => PackageVersion is { Length: > 0 } v && v.TrimStart().StartsWith('3');
}

/// <summary>
/// The checks on an uploaded .epub before any checker runs (12 Dec 2026, the EPUB validator, step 1), all on the file on
/// disk, reading only the zip's index and a few small entries through <see cref="SafeZip"/>'s counted streams:
/// <list type="number">
/// <item>it is a zip (not cut short), within the zip-bomb limits (<see cref="ZipLimitsOptions"/>: entry count, each
/// entry's and the total unpacked size, the packing ratio);</item>
/// <item>it has a <c>mimetype</c> entry saying <c>application/epub+zip</c> (EPUBCheck reports whether it is first and
/// stored: that's a finding, not a refusal);</item>
/// <item>it isn't protected by DRM (<see cref="DrmScheme"/>): only font obfuscation is allowed in
/// <c>META-INF/encryption.xml</c>;</item>
/// <item>its package version (EPUB 2 or 3: Ace checks EPUB 3 only) and, for Ace's sample on a big book, its block-level
/// elements per spine document.</item>
/// </list>
/// </summary>
public static class EpubUploadInspector
{
    /// <summary>IDPF font obfuscation (EPUB 3 OCF): allowed, the book's text is readable.</summary>
    public const string IdpfFontObfuscation = "http://www.idpf.org/2008/embedding";

    /// <summary>Adobe font obfuscation (EPUB 2 era): allowed.</summary>
    public const string AdobeFontObfuscation = "http://ns.adobe.com/pdf/enc#RC";

    private const long SmallEntryBytes = 2 * 1024 * 1024;

    // The elements counted as blocks for Ace's sample (the export's blocks are paragraphs, headings, list items, tables,
    // figures, quotations, code and display maths).
    private static readonly HashSet<string> BlockElements = new(StringComparer.Ordinal)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6", "li", "dt", "dd", "table", "figure", "blockquote", "pre", "math", "aside",
    };

    public static EpubUploadInspection Inspect(string path, ZipLimitsOptions? limits = null)
    {
        limits ??= ZipLimitsOptions.Default;
        ZipArchive zip;
        try
        {
            zip = ZipFile.OpenRead(path);
        }
        catch (InvalidDataException ex)
        {
            throw new EpubUploadRefusedException("epub_not_zip",
                $"This file isn't an EPUB: an EPUB is a zip file, and {UnsafeZipException.Damaged(ex)}.");
        }
        using (zip)
        {
            try
            {
                SafeZip.CheckHeaders(zip, limits);
            }
            catch (UnsafeZipException ex)
            {
                throw new EpubUploadRefusedException("epub_too_large", ex.ForBook, StatusCodes.Status413PayloadTooLarge);
            }
            var budget = new ZipBudget(limits);

            var mimetype = zip.GetEntry("mimetype");
            if (mimetype is null)
                throw new EpubUploadRefusedException("epub_not_epub",
                    "This file is a zip but not an EPUB: it has no \"mimetype\" file (an EPUB's first file says application/epub+zip).");
            var type = ReadSmall(mimetype, budget, 1024)?.Trim();
            if (type != "application/epub+zip")
                throw new EpubUploadRefusedException("epub_not_epub",
                    $"This file is a zip but not an EPUB: its \"mimetype\" file says \"{Shorten(type)}\", not application/epub+zip.");

            if (DrmScheme(zip, budget) is { } drm)
                throw new EpubUploadRefusedException("epub_drm",
                    $"This book is protected by DRM ({drm}): its pages are encrypted, so no checker can read them. "
                    + "Check the file as it was before the protection was added (the one you or your publisher made).",
                    StatusCodes.Status422UnprocessableEntity);

            var (version, opfPath, spine) = Package(zip, budget);
            var blocks = spine.Count > 0 ? Blocks(zip, budget, spine) : Array.Empty<EpubV2BlockSpan>();
            return new EpubUploadInspection(version, opfPath, zip.Entries.Count, zip.Entries.Sum(e => e.Length), blocks);
        }
    }

    /// <summary>
    /// The DRM the book carries, named, or null when it has none. Encryption other than font obfuscation is DRM:
    /// every <c>EncryptionMethod</c> in <c>META-INF/encryption.xml</c> must be <see cref="IdpfFontObfuscation"/> or
    /// <see cref="AdobeFontObfuscation"/>. A Readium LCP licence (<c>META-INF/license.lcpl</c>) or Apple FairPlay's
    /// <c>META-INF/sinf.xml</c> is DRM too, whatever the encryption file says. An encryption file that can't be read is
    /// left to EPUBCheck, which reports it.
    /// </summary>
    public static string? DrmScheme(ZipArchive zip, ZipBudget? budget = null)
    {
        budget ??= new ZipBudget(ZipLimitsOptions.Default);
        if (zip.GetEntry("META-INF/license.lcpl") is not null) return "Readium LCP";
        if (zip.GetEntry("META-INF/sinf.xml") is not null) return "Apple FairPlay";
        var encryption = zip.GetEntry("META-INF/encryption.xml");
        if (encryption is null) return null;
        var algorithms = new List<string>();
        try
        {
            using var stream = SafeZip.OpenBounded(encryption, budget);
            using var reader = XmlReader.Create(stream, SafeXml);
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "EncryptionMethod" && reader.GetAttribute("Algorithm") is { } a)
                    algorithms.Add(a.Trim());
        }
        catch (XmlException)
        {
            return null;
        }
        var other = algorithms.Where(a => a is not (IdpfFontObfuscation or AdobeFontObfuscation)).ToList();
        if (other.Count == 0) return null;
        if (zip.GetEntry("META-INF/rights.xml") is not null) return "Adobe ADEPT";
        return "encrypted content: " + string.Join(", ", other.Distinct().Select(a => a.Contains('#') ? a[(a.LastIndexOf('#') + 1)..] : a).Take(3));
    }

    /// <summary>The package's version, its path, and its spine's documents in reading order (paths in the zip).</summary>
    internal static (string? Version, string? OpfPath, List<string> Spine) Package(ZipArchive zip, ZipBudget budget)
    {
        var spine = new List<string>();
        var container = zip.GetEntry("META-INF/container.xml");
        if (container is null) return (null, null, spine);
        string? opfPath = null;
        try
        {
            using var stream = SafeZip.OpenBounded(container, budget);
            using var reader = XmlReader.Create(stream, SafeXml);
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "rootfile" && reader.GetAttribute("full-path") is { Length: > 0 } p)
                {
                    opfPath = p;
                    break;
                }
        }
        catch (XmlException) { return (null, null, spine); }
        if (opfPath is null || zip.GetEntry(opfPath) is not { } opf || opf.Length > SmallEntryBytes * 4) return (null, opfPath, spine);

        string? version = null;
        var items = new Dictionary<string, (string Href, string Type)>(StringComparer.Ordinal);
        var order = new List<string>();
        try
        {
            using var stream = SafeZip.OpenBounded(opf, budget);
            using var reader = XmlReader.Create(stream, SafeXml);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                switch (reader.LocalName)
                {
                    case "package": version = reader.GetAttribute("version"); break;
                    case "item" when reader.GetAttribute("id") is { } id && reader.GetAttribute("href") is { } href:
                        items.TryAdd(id, (href, reader.GetAttribute("media-type") ?? ""));
                        break;
                    case "itemref" when reader.GetAttribute("idref") is { } idref: order.Add(idref); break;
                }
            }
        }
        catch (XmlException) { return (version, opfPath, spine); }
        var folder = opfPath.Contains('/') ? opfPath[..(opfPath.LastIndexOf('/') + 1)] : "";
        foreach (var idref in order)
            if (items.TryGetValue(idref, out var item) && item.Type.Contains("html", StringComparison.OrdinalIgnoreCase))
                spine.Add(Resolve(folder, Uri.UnescapeDataString(item.Href.Split('#')[0])));
        return (version, opfPath, spine);
    }

    /// <summary>
    /// One span per block-level element of each spine document (its file name and element name), for Ace's sample
    /// (<see cref="EpubV2Gate.AceSample"/>): read as a stream, nothing kept but the counts. A document that isn't
    /// well-formed counts the blocks read before the fault (EPUBCheck reports the fault).
    /// </summary>
    internal static IReadOnlyList<EpubV2BlockSpan> Blocks(ZipArchive zip, ZipBudget budget, IReadOnlyList<string> spine)
    {
        var spans = new List<EpubV2BlockSpan>();
        var number = 0;
        foreach (var path in spine.Distinct(StringComparer.Ordinal))
        {
            if (zip.GetEntry(path) is not { } entry) continue;
            var file = Path.GetFileName(path);
            var before = spans.Count;
            try
            {
                using var stream = SafeZip.OpenBounded(entry, budget);
                using var reader = XmlReader.Create(stream, SafeXml);
                while (reader.Read())
                    if (reader.NodeType == XmlNodeType.Element && BlockElements.Contains(reader.LocalName))
                        spans.Add(new EpubV2BlockSpan(file, 0, 0, ++number, Guid.Empty, reader.LocalName, "",
                            Array.Empty<(string, string)>(), Array.Empty<string>()));
            }
            catch (XmlException) { }
            // A chapter with no block (a cover picture, say) still counts as one, so Ace's sample knows it exists.
            if (spans.Count == before)
                spans.Add(new EpubV2BlockSpan(file, 0, 0, ++number, Guid.Empty, "document", "", Array.Empty<(string, string)>(), Array.Empty<string>()));
        }
        return spans;
    }

    // No DTD is read or fetched (an XHTML 1.1 doctype in an EPUB 2 chapter is skipped, not followed).
    private static readonly XmlReaderSettings SafeXml = new()
    {
        DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreComments = true, IgnoreWhitespace = true,
        MaxCharactersFromEntities = 1024, CloseInput = false,
    };

    private static string Resolve(string folder, string href)
    {
        var parts = new List<string>();
        foreach (var part in (folder + href).Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }
        return string.Join('/', parts);
    }

    private static string? ReadSmall(ZipArchiveEntry entry, ZipBudget budget, int max)
    {
        if (entry.Length > max) return new string('?', 40);
        using var stream = SafeZip.OpenBounded(entry, budget);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string Shorten(string? text) => text is null ? "" : text.Length > 40 ? text[..40] + "…" : text;
}
