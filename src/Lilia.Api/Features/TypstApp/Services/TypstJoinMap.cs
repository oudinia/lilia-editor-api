namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>Where one block sits in <c>main.typ</c>: its first line (from 1) and how many lines it has.</summary>
public sealed record TypstJoinSpan(Guid BlockId, int StartLine, int LineCount)
{
    public int EndLine => StartLine + LineCount - 1;
}

/// <summary>
/// The join map (12 Dec 2026, Lilia for Typst PoC 1): the document's setup and its blocks, in order, joined into one
/// <c>main.typ</c>, and where each block landed, so a compiler message at <c>main.typ:L:C</c> goes back to its block.
///
/// <para>Blocks are separated by one empty line ("\n\n"), not a bare newline: in Typst two lines of text with only a
/// newline between them are one paragraph, so two paragraph blocks would have merged. One file (not an
/// <c>#include</c> per block) keeps Typst's scoping: a <c>#let</c> or <c>#set</c> in one block reaches the ones after
/// it. "\r\n" is read as "\n". Every block starts at column 1 of its own line, so a column is the same in the block and
/// in the file.</para>
/// </summary>
public sealed class TypstJoinMap
{
    public const string Separator = "\n\n";

    public string Text { get; }
    public IReadOnlyList<TypstJoinSpan> Spans { get; }

    private TypstJoinMap(string text, IReadOnlyList<TypstJoinSpan> spans)
    {
        Text = text;
        Spans = spans;
    }

    public static TypstJoinMap Build(string? setup, IReadOnlyList<(Guid Id, string Source)> blocks)
    {
        var sb = new System.Text.StringBuilder();
        var spans = new List<TypstJoinSpan>(blocks.Count);
        var line = 1; // the line the next character goes on
        var first = true;
        setup = Normalize(setup);
        if (setup.Length > 0)
        {
            sb.Append(setup);
            line += LinesIn(setup) - 1;
            first = false;
        }
        foreach (var (id, raw) in blocks)
        {
            var source = Normalize(raw);
            if (!first)
            {
                sb.Append(Separator);
                line += 2; // the end of the previous line, then one empty line
            }
            first = false;
            var count = LinesIn(source);
            spans.Add(new TypstJoinSpan(id, line, count));
            sb.Append(source);
            line += count - 1;
        }
        sb.Append('\n');
        return new TypstJoinMap(sb.ToString(), spans);
    }

    /// <summary>
    /// A position in <c>main.typ</c> (line and column from 1) as a position in its block. A line in the empty line
    /// after a block, or past the end, goes to that block's last line (an unclosed bracket is reported at the end);
    /// a line before the first block (the setup) has no block.
    /// </summary>
    public (Guid? BlockId, int Line, int Column) Locate(int line, int column)
    {
        if (Spans.Count == 0 || line < Spans[0].StartLine) return (null, Math.Max(1, line), Math.Max(1, column));
        // The last block starting at or before the line.
        int lo = 0, hi = Spans.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Spans[mid].StartLine <= line) lo = mid; else hi = mid - 1;
        }
        var span = Spans[lo];
        if (line > span.EndLine) return (span.BlockId, span.LineCount, Math.Max(1, column));
        return (span.BlockId, line - span.StartLine + 1, Math.Max(1, column));
    }

    private static string Normalize(string? s) => (s ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    private static int LinesIn(string s)
    {
        var n = 1;
        foreach (var c in s) if (c == '\n') n++;
        return n;
    }
}
