using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Export;
using Lilia.Api.Tests.Features.Export.Publishers;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Engines.Publishers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Accessibility;

/// <summary>
/// The accessible PDF's guard (13 Dec 2026). The 12 Dec audit found that no test ran veraPDF: the PDF/UA-2 pass was
/// checked by hand, and nothing stopped a change from undoing it. This compiles the guard's thesis (A11yThesis) the way
/// the export does (LaTeX export, TaggedPdf.Apply, the formulas' spoken words, LuaLaTeX), and a Lilia publisher-class
/// paper (ACM sigconf, whose author boxes once failed veraPDF), then has veraPDF check both against PDF/UA-2, through
/// its Docker image pinned to the version the audit used. 0 failed rules, and in the thesis:
/// <list type="bullet">
/// <item>every Formula has an /Alt (its spoken words);</item>
/// <item>the table's header row is TH cells, each with its scope in its own /A (PAC and Edge read no classes);</item>
/// <item>one Figure, with its alt text, and no second figure or description inside it;</item>
/// <item>no "figures" or "tables" end groups (the floats stay in their section);</item>
/// <item>no U+FE02/U+FE03 in any font's ToUnicode map (∑ and big brackets read as themselves).</item>
/// </list>
/// Category A11yGuard: <c>ops/ci-local.sh</c> runs it when a branch touches the accessible-PDF or EPUB code
/// (<c>ops/affected-tests.py</c>, A11Y), and <c>ops/a11y-check.sh</c> runs it on demand. Also RequiresTeX, so the
/// ordinary test run leaves it out. Docker, veraPDF's image, LuaLaTeX or Node missing fails the test by name.
/// The PDFs and veraPDF's report stay in <c>$TMPDIR/lilia-a11y-guard/</c>.
/// </summary>
[Trait("Category", "A11yGuard")]
[Trait("Category", "RequiresVeraPdf")]
[Trait("Category", "RequiresTeX")]
public class AccessiblePdfGuardTests
{
    /// <summary>The image the audit ran (12 Dec 2026, API #824). Change it on purpose, with a run of this guard.</summary>
    public const string VeraPdfImage = "verapdf/cli:v1.30.3";
    public const string VeraPdfVersion = "1.30.3";
    public static readonly string OutDir = Path.Combine(Path.GetTempPath(), "lilia-a11y-guard");

