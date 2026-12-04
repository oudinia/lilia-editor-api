using System.Collections.Concurrent;
using System.Text;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB export's pictures in batches (4 Dec 2026, the tester's Gutenberg book: 188 raw-LaTeX blocks in the book's own
/// <c>DPalign*</c>/<c>DPgather*</c> displays were two failed compiles each, and a formula batch with a bad formula was
/// halved again and again). The definitions a picture needs, the log read to find what TeX refused, the redraw of the
/// rest, and the pictures kept across exports. No database; the last tests run real TeX.
/// </summary>
public class EpubV2PictureBatchTests
{
    // A preamble shaped like the book's (written for this test): the import left package dates as text, page setup in
    // \ifthenelse, hyperref's \hypersetup, and a display environment built on \makeatletter internals.
    private const string BookPreamble = """
        \def\ebook{00000}
        \IfFileExists{indentfirst.sty}{%
          [1995/11/23]
        }{}
        \newboolean{ForPrinting}
        \newcommand{\NoteTitle}{A note}
        \ifthenelse{\boolean{ForPrinting}}{%
          \setlength{\paperwidth}{8.5in}%
          [2002/07/08]
        }{}
        \ifthenelse{\boolean{ForPrinting}}{}{\hypersetup{pdfpagescrop= 20 0 412 580}}
        \newcounter{mynote}
        \newcommand{\BoxNote}[1]{%
          \refstepcounter{mynote}%
          \phantomsection
          \pdfbookmark[0]{A note}{Note\themynote}%
          \fbox{#1}%
        }
        \newcommand{\efrac}[2]{\frac{#1}{#2}}
        \newcommand{\ds}{\displaystyle}
        \DeclareMathOperator{\Arccos}{arc\,cos}
        \renewcommand{\arccos}{\Arccos}
        \newcommand{\Unused}{\NeverDefined}
        \makeatletter
        \providecommand\shortintertext\intertext
        \newcount\LL@rows
        \newtoks\LL@body
        \newif\ifLL@open
        \def\LL@add#1{\global\LL@body\expandafter{\the\LL@body#1}}
        \def\lintertext#1{\text{#1}\\}
        \let\LL@hook\empty\let\LL@tail\empty
        \newenvironment{LLalign*}{%
          \global\LL@rows\z@\LL@opentrue\LL@hook\LL@add{}%
          \start@align\@ne\st@rredtrue\m@ne
        }{%
          \endalign
        }
        \makeatother
        \setlength{\arraycolsep}{1.5em}
        """;

    // ── The definitions a picture needs ─────────────────────────────────

    [Fact]
    public void A_picture_gets_the_definitions_it_uses_and_what_those_use_with_makeatletter_and_nothing_else()
    {
        var preamble = EpubV2PicturePreamble.Parse(BookPreamble);
        var lines = preamble.For(new[] { "\\begin{LLalign*}\ny &= x \\\\\n\\lintertext{and} y &= 2\n\\end{LLalign*}" });

        lines.Should().Contain(@"\newenvironment{LLalign*}").And.Contain(@"\def\LL@add").And.Contain(@"\newcount\LL@rows")
            .And.Contain(@"\newtoks\LL@body").And.Contain(@"\newif\ifLL@open").And.Contain(@"\def\lintertext#1").And.Contain(@"\let\LL@hook\empty");
        lines.IndexOf(@"\makeatletter", StringComparison.Ordinal).Should().BeLessThan(lines.IndexOf(@"\newcount", StringComparison.Ordinal));
        lines.IndexOf(@"\makeatother", StringComparison.Ordinal).Should().BeGreaterThan(lines.IndexOf(@"\newenvironment{LLalign*}", StringComparison.Ordinal));
        lines.Should().Contain(@"\setlength{\arraycolsep}{1.5em}", "a layout length changes a picture without being named in it");
        lines.Should().NotContain("[1995/11/23]").And.NotContain("[2002/07/08]").And.NotContain(@"\hypersetup").And.NotContain(@"\paperwidth")
            .And.NotContain(@"\BoxNote").And.NotContain(@"\efrac").And.NotContain(@"\LL@tail").And.NotContain(@"\NeverDefined", "only what the picture uses");
    }

