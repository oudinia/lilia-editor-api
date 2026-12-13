using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Export;
using Lilia.Api.Tests.Integration.Infrastructure;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB's formulas with spoken descriptions as their <c>alttext</c> (13 Dec 2026, the accessible-maths push): a
/// screen reader falling back to the alternative text read "backslash frac a b"; it reads "a over b" now, in the book's
/// language when the speech engine has it. The LaTeX stays as the MathML's <c>application/x-tex</c> annotation. Without
/// the engine, or when it fails, the LaTeX is the alttext as before, and a passing failure is not cached.
/// </summary>
public class EpubV2SpokenMathTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    private static readonly XNamespace M = "http://www.w3.org/1998/Math/MathML";

    public EpubV2SpokenMathTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private static string J(object o) => System.Text.Json.JsonSerializer.Serialize(o);

    private static InMemoryEpubSource Book(string language = "en") => new(EpubV2Fixtures.Doc("Spoken maths", language), new List<(string, string)>
    {
        ("heading", J(new { text = "Formulas", level = 1 })),
        ("paragraph", J(new { text = "Take $\\frac{a}{b}$ and $x_i^2$." })),
        ("equation", J(new { latex = @"\sum_{i=1}^{n} i^2", equationMode = "display" })),
        ("equation", J(new { latex = @"\int_0^1 f(x)\,dx", equationMode = "display" })),
        ("equation", J(new { latex = @"\begin{pmatrix} a & b \\ c & d \end{pmatrix}", equationMode = "display" })),
    });

    private static List<XElement> Maths(byte[] epub) =>
        EpubV2Fixtures.Xhtml(epub).Values.SelectMany(d => d.Descendants(M + "math")).ToList();

    [Fact]
    public async Task Each_formulas_alttext_is_its_spoken_description_and_the_LaTeX_stays_as_annotation()
    {
        using var speech = MathSpeechTests.NewSpeech();
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), Book(), "3.4", speech: speech);
        _out.WriteLine(string.Join(", ", result.Timings.Select(t => $"{t.Key} {t.Value}")));

        var maths = Maths(epub);
        foreach (var m in maths) _out.WriteLine((string?)m.Attribute("alttext"));
        maths.Select(m => (string?)m.Attribute("alttext")).Should().Equal(
            "a over b", "x sub i squared", "the sum from i equals 1 to n of i squared", "the integral from 0 to 1 of f of x d x",
            "the 2 by 2 matrix Row 1: a b Row 2: c d");
        maths.Select(m => m.Descendants(M + "annotation").Single(a => (string?)a.Attribute("encoding") == "application/x-tex").Value)
            .Should().Contain(@"\frac{a}{b}").And.Contain(@"\sum_{i=1}^{n} i^2");
        maths.Should().OnlyContain(m => EpubV2MathSchema.Problems(m).Count == 0);
        result.Timings.Should().ContainKey("speech").And.ContainKey("spoken");
        result.Timings["spoken"].Should().Be(5);

        var opf = EpubV2Fixtures.Entry(epub, "EPUB/package.opf");
        opf.Should().Contain("with a spoken description of each formula as alternative text and its LaTeX source as an annotation")
            .And.NotContain("with its LaTeX source as alternative text");
    }

    [Fact]
    public async Task A_French_book_speaks_French()
    {
        using var speech = MathSpeechTests.NewSpeech();
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), Book("fr"), "3.4", speech: speech);

        ((string?)Maths(epub)[0].Attribute("alttext")).Should().Be("a sur b");
    }

    [Fact]
    public async Task Without_the_engine_the_alttext_is_the_LaTeX_as_before()
    {
        using var missing = MathSpeechTests.NewSpeech(new() { ["MathSpeech:SrePath"] = "/nonexistent/sre" });
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), Book(), "3.4", speech: missing);

        Maths(epub).Select(m => (string?)m.Attribute("alttext")).First().Should().Be(@"\frac{a}{b}");
        result.Timings.Should().NotContainKey("speech");
        EpubV2Fixtures.Entry(epub, "EPUB/package.opf").Should().Contain("with its LaTeX source as alternative text");
    }

    [Fact]
    public async Task A_formula_the_engine_failed_on_keeps_its_LaTeX_and_is_spoken_on_the_next_export()
    {
        var cache = new EpubV2MemoryFragmentCache();
        var flaky = new FlakySpeech { Failing = true };
        var catalog = await CatalogAsync();

        var (first, _) = await EpubV2ExportTests.ExportAsync(catalog, Book(), "3.4", cache: cache, speech: flaky);
        Maths(first).Select(m => (string?)m.Attribute("alttext")).Should().Contain(@"\frac{a}{b}");

        flaky.Failing = false;
        var (second, _) = await EpubV2ExportTests.ExportAsync(catalog, Book(), "3.4", cache: cache, speech: flaky);
        Maths(second).Select(m => (string?)m.Attribute("alttext")).Should().OnlyContain(a => a!.StartsWith("words for "),
            "a block whose speech failed for a passing reason was not cached");
    }

    /// <summary>An engine that fails (as a timeout would) until told otherwise, then answers "words for …".</summary>
    private sealed class FlakySpeech : IMathSpeech
    {
        public bool Failing { get; set; }
        public bool Available => true;
        public string LocaleFor(string? language) => "en";

        public Task<MathSpeechAnswer> SpeakAsync(string mathml, string locale, CancellationToken ct = default) =>
            Task.FromResult(Failing ? MathSpeechAnswer.Failure : new MathSpeechAnswer("words for " + mathml.Length, false));
    }
}
