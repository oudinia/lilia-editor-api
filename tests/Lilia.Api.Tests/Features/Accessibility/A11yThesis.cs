using System.Text.Json;
using Lilia.Api.Tests.Features.EpubExport;
using Lilia.Core.Entities;

namespace Lilia.Api.Tests.Features.Accessibility;

/// <summary>
/// The accessibility guard's thesis (13 Dec 2026): one short document holding what Lilia's accessible PDF and EPUB promise
/// to make readable. A title, an abstract, two chapters with sections, a table with a header row, a TikZ figure with alt
/// text, a footnote, ten display formulas (a fraction, a sum, an integral, a matrix, cases, a limit, a root, an alignment,
/// scripts, Greek) and inline ones, one Arabic line and one Persian line. The PDF guard exports it as a report (chapters);
/// the EPUB guard exports the same blocks.
/// </summary>
internal static class A11yThesis
{
    public const string Title = "Heat in a thin rod: an accessible thesis";
    public const string FigureAlt = "A rising curve from the lower left to the upper right, with one labelled point near its top.";
    public static readonly string[] Headers = ["Position (cm)", "Measured (°C)", "Model (°C)"];

    /// <summary>The ten display formulas, each a kind a screen reader must speak: words, never LaTeX.</summary>
    public static readonly string[] Equations =
    [
        @"\frac{\partial u}{\partial t} = \alpha \frac{\partial^{2} u}{\partial x^{2}}",
        @"u(x,t) = \sum_{n=1}^{\infty} b_{n} e^{-\alpha \lambda_{n} t} \sin\left(\frac{n \pi x}{L}\right)",
        @"b_{n} = \frac{2}{L} \int_{0}^{L} f(x) \sin\left(\frac{n \pi x}{L}\right) dx",
        @"A = \begin{pmatrix} 2 & -1 \\ -1 & 2 \end{pmatrix}",
        @"|x| = \begin{cases} x & x \ge 0 \\ -x & x < 0 \end{cases}",
        @"\lim_{n \to \infty} \left(1 + \frac{1}{n}\right)^{n} = e",
        @"\sqrt[3]{x^{3} + y^{3}}",
        @"\begin{aligned} f(x) &= (x+1)^{2} \\ &= x^{2} + 2x + 1 \end{aligned}",
        @"x_{i}^{2} + y_{j}^{3} = z_{ij}",
        @"\alpha + \beta \leq \gamma",
    ];

    /// <summary>The blocks, as (type, content), in order.</summary>
    public static List<(string Type, object Content)> Blocks()
    {
        var blocks = new List<(string, object)>
        {
            ("title", new { title = Title, author = "Guard Tester", date = "13 December 2026" }),
            ("abstract", new { text = "We model the temperature $u(x,t)$ of a thin rod with the heat equation and compare it with three readings; the error stays below $2\\%$." }),
            ("heading", new { text = "Introduction", level = 1, numbered = true }),
            ("paragraph", new { text = "The rod has length $L$ and diffusivity $\\alpha$. The cooling rate is $\\frac{1}{\\tau}$ and the profile is $x_i^2 + 1$." }),
            ("paragraph", new { text = "Lilia writes this thesis for every reader.\\footnote{Readings were taken with a type K thermocouple.}" }),
            ("paragraph", new { text = "هذه الأطروحة تدرس انتقال الحرارة في قضيب رفيع." }),
            ("paragraph", new { text = "این پایان‌نامه گرما را در یک میله نازک بررسی می‌کند." }),
            ("heading", new { text = "The model", level = 2, numbered = true }),
        };
        for (var k = 0; k < Equations.Length; k++)
        {
            if (k == 5) blocks.Add(("heading", new { text = "Results", level = 1, numbered = true }));
            if (k == 5)
            {
                blocks.Add(("heading", new { text = "Measurements", level = 2, numbered = true }));
                blocks.Add(("table", new
                {
                    headers = Headers,
                    rows = new[] { new[] { "10", "41.2", "40.6" }, new[] { "20", "35.8", "35.1" }, new[] { "30", "30.9", "30.4" } },
                    caption = "Measured and modelled temperature", label = "tab:measured",
                }));
                blocks.Add(("figure", new
                {
                    kind = "tikz", alt = FigureAlt, placement = "htbp", caption = "The heating curve", label = "fig:curve",
                    source = "\\begin{tikzpicture}\n\\draw[->] (0,0) -- (4,0) node[right] {$t$};\n\\draw[->] (0,0) -- (0,3) node[above] {$u$};\n"
                           + "\\draw[thick] (0,0.2) .. controls (1.5,0.4) and (2.5,2.6) .. (4,2.8);\n\\fill (3.5,2.7) circle (2pt) node[below right] {peak};\n\\end{tikzpicture}",
                }));
                blocks.Add(("heading", new { text = "A two-point model", level = 2, numbered = true }));
            }
            blocks.Add(("paragraph", new { text = $"Equation {k + 1} follows." }));
            blocks.Add(("equation", new { latex = Equations[k], equationMode = "display", numbered = true }));
        }
        return blocks;
    }

    /// <summary>The thesis as a document of blocks, for the LaTeX export: a report, so its level-1 headings are chapters.</summary>
    public static Document Document()
    {
        var doc = new Document
        {
            Id = Guid.NewGuid(), Title = Title, Language = "en", PaperSize = "a4", FontFamily = "serif", FontSize = 11,
            LatexDocumentClass = "report", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        doc.Blocks = Blocks().Select((b, i) => new Block
        {
            Id = Guid.NewGuid(), DocumentId = doc.Id, Document = doc, Type = b.Type, SortOrder = i,
            Content = JsonDocument.Parse(JsonSerializer.Serialize(b.Content)),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        }).ToList();
        return doc;
    }

    /// <summary>The thesis as the EPUB export reads it.</summary>
    public static InMemoryEpubSource EpubSource() =>
        new(EpubV2Fixtures.Doc(Title), Blocks().Select(b => (b.Type, JsonSerializer.Serialize(b.Content))).ToList());
}
