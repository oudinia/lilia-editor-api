using FluentAssertions;
using Lilia.Api.Features.TypstApp.Services;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// Reading typst watch's standard error (Typst 0.15.1, 12 Dec 2026): when a compile ends, and its diagnostics. The
/// transcript is what the watch printed on this server for: a success, a warning, a syntax error, a missing label.
/// </summary>
public class TypstWatchOutputTests
{
    private const string Transcript = """
        watching main.typ
        writing to out/{p}-{t}.svg

        [15:19:47] compiling ...

        watching main.typ
        writing to out/{p}-{t}.svg

        [15:19:47] compiled successfully in 43.19 ms

        watching main.typ
        writing to out/{p}-{t}.svg

        [15:21:49] compiling ...

        watching main.typ
        writing to out/{p}-{t}.svg

        [15:21:49] compiled with warnings in 3.96 ms

        main.typ:1:12: warning: unknown font family: nosuchfont
        watching main.typ
        writing to out/{p}-{t}.svg

        [15:21:49] compiling ...

        watching main.typ
        writing to out/{p}-{t}.svg

        [15:21:49] compiled with errors

        main.typ:2:1: error: unknown variable: foo
        main.typ:1:12: warning: unknown font family: nosuchfont
        """;

    [Fact]
    public void Each_compile_ends_once_with_its_diagnostics()
    {
        var parser = new TypstWatchOutput();
        var ended = Transcript.Split('\n').SelectMany(parser.Feed).ToList();
        // The last list is still open: nothing follows it until the next edit.
        parser.Collecting.Should().BeTrue();
        ended.Add(parser.Flush()!);

        ended.Select(e => e.Status).Should().Equal(TypstWatchStatus.Success, TypstWatchStatus.Warnings, TypstWatchStatus.Errors);
        ended[0].Diagnostics.Should().BeEmpty();
        ended[1].Diagnostics.Should().Equal(new TypstRawDiagnostic("main.typ", 1, 13, "warning", "unknown font family: nosuchfont"));
        ended[2].Diagnostics.Should().Equal(
            new TypstRawDiagnostic("main.typ", 2, 2, "error", "unknown variable: foo"),
            new TypstRawDiagnostic("main.typ", 1, 13, "warning", "unknown font family: nosuchfont"));
        ended[2].WrotePages.Should().BeFalse("Typst writes no page when a compile has errors");
        ended[1].WrotePages.Should().BeTrue();
        parser.Flush().Should().BeNull();
    }

    [Fact]
    public void Success_ends_at_once()
    {
        var parser = new TypstWatchOutput();
        parser.Feed("[09:00:00] compiling ...").Should().BeEmpty();
        parser.Feed("[09:00:00] compiled successfully in 2.32 ms").Should().ContainSingle()
            .Which.Status.Should().Be(TypstWatchStatus.Success);
        parser.Collecting.Should().BeFalse();
    }

    [Theory]
    [InlineData("main.typ:7:4: error: expected pattern", "main.typ", 7, 5, "error", "expected pattern")]
    [InlineData("main.typ:3:3: error: label `<missing>` does not exist in the document", "main.typ", 3, 4, "error", "label `<missing>` does not exist in the document")]
    [InlineData("main.typ:1:12: warning: unknown font family: nosuchfont", "main.typ", 1, 13, "warning", "unknown font family: nosuchfont")]
    [InlineData("error: failed to download package", null, 0, 0, "error", "failed to download package")]
    public void Reads_short_diagnostics(string line, string? file, int l, int c, string severity, string message)
    {
        TypstWatchOutput.ParseDiagnostic(line).Should().Be(new TypstRawDiagnostic(file, l, c, severity, message));
    }

    [Theory]
    [InlineData("watching main.typ")]
    [InlineData("")]
    [InlineData("[15:19:47] compiling ...")]
    public void Other_lines_are_not_diagnostics(string line)
    {
        TypstWatchOutput.ParseDiagnostic(line).Should().BeNull();
    }
}
