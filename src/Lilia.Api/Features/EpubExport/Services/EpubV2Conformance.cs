using System.IO.Compression;
using System.Text;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// The EPUB's accessibility conformance claim (12 Dec 2026, the accessible-maths audit's item 4: the European Accessibility
/// Act expects a book to say which standard it meets, and Lilia's books never did, even after Ace passed).
///
/// <para>Written only when the check before download passed on an EPUB 3 book with Ace reading <b>every</b> chapter:
/// never by default, never for EPUB 2 (Ace doesn't check it), never for a sample of a big book, never for "EPUBCheck only".
/// That is the rule the EPUB catalog set for <c>dcterms:conformsTo</c> on 22 Nov ("only after an accessibility check passes").</para>
///
/// <para>What it writes, inside <c>&lt;metadata&gt;</c> of <c>EPUB/package.opf</c> (EPUB Accessibility 1.1, section 2):</para>
/// <list type="bullet">
/// <item><c>dcterms:conformsTo</c> = "EPUB Accessibility 1.1 - WCAG 2.2 Level AA";</item>
/// <item><c>a11y:certifiedBy</c> = who evaluated it: Lilia's automated check, naming the tools and their versions, so no
/// reader takes it for a human audit;</item>
/// <item>and a sentence added to <c>schema:accessibilitySummary</c> saying the same.</item>
/// </list>
/// <para><c>dcterms</c> and <c>a11y</c> are reserved prefixes in EPUB 3, so no <c>prefix</c> attribute is needed.</para>
/// </summary>
public static class EpubV2Conformance
{
    public const string ConformsTo = "EPUB Accessibility 1.1 - WCAG 2.2 Level AA";

    /// <summary>Whether a passed check is enough to claim: EPUB 3, Ace ran on every chapter.</summary>
    public static bool CanClaim(EpubV2GateReport report, bool isEpub2) =>
        report.Passed && report.Unavailable is null && report.TimedOut is null && !isEpub2
        && report.AceChapters is null
        && report.Tools.TryGetValue("ace", out var ace) && !ace.StartsWith("not ", StringComparison.Ordinal);

    /// <summary>Who evaluated the book, for <c>a11y:certifiedBy</c>: "Lilia automated check (EPUBCheck 5.4.0, DAISY Ace 1.4.6)".</summary>
    public static string CertifiedBy(IReadOnlyDictionary<string, string> tools)
    {
        var names = new List<string>();
        if (tools.TryGetValue("epubcheck", out var e)) names.Add(e.Contains("EPUBCheck", StringComparison.OrdinalIgnoreCase) ? e : $"EPUBCheck {e}");
        if (tools.TryGetValue("ace", out var a)) names.Add(a.Contains("Ace", StringComparison.OrdinalIgnoreCase) ? a : $"DAISY Ace {a}");
        return names.Count == 0 ? "Lilia automated check" : $"Lilia automated check ({string.Join(", ", names)})";
    }

    /// <summary>The package document with the claim added (unchanged if it already has one).</summary>
    public static string AddClaim(string opf, string certifiedBy)
    {
        if (opf.Contains("dcterms:conformsTo", StringComparison.Ordinal)) return opf;
        var end = opf.IndexOf("</metadata>", StringComparison.Ordinal);
        if (end < 0) return opf;
        var sb = new StringBuilder(opf.Length + 400);
        sb.Append(opf, 0, end);
        sb.Append("<meta property=\"dcterms:conformsTo\">").Append(EpubV2Xml.Text(ConformsTo)).Append("</meta>\n");
        sb.Append("<meta property=\"a11y:certifiedBy\">").Append(EpubV2Xml.Text(certifiedBy)).Append("</meta>\n");
        sb.Append(opf, end, opf.Length - end);
        var result = sb.ToString();
        // The summary says how it was checked, in words a reader sees in their app's accessibility panel.
        const string open = "<meta property=\"schema:accessibilitySummary\">";
        var s = result.IndexOf(open, StringComparison.Ordinal);
        if (s >= 0)
        {
            var close = result.IndexOf("</meta>", s, StringComparison.Ordinal);
            if (close > 0)
                result = result.Insert(close, EpubV2Xml.Text(
                    " It passed an automated accessibility check (EPUBCheck and DAISY Ace) against WCAG 2.2 Level AA when it was exported."));
        }
        return result;
    }

    /// <summary>Writes the claim into the book on disk. The <c>mimetype</c> entry stays first and stored.</summary>
    public static void Claim(string epubPath, string certifiedBy)
    {
        using var zip = ZipFile.Open(epubPath, ZipArchiveMode.Update);
        var entry = zip.GetEntry("EPUB/package.opf");
        if (entry is null) return;
        string opf;
        using (var r = new StreamReader(entry.Open(), new UTF8Encoding(false))) opf = r.ReadToEnd();
        var claimed = AddClaim(opf, certifiedBy);
        if (ReferenceEquals(claimed, opf) || claimed == opf) return;
        entry.Delete();
        var fresh = zip.CreateEntry("EPUB/package.opf", CompressionLevel.Optimal);
        using var w = new StreamWriter(fresh.Open(), new UTF8Encoding(false));
        w.Write(claimed);
    }
}
