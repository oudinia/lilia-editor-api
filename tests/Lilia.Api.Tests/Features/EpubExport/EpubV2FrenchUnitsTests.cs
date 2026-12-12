using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Engines;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The tester's French EPUB (12 Dec 2026): <c>Température (\si{\celsius})</c> in a table header read "Température
/// (celsius)", and <c>XIX\textsuperscript{e}</c> read "XIXe". siunitx's units now come from one table
/// (<see cref="SiunitxText"/>) shared with the Word export; these are the reading, without a database.
/// </summary>
public class EpubV2SiunitxTextTests
{
    private const string Nnbsp = " ", Nbsp = " ";

    [Theory]
    [InlineData(@"\celsius", "°C")]
    [InlineData(@"\degreeCelsius", "°C")]
    [InlineData(@"\degree", "°")]
    [InlineData(@"\percent", "%")]
    [InlineData(@"\metre", "m")]
    [InlineData(@"\meter", "m")]
    [InlineData(@"\kilo\metre", "km")]
    [InlineData(@"\milli\gram", "mg")]
    [InlineData(@"\centi\metre", "cm")]
    [InlineData(@"\micro\second", "µs")]
    [InlineData(@"\kilogram", "kg")]
    [InlineData(@"\kelvin", "K")]
    [InlineData(@"\joule", "J")]
    [InlineData(@"\watt", "W")]
    [InlineData(@"\newton", "N")]
    [InlineData(@"\pascal", "Pa")]
    [InlineData(@"\hertz", "Hz")]
    [InlineData(@"\litre", "L")]
    [InlineData(@"\mole", "mol")]
    [InlineData(@"\ampere", "A")]
    [InlineData(@"\volt", "V")]
    [InlineData(@"\metre\per\second", "m/s")]
    [InlineData(@"\metre\per\second\squared", "m/s²")]
    [InlineData(@"\centi\metre\cubed", "cm³")]
    [InlineData(@"\square\metre", "m²")]
    [InlineData(@"\metre\tothe{4}", "m⁴")]
    [InlineData(@"\milli\gram\per\liter", "mg/L")]
    [InlineData(@"\newton\metre", "N" + Nnbsp + "m")]
    [InlineData(@"\kilo\watt\hour", "kW" + Nnbsp + "h")]
    [InlineData(@"\joule\per\kilogram\per\kelvin", "J/kg/K")]
    [InlineData(@"m/s^2", "m/s²")]
    [InlineData(@"kg.m", "kg" + Nnbsp + "m")]
    [InlineData(@"\furlong", "furlong")]
    [InlineData(@"\furlong\per\fortnight", "furlong/fortnight")]
    public void A_unit_reads_as_siunitx_prints_it(string latex, string text) =>
        SiunitxText.Units(latex).Should().Be(text);

    [Theory]
    [InlineData("20", @"\celsius", "20" + Nbsp + "°C")]
    [InlineData("30", @"\degree", "30°")]
    [InlineData("1.5e3", @"\metre", "1.5 × 10³" + Nbsp + "m")]
    [InlineData(@"9.81 \pm 0.02", @"\metre\per\second\squared", "9.81 ± 0.02" + Nbsp + "m/s²")]
    [InlineData("5", @"\percent", "5" + Nbsp + "%")]
    public void A_quantity_keeps_its_number_off_the_unit_except_an_angle(string number, string unit, string text) =>
        SiunitxText.Quantity(number, unit).Should().Be(text);

    // ── the EPUB's inline reading ──

    private static readonly EpubV2InlineParser Inline = new(new EpubV2Catalog([], [], [], [], [], []));

    private static string Text(string latex) =>
        string.Concat(Inline.Parse(latex).Select(n => n is EpubV2InlineText t ? t.Text : "?"));

    [Theory]
    [InlineData(@"Température (\si{\celsius})", "Température (°C)")]
    [InlineData(@"\SI{20}{\celsius}", "20" + Nbsp + "°C")]
    [InlineData(@"\qty{3}{\kilo\metre\per\hour}", "3" + Nbsp + "km/h")]
    [InlineData(@"\unit{\milli\litre}", "mL")]
    [InlineData(@"\num{1.5e-3}", "1.5 × 10⁻³")]
    [InlineData(@"un angle de \ang{45}", "un angle de 45°")]
    [InlineData(@"de \SIrange{10}{20}{\celsius}", "de 10–20" + Nbsp + "°C")]
    [InlineData(@"\si[per-mode=symbol]{\joule\per\mole}", "J/mol")]
    [InlineData(@"(\si{\unknownunit})", "(unknownunit)")]
    public void Siunitx_in_prose_reads_as_its_symbols(string latex, string text) =>
        Text(latex).Should().Be(text);

