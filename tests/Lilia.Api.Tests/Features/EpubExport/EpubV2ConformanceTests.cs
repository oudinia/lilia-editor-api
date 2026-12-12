using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB's accessibility conformance claim (12 Dec 2026, the accessible-maths audit): written only after the full
/// check passed on an EPUB 3 book, and it says who checked (Lilia's automated check), never a human audit.
/// </summary>
public class EpubV2ConformanceTests
{
    private static readonly Dictionary<string, string> BothTools = new()
    {
        ["epubcheck"] = "EPUBCheck v5.4.0", ["ace"] = "DAISY Ace 1.4.6",
    };

    private static EpubV2GateReport Report(bool passed, Dictionary<string, string>? tools = null, string? unavailable = null,
        string? timedOut = null, (int, int)? sample = null) =>
        new(passed, "epub-3.4", Array.Empty<EpubV2Finding>(), tools ?? BothTools, unavailable) { TimedOut = timedOut, AceChapters = sample };

    [Fact]
    public void Only_a_full_pass_on_EPUB_3_with_Ace_claims()
    {
        EpubV2Conformance.CanClaim(Report(true), isEpub2: false).Should().BeTrue();

        EpubV2Conformance.CanClaim(Report(false), false).Should().BeFalse("the check failed");
        EpubV2Conformance.CanClaim(Report(true), isEpub2: true).Should().BeFalse("Ace doesn't check EPUB 2");
        EpubV2Conformance.CanClaim(Report(true, sample: (40, 300)), false).Should().BeFalse("Ace read a sample, not the whole book");
        EpubV2Conformance.CanClaim(Report(true, timedOut: "ace"), false).Should().BeFalse();
        EpubV2Conformance.CanClaim(Report(true, unavailable: "Ace missing"), false).Should().BeFalse();
        EpubV2Conformance.CanClaim(Report(true, new() { ["epubcheck"] = "EPUBCheck v5.4.0", ["ace"] = "not run (EPUBCheck only, as asked)" }), false)
            .Should().BeFalse("EPUBCheck only, the writer's choice");
        EpubV2Conformance.CanClaim(Report(true, new() { ["epubcheck"] = "EPUBCheck v5.4.0" }), false).Should().BeFalse("no Ace at all");
    }

    [Fact]
    public void Certified_by_names_the_automated_check_and_its_tools()
    {
        EpubV2Conformance.CertifiedBy(BothTools).Should().Be("Lilia automated check (EPUBCheck v5.4.0, DAISY Ace 1.4.6)");
        EpubV2Conformance.CertifiedBy(new Dictionary<string, string> { ["epubcheck"] = "5.4.0", ["ace"] = "1.4.6" })
            .Should().Be("Lilia automated check (EPUBCheck 5.4.0, DAISY Ace 1.4.6)");
    }

    private const string Opf = """
        <?xml version="1.0" encoding="UTF-8"?>
        <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="pub-id">
        <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
        <dc:title>Book</dc:title>
        <meta property="schema:accessibilitySummary">This publication has a navigable table of contents.</meta>
        </metadata>
        <manifest/>
        <spine/>
        </package>
        """;

    [Fact]
    public void The_claim_goes_inside_metadata_once_and_the_summary_says_how_it_was_checked()
    {
        var claimed = EpubV2Conformance.AddClaim(Opf, "Lilia automated check (EPUBCheck v5.4.0, DAISY Ace 1.4.6)");

        claimed.Should().Contain("<meta property=\"dcterms:conformsTo\">EPUB Accessibility 1.1 - WCAG 2.2 Level AA</meta>")
            .And.Contain("<meta property=\"a11y:certifiedBy\">Lilia automated check (EPUBCheck v5.4.0, DAISY Ace 1.4.6)</meta>")
            .And.Contain("table of contents. It passed an automated accessibility check (EPUBCheck and DAISY Ace) against WCAG 2.2 Level AA when it was exported.</meta>");
        claimed.IndexOf("dcterms:conformsTo", StringComparison.Ordinal).Should().BeLessThan(claimed.IndexOf("</metadata>", StringComparison.Ordinal));
        EpubV2Conformance.AddClaim(claimed, "x").Should().Be(claimed, "a book already claimed isn't claimed twice");
    }

    [Fact]
    public void Writing_the_claim_keeps_the_mimetype_first_and_stored()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lilia-claim-{Guid.NewGuid():N}.epub");
        try
        {
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using (var w = new StreamWriter(zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open(), new UTF8Encoding(false)))
                    w.Write("application/epub+zip");
                using (var w = new StreamWriter(zip.CreateEntry("EPUB/package.opf").Open(), new UTF8Encoding(false))) w.Write(Opf);
                using (var w = new StreamWriter(zip.CreateEntry("EPUB/ch001.xhtml").Open(), new UTF8Encoding(false))) w.Write("<html/>");
            }

            EpubV2Conformance.Claim(path, "Lilia automated check");

            using var read = ZipFile.OpenRead(path);
            read.Entries[0].FullName.Should().Be("mimetype");
            read.Entries[0].CompressedLength.Should().Be(read.Entries[0].Length, "the mimetype stays stored, uncompressed");
            read.Entries.Select(e => e.FullName).Should().Contain(new[] { "EPUB/package.opf", "EPUB/ch001.xhtml" });
            using var r = new StreamReader(read.GetEntry("EPUB/package.opf")!.Open());
            r.ReadToEnd().Should().Contain("dcterms:conformsTo");
            // The raw bytes: "mimetype" then its content right after the first local header (EPUB OCF's rule).
            Encoding.ASCII.GetString(File.ReadAllBytes(path), 30, 28).Should().Be("mimetypeapplication/epub+zip");
        }
        finally { File.Delete(path); }
    }
}
