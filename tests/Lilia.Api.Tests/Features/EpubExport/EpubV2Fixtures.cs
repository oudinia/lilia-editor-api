using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Core.Entities;
using SkiaSharp;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>A document held in memory, read through the same interface the database source implements.</summary>
public sealed class InMemoryEpubSource : IEpubV2DocumentSource
{
    private readonly IReadOnlyList<(string Type, string Json)> _blocks;
    private readonly IReadOnlyList<BibliographyEntry> _entries;
    private readonly IReadOnlyDictionary<string, EpubV2Image> _images;

    public InMemoryEpubSource(EpubV2SourceDocument doc, IReadOnlyList<(string Type, string Json)> blocks,
        IReadOnlyList<BibliographyEntry>? entries = null, IReadOnlyDictionary<string, EpubV2Image>? images = null)
    {
        Document = doc;
        _blocks = blocks;
        _entries = entries ?? Array.Empty<BibliographyEntry>();
        _images = images ?? new Dictionary<string, EpubV2Image>();
    }

    public EpubV2SourceDocument Document { get; }
    public int Reads { get; private set; }

    public async IAsyncEnumerable<EpubV2SourceBlock> BlocksAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        Reads++;
        foreach (var (type, json) in _blocks)
        {
            await Task.Yield();
            // No stored hash: the renderer hashes the content itself, as for a row written before the hash trigger.
            yield return new EpubV2SourceBlock(Guid.NewGuid(), type, JsonDocument.Parse(json), null);
        }
    }

    public Task<IReadOnlyList<BibliographyEntry>> BibliographyAsync(CancellationToken ct = default) => Task.FromResult(_entries);

    public Task<EpubV2Image?> ImageAsync(string src, CancellationToken ct = default) =>
        Task.FromResult(_images.TryGetValue(src, out var i) ? i : null);
}

/// <summary>The documents the EPUB v2 tests export: an academic sample, every block type, an Arabic one, a big one.</summary>
public static class EpubV2Fixtures
{
    public static EpubV2SourceDocument Doc(string title = "A Study of Exported Books", string? language = "en", string? labelNumbers = null) =>
        new(Guid.Parse("11111111-2222-3333-4444-555555555555"), title, language, null, labelNumbers, null, false, DateTime.UtcNow);