    [Theory]
    [InlineData(@"XIX\textsuperscript{e} siècle", "superscript", "XIX", "e")]
    [InlineData(@"H\textsubscript{2}O", "subscript", "H", "2")]
    public void Superscript_and_subscript_are_marks(string latex, string mark, string before, string inner)
    {
        var nodes = Inline.Parse(latex);
        nodes[0].Should().Be(new EpubV2InlineText(before));
        var m = nodes[1].Should().BeOfType<EpubV2InlineMark>().Subject;
        m.MarkKey.Should().Be(mark);
        m.Children.Should().ContainSingle().Which.Should().Be(new EpubV2InlineText(inner));
    }
}

/// <summary>The same cases through the whole export (the catalog from the database, KaTeX for the maths): the XHTML.</summary>
public class EpubV2FrenchUnitsTests : IntegrationTestBase
{
    public EpubV2FrenchUnitsTests(TestDatabaseFixture fixture) : base(fixture) { }

    private async Task<(string Page, EpubV2ExportResult Result)> ExportAsync(string version, params (string Type, string Json)[] blocks)
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("Unités", "fr"), blocks.ToList());
        var (epub, result) = await EpubV2ExportTests.ExportAsync(catalog, source, version);
        var page = string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Where(k => !k.EndsWith("nav.xhtml")).OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));
        return (page, result);
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task Celsius_reads_as_degrees_in_headers_cells_and_paragraphs(string version)
    {
        var (page, _) = await ExportAsync(version,
            ("table", """{"headers": ["Ville", "Température (\\si{\\celsius})"], "rows": [["Paris", "\\SI{20}{\\celsius}"], ["Lyon", "\\num{22}"]], "caption": "Températures"}"""),
            ("paragraph", """{"text":"Il fait \\SI{20}{\\celsius} et l'eau bout à \\qty{100}{\\degreeCelsius}; vitesse \\qty{3}{\\kilo\\metre\\per\\hour}."}"""));

        page.Should().NotContain("celsius").And.NotContain("degreeCelsius");
        Regex.Replace(page, @"[ \t\r\n]+", " ").Should().MatchRegex(@"<th scope=""col"">Température \(°C\)</th>");
        page.Should().Contain("<td>20 °C</td>").And.Contain("<td>22</td>");
        page.Should().Contain("Il fait 20\u00A0°C et l'eau bout à 100\u00A0°C")
            .And.Contain("vitesse 3 km/h.");
    }

    [Fact]
    public async Task Celsius_in_maths_is_a_degree_sign()
    {
        var (page, result) = await ExportAsync("3.4", ("paragraph", """{"text":"On mesure $T = \\SI{20}{\\celsius}$ et $\\si{\\kilo\\metre\\per\\hour}$."}"""));
        result.Warnings.Should().NotContain(w => w.Contains("maths kept as LaTeX text"));
        var maths = Regex.Matches(page, @"<math\b.*?</math>", RegexOptions.Singleline).Select(m => Regex.Replace(m.Value, @"<annotation\b.*?</annotation>", "", RegexOptions.Singleline)).ToList();
        maths.Should().HaveCount(2);
        maths[0].Should().Contain("<mtext>°C</mtext>").And.NotContain("∘", "a degree sign, not a raised ring operator");
        Regex.Replace(maths[1], "<[^>]+>", "").Should().Be("km/h", "the unit's symbols, not the macros' names");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task Superscript_and_subscript_are_written_as_sup_and_sub(string version)
    {
        var (page, _) = await ExportAsync(version,
            ("paragraph", """{"text":"Au XIX\\textsuperscript{e} siècle, H\\textsubscript{2}O."}"""),
            ("table", """{"headers": ["Siècle"], "rows": [["XIX\\textsuperscript{e}"]]}"""),
            ("heading", """{"text":"Le XX\\textsuperscript{e} siècle","level":2}"""));

        page.Should().Contain("XIX<sup>e</sup> siècle").And.Contain("H<sub>2</sub>O");
        page.Should().Contain("<td>XIX<sup>e</sup></td>");
        page.Should().Contain("XX<sup>e</sup> siècle");
    }

    private const string FrenchTex = """
        \documentclass{article}
        \usepackage[french]{babel}
        \usepackage{siunitx}
        \begin{document}
        \section{Le XIX\textsuperscript{e} siècle}
        Au XIX\textsuperscript{e} siècle, l'eau (H\textsubscript{2}O) bout à \SI{100}{\celsius}.

        \begin{table}[h]
        \centering
        \begin{tabular}{lc}
        \hline
        Ville & Température (\si{\celsius}) \\
        \hline
        Paris & \SI{20}{\celsius} \\
        Lyon & 22 \\
        \hline
        \end{tabular}
        \caption{Températures au XIX\textsuperscript{e} siècle}
        \end{table}
        \end{document}
        """;

    /// <summary>The tester's path: a French LaTeX file imported, then exported.</summary>
    [Fact]
    public async Task An_imported_french_file_keeps_its_superscripts_and_degrees()
    {
        var doc = await Lilia.Api.Tests.Features.Compilation.TikzFigureTests.ImportAsync(FrenchTex);
        var blocks = doc.Blocks.OrderBy(b => b.SortOrder).Select(b => (b.Type, System.Text.Json.JsonSerializer.Serialize(b.Content.RootElement))).ToList();
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        var source = new InMemoryEpubSource(new EpubV2SourceDocument(doc.Id, "Unités", "fr", doc.CustomPreamble, null, null, false, DateTime.UtcNow)
        {
            OwnerId = doc.OwnerId, LatexPackages = doc.LatexPackages,
        }, blocks);
        var (epub, _) = await EpubV2ExportTests.ExportAsync(catalog, source, "3.4");
        var page = Regex.Replace(string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Where(k => !k.EndsWith("nav.xhtml")).OrderBy(k => k)
            .Select(k => EpubV2Fixtures.Entry(epub, k))), @"[ \t\r\n]+", " ");

        // The import keeps the marks (the editor's ^e^ and %%2%%), which the EPUB writes as sup and sub.
        blocks.Single(b => b.Type == "paragraph").Item2.Should().Contain("XIX^e^").And.Contain("H%%2%%O");
        page.Should().NotContain("celsius").And.NotContain("<p>Au XIXe").And.NotContain("H2O");
        page.Should().MatchRegex(@"<h1[^>]*>.*Le XIX<sup>e</sup> siècle</h1>");
        page.Should().Contain("Au XIX<sup>e</sup> siècle").And.Contain("H<sub>2</sub>O").And.Contain("100\u00A0°C");
        page.Should().Contain("Température (°C)</th>").And.Contain("20\u00A0°C</td>");
    }
}

