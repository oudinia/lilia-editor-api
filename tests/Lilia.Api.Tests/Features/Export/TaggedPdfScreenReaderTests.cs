using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Engines;
using Microsoft.Extensions.Logging.Abstractions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Tokens;
using Xunit;

namespace Lilia.Api.Tests.Features.Export;

/// <summary>
/// The accessible PDF as a screen reader met it (Mohammed's test with NVDA, Edge and PAC 2024, 13 Dec 2026, on a short
/// thesis: 2 chapters, a table with a header row, a TikZ plot with alt text, a footnote and 12 formulas). What he found,
/// each checked here: the header row was TD, not TH; the table and the figure sat at the end of the structure, after
/// section 2.2; the plot's axis numbers were read instead of its description; ∑ and the big brackets came out as
/// U+FE02/U+FE03 in the text; the footnote link had no description.
/// </summary>
public class TaggedPdfScreenReaderTests
{
    [Fact]
    public void A_header_row_is_told_to_the_tagging_code_and_cleared_after_its_table()
    {
        const string table = "\\begin{tabular}{ll}\n\\toprule\n\\liliaHeadRow {A} & {B} \\\\\n\\midrule\n1 & 2 \\\\\n\\end{tabular}";

        var made = TaggedPdf.WithHeaderRows(table);

        made.Should().Be("\\tagpdfsetup{table/header-rows={1}}%\n" + table + "%\n\\tagpdfsetup{table/header-rows={}}");
    }

    [Fact]
    public void A_group_header_row_above_is_a_header_and_a_longtable_is_left_to_its_head()
    {
        const string grouped = "\\begin{tabular}{lll}\n\\multicolumn{2}{c}{Group} & \\\\\n\\cmidrule(lr){1-2}\n\\liliaHeadRow {A} & {B} & {C} \\\\\n1 & 2 & 3 \\\\\n\\end{tabular}";
        TaggedPdf.WithHeaderRows(grouped).Should().StartWith("\\tagpdfsetup{table/header-rows={1,2}}%");

        var longtable = "\\begin{longtable}{ll}\n" + TableLayout.LongTableHead(@"\caption{Long}\label{tab:l}\\", true, "\\liliaHeadRow {A} & {B} \\\\") + "\n1 & 2 \\\\\n\\end{longtable}";
        TaggedPdf.WithHeaderRows(longtable).Should().Be(longtable);
    }

    [Fact]
    public void A_table_without_a_header_row_is_left_as_it_was()
    {
        const string table = "\\begin{tabular}{ll}\n1 & 2 \\\\\n\\end{tabular}";
        TaggedPdf.WithHeaderRows(table).Should().Be(table);
    }

    [Fact]
    public void The_source_puts_floats_in_place_and_describes_footnote_links_in_the_documents_language()
    {
        const string latex = "\\documentclass{report}\n\\usepackage{amsmath}\n\\usepackage{hyperref}\n\\begin{document}\nText.\\footnote{A note.}\n\\end{document}\n";

        var made = TaggedPdf.Apply(latex, "fr", "T").Latex;

        made.Should().Contain(@"\tagpdfsetup{float/here=true}").And.Contain(@"\AssignStructureRole{para/semantic}{Div}");
        made.Should().Contain("{hyp/link/GoTo/Contents} {lilia-footnote}").And.Contain("Note~de~bas~de~page~");
        TaggedPdf.Apply(latex, "en", "T").Latex.Should().Contain("{ Footnote~");
        TaggedPdf.Apply(latex.Replace("\\footnote{A note.}", ""), "en", "T").Latex.Should().NotContain("lilia-footnote");
    }

