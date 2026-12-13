using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.Tools.Services;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Export;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Features.Tools;

/// <summary>
/// "Hear your formula" (13 Dec 2026): the tool behind <c>POST /api/tools/math-speech</c>, through the real KaTeX and
/// Speech Rule Engine pools (as <see cref="MathSpeechTests"/>: without SRE installed these fail, they don't pass silently).
/// The HTTP side (CORS, the limit per address, the status codes) is <see cref="MathSpeechToolEndpointTests"/>.
/// </summary>
public class MathSpeechToolTests
{
    private static readonly SreMathSpeech Speech = MathSpeechTests.NewSpeech();

    private static MathSpeechTool NewTool(Dictionary<string, string?>? settings = null, IMathSpeech? speech = null, IEpubV2MathConverter? katex = null) =>
        new(katex ?? MathSpeechTests.Katex, speech ?? Speech, NullLogger<MathSpeechTool>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(settings ?? new()).Build());

    private static readonly MathSpeechTool Tool = NewTool();

    // The site's five examples, and what a person hears.
    [Theory]
    [InlineData(@"\frac{a+b}{2}", "the fraction with numerator a plus b and denominator 2")]
    [InlineData(@"\sum_{i=1}^{n} i^2", "the sum from i equals 1 to n of i squared")]
    [InlineData(@"\int_0^1 x^2 \, dx", "the integral from 0 to 1 of x squared d x")]
    [InlineData(@"\begin{pmatrix} a & b \\ c & d \end{pmatrix}", "the 2 by 2 matrix Row 1: a b Row 2: c d")]
    // SRE 4.1.6's ClearSpeak reads KaTeX's \lim as "lim over …" (the exports' alt text says the same); kept as it is.
    [InlineData(@"\lim_{x \to 0} \frac{\sin x}{x} = 1", "lim over x right arrow 0 of sine x over x equals 1")]
    public async Task A_formula_comes_back_in_words_and_as_MathML_carrying_them(string latex, string words)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status200OK, answer.Message);
        answer.Speech.Should().Contain(words);
        answer.MathML.Should().StartWith("<math").And.Contain("display=\"block\"")
            .And.Contain("application/x-tex", "the LaTeX stays as KaTeX's annotation");
        MathSpeechToolAlt(answer.MathML!).Should().Be(answer.Speech, "the MathML's alttext is the words, not the LaTeX");
    }

    [Theory]
    [InlineData(@"$\frac{a}{b}$")]
    [InlineData(@"$$\frac{a}{b}$$")]
    [InlineData(@"\[ \frac{a}{b} \]")]
    [InlineData(@"\(\frac{a}{b}\)")]
    [InlineData("  \\frac{a}{b}\n")]
    public async Task Maths_delimiters_around_the_formula_are_fine(string latex)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);
        answer.Speech.Should().Be("a over b");
    }

    [Fact]
    public async Task A_formula_over_2000_characters_is_refused_before_anything_runs()
    {
        var fake = new CountingSpeech();
        var answer = await NewTool(speech: fake).HearAsync(new string('x', MathSpeechTool.MaxChars + 1), CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status400BadRequest);
        answer.Code.Should().Be("too-long");
        answer.Message.Should().Contain("2,000");
        fake.Calls.Should().Be(0);
        (await Tool.HearAsync("x + " + new string('1', MathSpeechTool.MaxChars - 4), CancellationToken.None)).Ok.Should().BeTrue("2,000 is allowed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("$$")]
    [InlineData(null)]
    public async Task Nothing_to_read_says_so(string? latex)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);
        answer.Status.Should().Be(StatusCodes.Status400BadRequest);
        answer.Code.Should().Be("empty");
    }

    [Theory]
    [InlineData(@"\input{/etc/passwd}", @"\input")]
    [InlineData(@"x + \include{chapter1}", @"\include")]
    [InlineData(@"\immediate\write18{rm -rf /}", @"\immediate")]
    [InlineData(@"\write18{ls}", @"\write18")]
    [InlineData(@"\openin1=secret.tex", @"\openin")]
    [InlineData(@"\usepackage{shellesc}", @"\usepackage")]
    [InlineData(@"\href{javascript:alert(1)}{x}", @"\href")]
    [InlineData(@"\url{https://example.com}", @"\url")]
    [InlineData(@"\includegraphics{a.png}", @"\includegraphics")]
    [InlineData(@"\htmlStyle{color:red}{x}", @"\htmlStyle")]
    public async Task File_shell_package_and_link_commands_are_refused(string latex, string command)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status400BadRequest);
        answer.Code.Should().Be("not-allowed");
        answer.Message.Should().StartWith("This formula couldn't be read: ").And.Contain(command);
    }

    [Theory]
    [InlineData(@"\inputs + \reading")] // longer names that start like a refused one are other commands
    [InlineData(@"\underline{x}")]
    public void A_command_that_only_starts_like_a_refused_one_is_not_refused(string latex)
    {
        MathSpeechTool.Forbidden.IsMatch(latex).Should().BeFalse();
    }

    [Theory]
    [InlineData(@"\frac{a}{")]
    [InlineData(@"\notacommand{x}")]
    [InlineData(@"x^^")]
    [InlineData(@"\begin{pmatrix} a & b")]
    public async Task Invalid_LaTeX_gets_a_400_with_KaTeXs_reason(string latex)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status400BadRequest, answer.Speech);
        answer.Code.Should().Be("invalid-latex");
        answer.Message.Should().StartWith("This formula couldn't be read: ").And.NotContain("KaTeX parse error");
        answer.Message!.Length.Should().BeGreaterThan("This formula couldn't be read: ".Length + 5);
    }

    [Fact]
    public async Task Switched_off_it_answers_503_with_a_clear_message()
    {
        var fake = new CountingSpeech();
        var answer = await NewTool(new() { ["MathSpeech:Enabled"] = "false" }, fake).HearAsync(@"\frac{a}{b}", CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        answer.Code.Should().Be("disabled");
        answer.Message.Should().Contain("switched off");
        fake.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Speech_slower_than_the_time_limit_answers_busy_in_time()
    {
        var slow = new CountingSpeech { Delay = TimeSpan.FromSeconds(30) };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var answer = await NewTool(new() { ["MathSpeechTool:TimeoutSeconds"] = "0.5" }, slow).HearAsync(@"\frac{a}{b}", CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        answer.Code.Should().Be("busy");
        answer.Message.Should().Be("The service is busy, try again in a moment.");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_speech_engine_that_failed_or_is_missing_answers_busy_not_a_formula_error()
    {
        (await NewTool(speech: new CountingSpeech { Answer = MathSpeechAnswer.Failure }).HearAsync("x", CancellationToken.None))
            .Code.Should().Be("busy");
        (await NewTool(speech: new CountingSpeech { IsAvailable = false }).HearAsync("x", CancellationToken.None))
            .Status.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    [Theory]
    [InlineData("KaTeX parse error: Expected '}', got 'EOF' at end of input: \\frac{a}{", "expected '}', got 'EOF' at end of input: \\frac{a}{.")]
    [InlineData("Undefined control sequence: \\foo", "undefined control sequence: \\foo.")]
    public void KaTeXs_message_is_made_readable(string error, string readable)
    {
        MathSpeechTool.Readable(error).Should().Be(readable);
    }

    private static string? MathSpeechToolAlt(string mathml) =>
        System.Xml.Linq.XElement.Parse(mathml).Attribute("alttext")?.Value;

    private sealed class CountingSpeech : IMathSpeech
    {
        public int Calls;
        public TimeSpan Delay = TimeSpan.Zero;
        public MathSpeechAnswer Answer = new("words", false);
        public bool IsAvailable = true;
        public bool Available => IsAvailable;
        public string LocaleFor(string? language) => "en";
        public async Task<MathSpeechAnswer> SpeakAsync(string mathml, string locale, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Calls);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            return Answer;
        }
    }
}
