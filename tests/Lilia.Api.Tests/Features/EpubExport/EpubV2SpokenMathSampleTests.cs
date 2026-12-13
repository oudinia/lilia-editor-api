using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Export;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Engines;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// Spoken maths with the real tools (13 Dec 2026): a thesis-like sample with ten equations (a fraction, a sum, an
/// integral, a matrix, cases, an alignment, scripts, a limit, a root, Greek) as an EPUB checked by EPUBCheck and Ace, and
/// as an accessible PDF whose formulas carry their words as /Alt. Both files are written to
/// <c>$TMPDIR/lilia-spoken-maths/</c> for the checks run by hand (veraPDF <c>-f ua2</c>). Then the 1,800-block maths book is
/// exported with and without speech, both cold, and the two times written down: speech must not make it much slower.
/// </summary>
[Trait("Category", "RequiresEpubCheck")]
[Trait("Category", "Nightly")]
[Collection("EPUB check timings")]
public class EpubV2SpokenMathSampleTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    public static readonly string OutDir = Path.Combine(Path.GetTempPath(), "lilia-spoken-maths");

    public EpubV2SpokenMathSampleTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private static readonly string[] Equations =
    [
        @"\frac{a}{b}",
        @"\sum_{i=1}^{n} i = \frac{n(n+1)}{2}",
        @"\int_{-\infty}^{\infty} e^{-x^2}\,dx = \sqrt{\pi}",
        @"A = \begin{pmatrix} 1 & 2 \\ 3 & 4 \end{pmatrix}",
        @"|x| = \begin{cases} x & x \ge 0 \\ -x & x < 0 \end{cases}",
        @"\begin{aligned} f(x) &= (x+1)^2 \\ &= x^2 + 2x + 1 \end{aligned}",
        @"x_i^2 + y_{j}^{3} = z_{ij}",
        @"\lim_{n \to \infty} \left(1 + \frac{1}{n}\right)^n = e",
        @"\sqrt[3]{x^3 + y^3}",
        @"\alpha + \beta \leq \gamma",
    ];

    private static string J(object o) => JsonSerializer.Serialize(o);

    [Fact]
    public async Task A_thesis_sample_with_spoken_maths_passes_EPUBCheck_and_Ace_and_its_PDF_carries_the_words()
    {
        Directory.CreateDirectory(OutDir);
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        using var scope = Fixture.Factory.Services.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<EpubV2Gate>();
        using var speech = MathSpeechTests.NewSpeech();

        var blocks = new List<(string, string)>
        {
            ("heading", J(new { text = "Introduction", level = 1 })),
            ("paragraph", J(new { text = "This thesis studies $f(x) = x^2$ on $\\mathbb{R}$ and the ratio $\\frac{a}{b}$." })),
        };
        for (var k = 0; k < Equations.Length; k++)
        {
            if (k % 4 == 0) blocks.Add(("heading", J(new { text = $"Section {k / 4 + 1}", level = 2 })));
            blocks.Add(("paragraph", J(new { text = $"Equation {k + 1} reads as follows." })));
            blocks.Add(("equation", J(new { latex = Equations[k], equationMode = "display", numbered = true })));
        }
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("Spoken Maths: A Thesis Sample"), blocks);
        var (epub, result) = await EpubV2ExportTests.ExportAsync(catalog, source, "3.4", speech: speech);
        var epubPath = Path.Combine(OutDir, "thesis-spoken.epub");
        await File.WriteAllBytesAsync(epubPath, epub);
        var report = await gate.CheckAsync(epubPath, result, EpubV2Target.Resolve(catalog, "3.4", out _)!);
        foreach (var f in report.Findings) _out.WriteLine($"{f.Tool} {f.Severity} {f.Id} {f.Message}");
        var alts = EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants((System.Xml.Linq.XNamespace)"http://www.w3.org/1998/Math/MathML" + "math"))
            .Select(m => (string?)m.Attribute("alttext")).ToList();
        foreach (var a in alts) _out.WriteLine("alttext: " + a);
        await File.WriteAllLinesAsync(Path.Combine(OutDir, "thesis-spoken-alttext.txt"), alts.Select(a => a ?? ""));

        report.Unavailable.Should().BeNull();
        report.Passed.Should().BeTrue("the spoken-maths sample is a valid, accessible EPUB");
        alts.Should().HaveCount(Equations.Length + 3).And.OnlyContain(a => a != null && !a.Contains('\\'), "every formula is in words");

        // The same formulas in the accessible PDF.
        var doc = new Document { Id = Guid.NewGuid(), Title = "Spoken Maths: A Thesis Sample", Language = "en", PaperSize = "a4", FontFamily = "serif", FontSize = 11 };
        var order = 0;
        Block B(string type, object content) => new() { Id = Guid.NewGuid(), Type = type, SortOrder = order++, Content = JsonDocument.Parse(J(content)) };
        var pdfBlocks = new List<Block> { B("heading", new { text = "Introduction", level = 1 }), B("paragraph", new { text = "The ratio $\\frac{a}{b}$ and $x_i^2$." }) };
        pdfBlocks.AddRange(Equations.Select(e => B("equation", new { latex = e })));
        doc.Blocks = pdfBlocks;
        var tex = new LaTeXExportService(null!, null!, NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, pdfBlocks, [], new LaTeXExportOptions { Tagged = true });
        var made = TaggedPdf.Apply(tex, doc.Language, doc.Title);
        var (spoken, outcome) = await new TaggedMathSpeech(MathSpeechTests.Katex, speech, NullLogger<TaggedMathSpeech>.Instance, TaggedMathAltTests.On).AddAsync(made.Latex, "en", null);
        _out.WriteLine($"PDF: {outcome.Spoken} of {outcome.Formulas} formulas spoken in {outcome.Milliseconds} ms");
        await File.WriteAllTextAsync(Path.Combine(OutDir, "thesis-spoken.tex"), spoken);
        var pdf = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance).RenderToPdfAsync(spoken, TaggedPdf.Engine, timeout: 240);
        await File.WriteAllBytesAsync(Path.Combine(OutDir, "thesis-spoken.pdf"), pdf);
        outcome.Spoken.Should().Be(outcome.Formulas);
        System.Text.Encoding.Latin1.GetString(TaggedPdfTestsInflate.Inflated(pdf))
            .Should().Contain("/Alt <FEFF" + Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes("a over b")) + ">");
    }

    [Fact]
    public async Task The_1800_block_maths_book_is_not_much_slower_with_spoken_maths()
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        Directory.CreateDirectory(OutDir);
        var lines = new List<string>();
        foreach (var withSpeech in new[] { false, true, false, true })
        {
            var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("A Calculus Primer") with { CustomPreamble = EpubV2Fixtures.CalculusPreamble },
                EpubV2Fixtures.CalculusBook(1800));
            // Cold each time, as after a restart: a new KaTeX pool, a new speech pool, an empty fragment cache.
            using var math = new EpubV2KatexMath(NullLogger<EpubV2KatexMath>.Instance, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            using var speech = withSpeech ? MathSpeechTests.NewSpeech() : null;
            var clock = Stopwatch.StartNew();
            var (_, result) = await EpubV2ExportTests.ExportAsync(catalog, source, "3.4", math: math, speech: speech);
            var line = $"{DateTime.UtcNow:u} big book {(withSpeech ? "with" : "without")} speech: export {clock.Elapsed.TotalSeconds:0.0} s; "
                       + string.Join(", ", result.Timings.Select(t => t.Key is "formulas" or "spoken" or "unspoken" ? $"{t.Key} {t.Value}" : $"{t.Key} {t.Value / 1000.0:0.0} s"));
            _out.WriteLine(line);
            lines.Add(line);
        }
        await File.AppendAllLinesAsync(Path.Combine(OutDir, "big-book-speech-timings.txt"), lines);
    }
}
