using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// A new user's university thesis template, uploaded as one .tex (2 Dec 2026): the old "Masters/Doctoral Thesis" class
/// family (\documentclass{Thesis}, not uploaded), which defines \Declaration{…}, \acknowledgements{…}, \abstract{…},
/// \listofnomenclature{…}{…}, \addtotoc{…} and \ttitle. The import made paragraphs of \myemptypage, \singlespacing and
/// \thepage, split the front matter at each class command's opening brace, titled the document "\ttitle", printed the
/// \hypersetup keys, cut a \makecell header at its \\, made a paragraph of the symbols table, kept one image of each image
/// grid, put \chapter and \section on one level, printed \include{Biography} and kept a commented-out title page as raw
/// LaTeX. The fixture below is neutral: it has the constructs, not the user's text.
/// </summary>
public class ThesisTemplateImportTests
{
    private const string Thesis = """
        \documentclass[12pt, a4paper, twoside, openright]{Thesis}
        \usepackage{setspace}
        \usepackage{lipsum}
        \usepackage{comment}
        \usepackage{makecell}
        \usepackage{booktabs}
        \usepackage{graphicx}
        \usepackage{hyperref}
        \newcommand\blankpage{
            \null
            \thispagestyle{empty}
            \addtocounter{page}{-1}
            \newpage
            }
        \title{\ttitle}
        \begin{document}
        \frontmatter
        \setstretch{1.6}
        \fancyhead{}
        \rhead{\thepage}
        \lhead{}
        \pagestyle{fancy}
        \newcommand{\HRule}{\rule{\linewidth}{0.5mm}}
        \hypersetup{pdftitle={\ttitle}}
        \hypersetup{pdfsubject=\subjectname}
        \begin{comment}
        \begin{titlepage}
        \HRule \\[0.4cm]
        {\huge \bfseries \ttitle}\\[0.4cm]
        Old commented-out title page
        \end{titlepage}
        \end{comment}
        \thispagestyle{empty}
        \singlespacing
        \begin{titlepage}
        \begin{center}
          \singlespacing
         \HRule \\
          {{\Large \textbf{A Study of Neutral Widgets}\par}}
        \HRule \\
            \vspace{1.5cm}
            {Thesis submitted for the degree of \par}
            {\large by\par}
            \vspace{0.1cm}
            {\large \textbf{\textcolor{blue}{Ann Example}}\par}
        \includegraphics[width=0.4\linewidth]{Images/logo.png}
            \singlespacing
            {\large Department of Examples\par}
        \end{center}
        \end{titlepage}
        \newpage
        \blankpage

        \Declaration{\addtocontents{toc}{} % a gap in the contents

        I declare that this thesis is my own work.

        \vfill{}}
        \clearpage
        \blankpage

        \addtotoc{Approval}
        {\addtocontents{toc}{}

        This thesis is approved.

        }

        \acknowledgements{\addtocontents{toc}{}

        I thank everyone who helped.

        }
        \clearpage

        \addtotoc{Abstract}
        \abstract{\addtocontents{toc}{}

        This thesis studies widgets.
        }

        \lhead{\emph{Contents}}
        \tableofcontents
        \addtocontents{toc}{\vspace{2em}}

        \listofnomenclature{lll}
        {
        $\mu$ & Location parameter & \\
        $\lambda$ & Scale parameter & \\
        }

        \mainmatter
        \chapter{Introduction}\doublespacing

        \label{chap:intro}

        \lhead{Chapter I. \emph{Introduction}}
        \section{Problem Statement}
        Widgets are everywhere.

        \subsection{Scope}
        \lipsum[1]

        \begin{figure}[ht]
        \centering
        \begin{tabular}{cc}
        \includegraphics[width=0.3\textwidth]{figures/left.png} & \includegraphics[width=0.3\textwidth]{figures/right.png} \\
        (a) Left view. & (b) Right view. \\
        \end{tabular}
        \caption{Two views in one row}
        \label{fig:two}
        \end{figure}

        \begin{figure}[ht]
        \centering
        \begin{tabular}{ccc}
        \includegraphics[width=0.3\textwidth]{figures/a.png} & \includegraphics[width=0.3\textwidth]{figures/b.png} & \\
        (a) First & (b) Second & \\
        \multicolumn{3}{c}{\includegraphics[width=0.3\textwidth]{figures/c.png}} \\
        \multicolumn{3}{c}{(c) Third} \\
        \end{tabular}
        \caption{Three views}
        \label{fig:three}
        \end{figure}

        \begin{figure}[htbp]
        \centering
          \begin{tabular}{c c}
            \includegraphics[width=65mm]{figures/p.png}  &    \includegraphics[width=65mm]{figures/q.png} \\
            \vspace{1mm}
            (a) P & (b) Q \\

            \vspace{1mm}

            \includegraphics[width=65mm]{figures/r.png}
             &
            \includegraphics[width=65mm]{figures/s.png}\\
            \vspace{1mm}
            (c) R & (d) S \\
          \end{tabular}
         \caption{A two by two grid.}
          \label{fig:grid}
        \end{figure}

        \begin{table}[!ht]
        \centering
        \caption{Study details.}
        \begin{tabular}{lll}
        \toprule
        \textbf{\makecell[l]{Type\\of site}} & \textbf{\makecell[l]{Sample\\ size}} & \textbf{Method} \\
        \midrule
        \makecell[l]{Town,\\North} & 34 & Survey \\
        \bottomrule
        \end{tabular}
        \label{tab:study}
        \end{table}

        \chapter{Method}
        \section{Data}
        Some data.

        \include{Biography}
        \end{document}
        """;

