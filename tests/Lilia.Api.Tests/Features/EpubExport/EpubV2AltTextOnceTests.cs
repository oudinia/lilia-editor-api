using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// 13 Dec 2026, Mohammed's A1 rerun: a formula whose spoken words equal its LaTeX ("L", "n") got a second alttext, so
/// the chapter was not well-formed XML ("'alttext' is a duplicate attribute name"). One alttext, always.
/// </summary>
public class EpubV2AltTextOnceTests
{
    [Theory]
    [InlineData("L", "L")]
    [InlineData("n", "n")]
    [InlineData("\\frac{a}{b}", "a over b")]
    public void A_formula_keeps_exactly_one_alttext(string tex, string words)
    {
        var mathml = $"<math xmlns=\"http://www.w3.org/1998/Math/MathML\" alttext=\"{tex}\"><mi>x</mi></math>";

        var spoken = EpubV2SpokenMath.WithAltText(mathml, words);

        var act = () => XElement.Parse(spoken);
        act.Should().NotThrow("the chapter must stay well-formed XML");
        System.Text.RegularExpressions.Regex.Matches(spoken, "alttext=").Count.Should().Be(1);
        XElement.Parse(spoken).Attribute("alttext")!.Value.Should().Be(words);
    }

    [Fact]
    public void A_formula_without_alttext_gets_one()
    {
        var spoken = EpubV2SpokenMath.WithAltText("<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mi>x</mi></math>", "x");
        XElement.Parse(spoken).Attribute("alttext")!.Value.Should().Be("x");
    }
}