    private readonly ITestOutputHelper _out;
    public AccessiblePdfGuardTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task The_thesis_and_a_publisher_paper_pass_PDF_UA_2_with_every_formula_described_and_header_cells()
    {
        Directory.CreateDirectory(OutDir);
        var clock = Stopwatch.StartNew();
        // Both compiles side by side: LuaLaTeX uses one core each.
        var thesisTask = CompileAsync(A11yThesis.Document());
        var paperTask = CompileAsync(PublisherPaper());
        var (thesis, thesisFormulas) = await thesisTask;
        var (paper, _) = await paperTask;
        _out.WriteLine($"compiled both in {clock.ElapsedMilliseconds} ms");
        var thesisPath = Path.Combine(OutDir, "thesis.pdf");
        var paperPath = Path.Combine(OutDir, "acm-sigconf.pdf");
        await File.WriteAllBytesAsync(thesisPath, thesis);
        await File.WriteAllBytesAsync(paperPath, paper);

        // 1. veraPDF, PDF/UA-2: 0 failed rules on both.
        clock.Restart();
        var results = await VeraPdfAsync(thesisPath, paperPath);
        _out.WriteLine($"veraPDF in {clock.ElapsedMilliseconds} ms");
        foreach (var name in new[] { "thesis.pdf", "acm-sigconf.pdf" })
        {
            results.Should().ContainKey(name, "veraPDF reports on every file it was given");
            var r = results[name];
            Summary($"veraPDF {name}: {(r.Compliant ? "compliant" : "NOT compliant")}, rules {r.PassedRules} passed / {r.FailedRules} failed, checks {r.PassedChecks} / {r.FailedChecks} ({r.Profile})");
            foreach (var f in r.Failures) _out.WriteLine("  failed: " + f);
            r.Profile.Should().Contain("PDF/UA-2");
            r.Failures.Should().BeEmpty($"{name} passes PDF/UA-2 with 0 failed rules");
            r.FailedRules.Should().Be(0);
            r.Compliant.Should().BeTrue();
            r.PassedRules.Should().BeGreaterThan(100, "veraPDF really checked the file");
        }

        // 2. The structure a screen reader walks (the thesis).
        var tree = PdfStructure.Read(thesis);
        var formulas = tree.Where(e => e.Tag == "Formula").ToList();
        Summary($"thesis: {formulas.Count} Formula elements, {formulas.Count(f => !string.IsNullOrWhiteSpace(f.Alt))} with /Alt; {thesisFormulas} formulas spoken");
        formulas.Count.Should().BeGreaterThanOrEqualTo(A11yThesis.Equations.Length, "every display formula is a Formula");
        formulas.Where(f => string.IsNullOrWhiteSpace(f.Alt)).Should().BeEmpty("every Formula carries its words as /Alt");
        formulas.Select(f => f.Alt!).Should().NotContain(a => a.Contains('\\'), "the /Alt is words, not LaTeX");

        tree.Count(e => e.Tag == "Table").Should().Be(1, "the thesis has one table");
        var table = tree.Single(e => e.Tag == "Table");
        var rows = table.Kids.Where(k => k.Tag == "TR").ToList();
        rows.Should().NotBeEmpty();
        rows[0].Kids.Select(c => c.Tag).Should().Equal(Enumerable.Repeat("TH", A11yThesis.Headers.Length), "the header row is header cells");
        rows[0].Kids.Select(c => c.Text.Trim()).Should().Equal(A11yThesis.Headers);
        // The scope on each header cell itself (/A), not only through its class (/C /TH-col): PAC 2024 and Edge read only
        // /A, and without it reported "no associated subcells" and exposed the headers as data cells (Mohammed, 13 Dec 2026).
        rows[0].Kids.Should().OnlyContain(c => c.OwnAttributes.Contains("/O=Table") && c.OwnAttributes.Contains("/Scope=Column"),
            "each TH carries /A << /O /Table /Scope /Column >> itself");
        rows.Skip(1).SelectMany(r => r.Kids).Should().OnlyContain(c => c.Tag == "TD");

        tree.Select(e => e.Tag).Should().NotContain(["figures", "tables"], "the floats stay inside their section, not in end groups");
        tree.Where(e => e.Tag == "Figure").Select(e => e.Alt).Should().Equal([A11yThesis.FigureAlt], "one Figure, carrying its alt text");
        tree.Where(e => e.Tag == "Figure").SelectMany(f => f.Descendants()).Should().NotContain(e => e.Tag == "Figure" || e.Alt != null,
            "nothing inside the Figure is a second figure or a second description");
        // LaTeX's own name, role-mapped to FENote.
        tree.Select(e => e.Tag).Should().Contain(t => t == "footnote" || t == "FENote", "the footnote is tagged as a note");

        var bad = ToUnicodeVariationSelectors(thesis).Concat(ToUnicodeVariationSelectors(paper)).ToList();
        bad.Should().BeEmpty("no glyph maps to U+FE02 or U+FE03 in a ToUnicode map (∑ and the big brackets read as themselves)");

        var raw = Encoding.Latin1.GetString(TaggedPdfTestsInflate.Inflated(thesis));
        raw.Should().Contain("/Lang (en)").And.Contain("pdfuaid");
        Summary($"thesis: {rows.Count} table rows, header TH x{rows[0].Kids.Count}; figure described; no end groups; ToUnicode clean");
    }