    private static readonly LatexImportOptions Options = new()
    {
        ExtractDocumentTitle = true, ConvertEquationEnvironments = true, ConvertDisplayMath = true,
    };

    private static Task<ImportDocument> Parse(string tex = Thesis) => new LatexParser().ParseTextAsync(tex, Options);

    private static async Task<List<(string Type, JsonElement Content)>> Blocks(string tex = Thesis)
    {
        var doc = await Parse(tex);
        return LatexImportJobExecutor.MapElements(doc.Elements)
            .Select(b => (b.type, JsonSerializer.SerializeToElement(b.content)))
            .ToList();
    }

    private static string Text(JsonElement content) => content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";

    private static async Task<List<string>> Paragraphs(string tex = Thesis) =>
        (await Blocks(tex)).Where(b => b.Type == "paragraph").Select(b => Text(b.Content)).ToList();

    private static async Task<List<(string Text, int Level)>> Headings() =>
        (await Blocks()).Where(b => b.Type == "heading")
            .Select(b => (Text(b.Content), b.Content.GetProperty("level").GetInt32())).ToList();

    // 1. Spacing and page commands, and the source's own layout macros, are not text.
    [Fact]
    public async Task Spacing_page_commands_and_own_layout_macros_make_no_paragraph()
    {
        var paragraphs = await Paragraphs();
        paragraphs.Should().NotContain(p => p.Contains(@"\blankpage") || p.Contains(@"\singlespacing")
            || p.Contains(@"\doublespacing") || p.Contains(@"\thepage") || p.Contains(@"\HRule") || p.Contains(@"\null"));
        paragraphs.Should().NotContain(p => p.Trim() == "{" || p.Trim() == "}");
    }

    // 2. The class's front matter: a heading and its content, the abstract as the document's abstract.
    [Fact]
    public async Task The_class_front_matter_becomes_headings_with_their_content()
    {
        var blocks = await Blocks();
        var paragraphs = await Paragraphs();
        paragraphs.Should().NotContain(p => p.Contains(@"\Declaration") || p.Contains(@"\acknowledgements") || p.Contains(@"\abstract"));

        var headings = blocks.Select((b, i) => (b, i)).Where(x => x.b.Type == "heading").ToList();
        var declaration = headings.Single(h => Text(h.b.Content) == "Declaration");
        Text(blocks[declaration.i + 1].Content).Should().Be("I declare that this thesis is my own work.");
        declaration.b.Content.GetProperty("level").GetInt32().Should().Be(1);
        declaration.b.Content.GetProperty("numbered").GetBoolean().Should().BeFalse();
        var thanks = headings.Single(h => Text(h.b.Content) == "Acknowledgements");
        Text(blocks[thanks.i + 1].Content).Should().Be("I thank everyone who helped.");

        Text(blocks.Single(b => b.Type == "abstract").Content).Should().Be("This thesis studies widgets.");
        paragraphs.Should().Contain("This thesis is approved.");
    }

