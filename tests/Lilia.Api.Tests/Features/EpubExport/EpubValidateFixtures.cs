using System.IO.Compression;
using System.Text;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// Small EPUB files for the upload validator's tests (12 Dec 2026), written by hand: a valid EPUB 3 with its
/// accessibility metadata (EPUBCheck and Ace pass it), and the same with a chapter, entries or encryption changed.
/// </summary>
public static class EpubValidateFixtures
{
    public const string GoodParagraph = "<p>Alice was beginning to get very tired of sitting by her sister on the bank.</p>";

    /// <summary>A valid EPUB 3 book at <paramref name="path"/>: one chapter holding <paramref name="body"/>.</summary>
    public static string Epub3(string path, string body = GoodParagraph, Action<ZipArchive>? more = null, string mimetype = "application/epub+zip",
        bool withMimetype = true)
    {
        if (File.Exists(path)) File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        if (withMimetype) Add(zip, "mimetype", mimetype, CompressionLevel.NoCompression);
        Add(zip, "META-INF/container.xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
              <rootfiles><rootfile full-path="EPUB/package.opf" media-type="application/oebps-package+xml"/></rootfiles>
            </container>
            """);
        Add(zip, "EPUB/package.opf", """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid" xml:lang="en">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uid">urn:uuid:6f1c6a52-2b0b-4c39-9d5e-0c0c1e5a9b11</dc:identifier>
                <dc:title>A Small Book</dc:title>
                <dc:language>en</dc:language>
                <meta property="dcterms:modified">2026-12-12T00:00:00Z</meta>
                <meta property="schema:accessMode">textual</meta>
                <meta property="schema:accessModeSufficient">textual</meta>
                <meta property="schema:accessibilityFeature">structuralNavigation</meta>
                <meta property="schema:accessibilityFeature">tableOfContents</meta>
                <meta property="schema:accessibilityHazard">none</meta>
                <meta property="schema:accessibilitySummary">A short text-only book with a table of contents and headings.</meta>
              </metadata>
              <manifest>
                <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
                <item id="ch1" href="ch1.xhtml" media-type="application/xhtml+xml"/>
              </manifest>
              <spine><itemref idref="ch1"/></spine>
            </package>
            """);
        Add(zip, "EPUB/nav.xhtml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE html>
            <html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops" lang="en" xml:lang="en">
            <head><title>Contents</title></head>
            <body>
            <nav epub:type="toc" id="toc"><h1>Contents</h1><ol><li><a href="ch1.xhtml">Chapter 1</a></li></ol></nav>
            </body>
            </html>
            """);
        Add(zip, "EPUB/ch1.xhtml", $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE html>
            <html xmlns="http://www.w3.org/1999/xhtml" lang="en" xml:lang="en">
            <head><title>Chapter 1</title></head>
            <body>
            <section><h1>Chapter 1</h1>
            {body}
            <p>So she was considering in her own mind whether the pleasure of making a daisy-chain would be worth the trouble.</p>
            </section>
            </body>
            </html>
            """);
        more?.Invoke(zip);
        return path;
    }

    /// <summary>An encryption file naming each algorithm once, for one font.</summary>
    public static string Encryption(params string[] algorithms) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
        + "<encryption xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\" xmlns:enc=\"http://www.w3.org/2001/04/xmlenc#\">\n"
        + string.Concat(algorithms.Select((a, i) =>
            $"  <enc:EncryptedData><enc:EncryptionMethod Algorithm=\"{a}\"/><enc:CipherData><enc:CipherReference URI=\"EPUB/fonts/f{i}.otf\"/></enc:CipherData></enc:EncryptedData>\n"))
        + "</encryption>\n";

    public static void Add(ZipArchive zip, string name, string text, CompressionLevel level = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(name, level);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(text);
    }
}
