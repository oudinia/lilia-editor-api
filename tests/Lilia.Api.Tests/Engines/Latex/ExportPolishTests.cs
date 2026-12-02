using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Engines;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// What a new user downloads (2 Dec 2026, the starter article's LaTeX checked after a real sign-up): every export
/// logged nine "Redefining Unicode character" warnings under pdflatex, and its README said to run bibtex for a
/// document with no references.
/// </summary>
public class ExportPolishTests
{
    private static readonly string[] Remapped = ["¹", "²", "³", "×", "÷", "·", "±", "→", "←"];

    [Fact]
    public void Characters_the_text_encoding_maps_are_declared_without_redefining_under_pdflatex()
    {
        var preamble = LaTeXPreamble.Packages;
        preamble.Should().Contain("\\usepackage{iftex}");
        var pdf = preamble.IndexOf("\\ifPDFTeX", StringComparison.Ordinal);
        var other = preamble.IndexOf("\\else", pdf, StringComparison.Ordinal);
        var end = preamble.IndexOf("\\fi", other, StringComparison.Ordinal);
        pdf.Should().BePositive();

        var pdflatexPart = preamble[pdf..other];
        var otherPart = preamble[other..end];
        pdflatexPart.Should().Contain("\\DeclareUnicodeCharacter{00D7}{\\ensuremath{\\times}}");
        foreach (var ch in Remapped)
        {
            pdflatexPart.Should().NotContain($"\\newunicodechar{{{ch}}}", "pdflatex already maps {0}: \\newunicodechar warns", ch);
            otherPart.Should().Contain($"\\newunicodechar{{{ch}}}", "xelatex and lualatex need {0} mapped for maths", ch);
            // Nowhere else in the preamble: one definition per engine.
            preamble.Split($"\\newunicodechar{{{ch}}}").Length.Should().Be(2, "{0} is defined once, inside the guard", ch);
        }
    }

    [Fact]
    public void The_readme_lists_bibtex_only_when_the_export_has_references()
    {
        var without = LaTeXExportService.GenerateReadme("Article", hasBibliography: false);
        without.Should().NotContain("bibtex");
        without.Should().Contain("pdflatex main.tex");

        var with = LaTeXExportService.GenerateReadme("Article", hasBibliography: true);
        with.Should().Contain("bibtex main");
    }
}