    // 3. \title{\ttitle} with \ttitle defined only by the missing class: the title page's own title and author.
    [Fact]
    public async Task An_unresolved_title_macro_is_read_from_the_title_page()
    {
        var doc = await Parse();
        doc.Title.Should().Be("A Study of Neutral Widgets");
        doc.Metadata.Author.Should().Be("Ann Example");
        var paragraphs = await Paragraphs();
        paragraphs.Should().NotContain(p => p.Contains("A Study of Neutral Widgets") || p.Contains("Ann Example") || p.Trim() == "by");
        paragraphs.Should().Contain("Thesis submitted for the degree of");
        paragraphs.Should().NotContain(p => p.Contains("blue"));
    }

    [Fact]
    public async Task A_title_macro_the_source_defines_is_its_text()
    {
        var doc = await Parse("""
            \documentclass{Thesis}
            \newcommand{\ttitle}{Widgets Revisited}
            \title{\ttitle}
            \begin{document}
            Body.
            \end{document}
            """);
        doc.Title.Should().Be("Widgets Revisited");
    }

    [Fact]
    public async Task The_class_title_setters_name_the_document()
    {
        var doc = await Parse("""
            \documentclass{Thesis}
            \thesistitle{Widgets Revisited}
            \authors{Bo Example}
            \title{\ttitle}
            \begin{document}
            Body.
            \end{document}
            """);
        doc.Title.Should().Be("Widgets Revisited");
        doc.Metadata.Author.Should().Be("Bo Example");
    }

    [Fact]
    public async Task A_title_macro_nothing_defines_is_no_title()
    {
        var doc = await Parse("""
            \documentclass{Thesis}
            \title{\ttitle}
            \begin{document}
            Body.
            \end{document}
            """);
        doc.Title.Should().BeEmpty();
    }

    // 4. \hypersetup in the body sets PDF metadata.
    [Fact]
    public async Task Hypersetup_in_the_body_is_not_text()
    {
        var paragraphs = await Paragraphs();
        paragraphs.Should().NotContain(p => p.Contains("pdftitle") || p.Contains("pdfsubject") || p.Contains("subjectname"));
    }

    // 5. A \\ inside \makecell breaks a line in the cell, not the row.
    [Fact]
    public async Task A_makecell_line_break_stays_in_its_cell()
    {
        var table = (await Blocks()).Single(b => b.Type == "table" && b.Content.GetProperty("label").GetString() == "tab:study").Content;
        table.GetProperty("headers").EnumerateArray().Select(h => h.GetString()).Should()
            .Equal("**Type of site**", "**Sample size**", "**Method**");
        var rows = table.GetProperty("rows").EnumerateArray().ToList();
        rows.Should().ContainSingle();
        rows[0].EnumerateArray().Select(c => c.GetString()).Should().Equal("Town, North", "34", "Survey");
    }

    // 6. The class's list of symbols is a table under its heading.
    [Fact]
    public async Task The_list_of_symbols_is_a_table()
    {
        var blocks = await Blocks();
        var at = blocks.FindIndex(b => b.Type == "heading" && Text(b.Content) == "Symbols");
        at.Should().BeGreaterThan(-1);
        var table = blocks[at + 1];
        table.Type.Should().Be("table");
        var all = table.Content.GetProperty("headers").EnumerateArray()
            .Concat(table.Content.GetProperty("rows").EnumerateArray().SelectMany(r => r.EnumerateArray()))
            .Select(c => c.GetString()).ToList();
        all.Should().Contain(@"$\mu$").And.Contain("Location parameter").And.Contain(@"$\lambda$");
        (await Paragraphs()).Should().NotContain(p => p.Contains("lll") || p.Contains("Location parameter"));
    }