    [Theory]
    [InlineData("\\documentclass{report}\n\\usepackage{amsmath,amssymb}\n", true)]
    [InlineData("\\documentclass[11pt]{article}\n\\usepackage{lmodern}\n\\usepackage{bm}\n", true)]
    [InlineData("\\documentclass{article}\n\\usepackage{mathptmx}\n", false)]          // Lilia's Times: its own maths
    [InlineData("\\documentclass{article}\n\\usepackage{amsmath,newtxmath}\n", false)]
    [InlineData("\\documentclass{article}\n\\usepackage{fontspec}\n\\setmathfont{STIX Two Math}\n", false)]
    [InlineData("\\documentclass[sigconf]{acmart}\n", false)]                           // a publisher's fonts stay
    [InlineData("\\documentclass{beamer}\n", false)]
    public void The_maths_go_to_an_OpenType_maths_font_unless_the_document_has_its_own(string preamble, bool expected)
    {
        var latex = preamble + "\\begin{document}\n$x$\n\\end{document}\n";
        TaggedPdf.UsesUnicodeMaths(latex).Should().Be(expected);
        var made = TaggedPdf.Apply(latex, "en", "T").Latex;
        if (expected) made.Should().Contain("\\usepackage{unicode-math}\n\\setmathfont{Latin Modern Math}");
        else made.Should().NotContain("\\setmathfont{Latin Modern Math}");
        TaggedPdf.HasUnicodeMaths(made).Should().Be(expected);
        // The setting off, and the export's fallback, give the same source without it.
        TaggedPdf.Apply(latex, "en", "T", unicodeMaths: false).Latex.Should().Be(TaggedPdf.WithoutUnicodeMaths(made));
    }

    [Fact]
    public void A_described_TikZ_picture_gets_the_plug_that_makes_its_words_artifacts()
    {
        const string latex = "\\documentclass{article}\n\\usepackage{tikz}\n\\begin{document}\n\\begin{tikzpicture}[alt={A line}]\\node{x};\\end{tikzpicture}\n\\end{document}\n";
        var made = TaggedPdf.Apply(latex, "en", "T").Latex;
        made.Should().Contain("{tikz/picture/begin}{lilia-alt}").And.Contain(@"\__lilia_figure_mc:n {artifact}");
        TaggedPdf.Apply(latex.Replace("\\begin{tikzpicture}[alt={A line}]\\node{x};\\end{tikzpicture}", "No picture."), "en", "T").Latex
            .Should().NotContain("lilia-alt");
    }

    private static int _order;

    private static Block B(string type, object content) => new()
    {
        Id = Guid.NewGuid(),
        Type = type,
        SortOrder = _order++,
        Content = JsonDocument.Parse(JsonSerializer.Serialize(content)),
    };

    /// <summary>Mohammed's document, block for block (test copy, 34154f18…, 13 Dec 2026).</summary>
    private static (Document Doc, List<Block> Blocks) HeatFlowThesis()
    {
        var doc = new Document
        {
            Id = Guid.NewGuid(), Title = "Heat flow in a thin rod: a short accessible thesis", Language = "en", PaperSize = "a4",
            FontFamily = "serif", FontSize = 11, LatexDocumentClass = "report", CustomPreamble = "\\usepackage{pgfplots}",
        };
        var blocks = new List<Block>
        {
            B("title", new { title = "Heat flow in a thin rod: a short accessible thesis", author = "Mohammed Tester", date = "13 December 2026" }),
            B("paragraph", new { text = "Abstract. We model the temperature $u(x,t)$ with the heat equation; the error stays below $2\\%$." }),
            B("heading", new { text = "Introduction", level = 1, numbered = true }),
            B("paragraph", new { text = "The rod has length $L$ and thermal diffusivity $\\alpha$. As a profile we use $x^2 + 1$, and the cooling rate is $\\frac{1}{\\tau}$." }),
            B("equation", new { latex = @"\frac{\partial u}{\partial t}=\alpha \frac{\partial^{2}u}{\partial x^{2}}" }),
            B("heading", new { text = "The model", level = 2, numbered = true }),
            B("paragraph", new { text = "Separating variables gives a sum of decaying sine modes, one for each $n$." }),
            B("equation", new { latex = @"u(x,t)=\sum_{n=1}^{\infty}b_{n}e^{-\alpha \lambda_{n}t}\sin \left(\frac{n \pi x}{L}\right)" }),
            B("paragraph", new { text = "The coefficients come from the initial profile $f(x)$." }),
            B("equation", new { latex = @"b_{n}=\frac{2}{L}\int_{0}^{L}f(x)\sin \left(\frac{n \pi x}{L}\right)d x" }),
            B("heading", new { text = "Results", level = 1, numbered = true }),
            B("heading", new { text = "Measurements", level = 2, numbered = true }),
            B("paragraph", new { text = "We measured the temperature at three points. The table compares each reading with the model." }),
            B("table", new
            {
                headers = new[] { "Position (cm)", "Measured (°C)", "Model (°C)" },
                rows = new[] { new[] { "10", "41.2", "40.6" }, new[] { "20", "35.8", "35.1" }, new[] { "30", "30.9", "30.4" } },
                caption = "Measured and modelled temperature", label = "tab:measured",
            }),
            B("paragraph", new { text = "The model stays within one degree of every reading.\\footnote{Readings were taken with a type K thermocouple.}" }),
            B("figure", new
            {
                kind = "tikz", alt = "Line plot for x from minus 3 to 3. A solid S-shaped curve rises from 0 to 1.", placement = "htbp",
                caption = "An S-shaped heating curve and a falling reference line", label = "fig:curve",
                source = "\\begin{tikzpicture}\n  \\begin{axis}[width=8cm, height=5cm, axis lines=left, xlabel={$x$}, ylabel={$y$}, legend pos=north west]\n"
                       + "    \\addplot[thick, domain=-3:3, samples=40] {1/(1+exp(-2*x))};\n    \\addlegendentry{$\\sigma(2x)$}\n"
                       + "    \\addplot[dashed, domain=-3:3] {0.5 - 0.1*x};\n    \\addlegendentry{$0.5 - 0.1x$}\n  \\end{axis}\n\\end{tikzpicture}",
            }),
            B("heading", new { text = "A two-point model", level = 2, numbered = true }),
            B("paragraph", new { text = "With two interior points the discrete heat equation is a small linear system." }),
            B("equation", new { latex = @"A=\begin{pmatrix} 2 & -1 \\ -1 & 2 \end{pmatrix}" }),
        };
        doc.Blocks = blocks;
        return (doc, blocks);
    }

