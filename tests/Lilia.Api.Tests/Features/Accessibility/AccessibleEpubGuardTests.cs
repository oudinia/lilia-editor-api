using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Features.EpubExport;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Accessibility;

/// <summary>
/// The accessible EPUB's guard (13 Dec 2026), on the same thesis as the PDF's (A11yThesis): exported by the API's own
/// exporter (its KaTeX, its spoken maths, its TeX pictures), then checked as a download with <c>?check=true</c> is:
/// EPUBCheck and DAISY Ace through the export's gate. Then:
/// <list type="bullet">
/// <item>0 errors from either tool;</item>
/// <item>every formula is MathML with exactly one alttext, in words (13 Dec: a second alttext made a chapter unreadable XML);</item>
/// <item>the check allows the conformance claim, the claim is written (dcterms:conformsTo, a11y:certifiedBy), and
/// EPUBCheck still finds nothing in the claimed book.</item>
/// </list>
/// Category A11yGuard (see AccessiblePdfGuardTests), and RequiresEpubCheck + Nightly like the other checker tests, so
/// the ordinary run leaves it out. The tools' install is in EpubV2ValidationTests' summary.
/// </summary>
[Trait("Category", "A11yGuard")]
[Trait("Category", "RequiresEpubCheck")]
[Trait("Category", "Nightly")]
public class AccessibleEpubGuardTests : IntegrationTestBase
{
    private static readonly XNamespace MathMl = "http://www.w3.org/1998/Math/MathML";
    private readonly ITestOutputHelper _out;

    public AccessibleEpubGuardTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    [Fact]
    public async Task The_thesis_EPUB_passes_EPUBCheck_and_Ace_with_one_alttext_per_formula_and_claims_conformance()
    {
        var dir = AccessiblePdfGuardTests.OutDir;
        Directory.CreateDirectory(dir);
        using var scope = Fixture.Factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        var catalog = await services.GetRequiredService<EpubV2CatalogProvider>().GetAsync();
        var target = EpubV2Target.Resolve(catalog, "3.4", out var why) ?? throw new InvalidOperationException(why);
        var exporter = services.GetRequiredService<EpubV2Exporter>();
        var gate = services.GetRequiredService<EpubV2Gate>();

        var path = Path.Combine(dir, "thesis.epub");
        EpubV2ExportResult result;
        await using (var file = File.Create(path))
            result = await exporter.ExportAsync(A11yThesis.EpubSource(), target, file);
        foreach (var w in result.Warnings) _out.WriteLine("export warning: " + w);

        // 1. EPUBCheck and Ace, as the download's check runs them.
        var report = await gate.CheckAsync(path, result, target);
        foreach (var f in report.Findings) _out.WriteLine($"{f.Tool} {f.Severity} {f.Id} {f.Message} ({f.File}:{f.Line}, block {f.Block} {f.BlockType})");
        Summary($"EPUB: {string.Join(", ", report.Tools.Select(t => $"{t.Key} {t.Value}"))}; {report.Errors} errors, {report.Warnings} warnings");
        // The errors first: a broken chapter also stops Ace, and its "not fully checked" would hide why.
        report.Findings.Where(f => f.Blocks).Select(f => $"{f.Tool} {f.Severity} {f.Id} {f.Message} ({f.File}:{f.Line})")
            .Should().BeEmpty("EPUBCheck and Ace find no error in the thesis");
        report.Unavailable.Should().BeNull("EPUBCheck and Ace are installed (EpubV2ValidationTests' summary) and read every chapter");
        report.Tools.Keys.Should().Contain(["epubcheck", "ace"]);
        report.Passed.Should().BeTrue();

        // 2. Every formula: MathML, one alttext, in words.
        var epub = await File.ReadAllBytesAsync(path);
        var maths = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(MathMl + "math")).ToList();
        var alts = maths.Select(m => (string?)m.Attribute("alttext")).ToList();
        var rawTags = EpubV2Fixtures.Xhtml(epub).Keys.Select(k => EpubV2Fixtures.Entry(epub, k))
            .SelectMany(x => Regex.Matches(x, "<math\\b[^>]*>").Select(m => m.Value)).ToList();
        Summary($"EPUB: {maths.Count} formulas as MathML, {alts.Count(a => !string.IsNullOrWhiteSpace(a))} with alttext; {result.Pictures} pictures");
        maths.Count.Should().BeGreaterThanOrEqualTo(A11yThesis.Equations.Length, "every formula is MathML, none a picture");
        rawTags.Should().HaveCount(maths.Count).And.OnlyContain(t => Regex.Matches(t, "\\balttext=").Count == 1, "one alttext per formula");
        alts.Should().OnlyContain(a => !string.IsNullOrWhiteSpace(a) && !a.Contains('\\'), "each alttext is the formula in words, not LaTeX");

        // 3. The conformance claim, as the download writes it after a passed check, and the claimed book still valid.
        EpubV2Conformance.CanClaim(report, target.IsEpub2).Should().BeTrue("a passed check on every chapter allows the claim");
        var claimed = Path.Combine(dir, "thesis-claimed.epub");
        File.Copy(path, claimed, overwrite: true);
        EpubV2Conformance.Claim(claimed, EpubV2Conformance.CertifiedBy(report.Tools));
        var opf = EpubV2Fixtures.Entry(await File.ReadAllBytesAsync(claimed), "EPUB/package.opf");
        opf.Should().Contain($"<meta property=\"dcterms:conformsTo\">{EpubV2Conformance.ConformsTo}</meta>")
            .And.Contain("<meta property=\"a11y:certifiedBy\">Lilia automated check");
        var json = Path.ChangeExtension(claimed, ".epubcheck.json");
        File.Delete(json);
        var (code, stdout, stderr) = await AccessiblePdfGuardTests.RunAsync(gate.JavaPath,
            ["-jar", gate.EpubCheckJar, claimed, "--json", json, "-u"], TimeSpan.FromMinutes(3));
        File.Exists(json).Should().BeTrue($"EPUBCheck writes its report (exit {code}): {stdout}{stderr}");
        using var check = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(json));
        var messages = check.RootElement.GetProperty("messages").EnumerateArray()
            .Select(m => $"{m.GetProperty("severity").GetString()} {m.GetProperty("ID").GetString()} {m.GetProperty("message").GetString()}").ToList();
        messages.Where(m => m.StartsWith("ERROR") || m.StartsWith("FATAL")).Should().BeEmpty("the claimed book is still valid");
        Summary($"EPUB: conformance claim written ({EpubV2Conformance.ConformsTo}); claimed book: {messages.Count} EPUBCheck messages");
    }

    private void Summary(string line)
    {
        _out.WriteLine(line);
        File.AppendAllText(Path.Combine(AccessiblePdfGuardTests.OutDir, "summary.txt"), line + "\n");
    }
}