    // 7. Every image of an image grid is kept, with its sub-caption.
    [Theory]
    [InlineData("fig:two", new[] { "figures/left.png", "figures/right.png" }, new[] { "Left view.", "Right view." })]
    [InlineData("fig:three", new[] { "figures/a.png", "figures/b.png", "figures/c.png" }, new[] { "First", "Second", "Third" })]
    [InlineData("fig:grid", new[] { "figures/p.png", "figures/q.png", "figures/r.png", "figures/s.png" }, new[] { "P", "Q", "R", "S" })]
    public async Task Every_image_of_a_grid_is_a_subfigure(string label, string[] sources, string[] captions)
    {
        var figure = (await Blocks()).Single(b => b.Type == "figure" && b.Content.TryGetProperty("label", out var l) && l.GetString() == label).Content;
        var subfigures = figure.GetProperty("subfigures").EnumerateArray().ToList();
        subfigures.Select(s => s.GetProperty("src").GetString()).Should().Equal(sources);
        subfigures.Select(s => s.GetProperty("caption").GetString()).Should().Equal(captions);
        figure.GetProperty("caption").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task An_image_on_its_own_line_is_a_figure_not_its_file_name()
    {
        var blocks = await Blocks();
        blocks.Should().Contain(b => b.Type == "figure" && b.Content.GetProperty("src").GetString() == "Images/logo.png");
        (await Paragraphs()).Should().NotContain(p => p.Contains("logo.png"));
    }

    // 8. With \chapter in an unknown class, a chapter is level 1 and a section level 2.
    [Fact]
    public async Task Chapters_are_the_top_level_and_sections_one_below()
    {
        var headings = await Headings();
        headings.Should().ContainInOrder(("Introduction", 1), ("Problem Statement", 2), ("Scope", 3), ("Method", 1), ("Data", 2));
    }

    [Fact]
    public async Task A_chapter_keeps_its_label_across_a_spacing_command()
    {
        var intro = (await Blocks()).First(b => b.Type == "heading" && Text(b.Content) == "Introduction").Content;
        intro.GetProperty("label").GetString().Should().Be("chap:intro");
    }

    [Theory]
    [InlineData("Thesis", "book")]   // \frontmatter: the book class's
    [InlineData("ociamthesis", "report")]
    public void An_uninstalled_class_with_chapters_is_stored_as_a_chapter_class(string cls, string stored)
    {
        var front = cls == "Thesis" ? "\\frontmatter\n" : "";
        LatexPreambleExtractor.Extract($"\\documentclass{{{cls}}}\n\\begin{{document}}\n{front}\\chapter{{One}}\n\\section{{A}}\n\\end{{document}}")
            .DocumentClass.Should().Be(stored);
    }

    [Theory]
    [InlineData(@"\documentclass{Thesis}" + "\n\\begin{document}\n\\section{A}\n\\end{document}", "Thesis")]
    [InlineData(@"\documentclass{article}" + "\n\\begin{document}\n\\chapter{A}\n\\end{document}", "article")]
    [InlineData(@"\documentclass{Thesis}" + "\n\\begin{document}\n%\\chapter{A}\n\\end{document}", "Thesis")]
    public void Other_classes_are_stored_as_written(string tex, string stored) =>
        LatexPreambleExtractor.Extract(tex).DocumentClass.Should().Be(stored);

    // 9. A file the upload doesn't have is a warning, not text.
    [Fact]
    public async Task A_missing_included_file_is_a_warning_not_a_paragraph()
    {
        var doc = await Parse();
        (await Paragraphs()).Should().NotContain(p => p.Contains("include") || p.Contains("Biography"));
        var warning = doc.Warnings.Should().ContainSingle(w => w.Message.Contains("Biography")).Subject;
        DiagnosticMapper.Map(warning, Guid.NewGuid()).Category.Should().Be("missing_asset");
    }

    // 10. A comment environment is a comment.
    [Fact]
    public async Task A_comment_environment_is_dropped()
    {
        var doc = await Parse();
        var blocks = await Blocks();
        blocks.Should().NotContain(b => JsonSerializer.Serialize(b.Content, (JsonSerializerOptions?)null).Contains("commented-out"));
        doc.Warnings.Should().NotContain(w => w.Message.Contains("'comment'"));
    }

    // \addtocontents{toc}{} adds nothing to the contents: dropped. One that adds something stays raw LaTeX (#237).
    [Fact]
    public async Task An_empty_addtocontents_is_dropped_and_one_with_content_kept()
    {
        var embeds = (await Blocks()).Where(b => b.Type == "embed").Select(b => b.Content.GetProperty("code").GetString()).ToList();
        embeds.Should().NotContain(@"\addtocontents{toc}{}");
        embeds.Should().Contain(@"\addtocontents{toc}{\vspace{2em}}");
    }

    // The general rule: a paragraph that is only a command left as written is raw LaTeX, not visible text.
    [Fact]
    public async Task A_paragraph_that_is_only_an_unknown_command_is_raw_LaTeX()
    {
        var blocks = await Blocks();
        (await Paragraphs()).Should().NotContain(p => p.StartsWith(@"\lipsum"));
        blocks.Should().Contain(b => b.Type == "embed" && b.Content.GetProperty("code").GetString() == @"\lipsum[1]");
    }

    [Fact]
    public async Task Header_and_footer_commands_print_nothing()
    {
        var paragraphs = await Paragraphs();
        paragraphs.Should().NotContain(p => p.Contains("Contents") || p.Contains("Chapter I."));
    }
}
