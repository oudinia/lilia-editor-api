using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Import.Models;
using Lilia.Import.Services;

namespace Lilia.Api.Tests.Features.References;

/// <summary>
/// The numbers a document's structure gives its labels before any compile (4 Dec 2026, the tester's retest: "Chapter ▯"
/// in the editor for seconds after a LaTeX import, until a background compile measured them, and once never). Counted as
/// the LaTeX export counts, with the custom preamble's counters: \numberwithin, a theorem kind within a section or sharing
/// another's counter, \setcounter{secnumdepth}. And the \ref{ch:intro} that stayed raw: the chapter's label after a mark,
/// or inside its title.
/// </summary>
public class StructureNumbersTests
{
    private static Block B(int order, string type, object content) => new()
    {
        Id = Guid.NewGuid(), DocumentId = Guid.Empty, Type = type, SortOrder = order,
        Content = JsonDocument.Parse(JsonSerializer.Serialize(content)),
    };

    private static Dictionary<string, string> Numbers(string? cls, string? preamble, params Block[] blocks)
    {
        var doc = new Document { Id = Guid.NewGuid(), Title = "T", LatexDocumentClass = cls, CustomPreamble = preamble, Blocks = blocks.ToList() };
        return DocumentExportService.WordNumbers(doc, asThePreambleSays: true).Labels;
    }

    [Fact]
    public void An_amsart_papers_counters_as_its_preamble_sets_them()
    {
        var numbers = Numbers("amsart", """
            \newtheorem{theorem}{Theorem}[section]
            \newtheorem{lemma}[theorem]{Lemma}
            \newtheorem{conjecture}[theorem]{Conjecture}
            \numberwithin{equation}{section}
            """,
            B(0, "heading", new { text = "Introduction", level = 1, label = "sec:intro" }),
            B(1, "equation", new { latex = "a+b=c", label = "eq:abc" }),
            B(2, "theorem", new { theoremType = "theorem", text = "x", label = "thm:a" }),
            B(3, "theorem", new { theoremType = "lemma", text = "y", label = "lem:b" }),
            B(4, "heading", new { text = "Proof", level = 1, label = "sec:proof" }),
            B(5, "theorem", new { theoremType = "conjecture", text = "z", label = "conj:c" }),
            B(6, "equation", new { latex = "x", label = "eq:x" }));

        numbers.Should().Contain("sec:intro", "1").And.Contain("eq:abc", "1.1").And.Contain("thm:a", "1.1").And.Contain("lem:b", "1.2")
            .And.Contain("sec:proof", "2").And.Contain("conj:c", "2.1").And.Contain("eq:x", "2.1");
    }

    [Fact]
    public void A_books_chapters_sections_and_equations()
    {
        var numbers = Numbers("book", null,
            B(0, "heading", new { text = "Intro", level = 1, label = "ch:intro" }),
            B(1, "heading", new { text = "Aim", level = 2, label = "sec:aim" }),
            B(2, "equation", new { latex = "y", label = "eq:y" }),
            B(3, "heading", new { text = "Next", level = 1, label = "ch:next" }),
            B(4, "equation", new { latex = "z", label = "eq:z" }));

        numbers.Should().Contain("ch:intro", "1").And.Contain("sec:aim", "1.1").And.Contain("eq:y", "1.1")
            .And.Contain("ch:next", "2").And.Contain("eq:z", "2.1");
    }

    [Fact]
    public void Secnumdepth_leaves_deeper_headings_unnumbered()
    {
        var numbers = Numbers("article", @"\setcounter{secnumdepth}{1}",
            B(0, "heading", new { text = "A", level = 1, label = "sec:a" }),
            B(1, "heading", new { text = "B", level = 2, label = "sec:b" }));

        numbers.Should().Contain("sec:a", "1").And.NotContainKey("sec:b");
    }

    [Fact]
    public void The_Word_files_own_count_is_unchanged()
    {
        var doc = new Document
        {
            Id = Guid.NewGuid(), Title = "T", LatexDocumentClass = "article", CustomPreamble = @"\numberwithin{equation}{section}",
            Blocks = [B(0, "heading", new { text = "A", level = 1 }), B(1, "equation", new { latex = "x", label = "eq:x" })],
        };
        DocumentExportService.WordNumbers(doc).Labels.Should().Contain("eq:x", "1");
    }

    [Theory]
    [InlineData("\\chapter{Introduction}\n\\markboth{Intro}{Intro}\\label{ch:intro}\nText.")]
    [InlineData("\\chapter{Introduction\\label{ch:intro}}\nText.")]
    [InlineData("\\chapter{Introduction}\n% the label\n\\label{ch:intro}\nText.")]
    [InlineData("\\chapter{Introduction}\\index{intro}\\label{ch:intro}\nText.")]
    public async Task A_chapters_label_is_the_chapters(string body)
    {
        var doc = await new LatexParser().ParseTextAsync($"\\documentclass{{book}}\n\\begin{{document}}\n{body}\n\nSee Chapter~\\ref{{ch:intro}}.\n\\end{{document}}");

        var heading = doc.Elements.OfType<ImportHeading>().Should().ContainSingle().Subject;
        heading.Text.Should().Be("Introduction");
        heading.Label.Should().Be("ch:intro");
        doc.Elements.OfType<ImportParagraph>().Should().NotContain(p => p.Text.Contains("\\label") || p.Text.Contains("markboth"));
    }
}
