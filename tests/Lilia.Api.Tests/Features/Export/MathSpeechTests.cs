using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Features.Export;

/// <summary>
/// The speech worker (<see cref="SreMathSpeech"/>, 13 Dec 2026): KaTeX's MathML in, ClearSpeak words out, through the
/// real Speech Rule Engine in Node. Needs SRE where <c>MathSpeech:SrePath</c> says, by default
/// <c>~/.local/lib/lilia-sre/node_modules/speech-rule-engine</c> (<c>npm i --prefix ~/.local/lib/lilia-sre
/// speech-rule-engine@4.1.6</c>): without it these tests fail, they don't pass silently.
/// </summary>
public class MathSpeechTests
{
    internal static readonly EpubV2KatexMath Katex = new(NullLogger<EpubV2KatexMath>.Instance, new ConfigurationBuilder().Build());

    internal static SreMathSpeech NewSpeech(Dictionary<string, string?>? settings = null) =>
        new(NullLogger<SreMathSpeech>.Instance, new ConfigurationBuilder().AddInMemoryCollection(settings ?? new()).Build());

    private static readonly SreMathSpeech Shared = NewSpeech();
    private static readonly IReadOnlyDictionary<string, string> NoMacros = new Dictionary<string, string>();

    private static async Task<string?> SpeakAsync(string tex, string locale = "en", bool display = false)
    {
        Shared.Available.Should().BeTrue("Speech Rule Engine must be installed: npm i --prefix ~/.local/lib/lilia-sre speech-rule-engine@4.1.6");
        var mathml = await Katex.ToMathMLAsync(tex, display, NoMacros);
        mathml.Should().NotBeNull(tex);
        var answer = await Shared.SpeakAsync(mathml!, locale);
        answer.Failed.Should().BeFalse(tex);
        return answer.Text;
    }

    [Theory]
    [InlineData(@"\frac{a}{b}", "a over b")]
    [InlineData(@"\frac{\sqrt{\pi}}{2}", "the fraction with numerator the square root of pi and denominator 2")]
    [InlineData(@"\sum_{i=1}^{n} i^2", "the sum from i equals 1 to n of i squared")]
    [InlineData(@"\int_0^1 f(x)\,dx", "the integral from 0 to 1 of f of x d x")]
    [InlineData(@"\begin{pmatrix} a & b \\ c & d \end{pmatrix}", "the 2 by 2 matrix Row 1: a b Row 2: c d")]
    [InlineData(@"x_i^2 + y_{j}^{3}", "x sub i squared plus y sub j cubed")]
    [InlineData(@"e^{-x^2}", "e raised to the exponent negative x squared end exponent")]
    // KaTeX's upright marks (mathvariant="normal") aren't read out: not "normal infinity", "normal Gamma".
    [InlineData(@"\int_{-\infty}^{\infty} g", "the integral from negative infinity to infinity of g")]
    [InlineData(@"\Gamma(n)", "Gamma of n")]
    public async Task A_formula_is_spoken_in_ClearSpeak_words(string tex, string words)
    {
        (await SpeakAsync(tex)).Should().Be(words);
    }

    [Fact]
    public async Task The_documents_language_is_spoken_when_the_engine_has_it_else_English()
    {
        (await SpeakAsync(@"\frac{a}{b}", Shared.LocaleFor("fr"))).Should().Be("a sur b");
        (await SpeakAsync(@"\frac{a}{b}", Shared.LocaleFor("de-AT"))).Should().Be("a geteilt durch b");
        Shared.LocaleFor("es").Should().Be("es");
        Shared.LocaleFor("it").Should().Be("it");
        Shared.LocaleFor("ar").Should().Be("en");
        Shared.LocaleFor("pt-BR").Should().Be("en");
        Shared.LocaleFor(null).Should().Be("en");
    }

    [Fact]
    public async Task Many_formulas_at_once_are_spoken_in_batches_each_its_own()
    {
        var texs = Enumerable.Range(1, 60).Select(k => $"x^{{{k}}} + {k}").ToList();
        var mathml = await Task.WhenAll(texs.Select(t => Katex.ToMathMLAsync(t, false, NoMacros)));
        using var speech = NewSpeech(new() { ["MathSpeech:Workers"] = "2" });

        var answers = await Task.WhenAll(mathml.Select(m => speech.SpeakAsync(m!, "en")));

        answers.Should().OnlyContain(a => !a.Failed && a.Text != null);
        answers[0].Text.Should().Be("x to the first power plus 1");
        answers[1].Text.Should().Be("x squared plus 2");
        answers.Select(a => a.Text).Should().OnlyHaveUniqueItems("each answer is its own formula's");
        answers[59].Text.Should().EndWith("plus 60");
    }

    [Fact]
    public async Task Without_the_engine_nothing_is_spoken_and_nothing_throws()
    {
        using var missing = NewSpeech(new() { ["MathSpeech:SrePath"] = "/nonexistent/speech-rule-engine" });
        missing.Available.Should().BeFalse();
        (await missing.SpeakAsync("<math><mi>x</mi></math>", "en")).Should().Be(MathSpeechAnswer.Failure);

        using var off = NewSpeech(new() { ["MathSpeech:Enabled"] = "false" });
        off.Available.Should().BeFalse();
    }

    [Fact]
    public async Task An_engine_that_cannot_start_fails_the_formula_then_is_given_up()
    {
        // A folder that exists but holds no engine: require() fails in Node, the helper says so.
        var empty = Directory.CreateTempSubdirectory("lilia-no-sre-").FullName;
        try
        {
            using var broken = NewSpeech(new() { ["MathSpeech:SrePath"] = empty, ["MathSpeech:Workers"] = "1" });
            broken.Available.Should().BeTrue("the folder is there; only starting it shows it is not an engine");
            for (var k = 0; k < 3; k++) (await broken.SpeakAsync($"<math><mi>x{k}</mi></math>", "en")).Should().Be(MathSpeechAnswer.Failure);
            broken.Available.Should().BeFalse("three failed starts and it is given up");
        }
        finally { Directory.Delete(empty, recursive: true); }
    }

    [Fact]
    public async Task Too_large_or_empty_MathML_is_not_spoken()
    {
        (await Shared.SpeakAsync("", "en")).Should().Be(MathSpeechAnswer.None);
        (await Shared.SpeakAsync("<math>" + new string('x', SreMathSpeech.MaxMathMLChars) + "</math>", "en")).Should().Be(MathSpeechAnswer.None);
    }

    [Fact]
    public void The_engines_text_is_one_trimmed_line()
    {
        SreMathSpeech.Clean("  a\n over  b ").Should().Be("a over b");
        SreMathSpeech.Clean("   ").Should().BeNull();
    }
}