/// <summary>The LaTeX import keeps \textsuperscript and \textsubscript as the editor's marks (12 Dec 2026): it kept only their text.</summary>
public class LatexImportScriptMarkTests
{
    private static async Task<string> ParagraphAsync(string body)
    {
        var doc = await Lilia.Api.Tests.Features.Compilation.TikzFigureTests.ImportAsync(
            "\\documentclass{article}\n\\begin{document}\n" + body + "\n\\end{document}\n");
        return doc.Blocks.Single(b => b.Type == "paragraph").Content.RootElement.GetProperty("text").GetString()!;
    }

    [Theory]
    [InlineData(@"Au XIX\textsuperscript{e} siècle.", "Au XIX^e^ siècle.")]
    [InlineData(@"the 1\textsuperscript{st} place", "the 1^st^ place")]
    [InlineData(@"a note\textsuperscript{see below}", "a note^see^ ^below^")]
    [InlineData(@"water, H\textsubscript{2}O", "water, H%%2%%O")]
    [InlineData(@"x\textsuperscript{\textbf{b}}", "x**b**")]
    [InlineData(@"IEEE\textsuperscript{*} mark", "IEEE* mark")]
    public async Task Superscripts_and_subscripts_are_kept_as_marks(string latex, string text) =>
        (await ParagraphAsync(latex)).Should().Be(text);
}
