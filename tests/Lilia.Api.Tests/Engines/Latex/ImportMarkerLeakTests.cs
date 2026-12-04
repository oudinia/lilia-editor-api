using System.Text.Json;
using FluentAssertions;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// 4 Dec 2026: two documents of the owner's 22 Nov round trips (an LNCS and an AMS sample) held the importer's own
/// placeholder, U+E000 "191:0" U+E001, in a footnote's text, and their compile stopped on U+E000. The inline-text
/// normaliser sets maths aside first, then sets aside commands kept as written (siunitx, the paper's own macros, text
/// accents) and puts everything back in one pass. When a command kept as written held maths, its stashed text held the
/// maths placeholder, and the single pass put the command back with the placeholder still inside. Now the restore runs
/// until no placeholder of that call is left, and a placeholder that still can't be resolved never reaches a block.
/// </summary>
public class ImportMarkerLeakTests
{
    private static async Task<string> BlocksText(string tex)
    {
        var doc = await new LatexParser().ParseTextAsync(tex);
        // Each element by its runtime type, so its text is in the JSON; and the metadata (title, authors, notes).
        return JsonSerializer.Serialize(doc.Elements.Cast<object>().ToList()) + JsonSerializer.Serialize(doc.Metadata) + doc.Title;
    }

    private static void NoMarker(string json)
    {
        json.Should().NotContain("\\uE000").And.NotContain("\\uE001").And.NotContain("\uE000").And.NotContain("\uE001");
    }

    [Fact]
    public async Task A_papers_own_macro_holding_maths_comes_back_whole()
    {
        var json = await BlocksText(@"\documentclass{article}
\newcommand{\note}[1]{\emph{#1}}
\begin{document}
Text \note{with $x^2$ inside} and more.
\end{document}");
        NoMarker(json);
        json.Should().Contain("x^2");
    }

    [Fact]
    public async Task A_footnote_whose_own_macro_holds_maths_comes_back_whole()
    {
        var json = await BlocksText(@"\documentclass{article}
\newcommand{\mark}[1]{\textsuperscript{#1}}
\begin{document}
Body.\footnote{\mark{$\star$} If the submission system is used, then the note.}
\end{document}");
        NoMarker(json);
        json.Should().Contain("\\\\star");
    }

    [Fact]
    public async Task A_siunitx_value_holding_maths_comes_back_whole()
    {
        var json = await BlocksText(@"\documentclass{article}
\usepackage{siunitx}
\begin{document}
A mass of \SI{5 $\pm$ 1}{\gram} was used.
\end{document}");
        NoMarker(json);
        json.Should().Contain("\\\\SI{5");
    }

    [Fact]
    public async Task An_accent_next_to_maths_comes_back_whole()
    {
        var json = await BlocksText(@"\documentclass{article}
\begin{document}
Erd\H{o}s showed $n^2$ and \d{o} with $m$.
\end{document}");
        NoMarker(json);
        json.Should().Contain("n^2").And.Contain("$m$");
    }
}