    [Fact]
    public void A_command_is_written_so_it_cant_fail_on_a_name_that_exists_and_counters_follow_their_names()
    {
        var preamble = EpubV2PicturePreamble.Parse(BookPreamble);

        var tnote = preamble.For(new[] { @"\vfill\BoxNote{A note}" });
        tnote.Should().Contain(@"\providecommand{\BoxNote}{}\renewcommand{\BoxNote}[1]{%");
        tnote.Should().Contain(@"\ifcsname c@mynote\endcsname\else \newcounter{mynote}\fi", "\\refstepcounter{mynote} names the counter");
        tnote.Should().NotContain(@"\newboolean");

        var arccos = preamble.For(new[] { @"$\arccos x + \efrac{1}{2}$" });
        arccos.Should().Contain(@"\providecommand{\Arccos}{}\renewcommand{\Arccos}{\operatorname{arc\,cos}}");
        arccos.Should().Contain(@"\providecommand{\arccos}{}\renewcommand{\arccos}{\Arccos}");
        arccos.IndexOf(@"\Arccos}{\operatorname", StringComparison.Ordinal).Should().BeLessThan(arccos.IndexOf(@"\renewcommand{\arccos}", StringComparison.Ordinal),
            "in the preamble's order");
    }

    [Fact]
    public void Packages_in_the_preamble_load_only_when_a_picture_can_use_them_and_bad_input_reads_as_nothing()
    {
        var preamble = EpubV2PicturePreamble.Parse("\\usepackage[utf8]{inputenc}\n\\usepackage{siunitx,hyperref}\n\\newcolumntype{.}[1]{D{.}{.}{#1}}\n\\newcommand{\\broken}{");
        var lines = preamble.For(new[] { "x" });
        lines.Should().Contain(@"\IfFileExists{siunitx.sty}{\usepackage{siunitx}}{}").And.NotContain("hyperref").And.NotContain("inputenc");
        lines.Should().Contain(@"\ifdefined\newcolumntype \newcolumntype{.}[1]{D{.}{.}{#1}}\fi");
        EpubV2PicturePreamble.Parse(null).For(new[] { "x" }).Should().BeEmpty();
    }

    // ── The log: which picture TeX refused ──────────────────────────────

    [Fact]
    public void The_log_names_each_refused_picture_by_its_lines_and_an_open_iffalse_by_where_it_started()
    {
        var source = TexPages.Source("\\documentclass[multi=liliapage]{standalone}", new[] { "$x$", "$\\undefinedthing$", "two\r\nlines", "\\iffalse" });
        var spans = TexPages.ItemLines(source);
        spans.Should().HaveCount(4);
        var lines = source.Split('\n');
        lines[spans[1].Start].Should().Be("$\\undefinedthing$");
        lines[spans[2].Start + 1].Should().Be("lines", "a Windows line end is one line");

        var log = $"""
            lilia-page:0:1
            ! Undefined control sequence.
            l.{spans[1].Start + 1} $\undefinedthing
                                     $
            lilia-page:1:2
            lilia-page:2:3
            ! Incomplete \iffalse; all text was ignored after line {spans[3].Start + 1}.
            ! Emergency stop.
            *** (job aborted, no legal \end found)
            """;
        var errors = TexPages.Errors(log, spans);
        errors.Select(e => e.Item).Should().Equal(1, 3, -1);
        errors[0].Message.Should().Be("Undefined control sequence.");
        TexPages.PagesPerItem(log, 4).Should().Equal(1, 1, 1, -1);
    }

    // ── The batches ─────────────────────────────────────────────────────