    [Fact]
    [Trait("Category", "TaggedCompile")]
    public async Task Mohammeds_thesis_reads_in_order_with_header_cells_a_described_figure_and_Unicode_maths()
    {
        var (doc, blocks) = HeatFlowThesis();
        var tex = new LaTeXExportService(null!, null!, NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, blocks, [], new LaTeXExportOptions { Tagged = true });
        var made = TaggedPdf.Apply(tex, "en", doc.Title);

        var pdf = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance).RenderToPdfAsync(made.Latex, TaggedPdf.Engine, timeout: 240);
        var tree = PdfStructure.Read(pdf);
        var sections = tree.Where(e => e.Tag == "Sect").ToList();

        // 1. The header row is header cells, scoped to their columns; the body rows stay data cells.
        var table = tree.Single(e => e.Tag == "Table");
        var rows = table.Kids.Where(k => k.Tag == "TR").ToList();
        rows[0].Kids.Select(c => c.Tag).Should().Equal("TH", "TH", "TH");
        rows[0].Kids.Should().OnlyContain(c => c.Attributes.Contains("/Scope=Column"));
        // On the cell itself too, not only through its class: PAC and Edge read only /A (Mohammed's retest).
        rows[0].Kids.Should().OnlyContain(c => c.OwnAttributes.Contains("/O=Table") && c.OwnAttributes.Contains("/Scope=Column"));
        rows[0].Kids.Select(c => c.Text).Should().Equal("Position (cm)", "Measured (°C)", "Model (°C)");
        rows.Skip(1).SelectMany(r => r.Kids).Should().OnlyContain(c => c.Tag == "TD");

        // 2. The table and the figure are inside section 2.1's structure, before 2.2's heading; no end groups.
        tree.Should().NotContain(e => e.Tag == "figures" || e.Tag == "tables");
        var measurements = sections.Single(s => s.Kids.Any(k => k.Tag == "section" && k.Text.Contains("Measurements")));
        measurements.Descendants().Should().Contain(e => e.Tag == "Table").And.Contain(e => e.Tag == "Figure");
        var order = tree.Select(e => e.Tag == "section" ? e.Text : e.Tag).ToList();
        order.IndexOf("Table").Should().BeLessThan(order.FindIndex(t => t.Contains("A two-point model")));

        // 3. The figure's own text (axis numbers, labels, legend) is not in it: only its description is read.
        var figure = tree.Single(e => e.Tag == "Figure");
        figure.Descendants().Should().NotContain(e => e.Tag == "Figure", "one Figure, not a figure inside a figure");
        figure.Alt.Should().StartWith("Line plot for x from minus 3 to 3.");
        figure.Text.Trim().Should().BeEmpty();
        PdfStructure.TaggedText(pdf).Should().NotContain("σ(2x)").And.NotContain("0.5−0.1x");

