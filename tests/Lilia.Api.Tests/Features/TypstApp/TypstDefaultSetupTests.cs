using FluentAssertions;
using Lilia.Api.Features.TypstApp.Services;
using Xunit;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>12 Dec 2026 (Siddik's test): references must work in a new document, so headings and equations start numbered.</summary>
public class TypstDefaultSetupTests
{
    [Fact]
    public void New_documents_number_headings_and_equations()
    {
        TypstDocumentStore.DefaultSetup.Should().Contain("#set heading(numbering:");
        TypstDocumentStore.DefaultSetup.Should().Contain("#set math.equation(numbering:");
    }

    [Fact]
    public void Blocks_after_the_setup_still_report_their_own_lines()
    {
        var a = Guid.NewGuid();
        var map = TypstJoinMap.Build(TypstDocumentStore.DefaultSetup, new[] { (a, "= Method <sec-method>\nSee @sec-method.") });
        var raw = TypstWatchOutput.ParseDiagnostic($"main.typ:{map.Spans[0].StartLine + 1}:4: error: x")!;
        TypstWatchOutput.Place(new[] { raw }, map).Should().ContainSingle()
            .Which.Should().Be(new Lilia.Api.Features.TypstApp.Contracts.TypstDiagnostic(a, 2, 5, "error", "x"));
    }
}