    private static Mock<ILaTeXRenderService> Latex(List<int> batches, Func<string, bool> refuses, Func<string, string>? preambleError = null)
    {
        var latex = new Mock<ILaTeXRenderService>();
        latex.Setup(l => l.RenderPagesAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<TexPageOutput>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string head, IReadOnlyList<string> items, TexPageOutput output, string _, int _, CancellationToken _) =>
            {
                lock (batches) batches.Add(items.Count);
                var source = TexPages.Source(head, items);
                var spans = TexPages.ItemLines(source);
                var starts = spans.Select(s => s.Start).ToList();
                if (preambleError?.Invoke(head) is { } bad)
                {
                    var line = head.Split('\n').ToList().FindIndex(l => l.Contains(bad, StringComparison.Ordinal)) + 1;
                    return Task.FromResult(new TexPagesResult(null, new[] { new TexPageError(-1, line, "Undefined control sequence.", $"! Undefined control sequence.\nl.{line} {bad}") }, false, "", starts));
                }
                var errors = items.Select((item, k) => (item, k)).Where(x => refuses(x.item))
                    .Select(x => new TexPageError(x.k, spans[x.k].Start + 1, "Undefined control sequence.", $"! Undefined control sequence.\nl.{spans[x.k].Start + 1} \\bad")).ToList();
                if (errors.Count > 0) return Task.FromResult(new TexPagesResult(null, errors, false, "", starts));
                var page = output == TexPageOutput.PdfPng
                    ? Convert.FromBase64String(EpubV2Fixtures.Png().Split(',')[1])
                    : Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40pt\" height=\"14pt\"/>");
                return Task.FromResult(new TexPagesResult(items.Select(_ => page).ToList(), Array.Empty<TexPageError>(), false, "", starts));
            });
        return latex;
    }

    private static EpubV2LatexPictures Renderer(Mock<ILaTeXRenderService> latex, EpubV2PictureCache? cache = null) =>
        new(latex.Object, new Mock<ITikzFigureService>().Object, NullLogger<EpubV2LatexPictures>.Instance, cache);

    /// <summary>
    /// Before: a failed batch was split in two again and again, about log₂(60) compiles for each bad formula. Now the
    /// log names the bad ones; they are dropped with their reason and the rest drawn in one more compile.
    /// </summary>
    [Fact]
    public async Task A_batch_TeX_refuses_drops_the_formulas_the_log_names_and_draws_the_rest_in_one_more_compile()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var batches = new List<int>();
        var renderer = Renderer(Latex(batches, item => item.Contains("bad")));
        var formulas = Enumerable.Range(0, 40).Select(i => (Tex: i is 5 or 23 ? $@"\bad{tag}{{{i}}}" : $@"x_{{{i}}}^{{{tag}}}", Display: i % 2 == 0)).ToList();

        foreach (var png in new[] { false, true })
        {
            batches.Clear();
            var results = await renderer.MathManyAsync(formulas, new Dictionary<string, string>(), png);

            results.Where((_, i) => i is not (5 or 23)).Should().OnlyContain(r => r.Picture != null);
            results[5].Picture.Should().BeNull();
            results[5].Error.Should().StartWith("the formula did not compile with LaTeX either (Undefined control sequence");
            results[5].Transient.Should().BeFalse();
            batches.Should().Equal(new[] { 40, 38 }, "one compile, then the rest once: no halving");
        }
    }

    [Fact]
    public async Task Raw_LaTeX_pictures_are_drawn_in_one_batch_with_the_definitions_they_need_and_a_reason_per_refusal()
    {
        var batches = new List<int>();
        string? lastHead = null;
        var latex = Latex(batches, item => item.Contains(@"\nope"));
        latex.Setup(l => l.RenderPagesAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), TexPageOutput.PdfSvg, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback((string head, IReadOnlyList<string> _, TexPageOutput _, string _, int _, CancellationToken _) => lastHead = head)
            .Returns((string head, IReadOnlyList<string> items, TexPageOutput _, string _, int _, CancellationToken _) =>
            {
                lock (batches) batches.Add(items.Count);
                var spans = TexPages.ItemLines(TexPages.Source(head, items));
                var errors = items.Select((item, k) => (item, k)).Where(x => x.item.Contains(@"\nope"))
                    .Select(x => new TexPageError(x.k, spans[x.k].Start + 2, "Undefined control sequence.", $"! Undefined control sequence.\nl.{spans[x.k].Start + 2} \\nope")).ToList();
                return Task.FromResult(errors.Count > 0
                    ? new TexPagesResult(null, errors, false, "", spans.Select(s => s.Start).ToList())
                    : new TexPagesResult(items.Select(_ => Encoding.UTF8.GetBytes("<svg width=\"30\"/>")).ToList(), Array.Empty<TexPageError>(), false, "", spans.Select(s => s.Start).ToList()));
            });
        var doc = new EpubV2SourceDocument(Guid.NewGuid(), "Book", "en", BookPreamble, null, null, false, DateTime.UtcNow)
        {
            LatexEngine = "pdflatex", LatexPackages = """[{"name":"ifthen"},{"name":"hyperref","options":"pdftex"},{"name":"multicol"}]""",
        };
        var tag = Guid.NewGuid().ToString("N")[..8];
        var sources = new[]
        {
            $"\\begin{{LLalign*}}\ny_{tag} &= x\n\\end{{LLalign*}}", $"\\BoxNote{{{tag}}}", $"first {tag}\n\\nope", $"$\\arccos {tag}$",
        };

        var results = await Renderer(latex).LatexManyAsync(doc, sources);

        results.Where((_, i) => i != 2).Should().OnlyContain(r => r.Picture != null && r.Picture.MediaType == "image/svg+xml");
        results[2].Error.Should().Be(@"line 2: Undefined control sequence \nope.");
        batches.Should().Equal(4, 3);
        lastHead.Should().Contain(@"\newenvironment{LLalign*}").And.Contain(@"\IfFileExists{ifthen.sty}").And.NotContain("hyperref.sty")
            .And.Contain(@"\providecommand{\phantomsection}{}").And.NotContain("[1995/11/23]").And.Contain("multi=liliapage");
    }

    [Fact]
    public async Task A_definition_that_breaks_the_batch_is_left_out_and_the_batch_compiled_again()
    {
        var batches = new List<int>();
        var renderer = Renderer(Latex(batches, _ => false, head => head.Contains(@"\renewcommand{\ds}") ? @"\renewcommand{\ds}" : null));
        var doc = new EpubV2SourceDocument(Guid.NewGuid(), "Book", "en", BookPreamble, null, null, false, DateTime.UtcNow);
        var tag = Guid.NewGuid().ToString("N")[..8];

        var results = await renderer.LatexManyAsync(doc, new[] { $"$\\ds x_{tag}$", $"$y_{tag}$" });

        results.Should().OnlyContain(r => r.Picture != null);
        batches.Should().Equal(2, 2);
    }

    // ── The time for pictures ───────────────────────────────────────────

    /// <summary>Pictures that never finish: every call waits until it is cancelled.</summary>
    private sealed class StuckPictures : IEpubV2PictureRenderer
    {
        public Task<EpubV2PictureResult> MathAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default) =>
            Wait<EpubV2PictureResult>(ct);
        public Task<EpubV2PictureResult> LatexAsync(EpubV2SourceDocument doc, string source, CancellationToken ct = default) => Wait<EpubV2PictureResult>(ct);
        public Task<IReadOnlyList<EpubV2PictureResult>> MathManyAsync(IReadOnlyList<(string Tex, bool Display)> formulas, IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default) =>
            Wait<IReadOnlyList<EpubV2PictureResult>>(ct);
        public Task<IReadOnlyList<EpubV2PictureResult>> LatexManyAsync(EpubV2SourceDocument doc, IReadOnlyList<string> sources, CancellationToken ct = default) =>
            Wait<IReadOnlyList<EpubV2PictureResult>>(ct);
        private static async Task<T> Wait<T>(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("never");
        }
    }

    /// <summary>
    /// The tester's 261-block slice in EPUB 2.0.1 was still "making" after 8 minutes. Pictures now have a time
    /// (EpubExport:PictureSeconds): past it the compile is stopped, nothing new starts, and what wasn't drawn says why.
    /// </summary>
    [Fact]
    public async Task Past_the_time_for_pictures_the_drawing_stops_and_the_pictures_left_say_why()
    {
        var budget = new EpubV2PictureBudget(new StuckPictures(), 300, TimeSpan.FromMilliseconds(400)) { Gathering = true };
        var doc = new EpubV2SourceDocument(Guid.NewGuid(), "Book", "en", null, null, null, false, DateTime.UtcNow);
        var macros = new Dictionary<string, string>();
        (await budget.MathAsync(@"rac12", true, macros, png: true)).Error.Should().Be("gathered for drawing");
        (await budget.LatexAsync(doc, @"egin{tabular}{c}x\end{tabular}", batch: true)).Error.Should().Be("gathered for drawing");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        await budget.DrawGatheredAsync(macros);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));

        budget.OutOfTime.Should().BeTrue();
        (await budget.MathAsync(@"rac12", true, macros, png: true)).IsTimeUp.Should().BeTrue();
        (await budget.LatexAsync(doc, @"egin{tabular}{c}x\end{tabular}", batch: true)).IsTimeUp.Should().BeTrue();
        (await budget.MathAsync(@"\sqrt2", false, macros, png: true)).IsTimeUp.Should().BeTrue("nothing new starts");
        (await budget.LatexAsync(doc, @"egin{tikzpicture}\end{tikzpicture}")).IsTimeUp.Should().BeTrue();
        budget.Late.Should().Be(4);
        EpubV2PictureResult.TimeUp.Transient.Should().BeTrue("the fragment isn't cached: the next export draws it");
    }

    /// <summary>The renderer stops between batches and while a compile runs, keeping what it drew.</summary>
    [Fact]
    public async Task A_renderer_stopped_by_the_time_keeps_what_it_drew_and_marks_the_rest()
    {
        var batches = new List<int>();
        var latex = Latex(batches, _ => false);
        using var time = new CancellationTokenSource();
        var calls = 0;
        latex.Setup(l => l.RenderPagesAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<TexPageOutput>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (string head, IReadOnlyList<string> items, TexPageOutput _, string _, int _, CancellationToken ct) =>
            {
                if (++calls == 2)
                {
                    time.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
                var starts = TexPages.ItemLines(TexPages.Source(head, items)).Select(x => x.Start).ToList();
                await Task.Yield();
                return new TexPagesResult(items.Select(_ => Encoding.UTF8.GetBytes("<svg height=\"10pt\"/>")).ToList(), Array.Empty<TexPageError>(), false, "", starts);
            });
        var tag = Guid.NewGuid().ToString("N")[..8];
        var formulas = Enumerable.Range(0, EpubV2LatexPictures.BatchSize * 3).Select(i => ($"y_{{{i}}}^{{{tag}}}", false)).ToList();

        var results = await Renderer(latex).MathManyAsync(formulas, new Dictionary<string, string>(), png: false, time.Token);

        results.Take(EpubV2LatexPictures.BatchSize).Should().OnlyContain(r => r.Picture != null);
        results.Skip(EpubV2LatexPictures.BatchSize).Should().OnlyContain(r => r.IsTimeUp);
        calls.Should().Be(2, "no batch starts after the time is up");
    }

    // ── Kept across exports ─────────────────────────────────────────────

    private sealed class FakeStore : IUserCacheStore
    {
        public readonly ConcurrentDictionary<string, byte[]> Entries = new();
        public TimeSpan? Ttl;
        public Task<byte[]?> GetAsync(string scope, string kind, string key) => Task.FromResult(Entries.TryGetValue($"{scope}|{kind}|{key}", out var v) ? v : null);
        public Task SetAsync(string scope, string kind, string key, byte[] value, TimeSpan ttl)
        {
            Ttl = ttl;
            Entries[$"{scope}|{kind}|{key}"] = value;
            return Task.CompletedTask;
        }
        public Task<long> PurgeAsync(string scope) => Task.FromResult(0L);
    }

    [Fact]
    public async Task A_second_export_finds_its_pictures_and_refusals_in_the_persons_store_and_compiles_nothing()
    {
        var store = new FakeStore();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var formulas = new[] { ($@"a_{{{tag}}}", false), ($@"\bad{tag}", true), ($@"b_{{{tag}}}", true) };
        var batches = new List<int>();
        var first = await Renderer(Latex(batches, i => i.Contains("bad")), new EpubV2PictureCache(store, () => "user-1")).MathManyAsync(formulas, new Dictionary<string, string>(), png: false);
        first.Count(r => r.Picture != null).Should().Be(2);
        store.Entries.Keys.Should().OnlyContain(k => k.Contains("|epubpic|")).And.HaveCount(3, "two pictures and one lasting refusal");
        store.Ttl.Should().Be(UserCache.Ttl);

        EpubV2PictureCache.ForgetMemory();
        batches.Clear();
        var cache = new EpubV2PictureCache(store, () => "user-1");
        var second = await Renderer(Latex(batches, i => i.Contains("bad")), cache).MathManyAsync(formulas, new Dictionary<string, string>(), png: false);

        batches.Should().BeEmpty("nothing is drawn again");
        cache.RedisHits.Should().Be(3);
        second.Select(r => r.Picture?.Data.Length).Should().Equal(first.Select(r => r.Picture?.Data.Length));
        second[1].Error.Should().Be(first[1].Error);

        EpubV2PictureCache.ForgetMemory();
        var otherPerson = new EpubV2PictureCache(store, () => "user-2");
        await Renderer(Latex(batches, i => i.Contains("bad")), otherPerson).MathManyAsync(formulas, new Dictionary<string, string>(), png: false);
        otherPerson.RedisHits.Should().Be(0, "kept under the person's own scope");
    }

    [Fact]
    public void A_stored_picture_reads_back_and_anything_else_reads_as_not_there()
    {
        var picture = new EpubV2PictureResult(new EpubV2Picture(new byte[] { 1, 2, 3 }, "image/png", 1.25));
        var back = EpubV2PictureCache.Read(EpubV2PictureCache.Write(picture))!;
        back.Picture!.Data.Should().Equal(1, 2, 3);
        back.Picture.MediaType.Should().Be("image/png");
        back.Picture.HeightEm.Should().Be(1.25);
        EpubV2PictureCache.Read(EpubV2PictureCache.Write(EpubV2PictureResult.Failed("no")))!.Error.Should().Be("no");
        EpubV2PictureCache.Read("not json"u8.ToArray()).Should().BeNull();
        EpubV2PictureCache.Read("""{"F":2,"T":"image/png","D":"AQ=="}"""u8.ToArray()).Should().BeNull("another format");
    }

    // ── Real TeX ────────────────────────────────────────────────────────

    /// <summary>
    /// A display environment of the document's own (built on \makeatletter internals, as the book's DPalign* is), drawn by
    /// real TeX from the definitions it needs, in a preamble that doesn't compile whole; a bad picture says its line.
    /// </summary>
    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_documents_own_display_environment_draws_with_real_TeX_and_a_bad_picture_has_its_line()
    {
        var latex = new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance);
        var renderer = new EpubV2LatexPictures(latex, new Mock<ITikzFigureService>().Object, NullLogger<EpubV2LatexPictures>.Instance);
        var doc = new EpubV2SourceDocument(Guid.NewGuid(), "A book", "en", BookPreamble, null, null, false, DateTime.UtcNow)
        {
            LatexEngine = "pdflatex",
            LatexPackages = """[{"name":"inputenc","options":"utf8"},{"name":"ifthen"},{"name":"amsmath"},{"name":"alltt"},{"name":"array"},{"name":"dcolumn"},{"name":"calc"},{"name":"hyperref","options":"pdftex"}]""",
        };
        var tag = Guid.NewGuid().ToString("N")[..6];
        var sources = new[]
        {
            "\\begin{LLalign*}\r\ny &= x \\tan 30° \\quad\\text{or}\\quad x = \\frac{y}{\\tan 30°} \\\\\r\n\\lintertext{and}\r\ny &= \\sqrt{ l^2 - x^2}" + tag + ".\r\n\\end{LLalign*}",
            "$\\ds \\frac{dy}{dx} = " + tag + " \\efrac{1}{2} \\arccos x$",
            "\\vfill\n\\BoxNote{\\NoteTitle " + tag + "}",
            "two\n\\nope{" + tag + "}",
        };

        var results = await renderer.LatexManyAsync(doc, sources);

        results[0].Picture.Should().NotBeNull(results[0].Error);
        results[1].Picture.Should().NotBeNull(results[1].Error);
        results[2].Picture.Should().NotBeNull(results[2].Error);
        Encoding.UTF8.GetString(results[0].Picture!.Data).Should().StartWith("<?xml").And.Contain("<svg");
        results[0].Picture!.WidthEm.Should().BeGreaterThan(5);
        results[3].Picture.Should().BeNull();
        results[3].Error.Should().Be(@"line 2: Undefined control sequence \nope.");
    }

    /// <summary>Formulas through real TeX: a batch with two bad ones draws the others, and each bad one says why.</summary>
    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_formula_batch_with_bad_formulas_draws_the_others_with_real_TeX()
    {
        var latex = new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance);
        var renderer = new EpubV2LatexPictures(latex, new Mock<ITikzFigureService>().Object, NullLogger<EpubV2LatexPictures>.Instance);
        var tag = Guid.NewGuid().ToString("N")[..6];
        var formulas = Enumerable.Range(0, 12).Select(i => (Tex: i switch
        {
            3 => $@"\nope{tag} x",
            7 => $@"\left( x_{i} {tag}",
            _ => $@"x_{{{i}}} = \frac{{{tag}}}{{2}} · 3 × 4",
        }, Display: i % 3 == 0)).ToList();

        foreach (var png in new[] { false, true })
        {
            var results = await renderer.MathManyAsync(formulas, new Dictionary<string, string>(), png);
            results.Where((_, i) => i is not (3 or 7)).Should().OnlyContain(r => r.Picture != null, png ? "PNG" : "SVG");
            results[3].Error.Should().Contain("Undefined control sequence");
            results[7].Error.Should().Contain("Missing \\right. inserted");
        }
    }
}