        // 4. ∑, ∫ and the big brackets are themselves in the text layer, never followed by U+FE02 or U+FE03.
        var text = PdfStructure.PageText(pdf);
        text.Should().Contain("∑").And.Contain("∫");
        text.Should().NotContain("\uFE02").And.NotContain("\uFE03");

        // 5. The footnote link says where it goes.
        PdfStructure.LinkContents(pdf).Should().Contain("Footnote 1");
    }

    [Fact]
    [Trait("Category", "TaggedCompile")]
    public async Task Unicode_maths_compiles_beside_bm_mathrsfs_amssymb_and_cancel()
    {
        const string latex = """
            \documentclass[11pt]{article}
            \usepackage{amsmath,amssymb,amsfonts,amsthm}
            \usepackage{mathtools}
            \usepackage{mathrsfs}
            \usepackage{cancel}
            \usepackage{bm}
            \usepackage{hyperref}
            \begin{document}
            \section{Symbols}
            Sets $\mathbb{R}$, $\mathscr{L}$, $\mathcal{F}$, $\mathfrak{g}$, a vector $\bm{v}$ and $\boldsymbol{\alpha}$, $\cancel{x}$.
            \[ \sum_{n=1}^{\infty} \frac{1}{n^2} = \frac{\pi^2}{6}, \quad \oint_C \mathbf{F}\cdot d\mathbf{r}, \quad \left\{ \Bigl( a \Bigr) \right\} \]
            \end{document}
            """;
        TaggedPdf.UsesUnicodeMaths(latex).Should().BeTrue();
        var made = TaggedPdf.Apply(latex, "en", "Symbols");

        var pdf = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance).RenderToPdfAsync(made.Latex, TaggedPdf.Engine, timeout: 240);

        var text = PdfStructure.PageText(pdf);
        text.Should().Contain("∑").And.Contain("∮").And.Contain("ℝ");
        text.Should().NotContain("\uFE02").And.NotContain("\uFE03");
        PdfStructure.Read(pdf).Count(e => e.Tag == "Formula").Should().BeGreaterThanOrEqualTo(7);
    }
}

/// <summary>
/// A tagged PDF's structure tree as a screen reader walks it (PdfPig, low level): each element's tag, alt text,
/// attributes and the text of its own marked content, in document order.
/// </summary>
internal sealed class PdfStructure
{
    public string Tag { get; init; } = "";
    public string? Alt { get; init; }
    public List<string> Attributes { get; } = [];
    /// <summary>The attributes written on the element itself (/A), without those of its classes (/C): PAC 2024 and Edge
    /// read only these (Mohammed's retest, 13 Dec 2026).</summary>
    public List<string> OwnAttributes { get; } = [];
    public List<PdfStructure> Kids { get; } = [];
    public string Text { get; set; } = "";

    public IEnumerable<PdfStructure> Descendants() => Kids.SelectMany(k => k.Descendants().Prepend(k));

