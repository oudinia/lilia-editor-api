using FluentAssertions;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// Notes under a table on LaTeX import (the EPUB comparison of 3 Dec 2026, item 4: "the LaTeX import drops table notes").
/// The tester's threeparttable imported its notes; the comparison's paper wrote its note as text under the tabular
/// (<c>\smallskip \footnotesize Note: …</c>), which was dropped with everything else in the float but the caption and
/// label. The other forms: <c>tablenotes</c> without threeparttable, <c>[flushleft]</c>, an item without a mark, and
/// <c>\tablefootnote</c> in a cell.
/// </summary>
public class TableNotesImportTests
{
    private static async Task<ImportDocument> Parse(string table) =>
        await new LatexParser().ParseTextAsync($"\\documentclass{{article}}\n\\begin{{document}}\nBefore.\n\n{table}\n\nAfter.\n\\end{{document}}");

    private static (ImportTable Table, List<ImportElement> After) TableAndAfter(ImportDocument doc)
    {
        var ordered = doc.Elements.OrderBy(e => e.Order).ToList();
        var i = ordered.FindIndex(e => e is ImportTable);
        i.Should().BeGreaterThanOrEqualTo(0, "the table is read");
        return ((ImportTable)ordered[i], ordered.Skip(i + 1).ToList());
    }

    private const string Tabular = @"\begin{tabular}{lr}
    \toprule
    Grid & Error \\
    \midrule
    Coarse & 3.2 \\
    Fine & 2.0 \\
    \bottomrule
  \end{tabular}";

    [Fact]
    public async Task Text_under_the_tabular_in_the_float_is_kept_after_the_table()
    {
        // The comparison's paper (lilia-docs/ops/epub-compare/fixtures/paper.tex), its shape.
        var doc = await Parse($@"\begin{{table}}[t]
  \centering
  \caption{{Maximum error.}}
  \label{{tab:error}}
  {Tabular}

  \smallskip
  \footnotesize Note: $L = 1$, $D = 1$; the error falls by about four each time $\Delta x$ halves.
\end{{table}}");

        var (table, after) = TableAndAfter(doc);
        table.Caption.Should().Be("Maximum error.");
        var note = after.First().Should().BeOfType<ImportParagraph>().Subject;
        note.Text.Should().Be(@"Note: $L = 1$, $D = 1$; the error falls by about four each time $\Delta x$ halves.");
        after.OfType<ImportParagraph>().Should().ContainSingle(p => p.Text.Contains("Note:"));
    }

    [Fact]
    public async Task Tablenotes_without_threeparttable_and_with_flushleft_are_the_tables_notes()
    {
        var doc = await Parse(@"\begin{table}
  \centering
  \begin{tabular}{lr}
    Grid & Error\tnote{a} \\
    Coarse & 3.2 \\
  \end{tabular}
  \begin{tablenotes}[flushleft]\small
    \item[a] Maximum over the grid.
  \end{tablenotes}
\end{table}");

        var (table, after) = TableAndAfter(doc);
        table.Notes.Should().Contain("a", "Maximum over the grid.");
        after.OfType<ImportParagraph>().Should().NotContain(p => p.Text.Contains("Maximum"));
    }

    [Fact]
    public async Task A_tablenotes_item_without_a_mark_is_kept_after_the_table()
    {
        var doc = await Parse(@"\begin{table}
  \begin{threeparttable}
  \begin{tabular}{lr}
    Grid & Error \\
    Coarse & 3.2 \\
  \end{tabular}
  \begin{tablenotes}
    \item Source: our own runs.
  \end{tablenotes}
  \end{threeparttable}
\end{table}");

        var (_, after) = TableAndAfter(doc);
        after.First().Should().BeOfType<ImportParagraph>().Which.Text.Should().Be("Source: our own runs.");
    }

    [Fact]
    public async Task A_tablefootnote_in_a_cell_is_that_cells_note()
    {
        var doc = await Parse(@"\begin{table}
  \begin{tabular}{lr}
    Grid & Error\tablefootnote{Measured at noon.} \\
    Coarse & 3.2 \\
  \end{tabular}
\end{table}");

        var (table, _) = TableAndAfter(doc);
        var cell = table.Rows[0][1];
        cell.Text.Should().Be("Error");
        cell.NoteMark.Should().NotBeNull();
        table.Notes.Should().Contain(cell.NoteMark!, "Measured at noon.");
    }

    [Fact]
    public async Task A_threeparttables_marked_notes_still_import()
    {
        var doc = await Parse(@"\begin{table}
  \begin{threeparttable}
  \begin{tabular}{lr}
    Grid\tnote{a} & Error \\
    Coarse & 3.2 \\
  \end{tabular}
  \begin{tablenotes}
    \item[a] Three sizes.
  \end{tablenotes}
  \end{threeparttable}
\end{table}");

        var (table, after) = TableAndAfter(doc);
        table.Notes.Should().Contain("a", "Three sizes.");
        after.OfType<ImportParagraph>().Should().NotContain(p => p.Text.Contains("Three sizes"));
    }
}
