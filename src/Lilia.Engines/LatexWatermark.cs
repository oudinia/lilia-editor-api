using System.Text.RegularExpressions;

namespace Lilia.Engines;

/// <summary>
/// A diagonal, light grey text on every page of a PDF (the owner, 8 Dec 2026, launch-bot #312: a document over the free
/// plan's per-document caps is shown, "but show something with watermark"). <c>draftwatermark</c> (TeX Live's 3.3) puts
/// it in the page's background through LaTeX's shipout hook, so it is under the text, on every page, and works the same
/// under pdfLaTeX, XeLaTeX and LuaLaTeX. The lines go just before <c>\begin{document}</c>, after the class and every
/// package, so nothing in the document's own preamble can come before them.
/// </summary>
public static partial class LatexWatermark
{
    /// <summary>Marks the watermark's lines in the .tex (the source views show them; tests look for them).</summary>
    public const string Marker = "% lilia:watermark";

    [GeneratedRegex(@"^[ \t]*\\begin\s*\{document\}", RegexOptions.Multiline)]
    private static partial Regex BeginDocument();

    /// <summary>The preamble lines that print <paramref name="text"/> across every page.</summary>
    public static string Lines(string text) =>
        $"{Marker}\n\\usepackage{{draftwatermark}}\n" +
        $"\\DraftwatermarkOptions{{text={{{LatexText.Escape(text)}}},angle=45,fontsize=1cm,color={{[gray]{{0.85}}}}}}\n";

    /// <summary>
    /// <paramref name="latex"/> with the watermark's lines before its <c>\begin{document}</c>; unchanged when it has none
    /// (a fragment) or already carries them.
    /// </summary>
    public static string Apply(string latex, string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || latex.Contains(Marker, StringComparison.Ordinal)) return latex;
        var begin = BeginDocument().Match(latex);
        return begin.Success ? latex.Insert(begin.Index, Lines(text)) : latex;
    }
}

/// <summary>
/// The watermark a document's PDF carries, if any (8 Dec 2026, #312: a document over its owner's per-document caps).
/// Implemented by the API, which knows the plans; null for every other document.
/// </summary>
public interface IDocumentWatermark
{
    Task<string?> TextForAsync(Guid documentId, CancellationToken ct = default);
}
