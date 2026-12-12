using FluentAssertions;
using Lilia.Api.Features.TypstApp.Services;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// The join map of Lilia for Typst PoC 1 (12 Dec 2026): blocks joined into main.typ with one empty line between them,
/// and a compiler position (main.typ:L:C) taken back to its block, line and column.
/// </summary>
public class TypstJoinMapTests
{
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid C = Guid.Parse("cccccccc-0000-0000-0000-000000000003");

    // main.typ:
    //  1 = Title            (A)
    //  2
    //  3 First line         (B, line 1)
    //  4 second line        (B, line 2)
    //  5 third $x$          (B, line 3)
    //  6
    //  7 #let y = 1         (C, line 1)
    //  8 #y                 (C, line 2)
    private static TypstJoinMap ThreeBlocks() => TypstJoinMap.Build("", [
        (A, "= Title"),
        (B, "First line\nsecond line\nthird $x$"),
        (C, "#let y = 1\n#y"),
    ]);

    [Fact]
    public void Joins_in_order_with_an_empty_line_between_blocks()
    {
        ThreeBlocks().Text.Should().Be("= Title\n\nFirst line\nsecond line\nthird $x$\n\n#let y = 1\n#y\n");
    }

    [Fact]
    public void Records_where_each_block_starts_and_how_long_it_is()
    {
        ThreeBlocks().Spans.Should().Equal(
            new TypstJoinSpan(A, 1, 1),
            new TypstJoinSpan(B, 3, 3),
            new TypstJoinSpan(C, 7, 2));
    }

    [Fact]
    public void The_first_block()
    {
        ThreeBlocks().Locate(1, 3).Should().Be(((Guid?)A, 1, 3));
    }

    [Theory]
    [InlineData(3, 1, 1)]
    [InlineData(4, 2, 1)]
    [InlineData(5, 3, 1)]
    public void Every_line_of_a_multi_line_block(int fileLine, int blockLine, int _)
    {
        ThreeBlocks().Locate(fileLine, 7).Should().Be(((Guid?)B, blockLine, 7));
    }

    [Fact]
    public void The_last_block_and_its_last_line()
    {
        var map = ThreeBlocks();
        map.Locate(7, 6).Should().Be(((Guid?)C, 1, 6));
        map.Locate(8, 2).Should().Be(((Guid?)C, 2, 2));
    }

    [Fact]
    public void The_empty_line_after_a_block_and_a_line_past_the_end_go_to_that_blocks_last_line()
    {
        var map = ThreeBlocks();
        map.Locate(2, 1).Should().Be(((Guid?)A, 1, 1));
        map.Locate(6, 1).Should().Be(((Guid?)B, 3, 1));
        map.Locate(9, 1).Should().Be(((Guid?)C, 2, 1), "an unclosed bracket is reported at the end of the file");
        map.Locate(500, 4).Should().Be(((Guid?)C, 2, 4));
    }

    [Fact]
    public void A_setup_comes_first_and_has_no_block()
    {
        var map = TypstJoinMap.Build("#set page(width: 10cm)\n#set text(size: 12pt)", [(A, "= Title"), (B, "Body")]);
        map.Text.Should().Be("#set page(width: 10cm)\n#set text(size: 12pt)\n\n= Title\n\nBody\n");
        map.Spans.Should().Equal(new TypstJoinSpan(A, 4, 1), new TypstJoinSpan(B, 6, 1));
        map.Locate(2, 5).Should().Be(((Guid?)null, 2, 5));
        map.Locate(4, 1).Should().Be(((Guid?)A, 1, 1));
        map.Locate(6, 2).Should().Be(((Guid?)B, 1, 2));
    }

    [Fact]
    public void Windows_line_ends_count_as_one_line()
    {
        var map = TypstJoinMap.Build(null, [(A, "one\r\ntwo"), (B, "three")]);
        map.Text.Should().Be("one\ntwo\n\nthree\n");
        map.Locate(4, 1).Should().Be(((Guid?)B, 1, 1));
    }

    [Fact]
    public void Empty_blocks_still_take_a_line()
    {
        var map = TypstJoinMap.Build(null, [(A, ""), (B, "x")]);
        map.Spans.Should().Equal(new TypstJoinSpan(A, 1, 1), new TypstJoinSpan(B, 3, 1));
    }

    [Fact]
    public void A_document_with_no_block()
    {
        var map = TypstJoinMap.Build(null, []);
        map.Text.Should().Be("\n");
        map.Locate(1, 1).Should().Be(((Guid?)null, 1, 1));
    }

    [Fact]
    public void Diagnostics_from_typst_land_on_their_block()
    {
        var map = ThreeBlocks();
        var raw = new[]
        {
            TypstWatchOutput.ParseDiagnostic("main.typ:4:8: error: unknown variable: foo")!,
            TypstWatchOutput.ParseDiagnostic("main.typ:8:2: warning: unknown font family: nosuchfont")!,
            TypstWatchOutput.ParseDiagnostic("error: failed to load something")!,
        };
        TypstWatchOutput.Place(raw, map).Should().Equal(
            new Lilia.Api.Features.TypstApp.Contracts.TypstDiagnostic(B, 2, 9, "error", "unknown variable: foo"),
            new Lilia.Api.Features.TypstApp.Contracts.TypstDiagnostic(C, 2, 3, "warning", "unknown font family: nosuchfont"),
            new Lilia.Api.Features.TypstApp.Contracts.TypstDiagnostic(null, 0, 0, "error", "failed to load something"));
    }
}
