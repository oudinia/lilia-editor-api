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
        answer.Message.Should().StartWith("This formula couldn't be read").And.NotContain("KaTeX parse error");
        answer.Message!.Length.Should().BeGreaterThan("This formula couldn't be read: ".Length + 5);
    }

    // 14 Dec 2026 (Mohammed's test): a plain sentence first for the usual slips, KaTeX's reason after "Details:".
    [Theory]
    [InlineData(@"\frac{a}{", "A { has no matching }.", "expected '}'")]
    [InlineData(@"\sqrt{x", "A { has no matching }.", "expected '}', got 'EOF'")]
    [InlineData(@"x}", "A } has no matching {.", "got '}'")]
    [InlineData(@"\left( x", @"A \left has no matching \right.", @"expected '\right'")]
    [InlineData(@"x \right)", @"A \right has no matching \left.", @"got '\right'")]
    [InlineData(@"\begin{pmatrix} a & b", @"A \begin{…} has no matching \end{…}.", @"or \end at end of input")]
    [InlineData(@"\end{pmatrix}", @"An \end{…} has no matching \begin{…}.", @"got '\end'")]
    [InlineData(@"\begin{pmatrix} a \end{bmatrix}", @"\begin{pmatrix} is closed by \end{bmatrix}: the names must match.", "mismatch")]
    [InlineData(@"x^", "A ^ has nothing after it.", "expected group after '^'")]
    [InlineData(@"x_", "A _ has nothing after it.", "expected group after '_'")]
    [InlineData(@"a_1_2", "Two _ in a row need braces: write a_{12}, or {a_1}_2.", "double subscript")]
    [InlineData(@"a^1^2", "Two ^ in a row need braces: write {a^2}^3.", "double superscript")]
    [InlineData(@"a & b", @"An & works only inside a matrix or table, such as \begin{pmatrix} … \end{pmatrix}.", "got '&'")]
    [InlineData(@"\notacommand{x}", @"\notacommand isn't a command this tool knows.", @"undefined control sequence: \notacommand")]
    [InlineData(@"\begin{multline} a \\ b \end{multline}", "The multline environment isn't one this tool knows.", "no such environment: multline")]
    public async Task A_common_slip_gets_a_plain_sentence_first_then_KaTeXs_reason(string latex, string plain, string katexReason)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);

        answer.Code.Should().Be("invalid-latex", answer.Speech);
        answer.Message.Should().StartWith($"This formula couldn't be read. {plain} Details: ").And.Contain(katexReason);
    }

    [Fact]
    public void Any_other_KaTeX_error_keeps_its_reason_alone()
    {
        MathSpeechTool.Plain("Too many expansions: infinite loop or need to increase maxExpand setting").Should().BeNull();
        MathSpeechTool.InvalidMessage("KaTeX parse error: Too many expansions: infinite loop")
            .Should().Be("This formula couldn't be read: too many expansions: infinite loop.");
    }

    // 14 Dec 2026 (Mohammed's test): "\begin{equation} E = mc^2 \end{equation}" was read "1 lines Line 1: blank E equals m
    // c squared blank blank" (KaTeX draws a numbered equation as a table with a number column). One outer equation,
    // equation* or displaymath goes, with \label, \nonumber and \notag.
    [Theory]
    [InlineData(@"\begin{equation} E = mc^2 \end{equation}")]
    [InlineData(@"\begin{equation*}E=mc^2\end{equation*}")]
    [InlineData(@"\begin{displaymath} E = mc^2 \end{displaymath}")]
    [InlineData("\\begin{equation}\n  \\label{eq:einstein}\n  E = mc^2\n\\end{equation}\n")]
    [InlineData(@"\begin{equation} E = mc^2 \label{eq:e} \nonumber \end{equation}")]
    [InlineData(@"\begin{equation} E = mc^2 \notag \end{equation}")]
    [InlineData(@"$$\begin{equation} E = mc^2 \end{equation}$$")]
    public async Task One_equation_around_the_formula_is_read_as_the_formula_alone(string latex)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status200OK, answer.Message);
        answer.Speech.Should().Be("E equals m c squared");
    }

    [Theory]
    [InlineData(@"\begin{equation} a \end{equation}", "a")]
    [InlineData(@"\begin{equation}\label{x}\notag a\nonumber\end{equation}", "a")]
    // Two equations side by side are not one wrapper: left as typed (KaTeX then says what it thinks).
    [InlineData(@"\begin{equation} a \end{equation} \begin{equation} b \end{equation}", @"\begin{equation} a \end{equation} \begin{equation} b \end{equation}")]
    // Only an outer wrapper: an equation inside something else, a \label without one, and other environments stay.
    [InlineData(@"x + \begin{equation} a \end{equation}", @"x + \begin{equation} a \end{equation}")]
    [InlineData(@"a \label{x}", @"a \label{x}")]
    [InlineData(@"\begin{align} a &= b \\ c &= d \end{align}", @"\begin{align} a &= b \\ c &= d \end{align}")]
    [InlineData(@"\begin{gather} a \end{gather}", @"\begin{gather} a \end{gather}")]
    [InlineData(@"\begin{equations} a \end{equations}", @"\begin{equations} a \end{equations}")]
    [InlineData(@"\begin{equation} a \notagged \end{equation}", @"a \notagged")]
    public void Unwrap_takes_one_outer_equation_only(string latex, string unwrapped)
    {
        MathSpeechTool.Unwrap(latex).Should().Be(unwrapped);
    }

    // align and gather stay as typed (14 Dec 2026): they are several lines, and SRE says so. The numbered ones keep KaTeX's
    // number columns, read as "blank"; the starred ones and aligned read clean. Pinned so a change here is seen.
    [Theory]
    [InlineData(@"\begin{align*} a &= b \\ c &= d \end{align*}", "2 lines Line 1: a equals b Line 2: c equals d")]
    [InlineData(@"\begin{aligned} a &= b \\ c &= d \end{aligned}", "2 lines Line 1: a equals b Line 2: c equals d")]
    [InlineData(@"\begin{align} a &= b \\ c &= d \end{align}", "2 lines Line 1: blank a equals b blank blank Line 2: blank c equals d blank blank")]
    [InlineData(@"\begin{gather} a = b \\ c = d \end{gather}", "2 lines Line 1: blank a equals b blank blank Line 2: blank c equals d blank blank")]
    public async Task Align_and_gather_are_read_as_lines(string latex, string words)
    {
        var answer = await Tool.HearAsync(latex, CancellationToken.None);
        answer.Speech.Should().Be(words);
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

    // 14 Dec 2026 (Mohammed with NVDA and MathCAT: "quantity lim of with x right arrow 0 below …"): KaTeX's operator name
    // with its function application inside the munder's base. The base becomes the bare <mi>, the U+2061 follows.
    private const string M = "http://www.w3.org/1998/Math/MathML";
    private const string Apply = "\u2061";

    [Fact]
    public async Task The_limit_example_has_a_bare_lim_under_its_script_and_SRE_says_the_same_words_as_before()
    {
        const string latex = @"\lim_{x \to 0} \frac{\sin x}{x} = 1";
        var (katex, _) = await MathSpeechTests.Katex.ToMathMLOrErrorAsync(latex, display: true, Lilia.Engines.MathMacros.ForEditor(null), CancellationToken.None);
        katex.Should().Contain($"<munder><mrow><mi>lim</mi><mo>{Apply}</mo></mrow>", "KaTeX 0.16 writes it this way");
        var before = await Speech.SpeakAsync(katex!, "en", CancellationToken.None);

        var answer = await Tool.HearAsync(latex, CancellationToken.None);

        answer.MathML.Should().Contain("<munder><mi>lim</mi><mrow><mi>x</mi><mo>→</mo><mn>0</mn></mrow></munder>")
            .And.Contain($"</munder><mo>{Apply}</mo><mfrac>").And.NotContain($"<mi>lim</mi><mo>{Apply}</mo>");
        // SRE 4.1.6's ClearSpeak reads both the same: the change is for the MathML people copy and their screen readers.
        before.Text.Should().Be("lim over x right arrow 0 of sine x over x equals 1");
        answer.Speech.Should().Be(before.Text);
    }

    [Theory]
    [InlineData("lim")]
    [InlineData("max")]
    [InlineData("min")]
    [InlineData("sup")]
    [InlineData("inf")]
    [InlineData("det")]
    [InlineData("gcd")]
    [InlineData("Pr")]
    [InlineData("liminf")]
    [InlineData("limsup")]
    public void An_operator_names_function_application_moves_out_of_the_base(string name)
    {
        var mathml = $"<math xmlns=\"{M}\"><mrow><munder><mrow><mi>{name}</mi><mo>{Apply}</mo></mrow><mi>n</mi></munder><mi>a</mi></mrow></math>";

        MathSpeechTool.BareOperatorNames(mathml).Should()
            .Be($"<math xmlns=\"{M}\"><mrow><munder><mi>{name}</mi><mi>n</mi></munder><mo>{Apply}</mo><mi>a</mi></mrow></math>");
    }

    [Fact]
    public async Task Limsup_with_KaTeXs_thin_space_and_munderover_and_msubsup_are_handled_too()
    {
        var limsup = (await Tool.HearAsync(@"\limsup_{n\to\infty} a_n", CancellationToken.None)).MathML;
        limsup.Should().Contain("<munder><mi mathvariant=\"normal\">lim\u2009sup</mi><mrow>").And.Contain($"</munder><mo>{Apply}</mo>");

        MathSpeechTool.BareOperatorNames($"<math xmlns=\"{M}\"><munderover><mrow><mi>max</mi><mo>{Apply}</mo></mrow><mi>a</mi><mi>b</mi></munderover></math>")
            .Should().Be($"<math xmlns=\"{M}\"><munderover><mi>max</mi><mi>a</mi><mi>b</mi></munderover><mo>{Apply}</mo></math>");
        MathSpeechTool.BareOperatorNames($"<math xmlns=\"{M}\"><mrow><msubsup><mrow><mi>sup</mi><mo>{Apply}</mo></mrow><mi>a</mi><mi>b</mi></msubsup></mrow></math>")
            .Should().Be($"<math xmlns=\"{M}\"><mrow><msubsup><mi>sup</mi><mi>a</mi><mi>b</mi></msubsup><mo>{Apply}</mo></mrow></math>");
    }

    [Fact]
    public void In_a_parent_whose_children_have_places_the_two_go_into_a_new_mrow()
    {
        var mathml = $"<math xmlns=\"{M}\"><mfrac><msub><mrow><mi>max</mi><mo>{Apply}</mo></mrow><mi>i</mi></msub><mn>2</mn></mfrac></math>";

        MathSpeechTool.BareOperatorNames(mathml).Should()
            .Be($"<math xmlns=\"{M}\"><mfrac><mrow><msub><mi>max</mi><mi>i</mi></msub><mo>{Apply}</mo></mrow><mn>2</mn></mfrac></math>",
                "the fraction keeps two children");
    }

    [Theory]
    [InlineData("<mrow><munder><mrow><mi>f</mi><mo>\u2061</mo></mrow><mi>n</mi></munder></mrow>")]          // not an operator name
    [InlineData("<mrow><mi>lim</mi><mo>\u2061</mo><mi>x</mi></mrow>")]                                       // no script
    [InlineData("<mrow><munder><mrow><mi>lim</mi><mo>\u2061</mo><mi>x</mi></mrow><mi>n</mi></munder></mrow>")] // more in the base
    [InlineData("<mrow><munder><mrow><mi>lim</mi><mo>+</mo></mrow><mi>n</mi></munder></mrow>")]               // not U+2061
    [InlineData("<mrow><mover><mrow><mi>lim</mi><mo>\u2061</mo></mrow><mi>n</mi></mover></mrow>")]           // over, not under
    public void Anything_else_is_left_as_it_is(string inner)
    {
        var mathml = $"<math xmlns=\"{M}\">{inner}</math>";
        MathSpeechTool.BareOperatorNames(mathml).Should().Be(mathml);
        MathSpeechTool.BareOperatorNames("<math><mrow>not xml").Should().Be("<math><mrow>not xml");
    }

    // 14 Dec 2026 (the owner's test: MathML pasted into the box was read tag by tag, "is less than m a t h of x m l n s
    // equals …"): MathML is read as MathML, never by KaTeX, and comes back rebuilt from its allowed parts only.
    private const string Frac = "<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mfrac><mi>a</mi><mi>b</mi></mfrac></math>";

    [Theory]
    [InlineData(Frac, "a over b")]
    [InlineData("<math xmlns=\"http://www.w3.org/1998/Math/MathML\" display=\"block\"><munderover><mo>∑</mo><mrow><mi>i</mi><mo>=</mo><mn>1</mn></mrow><mi>n</mi></munderover><msup><mi>i</mi><mn>2</mn></msup></math>",
        "the sum from i equals 1 to n of i squared")]
    [InlineData("<math xmlns=\"http://www.w3.org/1998/Math/MathML\"><mrow><mo>(</mo><mtable><mtr><mtd><mi>a</mi></mtd><mtd><mi>b</mi></mtd></mtr><mtr><mtd><mi>c</mi></mtd><mtd><mi>d</mi></mtd></mtr></mtable><mo>)</mo></mrow></math>",
        "the 2 by 2 matrix Row 1: a b Row 2: c d")]
    // No xmlns: MathML all the same.
    [InlineData("<math><mfrac><mi>a</mi><mi>b</mi></mfrac></math>", "a over b")]
    // A prefix, declared or not, an XML declaration, indentation, comments, a BOM.
    [InlineData("<m:math xmlns:m=\"http://www.w3.org/1998/Math/MathML\"><m:mfrac><m:mi>a</m:mi><m:mi>b</m:mi></m:mfrac></m:math>", "a over b")]
    [InlineData("<mml:math><mml:mfrac><mml:mi>a</mml:mi><mml:mi>b</mml:mi></mml:mfrac></mml:math>", "a over b")]
    [InlineData("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<math xmlns=\"http://www.w3.org/1998/Math/MathML\">\n  <mfrac>\n    <mi>a</mi>\n    <mi>b</mi>\n  </mfrac>\n</math>\n", "a over b")]
    [InlineData("﻿  <!-- from Word --><math><!-- a fraction --><mfrac><mi>a</mi><mi>b</mi></mfrac></math>", "a over b")]
    // HTML's and MathML's named characters, as Word and MathType write them.
    [InlineData("<math><mi>a</mi><mo>&InvisibleTimes;</mo><mi>b</mi><mo>&times;</mo><mn>2</mn></math>", "a b times 2")]
    public async Task MathML_comes_back_in_words_and_as_clean_MathML_carrying_them(string mathml, string words)
    {
        var answer = await Tool.HearAsync(mathml, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status200OK, answer.Message);
        answer.Speech.Should().Be(words);
        answer.MathML.Should().StartWith("<math xmlns=\"http://www.w3.org/1998/Math/MathML\"")
            .And.NotContain("<!--").And.NotContain("m:").And.NotContain("<?xml");
        MathSpeechToolAlt(answer.MathML!).Should().Be(answer.Speech);
    }

    [Fact]
    public async Task MathML_never_goes_to_KaTeX_and_a_less_than_in_LaTeX_is_still_LaTeX()
    {
        var katex = new ThrowingKatex();
        (await NewTool(katex: katex).HearAsync(Frac, CancellationToken.None)).Speech.Should().Be("a over b");

        MathMLInput.Looks(@"a < b").Should().BeFalse();
        MathMLInput.Looks(@"<mathematics>").Should().BeFalse();
        MathMLInput.Looks(@"x <math>").Should().BeFalse();
        (await Tool.HearAsync(@"a < b", CancellationToken.None)).Speech.Should().Be("a is less than b");
    }

    [Theory]
    [InlineData("<math><mfrac><mi>a</mi><mi>b</mi></math>")]
    [InlineData("<math><mi>a</mi>")]
    [InlineData("<math><mi>a</mi></math><math><mi>b</mi></math>")]
    [InlineData("<math><mi a=1>x</mi></math>")]
    [InlineData("<math xmlns:q=\"urn:x\"><zz:mi>x</zz:mi></math>")]
    public async Task Malformed_MathML_gets_a_400_saying_why(string mathml)
    {
        var fake = new CountingSpeech();
        var answer = await NewTool(speech: fake).HearAsync(mathml, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status400BadRequest);
        answer.Code.Should().Be("invalid-mathml");
        answer.Message.Should().StartWith("This MathML couldn't be read: ").And.EndWith(".");
        answer.Message!.Length.Should().BeGreaterThan("This MathML couldn't be read: ".Length + 5);
        fake.Calls.Should().Be(0);
    }

    [Theory]
    [InlineData("<math><mi>a</mi><script>alert(1)</script></math>", "This MathML has <script>, which isn't allowed.")]
    [InlineData("<math><mrow><mi onclick=\"alert(1)\">a</mi></mrow></math>", "This MathML has an onclick attribute, which isn't allowed.")]
    [InlineData("<math><mrow href=\"javascript:alert(1)\"><mi>a</mi></mrow></math>", "This MathML has an href attribute, which isn't allowed.")]
    [InlineData("<math xmlns:xlink=\"http://www.w3.org/1999/xlink\"><mi xlink:href=\"javascript:alert(1)\">a</mi></math>", "This MathML has an xlink:href attribute, which isn't allowed.")]
    [InlineData("<math><mi>a</mi><mglyph src=\"https://evil.example/alert(1).png\"/></math>", "This MathML has an src attribute, which isn't allowed.")]
    [InlineData("<math><semantics><mi>a</mi><annotation-xml encoding=\"text/html\"><script xmlns=\"http://www.w3.org/1999/xhtml\">alert(1)</script></annotation-xml></semantics></math>", "This MathML has <script>, which isn't allowed.")]
    [InlineData("<math><mi>a</mi><svg xmlns=\"http://www.w3.org/2000/svg\"><text>alert(1)</text></svg></math>", "This MathML has <svg>, which isn't allowed.")]
    [InlineData("<math><maction actiontype=\"toggle\"><mi>a</mi><mi>alert(1)</mi></maction></math>", "This MathML has <maction>, which isn't allowed.")]
    public async Task Scripts_links_and_handlers_are_refused_by_name_and_never_echoed(string mathml, string why)
    {
        var fake = new CountingSpeech();
        var answer = await NewTool(speech: fake).HearAsync(mathml, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status400BadRequest);
        answer.Code.Should().Be("not-allowed");
        answer.Message.Should().StartWith(why).And.NotContain("alert(1)").And.NotContain("javascript");
        answer.MathML.Should().BeNull();
        fake.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Styles_classes_and_other_annotations_are_dropped_and_the_maths_kept()
    {
        const string mathml = "<math class=\"x\" id=\"y\" style=\"background:url(javascript:alert(1))\" alttext=\"backslash frac a b\">"
            + "<semantics><mfrac data-x=\"1\" style=\"color:red\"><mi>a</mi><mi>b</mi></mfrac>"
            + "<annotation encoding=\"application/x-tex\">\\frac{a}{b}</annotation>"
            + "<annotation-xml encoding=\"MathML-Content\"><apply><divide/><ci>a</ci><ci>b</ci></apply></annotation-xml>"
            + "<annotation-xml encoding=\"application/xhtml+xml\"><p xmlns=\"http://www.w3.org/1999/xhtml\">a over b</p></annotation-xml>"
            + "</semantics></math>";

        var answer = await Tool.HearAsync(mathml, CancellationToken.None);

        answer.Status.Should().Be(StatusCodes.Status200OK, answer.Message);
        answer.Speech.Should().Be("a over b");
        answer.MathML.Should().Be("<math xmlns=\"http://www.w3.org/1998/Math/MathML\" alttext=\"a over b\"><semantics><mfrac><mi>a</mi><mi>b</mi></mfrac>"
            + "<annotation encoding=\"application/x-tex\">\\frac{a}{b}</annotation></semantics></math>");
    }

    [Fact]
    public async Task Content_MathML_gets_a_plain_message()
    {
        var answer = await Tool.HearAsync("<math><apply><divide/><ci>a</ci><ci>b</ci></apply></math>", CancellationToken.None);

        answer.Code.Should().Be("invalid-mathml");
        answer.Message.Should().StartWith("This is Content MathML (<apply>), which this tool can't read. Paste presentation MathML");
    }

    [Theory]
    // A DTD of its own: entity expansion ("billion laughs"), a file or URL entity.
    [InlineData("<!DOCTYPE math [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\"><!ENTITY c \"&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;\">]><math><mi>&c;</mi></math>")]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE math [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><math><mi>&x;</mi></math>")]
    [InlineData("<!DOCTYPE math PUBLIC \"-//W3C//DTD MathML 2.0//EN\" \"http://www.w3.org/Math/DTD/mathml2/mathml2.dtd\"><math><mi>a</mi></math>")]
    public async Task A_DOCTYPE_and_its_entities_are_refused_before_parsing(string mathml)
    {
        var fake = new CountingSpeech();
        var answer = await NewTool(speech: fake).HearAsync(mathml, CancellationToken.None);

        answer.Code.Should().Be("not-allowed");
        answer.Message.Should().Be("This MathML has a <!DOCTYPE>, which isn't allowed. Paste the <math> element alone, from <math> to </math>.");
        fake.Calls.Should().Be(0);
    }

    [Fact]
    public void Even_past_the_DOCTYPE_check_the_parser_prohibits_DTDs_and_undeclared_entities()
    {
        // Read() refuses a DOCTYPE by name first; the reader under it refuses one too (DtdProcessing.Prohibit).
        MathMLInput.Read("<math><mi>&lol;</mi></math>").Should().Be(MathMLRead.Refused("invalid-mathml",
            "This MathML couldn't be read: &lol; is a named character this tool doesn't know. Type the character itself, or its number, such as &#x2062;."));
        var thrown = () => MathMLInput.Parse("<!DOCTYPE math [<!ENTITY a \"x\">]><math><mi>&a;</mi></math>");
        thrown.Should().Throw<System.Xml.XmlException>().Which.Message.Should().Contain("DTD");
    }

    [Fact]
    public async Task MathML_nested_too_deep_is_refused()
    {
        var deep = "<math>" + string.Concat(Enumerable.Repeat("<mrow>", 150)) + "<mi>a</mi>" + string.Concat(Enumerable.Repeat("</mrow>", 150)) + "</math>";
        var answer = await Tool.HearAsync(deep, CancellationToken.None);

        answer.Code.Should().Be("invalid-mathml");
        answer.Message.Should().Be("This MathML couldn't be read: it is nested over 100 levels deep.");
    }

    [Fact]
    public async Task MathML_has_its_own_cap_of_20000_characters()
    {
        var fake = new CountingSpeech();
        var over = "<math><mi>a</mi>" + new string(' ', MathSpeechTool.MaxMathMLChars) + "</math>";
        var answer = await NewTool(speech: fake).HearAsync(over, CancellationToken.None);

        answer.Code.Should().Be("too-long");
        answer.Message.Should().Be("This MathML is too long: at most 20,000 characters, one formula at a time.");
        fake.Calls.Should().Be(0);

        // Over LaTeX's 2,000, within MathML's 20,000: read.
        var sum = "<math>" + string.Concat(Enumerable.Repeat("<mi>x</mi><mo>+</mo>", 150)) + "<mn>1</mn></math>";
        sum.Length.Should().BeInRange(MathSpeechTool.MaxChars + 1, MathSpeechTool.MaxMathMLChars);
        (await Tool.HearAsync(sum, CancellationToken.None)).Status.Should().Be(StatusCodes.Status200OK);
    }

    private sealed class ThrowingKatex : IEpubV2MathConverter
    {
        public Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default) =>
            throw new InvalidOperationException("MathML must not reach KaTeX");
        public Task<(string? MathML, string? Error)> ToMathMLOrErrorAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default) =>
            throw new InvalidOperationException("MathML must not reach KaTeX");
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
