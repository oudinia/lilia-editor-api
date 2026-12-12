using System.Text.RegularExpressions;

namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>One line of <c>--diagnostic-format short</c>: "main.typ:7:4: error: expected pattern".</summary>
public sealed record TypstRawDiagnostic(string? File, int Line, int Column, string Severity, string Message);

/// <summary>How a compile of <c>typst watch</c> ended.</summary>
public enum TypstWatchStatus { Success, Warnings, Errors }

public sealed record TypstWatchCompletion(TypstWatchStatus Status, IReadOnlyList<TypstRawDiagnostic> Diagnostics)
{
    /// <summary>Typst wrote pages (it writes none when a compile has errors).</summary>
    public bool WrotePages => Status != TypstWatchStatus.Errors;
}

/// <summary>
/// Reads <c>typst watch</c>'s standard error (Typst 0.15.1, not a terminal, so no colours or screen clearing) and says
/// when a compile has ended (12 Dec 2026, Lilia for Typst PoC 1). Measured: each compile prints a status block
/// ("watching main.typ", "writing to …", "[hh:mm:ss] compiling ..."), then the same block ending in
/// "[hh:mm:ss] compiled successfully in 7.36 ms", "… compiled with warnings in 3.96 ms" or "… compiled with errors",
/// then one line per diagnostic. Typst writes the pages before it prints the status.
///
/// <para>So: "compiled successfully" ends a compile at once (no diagnostics follow). "with warnings" or "with errors"
/// opens a list of diagnostics, which nothing closes: it ends at the next status block's first line, or, as nothing
/// follows until the next edit, when the caller calls <see cref="Flush"/> after a short quiet time.</para>
/// </summary>
public sealed class TypstWatchOutput
{
    private static readonly Regex Status = new(@"^\[\d{1,2}:\d{2}:\d{2}\]\s+compil(?<what>ing|ed successfully|ed with warnings|ed with errors)", RegexOptions.Compiled);
    private static readonly Regex Located = new(@"^(?<file>.+?):(?<line>\d+):(?<col>\d+): (?<sev>error|warning): (?<msg>.*)$", RegexOptions.Compiled);
    private static readonly Regex Unlocated = new(@"^(?<sev>error|warning): (?<msg>.*)$", RegexOptions.Compiled);

    private TypstWatchStatus? _open;
    private List<TypstRawDiagnostic> _diagnostics = [];

    /// <summary>A compile ended with diagnostics and the list may still grow: call <see cref="Flush"/> after a quiet time.</summary>
    public bool Collecting => _open is not null;

    /// <summary>Feeds one line; returns the compiles that ended with it (none, usually; at most two).</summary>
    public IReadOnlyList<TypstWatchCompletion> Feed(string line)
    {
        line = line.TrimEnd('\r');
        var ended = new List<TypstWatchCompletion>(1);
        var status = Status.Match(line);
        if (status.Success)
        {
            // A new status block: whatever list was open is complete.
            if (Flush() is { } closed) ended.Add(closed);
            switch (status.Groups["what"].Value)
            {
                case "ed successfully":
                    ended.Add(new TypstWatchCompletion(TypstWatchStatus.Success, []));
                    break;
                case "ed with warnings":
                    _open = TypstWatchStatus.Warnings;
                    break;
                case "ed with errors":
                    _open = TypstWatchStatus.Errors;
                    break;
            }
            return ended;
        }
        if (line.StartsWith("watching ", StringComparison.Ordinal))
        {
            if (Flush() is { } closed) ended.Add(closed);
            return ended;
        }
        if (_open is not null && ParseDiagnostic(line) is { } d) _diagnostics.Add(d);
        return ended;
    }

    /// <summary>Closes the open list of diagnostics, if one is open.</summary>
    public TypstWatchCompletion? Flush()
    {
        if (_open is not { } open) return null;
        var done = new TypstWatchCompletion(open, _diagnostics);
        _open = null;
        _diagnostics = [];
        return done;
    }

    public static TypstRawDiagnostic? ParseDiagnostic(string line)
    {
        var m = Located.Match(line);
        if (m.Success)
            // Typst's short format counts columns from 0 (lines from 1); the editor shows both from 1 (12 Dec 2026,
            // Siddik's test: an "@" at character 73 was reported as column 72).
            return new TypstRawDiagnostic(m.Groups["file"].Value, int.Parse(m.Groups["line"].Value),
                int.Parse(m.Groups["col"].Value) + 1, m.Groups["sev"].Value, m.Groups["msg"].Value);
        m = Unlocated.Match(line);
        return m.Success ? new TypstRawDiagnostic(null, 0, 0, m.Groups["sev"].Value, m.Groups["msg"].Value) : null;
    }

    /// <summary>
    /// Every diagnostic placed on its block. A message in another file than <c>main.typ</c> (none exist in PoC 1) or
    /// with no place has no block.
    /// </summary>
    public static IReadOnlyList<Contracts.TypstDiagnostic> Place(IEnumerable<TypstRawDiagnostic> raw, TypstJoinMap map, string mainFile = "main.typ")
    {
        var placed = new List<Contracts.TypstDiagnostic>();
        foreach (var d in raw)
        {
            if (d.File is null || d.Line <= 0 || !string.Equals(Path.GetFileName(d.File), mainFile, StringComparison.Ordinal))
            {
                placed.Add(new Contracts.TypstDiagnostic(null, Math.Max(0, d.Line), Math.Max(0, d.Column), d.Severity, d.Message));
                continue;
            }
            var (blockId, line, column) = map.Locate(d.Line, d.Column);
            placed.Add(new Contracts.TypstDiagnostic(blockId, line, column, d.Severity, d.Message));
        }
        return placed;
    }
}