    public static string Png(int w = 8, int h = 6)
    {
        using var bmp = new SKBitmap(w, h);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.SteelBlue);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return "data:image/png;base64," + Convert.ToBase64String(data.ToArray());
    }

    private static string J(object o) => JsonSerializer.Serialize(o);

    public const string LabelNumbersJson = """{"sec:intro":{"n":"1","p":1},"sec:method":{"n":"2","p":3},"eq:energy":{"n":"1","p":3},"fig:plot":{"n":"1","p":4}}""";

    /// <summary>The academic sample: title, abstract, contents, chapters, marks, maths, a figure, tables, notes, citations.</summary>
    public static List<(string, string)> Academic() => new()
    {
        ("title", J(new { title = "A Study of **Exported** Books", author = @"Ada Lovelace \and Alan Turing", date = "2026-12-03" })),
        ("abstract", J(new { text = "We export blocks to EPUB with $E = mc^2$ inside, and check it." })),
        ("tableOfContents", J(new { })),
        ("heading", J(new { text = "Introduction", level = 1, label = "sec:intro" })),
        ("paragraph", J(new { text = @"Text with **bold**, *italic*, __underline__, ~~strike~~, `code`, ==marked== and x^2^ and H%%2%%O. A link to \href{https://example.org/a?b=1&c=2}{Example}, inline maths $\alpha^2 + \beta^2 = \gamma^2$ and \(\frac{a}{b}\), a citation @cite{knuth84} and \cite{lamport94,knuth84}, a reference to Equation~(eq:energy), to \eqref{eq:energy} and to @ref{fig:plot}; a note.\footnote{The note has $x^2$ and **bold**.} Prices like $5 and $10 stay text." })),
        ("paragraph", "\"An old block stored as a bare string, with * stars and <angle> & ampersand.\""),
        ("list", J(new { ordered = false, items = new object[] { "First **item**", new { text = "Second item", children = new object[] { "Nested one", new { text = "Nested two", children = new[] { "Deeper" } } } }, "Third $x$" } })),
        ("list", J(new { kind = "numbered", start = 3, labelFormat = "(i)", items = new[] { "Third", "Fourth" } })),
        ("list", J(new { ordered = "true", items = new[] { "Ordered stored as text" } })),
        ("heading", J(new { text = "Method", level = 1, label = "sec:method" })),
        ("heading", J(new { text = "The Equations", level = 2 })),
        ("equation", J(new { latex = @"E = m c^2 \label{eq:energy}", label = "energy", equationMode = "display" })),
        ("equation", J(new { source = @"a &= b + c \\ d &= e - f", equationMode = "align" })),
        ("equation", J(new { latex = @"\int_0^1 x^2\,dx = \frac{1}{3}", equationMode = "display*" })),
        ("equation", J(new { latex = @"\begin{pmatrix} 1 & 2 \\ 3 & 4 \end{pmatrix} \mathbb{R}^n \lim_{n\to\infty} \sum_{k=1}^n k", equationMode = "display" })),
        ("equation", J(new { latex = @"\badmacro{x}", equationMode = "display" })),
        ("heading", J(new { text = "Results", level = 3 })),
        ("figure", J(new { src = Png(), alt = "A blue rectangle", caption = "A plot of $y = x$.", label = "fig:plot" })),
        ("figure", J(new { src = "https://example.org/remote.png", caption = "A remote picture" })),
        ("figure", J(new { src = Png(4, 4), caption = "No alt text, the caption describes it" })),
        ("table", J(new { headers = new[] { "Name", "Value" }, rows = new[] { new[] { "alpha", "$1$" }, new[] { "beta", "**2**" } }, caption = "Values", label = "tbl:values" })),
        ("table", J(new { rows = new object[] { new object[] { new { content = "H1" }, new { content = "H2" } }, new object[] { new { content = "a", colspan = 2 } } }, hasHeader = true })),
        ("code", J(new { code = "for (int i = 0; i < n; i++) { x &= y; }", language = "c#", caption = "A loop" })),
        ("blockquote", J(new { text = "To be, or not to be.", attribution = "Shakespeare" })),
        ("blockquote", J(new { text = "Line one\nLine two", variant = "verse" })),
        ("theorem", J(new { theoremType = "theorem", title = "Main", text = "For all $n$, $n^2 \\geq 0$.", label = "thm:main" })),
        ("theorem", J(new { theoremType = "proof", text = "Obvious." })),
        ("theorem", J(new { theoremType = "lemma", text = "A lemma." })),
        ("callout", J(new { title = "Note", text = "Careful here.", variant = "warning" })),
        ("algorithm", J(new { code = "x := 1\nwhile x < 10\n  x := x + 1", caption = "Counting" })),
        ("footnote", J(new { text = "A footnote block." })),
        ("pageBreak", J(new { })),
        ("columnBreak", J(new { })),
        ("chapterBreak", J(new { })),
        ("heading", J(new { text = "Appendix Things", level = 1 })),
        ("paragraph", J(new { text = "Last words before the references." })),
        ("bibliography", J(new { })),
    };

    /// <summary>Piece 2's sample: maths KaTeX refuses, a TikZ figure, raw LaTeX, a Typst embed, sub-figures, a table with
    /// notes, a group header and row groups, a page break.</summary>
    public static List<(string, string)> PicturesAndTables() => new()
    {
        ("title", J(new { title = "Pictures and Tables", author = "Tester" })),
        ("heading", J(new { text = "Pictures", level = 1, label = "sec:pictures" })),
        ("paragraph", J(new { text = @"Simple $x^2 + y_i$, structured $\frac{a}{b}$, amsmath only $\sideset{}{'}\sum_{n<k} a_n$ and refused $\badmacro{x}$; see @ref{fig:subs-b}, Figure~(fig:subs) and Table~(tbl:ranges)." })),
        ("equation", J(new { latex = @"\sqrt{2} \approx 1.414", equationMode = "display" })),
        ("equation", J(new { latex = @"\idotsint_V f \, dV", equationMode = "display" })),
        ("figure", J(new { kind = "tikz", source = @"\begin{tikzpicture}\draw (0,0) -- (1,1);\end{tikzpicture}", caption = "A line", alt = "A diagonal line", label = "fig:tikz" })),
        ("embed", J(new { engine = "latex", code = @"\begin{figure}[h]\centering" + "\n" + @"\begin{tikzpicture}\draw (0,0) circle (1);\end{tikzpicture}" + "\n" + @"\caption{A circle}\label{fig:circle}" + "\n" + @"\end{figure}" })),
        ("embed", J(new { engine = "typst", code = "#circle(radius: 1cm)" })),
        ("figure", J(new
        {
            caption = "Two pictures", label = "fig:subs",
            subfigures = new object[] { new { src = Png(), caption = "Left", label = "subs-a" }, new { src = Png(5, 5), caption = "Right", label = "subs-b", alt = "The right one" } },
        })),
        ("pageBreak", J(new { })),
        ("table", J(new
        {
            headers = new object[] { new { content = "Name" }, new { content = "Min", note = "Measured at noon." }, new { content = "Max" } },
            headerGroups = new[] { new { label = "Range", start = 1, span = 2 } },
            rows = new object[] { new object[] { "a", "1", new { content = "2", note = "Estimated." } }, new object[] { "b", "3", "4" }, new object[] { "c", "5", "6" } },
            rowGroups = new[] { 2 }, caption = "Ranges", label = "tbl:ranges",
        })),
    };

    /// <summary>The science document's references as its import left them: a thebibliography's \bibitem lines, as text.</summary>
    public const string ScienceReferences =
        "@cite[einstein1905] A.~Einstein. \\newblock {\\\"U}ber einen die Erzeugung und Verwandlung des Lichtes betreffenden heuristischen Gesichtspunkt. \\newblock \\emph{Annalen der Physik}, 17(6):132--148, 1905.\n" +
        "@cite[knuth1984] D.~E. Knuth. \\newblock \\emph{The {\\TeX}book}. \\newblock Addison-Wesley, Reading, Massachusetts, 1984.\n" +
        "@cite[goldstein2002] H.~Goldstein, C.~Poole, and J.~Safko. \\newblock \\emph{Classical Mechanics}. \\newblock Addison-Wesley, San Francisco, third edition, 2002.\n" +
        "@cite[feynman1963] R.~P. Feynman, R.~B. Leighton, and M.~Sands. \\newblock \\emph{The Feynman Lectures on Physics}, volume~1. \\newblock Addison-Wesley, Reading, Massachusetts, 1963.\n" +
        "@cite[landau1976] L.~D. Landau and E.~M. Lifshitz. \\newblock \\emph{Mechanics}, volume~1 of \\emph{Course of Theoretical Physics}. \\newblock Butterworth-Heinemann, Oxford, third edition, 1976.";

    /// <summary>The tester's science document (12 Dec 2026), shortened: a contents block, numbered sections, and an imported
    /// thebibliography cited out of its written order.</summary>
    public static List<(string, string)> Science() => new()
    {
        ("title", J(new { title = "Damped oscillations", author = "Tester" })),
        ("tableOfContents", J(new { })),
        ("heading", J(new { text = "Introduction", level = 1 })),
        ("paragraph", J(new { text = @"Mechanics~\cite{goldstein2002} and Feynman's lectures~\cite{feynman1963}." })),
        ("heading", J(new { text = "Scope", level = 2 })),
        ("paragraph", J(new { text = @"Radiation~\cite{einstein1905,landau1976}; computing~\cite{knuth1984}." })),
        ("bibliography", J(new { text = ScienceReferences, title = "References" })),
    };

    /// <summary>Hassan's retest (12 Dec 2026), his Prism sample shortened: a French paper whose author line holds the
    /// affiliation, no date unless given, a TikZ figure, a table and a bibliography block with the editor's default title.</summary>
    public static List<(string, string)> PrismFrench(object? date = null) => new()
    {
        ("title", J(new { title = "Diffusion de la chaleur", author = @"A. Researcher\\Department of Physics \and B. Autre\thanks{Merci.}", date })),
        ("heading", J(new { text = "Introduction", level = 1 })),
        ("paragraph", J(new { text = @"La chaleur se diffuse~\cite{knuth84}, comme le montre la figure." })),
        ("figure", J(new { kind = "tikz", source = @"\begin{tikzpicture}\draw (0,0) -- (1,1);\end{tikzpicture}", caption = "Une droite", alt = "Une droite en diagonale" })),
        ("table", J(new { headers = new[] { "Pas", "Erreur" }, rows = new[] { new[] { "0,1", "4,3" } }, caption = "Erreurs" })),
        ("bibliography", J(new { title = "References" })),
    };

    public static List<BibliographyEntry> Entries() => new()
    {
        new() { CiteKey = "knuth84", EntryType = "book", Data = JsonDocument.Parse(J(new { author = "Donald E. Knuth", title = "The {\\TeX}book", publisher = "Addison-Wesley", year = "1984" })) },
        new() { CiteKey = "lamport94", EntryType = "book", Data = JsonDocument.Parse(J(new { author = "Leslie Lamport", title = "LaTeX: A Document Preparation System", publisher = "Addison-Wesley", year = "1994", doi = "10.5555/123" })) },
        new() { CiteKey = "uncited", EntryType = "misc", Data = JsonDocument.Parse(J(new { title = "Never cited" })) },
    };

    /// <summary>Every BlockTypes constant with plausible content: the unsupported ones show placeholders.</summary>
    public static List<(string, string)> EveryBlockType()
    {
        var blocks = new List<(string, string)>();
        foreach (var type in typeof(BlockTypes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!))
        {
            blocks.Add((type, type switch
            {
                "heading" => J(new { text = "Heading of every type", level = 1 }),
                "equation" => J(new { latex = "x^2" }),
                "figure" or "image" or "photo" => J(new { src = Png(), alt = "pic", caption = "cap" }),
                "cover" => J(new { src = Png(10, 14), alt = "The cover" }),
                "table" => J(new { headers = new[] { "a" }, rows = new[] { new[] { "1" } } }),
                "list" => J(new { items = new[] { "one" } }),
                "code" => J(new { code = "x" }),
                "title" => J(new { title = "All types", author = "Tester" }),
                "tableOfContents" => J(new { }),
                _ => J(new { text = $"Text of a {type} block", title = $"{type} title" }),
            }));
        }
        return blocks;
    }

    /// <summary>
    /// The tester's known-bad cases (3 Dec 2026): links without text, a header row of empty cells, an empty corner
    /// header. The writer gives each a name (or a plain cell) and a warning; the checkers then find nothing to block.
    /// </summary>
    public static List<(string, string)> KnownBad() => new()
    {
        ("heading", J(new { text = "Known bad cases", level = 1 })),
        ("paragraph", J(new { text = @"Case 1, a link with no text: \href{https://example.com/data}{ } (should block)." })),
        ("paragraph", J(new { text = @"Case 2, an empty link: \href{https://example.org/}{} and a long one: \href{https://data.example.org/datasets/2026/very-long-name?format=csv&download=true}{~}." })),
        ("table", J(new { rows = new[] { new[] { "a", "b" }, new[] { "c", "d" } }, caption = "Empty headers", headers = new[] { "", "" } })),
        ("table", J(new { headers = new[] { "", "2024", "2025" }, rows = new[] { new[] { "Paris", "1", "2" }, new[] { "Lyon", "3", "4" } }, caption = "Visits" })),
    };

    public static List<(string, string)> Arabic() => new()
    {
        ("title", J(new { title = "كتاب تجريبي", author = "مؤلف" })),
        ("heading", J(new { text = "المقدمة", level = 1 })),
        ("paragraph", J(new { text = "هذا نص عربي مع معادلة $x^2 + y^2 = z^2$ وكلمة **غامقة**." })),
        ("heading", J(new { text = "الخاتمة", level = 1 })),
        ("paragraph", J(new { text = "نهاية الكتاب." })),
    };

    /// <summary>A Persian book (12 Dec 2026, the accessible-maths audit): Persian letters (پ چ ژ گ ی ک), inline and display maths.</summary>
    public static List<(string, string)> Persian() => new()
    {
        ("title", J(new { title = "کتاب آزمایشی", author = "نویسنده" })),
        ("heading", J(new { text = "پیش‌گفتار", level = 1 })),
        ("paragraph", J(new { text = "این پژوهش کوتاه روش و نتایجی را که به دست آوردیم توصیف می‌کند، با معادلهٔ $x^2 + y^2 = z^2$ و واژهٔ **پررنگ**." })),
        ("equation", J(new { latex = @"\int_0^1 f(x)\,dx = \frac{1}{2}" })),
        ("heading", J(new { text = "نتیجه‌گیری", level = 1 })),
        ("paragraph", J(new { text = "پایان کتاب. گچ و ژاله و چای." })),
    };

    /// <summary>A long document: n blocks, a chapter every 100, sections, maths, lists and tables mixed in.</summary>
    public static List<(string, string)> Large(int n)
    {
        var blocks = new List<(string, string)> { ("title", J(new { title = "A Long Book", author = "Tester" })) };
        for (var i = 1; blocks.Count < n; i++)
        {
            if (i % 100 == 1) blocks.Add(("heading", J(new { text = $"Chapter {i / 100 + 1}", level = 1, label = $"sec:ch{i}" })));
            else if (i % 20 == 0) blocks.Add(("heading", J(new { text = $"Section {i}", level = 2 })));
            else if (i % 17 == 0) blocks.Add(("equation", J(new { latex = $@"\sum_{{k=1}}^{{{i}}} k^2 = \frac{{{i}({i}+1)(2\cdot {i}+1)}}{{6}}" })));
            else if (i % 13 == 0) blocks.Add(("list", J(new { items = new[] { $"Item {i} a", $"Item {i} b with $x_{i}$" } })));
            else if (i % 29 == 0) blocks.Add(("table", J(new { headers = new[] { "n", "n²" }, rows = new[] { new[] { $"{i}", $"{i * i}" } }, caption = $"Table {i}" })));
            else blocks.Add(("paragraph", J(new { text = $"Paragraph {i}: **bold {i}**, *italic*, a reference to @ref{{sec:ch1}} and maths $a_{{{i}}} + b$. Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore et dolore magna aliqua." })));
        }
        return blocks;
    }

    /// <summary>The calculus book's maths macros (as a LaTeX import keeps them in the preamble).</summary>
    public const string CalculusPreamble = """
        \newcommand{\Dx}{\dfrac{d}{dx}}
        \newcommand{\dd}{\,d}
        \newcommand{\half}{\tfrac{1}{2}}
        \newcommand{\deriv}[2]{\frac{d#1}{d#2}}
        """;

    /// <summary>
    /// A synthetic book shaped like the tester's calculus primer (3 Dec 2026): n blocks, a chapter every 80, a section
    /// every 16, paragraphs with three inline formulas, display equations about one block in four, a table with maths
    /// every 70, a list now and then, and every 90th equation one KaTeX refuses (LaTeX draws it). Every formula holds its
    /// block's number, so neither KaTeX's nor the fragment cache helps: a cold export.
    /// </summary>
    public static List<(string, string)> CalculusBook(int n)
    {
        var blocks = new List<(string, string)> { ("title", J(new { title = "A Calculus Primer", author = "Tester" })), ("tableOfContents", J(new { })) };
        for (var i = 1; blocks.Count < n; i++)
        {
            if (i % 80 == 1) blocks.Add(("heading", J(new { text = $"Chapter {i / 80 + 1}: on growing $x^{{{i}}}$", level = 1, label = $"chap:c{i / 80 + 1}" })));
            else if (i % 16 == 0) blocks.Add(("heading", J(new { text = $"Section {i}", level = 2 })));
            else if (i % 90 == 45) blocks.Add(("equation", J(new { latex = $@"\sideset{{}}{{'}}\sum_{{n<{i}}} a_n", equationMode = "display" })));
            else if (i % 70 == 35) blocks.Add(("table", J(new
            {
                headers = new[] { "$x$", "$y$", $"$\\deriv{{y}}{{x}}$" },
                rows = new[] { new[] { $"${i}$", $"${i}^2$", $"$2\\cdot {i}$" }, new[] { $"$\\sqrt{{{i}}}$", "$x^{1/2}$", $"$\\frac{{1}}{{2\\sqrt{{{i}}}}}$" } },
                caption = $"Growth at {i}",
            })));
            else if (i % 4 == 0) blocks.Add(("equation", J(new
            {
                latex = (i % 3) switch
                {
                    0 => $@"\Dx \left( x^{{{i}}} \right) = {i} x^{{{i - 1}}}",
                    1 => $@"\int_0^{{{i}}} x^2 \dd x = \frac{{{i}^3}}{{3}}",
                    _ => $@"y + dy = (x + dx)^{{{i}}} = x^{{{i}}} + {i} x^{{{i - 1}}} \cdot dx + \frac{{{i}({i}-1)}}{{1 \cdot 2}} x^{{{i - 2}}} (dx)^2 + \cdots",
                },
                equationMode = "display",
            })));
            else if (i % 23 == 0) blocks.Add(("list", J(new { items = new[] { $"if $y = x^{{{i}}}$, then $\\deriv{{y}}{{x}} = {i}x^{{{i - 1}}}$", $"and $\\half a t^{{{i}}}$ grows" } })));
            else blocks.Add(("paragraph", J(new
            {
                text = $"Let us take $y = x^{{{i}}}$ and let $x$ grow a little, to $x + dx$; then $\\frac{{dy}}{{dx}} = {i} x^{{{i - 1}}}$, " +
                       $"which, for small things like $(dx)^2 = \\half \\cdot 10^{{-{i % 9 + 2}}}$, we may neglect. See Chapter~(chap:c{i / 80 + 1}).",
            })));
        }
        return blocks;
    }

    /// <summary>The preamble of the precision sample: a lemma sharing the theorem counter, definitions upright.</summary>
    public const string PrecisionPreamble = "\\newtheorem{theorem}{Theorem}[section]\n\\newtheorem{lemma}[theorem]{Lemma}\n\\theoremstyle{definition}\n\\newtheorem{definition}{Definition}";

    public static EpubV2SourceDocument PrecisionDoc() =>
        new(Guid.Parse("22222222-3333-4444-5555-666666666666"), "Precision", "en", PrecisionPreamble, null, null, false, DateTime.UtcNow);

    /// <summary>
    /// The comparison's precision cases (4 Dec 2026): display maths inside a lemma and a proof, an align with a label per
    /// line, styled letters, a TikZ figure, a theorem, a lemma on the shared counter and a definition, a table whose
    /// header cells are maths only, and links holding a link, a citation, a reference and a note.
    /// </summary>
    public static List<(string, string)> Precision() => new()
    {
        ("heading", J(new { text = "Spectra", level = 1, label = "sec:spectra" })),
        ("paragraph", J(new { text = @"Let $A \in \mathbb{R}^{n \times n}$, $\mathcal{O}(h^2)$, $A^{\mathsf{T}}$, $\mathfrak{g}$ and $\mathscr{L}$." })),
        ("equation", J(new { latex = @"x = 1", equationMode = "display", label = "eq:one" })),
        ("theorem", J(new { theoremType = "definition", title = "Spectral radius", label = "def:rho", text = @"The spectral radius is $\rho(A) = \max_i |\lambda_i|$." })),
        ("theorem", J(new { theoremType = "theorem", title = "Gelfand", label = "thm:gelfand", text = @"For every matrix norm, $\rho(A) = \lim_{k} \|A^k\|^{1/k}$." })),
        ("theorem", J(new { theoremType = "lemma", label = "lem:sums", text = "For $|q| < 1$,\n\\begin{gather}\n  \\sum_{k=0}^{n-1} q^k = \\frac{1 - q^n}{1 - q}, \\label{eq:sums}\\\\\n  \\int_{-\\infty}^{\\infty} e^{-x^2}\\,\\mathrm{d}x = \\sqrt{\\pi}. \\label{eq:integrals}\n\\end{gather}" })),
        ("theorem", J(new { theoremType = "proof", text = "Sum it:\n\\begin{equation*}\n  1 + q + q^2 = \\frac{1-q^3}{1-q}.\n\\end{equation*}\nDone." })),
        ("equation", J(new { latex = "\\begin{align}\nc &= a + b, \\label{eq:series}\\\\\n  J &= -D c'. \\label{eq:flux}\n\\end{align}", equationMode = "display" })),
        ("paragraph", J(new { text = @"The series \eqref{eq:series}, the flux \eqref{eq:flux}, the sums \eqref{eq:sums} and \eqref{eq:integrals}, Lemma~\ref{lem:sums}." })),
        ("figure", J(new { kind = "tikz", source = @"\begin{tikzpicture}\draw (0,0) -- (6,0);\end{tikzpicture}", caption = "A line.", label = "fig:line" })),
        ("table", J(new { headers = new[] { "Grid", "$\\Delta x$", "$r$" }, rows = new[] { new[] { "Coarse", "$0.1$", "$0.4$" } }, caption = "Errors." })),
        ("paragraph", J(new { text = @"Links: \href{https://example.org/a}{see \url{https://example.org/b}}, \href{https://example.org/c}{as \cite{knuth84} says}, \href{https://example.org/d}{by \eqref{eq:one}}, \href{https://example.org/e}{noted\footnote{Inside a link.}}." })),
    };

    /// <summary>Every KaTeX environment, as display equations (4 Dec 2026: KaTeX wrote columnspacing="" for a one-column
    /// aligned, which EPUBCheck refuses).</summary>
    public static readonly string[] KatexEnvironments =
    {
        @"\begin{array}{cc} a & b \\ c & d \end{array}",
        @"\begin{array}{|l|r|} \hline a & b \\ \hline \end{array}",
        @"\begin{array}{l} a \\ b \end{array}",
        @"\left\{ \begin{aligned} \frac{\partial U}{\partial x} = M, \\ \frac{\partial U}{\partial y} = N. \end{aligned} \right.",
        @"\begin{aligned} a &= b \\ c &= d \end{aligned}",
        @"\begin{gathered} a \\ b \end{gathered}",
        @"\begin{cases} 1 & x > 0 \\ 0 & \text{else} \end{cases}",
        @"\begin{rcases} a \\ b \end{rcases}",
        @"\begin{matrix} a & b \end{matrix} \begin{pmatrix} a \end{pmatrix} \begin{bmatrix} a & b \\ c & d \end{bmatrix} \begin{Bmatrix} a \end{Bmatrix} \begin{vmatrix} a \end{vmatrix} \begin{Vmatrix} a \end{Vmatrix}",
        @"\begin{smallmatrix} a & b \\ c & d \end{smallmatrix}",
        @"\begin{matrix*}[r] a & b \end{matrix*}",
        @"\begin{alignedat}{2} a &= b & c &= d \end{alignedat}",
        @"\begin{split} a &= b \\ &= c \end{split}",
        @"\begin{CD} A @>a>> B \\ @VbVV @AAcA \\ C @= D \end{CD}",
        @"\sum_{\substack{i < n \\ j < m}} a_{ij}",
        @"\begin{darray}{cc} a & b \end{darray}",
        @"\begin{equation} x = 1 \end{equation}",
        @"\begin{align} a &= b \\ c &= d \end{align}",
        @"\begin{gather} a \\ b \end{gather}",
        @"\begin{alignat}{2} a &= b & c &= d \end{alignat}",
    };

    public static List<(string, string)> KatexSample() =>
        new[] { ("heading", J(new { text = "KaTeX environments", level = 1 })) }
            .Concat(KatexEnvironments.Select(tex => ("equation", J(new { latex = tex, equationMode = "display" })))).ToList();

    /// <summary>
    /// A tester file from <c>Fixtures/tester-files</c>, imported in-process as the LaTeX import maps it (no database), as
    /// an EPUB source with its preamble and packages (4 Dec 2026: arXiv 2505.13991, whose EPUB 3 EPUBCheck refused).
    /// </summary>
    public static Task<InMemoryEpubSource> TesterFileAsync(string fileName, string? language = "en") =>
        FromTexAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tester-files", fileName)), fileName, language);

    /// <summary>LaTeX imported in-process as the LaTeX import maps it (no database), as an EPUB source.</summary>
    public static async Task<InMemoryEpubSource> FromTexAsync(string tex, string fileName, string? language = "en")
    {
        // As the import route reads it (LatexImportJobExecutor): the title block first, display maths as equations.
        var parsed = await new Lilia.Import.Services.LatexParser().ParseTextAsync(tex, new Lilia.Import.Interfaces.LatexImportOptions
        {
            ExtractDocumentTitle = true,
            ConvertEquationEnvironments = true,
            ConvertDisplayMath = true,
        });
        var blocks = new List<(string Type, string Json)>();
        if (Lilia.Api.Services.LatexImportJobExecutor.TitleBlockFor(parsed) is { } title) blocks.Add((title.type, JsonSerializer.Serialize(title.content)));
        blocks.AddRange(Lilia.Api.Services.LatexImportJobExecutor.MapElements(parsed.Elements).Select(m => (m.type, JsonSerializer.Serialize(m.content))));
        var pre = Lilia.Api.Services.LatexPreambleExtractor.Extract(tex);
        var name = string.IsNullOrEmpty(parsed.Title) ? Path.GetFileNameWithoutExtension(fileName) : parsed.Title;
        var source = new EpubV2SourceDocument(Guid.NewGuid(), name, language, pre.CustomPreamble, null, null, false, DateTime.UtcNow)
        {
            OwnerId = "epub-tester-files",
            LatexPackages = pre.PackagesJson,
        };
        return new InMemoryEpubSource(source, blocks);
    }


    /// <summary>
    /// The four <c>\tag*{[\textsc{a}]}</c> displays and the <c>\tag*{(i)}</c> align of Calculus Made Easy (Project Gutenberg
    /// #33283, public domain), as the LaTeX import stores them (the test copy, 4 Dec 2026). EPUBCheck refused their EPUB 3:
    /// the tag reached KaTeX, whose tagged layout writes <c>mtd width="50%"</c> (RSC-005 "attribute width not allowed here").
    /// </summary>
    /// <summary>Calculus Made Easy's preamble as the import keeps it (its maths macros: \efrac, \DPchg…).</summary>
    public static string GutenbergPreamble() => Lilia.Api.Services.LatexPreambleExtractor.Extract(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tester-files", "gutenberg-33283-t-2026-12-04.tex"))).CustomPreamble ?? "";

    public static List<(string, string)> TagStar() =>
        new[] { ("heading", J(new { text = "Fourier", level = 1 })) }
            .Concat(System.Text.Json.JsonDocument.Parse(TagStarJson).RootElement.EnumerateArray()
                .Select(b => (b.GetProperty("type").GetString()!, b.GetProperty("content").GetRawText()))).ToList();

    private const string TagStarJson = """""
[
 {
  "type": "equation",
  "content": {
   "latex": "\\begin{align}\ny &= x^2 - 5x + 6, \\tag*{(i)}   \\\\\r\n  y &= ax + b,       \\tag*{(ii)}  \\\\[-0.6\\baselineskip]\n\\smash{\\left\\{\\begin{aligned} & \\\\ & \\\\ & \\\\ & \\\\ \\end{aligned} \\right.} \\phantom{-1} & \\\\[-1.5ex]\r\n -1 &= 2a + b,       \\tag*{(iii)} \\\\\r\n  a &= 2x - 5,       \\tag*{(iv)}\n\\end{align}",
   "numbered": false,
   "equationMode": "display"
  }
 },
 {
  "type": "embed",
  "content": {
   "code": "\\begin{DPalign*}\r\n  y \\epsilon^{\\efrac{a}{b} t}\r\n  &= \\frac{g}{b} \\int \\epsilon^{\\efrac{a}{b} t} · \\sin 2 \\pi nt · dt + C, \\\\\r\n\\lintertext{or}\r\ny &= \\frac{g}{b} \\epsilon^{-\\efrac{a}{b} t}\r\n     \\int \\epsilon^{ \\efrac{a}{b} t} · \\sin 2\\pi nt · dt\r\n       + C\\epsilon^{-\\efrac{a}{b} t}.\r\n\\tag*{[\\textsc{a}]}\n\\end{DPalign*}",
   "engine": "latex"
  }
 },
 {
  "type": "equation",
  "content": {
   "latex": "\\begin{align}\n\\int \\epsilon^{\\efrac{a}{b} t} &{} · \\sin 2 \\pi n t · dt \\\\\r\n&= -\\frac{1}{2 \\pi n} · \\epsilon^{\\efrac{a}{b} t} · \\cos 2 \\pi nt\r\n   -\\int -\\frac{1}{2\\pi n} \\cos 2 \\pi nt · \\epsilon^{\\efrac{a}{b} t} · \\frac{a}{b}\\, dt \\\\\r\n&= -\\frac{1}{2 \\pi n} \\epsilon^{\\efrac{a}{b} t} \\cos 2 \\pi nt\r\n   +\\frac{a}{2 \\pi nb} \\int \\epsilon^{\\efrac{a}{b} t} · \\cos 2 \\pi nt · dt.\r\n\\tag*{[\\textsc{b}]}\n\\end{align}",
   "numbered": false,
   "equationMode": "display"
  }
 },
 {
  "type": "equation",
  "content": {
   "latex": "\\begin{align}\n\\int \\epsilon^{\\efrac{a}{b} t} &{} · \\sin 2 \\pi n t · dt\\\\\r\n&= \\frac{b}{a} · \\epsilon^{\\efrac{a}{b} t} · \\sin 2 \\pi n t -\r\n   \\frac{2 \\pi n b}{a} \\int \\epsilon^{\\efrac{a}{b} t} · \\cos 2 \\pi n t · dt. \\tag*{[\\textsc{c}]}\n\\end{align}",
   "numbered": false,
   "equationMode": "display"
  }
 },
 {
  "type": "equation",
  "content": {
   "latex": "\\begin{align}\n\\int \\epsilon^{\\efrac{a}{b} t} · \\sin 2 \\pi n t · dt\r\n  &= \\epsilon^{\\efrac{a}{b} t} \\left\\{\\frac{ ab · \\sin 2 \\pi nt - 2 \\pi n b^2 · \\cos 2 \\pi n t}{ a^2 + 4 \\pi^2 n^2 b^2 } \\right\\}\r\n\\tag*{[\\textsc{d}]} &\\\\\r\n\\intertext{\\indent Inserting this value in~[\\textsc{a}], we get}\r\ny &= g \\left\\{\\frac{ a · \\sin 2 \\pi n t - 2 \\pi n b · \\cos 2 \\pi nt}{ a^2 + 4 \\pi^2  n^2 b^2}\\right\\}. &\n\\end{align}",
   "numbered": false,
   "equationMode": "display"
  }
 },
 {
  "type": "embed",
  "content": {
   "code": "\\begin{DPgather*}\r\n\\log_\\epsilon (y + \\sqrt{y^2 + c^2} ) = nx + \\log_\\epsilon C, \\\\\r\ny + \\sqrt{y^2 + c^2} = C \\epsilon^{nx}.\r\n\\tag*{(1)} \\displaybreak[1] \\\\\r\n\\lintertext{\\indent Now} \\qquad ( y + \\sqrt{y^2 + c^2} ) × ( -y + \\sqrt{y^2 + c^2} ) = c^2 ;    \\\\\r\n\\lintertext{whence} \\qquad  -y + \\sqrt{y^2 + c^2} = \\dfrac{c^2}{C} \\epsilon^{-nx}.\r\n\\tag*{(2)}\r\n\\end{DPgather*}",
   "engine": "latex"
  }
 }
]
""""";

    /// <summary>Every XHTML file of an EPUB, by name, parsed (throws on malformed XML).</summary>
    public static Dictionary<string, XDocument> Xhtml(byte[] epub)
    {
        using var zip = new ZipArchive(new MemoryStream(epub));
        return zip.Entries.Where(e => e.FullName.EndsWith(".xhtml", StringComparison.Ordinal))
            .ToDictionary(e => e.FullName, e => { using var s = e.Open(); return XDocument.Load(s); });
    }

    public static string Entry(byte[] epub, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(epub));
        using var r = new StreamReader(zip.GetEntry(name)!.Open());
        return r.ReadToEnd();
    }
}