    /// <summary>Every structure element, in document order (depth first).</summary>
    public static List<PdfStructure> Read(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        var texts = MarkedText(doc, out var pageOf);
        IToken? Res(IToken? t) { while (t is IndirectReferenceToken r) t = doc.Structure.GetObject(r.Data).Data; return t; }
        string S(IToken? t) => Res(t) switch { StringToken s => s.Data, HexToken h => h.Data, NameToken n => n.Data, NumericToken n => n.Data.ToString(), _ => "" };
        var all = new List<PdfStructure>();
        var root = Res(doc.Structure.Catalog.CatalogDictionary.Data["StructTreeRoot"]) as DictionaryToken;
        var classMap = Res(root?.Data.GetValueOrDefault("ClassMap")) as DictionaryToken;

        void Walk(IToken? k, PdfStructure? parent, int page)
        {
            var t = Res(k);
            if (t is ArrayToken a) { foreach (var x in a.Data) Walk(x, parent, page); return; }
            if (t is NumericToken mcid) { if (parent is not null) parent.Text += texts.GetValueOrDefault((page, (int)mcid.Data), ""); return; }
            if (t is not DictionaryToken d) return;
            var pg = d.Data.TryGetValue("Pg", out var p) && p is IndirectReferenceToken pr && pageOf.TryGetValue(pr.Data.ObjectNumber, out var n) ? n : page;
            if (d.Data.TryGetValue("MCID", out var m))
            {
                if (parent is not null) parent.Text += texts.GetValueOrDefault((pg, (int)((NumericToken)Res(m)!).Data), "");
                return;
            }
            if (S(d.Data.GetValueOrDefault("Type")) == "OBJR") return;
            var e = new PdfStructure { Tag = S(d.Data.GetValueOrDefault("S")), Alt = d.Data.TryGetValue("Alt", out var alt) ? S(alt) : null };
            if (d.Data.TryGetValue("A", out var attr))
            {
                var list = Res(attr) is ArrayToken aa ? aa.Data.Select(Res) : [Res(attr)];
                foreach (var ad in list.OfType<DictionaryToken>())
                    foreach (var kv in ad.Data) { e.Attributes.Add($"/{kv.Key}={S(kv.Value)}"); e.OwnAttributes.Add($"/{kv.Key}={S(kv.Value)}"); }
            }
            // Attribute classes (/C), as the ClassMap defines them: TH-col is /O /Table /Scope /Column.
            if (d.Data.TryGetValue("C", out var cls) && classMap is not null)
            {
                var names = Res(cls) is ArrayToken ca ? ca.Data.Select(S) : [S(cls)];
                foreach (var name in names)
                {
                    var def = Res(classMap.Data.GetValueOrDefault(name));
                    var defs = def is ArrayToken da ? da.Data.Select(Res) : [def];
                    foreach (var cd in defs.OfType<DictionaryToken>())
                        foreach (var kv in cd.Data) e.Attributes.Add($"/{kv.Key}={S(kv.Value)}");
                }
            }
            parent?.Kids.Add(e);
            all.Add(e);
            Walk(d.Data.GetValueOrDefault("K"), e, pg);
        }

        Walk(root!.Data.GetValueOrDefault("K"), null, 0);
        return all;
    }

    /// <summary>The text of every page, as copied or searched.</summary>
    public static string PageText(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        return string.Join("\n", doc.GetPages().Select(p => p.Text));
    }

    /// <summary>The text in marked content that is not an artifact: what a reader of the tags reads.</summary>
    public static string TaggedText(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        return string.Join(" ", MarkedText(doc, out _).Values);
    }

    /// <summary>The /Contents of every link annotation.</summary>
    public static List<string> LinkContents(byte[] pdf)
    {
        using var doc = PdfDocument.Open(pdf);
        return doc.GetPages().SelectMany(p => p.ExperimentalAccess.GetAnnotations())
            .Where(a => a.Type == UglyToad.PdfPig.Annotations.AnnotationType.Link).Select(a => a.Content ?? "").ToList();
    }

    private static Dictionary<(int Page, int Mcid), string> MarkedText(PdfDocument doc, out Dictionary<long, int> pageOf)
    {
        var texts = new Dictionary<(int, int), string>();
        pageOf = [];
        var refs = new List<long>();
        IToken? Res(IToken? t) { while (t is IndirectReferenceToken r) t = doc.Structure.GetObject(r.Data).Data; return t; }
        void Leaves(IToken? t)
        {
            if (Res(t) is not DictionaryToken d) return;
            if (d.Data.TryGetValue("Kids", out var kids) && Res(kids) is ArrayToken ka) foreach (var k in ka.Data) Leaves(k);
            else if (t is IndirectReferenceToken r) refs.Add(r.Data.ObjectNumber);
        }
        Leaves(doc.Structure.Catalog.CatalogDictionary.Data["Pages"]);
        for (var n = 1; n <= doc.NumberOfPages; n++)
        {
            pageOf[refs[n - 1]] = n;
            void Collect(UglyToad.PdfPig.Content.MarkedContentElement e)
            {
                if (!e.IsArtifact && e.MarkedContentIdentifier >= 0)
                    texts[(n, e.MarkedContentIdentifier)] = string.Concat(e.Letters.Select(l => l.Value));
                foreach (var c in e.Children) Collect(c);
            }
            foreach (var e in doc.GetPage(n).GetMarkedContents()) Collect(e);
        }
        return texts;
    }
}