    // ── The export's steps ──────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The accessible PDF as DocumentExportService makes it: the export's LaTeX, tagged, the formulas' words, LuaLaTeX.</summary>
    private static async Task<(byte[] Pdf, int Spoken)> CompileAsync(Document doc)
    {
        var tex = new LaTeXExportService(null!, null!, NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, doc.Blocks.OrderBy(b => b.SortOrder).ToList(), doc.BibliographyEntries.ToList(),
                new LaTeXExportOptions { Tagged = true });
        var language = DocumentLanguage.For(doc).Code;
        var made = TaggedPdf.Apply(tex, language, doc.Title);
        // The production default (Export:SpokenMathAlt unset: on).
        using var speech = MathSpeechTests.NewSpeech();
        speech.Available.Should().BeTrue("Speech Rule Engine must be installed (MathSpeechTests' summary)");
        var (latex, outcome) = await new TaggedMathSpeech(MathSpeechTests.Katex, speech, NullLogger<TaggedMathSpeech>.Instance,
            new ConfigurationBuilder().Build()).AddAsync(made.Latex, language, doc.CustomPreamble);
        await File.WriteAllTextAsync(Path.Combine(OutDir, $"{doc.LatexDocumentClass}.tex"), latex);
        var pdf = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance).RenderToPdfAsync(latex, TaggedPdf.Engine, timeout: 240);
        return (pdf, outcome.Spoken);
    }

    /// <summary>A paper in ACM's sigconf, as its venue writes it (TaggedPdfPublisherTests' paper, with a figure).</summary>
    private static Document PublisherPaper()
    {
        var p = PublisherProfiles.Find("acm-sigconf-final")!;
        var doc = PublisherClassTests.Doc(p.DocumentClass, p.ClassOptions, "Ada Lovelace\\\\Analytical Engines\\\\UK \\and Alan Turing");
        doc.PublisherProfile = p.Id;
        var figure = PublisherClassTests.B("figure", new { src = "example-image-a.png", alt = "A grey test picture with the letter A", caption = "An example" });
        foreach (var b in doc.Blocks.Where(b => b.SortOrder >= 7)) b.SortOrder++;
        figure.SortOrder = 7; figure.Document = doc; figure.DocumentId = doc.Id;
        doc.Blocks.Add(figure);
        return doc;
    }

    // ── veraPDF ─────────────────────────────────────────────────────────────────────────────────────────────────────

    public sealed record VeraResult(bool Compliant, string Profile, int PassedRules, int FailedRules, int PassedChecks, int FailedChecks, List<string> Failures);

    /// <summary>veraPDF's PDF/UA-2 profile on the files (one container for all: its start is most of its time), by file name.</summary>
    public static async Task<Dictionary<string, VeraResult>> VeraPdfAsync(params string[] files)
    {
        var dir = Path.GetDirectoryName(files[0])!;
        files.Should().OnlyContain(f => Path.GetDirectoryName(f) == dir);
        var args = new List<string> { "run", "--rm", "--network", "none", "-v", $"{dir}:/data:ro", VeraPdfImage, "-f", "ua2", "--format", "json" };
        args.AddRange(files.Select(f => "/data/" + Path.GetFileName(f)));
        var (code, stdout, stderr) = await RunAsync("docker", args, TimeSpan.FromMinutes(4));
        await File.WriteAllTextAsync(Path.Combine(dir, "verapdf.json"), stdout);
        var start = stdout.IndexOf('{');
        start.Should().BeGreaterThanOrEqualTo(0, $"veraPDF ({VeraPdfImage}) answers with its JSON report (exit {code}). Docker and the image are needed: docker pull {VeraPdfImage}. {stderr}");
        using var report = JsonDocument.Parse(stdout[start..]);
        var root = report.RootElement.GetProperty("report");
        root.GetProperty("buildInformation").GetProperty("releaseDetails").EnumerateArray()
            .Select(d => d.GetProperty("version").GetString()).Should().Contain(VeraPdfVersion, "the pinned veraPDF ran");
        var results = new Dictionary<string, VeraResult>();
        foreach (var job in root.GetProperty("jobs").EnumerateArray())
        {
            var name = Path.GetFileName(job.GetProperty("itemDetails").GetProperty("name").GetString()!);
            if (!job.TryGetProperty("validationResult", out var vr) || vr.ValueKind != JsonValueKind.Array || vr.GetArrayLength() == 0)
            {
                results[name] = new VeraResult(false, "", 0, -1, 0, -1, [$"no validation result: {job}"]);
                continue;
            }
            var v = vr[0];
            var d = v.GetProperty("details");
            var failures = d.GetProperty("ruleSummaries").EnumerateArray()
                .Where(s => s.GetProperty("ruleStatus").GetString() != "PASSED")
                .Select(s => $"{s.GetProperty("specification").GetString()} {s.GetProperty("clause").GetString()}-{s.GetProperty("testNumber").GetInt32()}: "
                             + $"{s.GetProperty("description").GetString()} ({s.GetProperty("failedChecks").GetInt32()} checks)")
                .ToList();
            results[name] = new VeraResult(v.GetProperty("compliant").GetBoolean(), v.GetProperty("profileName").GetString() ?? "",
                d.GetProperty("passedRules").GetInt32(), d.GetProperty("failedRules").GetInt32(),
                d.GetProperty("passedChecks").GetInt32(), d.GetProperty("failedChecks").GetInt32(), failures);
        }
        return results;
    }

    // ── ToUnicode ───────────────────────────────────────────────────────────────────────────────────────────────────

    private static readonly Regex HexToken = new("<([0-9A-Fa-f]+)>");

    /// <summary>
    /// Every ToUnicode entry whose text holds U+FE02 or U+FE03 (Mohammed's NVDA check, 13 Dec 2026: ∑ and the big
    /// brackets came out followed by them). Read from each inflated stream that is a CMap: in a bfchar line the text is
    /// what follows the code; in a bfrange line, what follows the two codes.
    /// </summary>
    public static IEnumerable<string> ToUnicodeVariationSelectors(byte[] pdf)
    {
        foreach (var stream in Streams(pdf).Where(s => s.Contains("begincmap", StringComparison.Ordinal)))
        {
            string? section = null;
            foreach (var line in stream.Split('\n'))
            {
                var l = line.Trim();
                if (l.EndsWith("beginbfchar", StringComparison.Ordinal)) { section = "char"; continue; }
                if (l.EndsWith("beginbfrange", StringComparison.Ordinal)) { section = "range"; continue; }
                if (l.StartsWith("endbf", StringComparison.Ordinal)) { section = null; continue; }
                if (section is null) continue;
                var hex = HexToken.Matches(l).Select(m => m.Groups[1].Value.ToUpperInvariant()).ToList();
                foreach (var text in hex.Skip(section == "char" ? 1 : 2))
                    for (var i = 0; i + 4 <= text.Length; i += 4)
                        if (text.Substring(i, 4) is "FE02" or "FE03") { yield return l; break; }
            }
        }
    }

    /// <summary>Every stream of the PDF that inflates, as Latin-1 text.</summary>
    private static IEnumerable<string> Streams(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        foreach (Match m in Regex.Matches(text, "stream\r?\n"))
        {
            string? s = null;
            try
            {
                using var z = new System.IO.Compression.ZLibStream(new MemoryStream(pdf, m.Index + m.Length, pdf.Length - m.Index - m.Length),
                    System.IO.Compression.CompressionMode.Decompress);
                using var output = new MemoryStream();
                z.CopyTo(output);
                s = Encoding.Latin1.GetString(output.ToArray());
            }
            catch (InvalidDataException) { }
            if (s is not null) yield return s;
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>A line for the run's summary (ops/a11y-check.sh prints these): the test output and a file.</summary>
    private void Summary(string line)
    {
        _out.WriteLine(line);
        File.AppendAllText(Path.Combine(OutDir, "summary.txt"), line + "\n");
    }

    internal static async Task<(int Code, string Stdout, string Stderr)> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception e) { return (-1, "", $"{file} could not start: {e.Message}"); }
        using (p)
        {
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeout);
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { p.Kill(entireProcessTree: true); return (-1, await stdout, $"timed out after {timeout}"); }
            return (p.ExitCode, await stdout, await stderr);
        }
    }
}
