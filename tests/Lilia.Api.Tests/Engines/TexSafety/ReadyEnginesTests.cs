using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Engines.TexSafety;
using Xunit;

namespace Lilia.Api.Tests.Engines.TexSafety;

/// <summary>
/// Engines started ahead (#318): the same arguments as a pass started on demand, a .tex the pipe can't carry
/// compiled on demand, and (with TeX) the same PDF, the files back in the compile's folder, and no hang when the
/// engine started ahead can't serve.
/// </summary>
public class ReadyEnginesTests
{
    [Fact]
    public void Pass_arguments_are_the_ones_the_render_service_always_used()
    {
        // The strings LaTeXRenderService built before ReadyEngines (BuildPdflatexArgs and the format's line).
        ReadyEngines.PassArguments(null, false, "/tmp/w", "/tmp/w/document.tex")
            .Should().Be("-interaction=nonstopmode -halt-on-error --no-shell-escape -output-directory /tmp/w /tmp/w/document.tex");
        ReadyEngines.PassArguments(null, true, "/tmp/w", "/tmp/w/document.tex")
            .Should().Be("-interaction=nonstopmode --no-shell-escape -output-directory /tmp/w /tmp/w/document.tex");
        ReadyEngines.PassArguments("/tmp/f/doc-ab", false, "/tmp/w", "/tmp/w/document.tex")
            .Should().Be("-interaction=nonstopmode -halt-on-error --no-shell-escape \"-fmt=/tmp/f/doc-ab\" -output-directory /tmp/w /tmp/w/document.tex");
        ReadyEngines.PassArguments("/tmp/f/doc-ab", true, "/tmp/w", "/tmp/w/document.tex")
            .Should().Be("-interaction=nonstopmode --no-shell-escape \"-fmt=/tmp/f/doc-ab\" -output-directory /tmp/w /tmp/w/document.tex");
    }

    [Theory]
    [InlineData("pdflatex", @"\documentclass{article}", true)]
    [InlineData("lualatex", @"\documentclass{article}", true)]
    [InlineData("xelatex", @"\documentclass{article}", false)]   // not measured: on demand
    [InlineData("pdflatex", "%&mylatex\n\\documentclass{article}", false)]   // a format line the pipe would swallow
    public void Only_measured_engines_and_texts_without_a_format_line_fit(string engine, string latex, bool fits)
    {
        ReadyEngines.Fits(engine, latex).Should().Be(fits);
    }

    [Fact]
    public void Off_unless_asked_for()
    {
        // The test run sets neither LILIA_READY_ENGINES nor the sandbox.
        if (!ReadyEngines.Requested) ReadyEngines.Shared.Should().BeNull();
    }

    private const string Doc = "\\documentclass{article}\n\\begin{document}\nHello, ready engine. \\label{a}See~\\ref{a}.\n\\end{document}\n";

    /// <summary>The PDF without what depends on the clock and the output path (the /ID, the dates).</summary>
    private static string Comparable(byte[] pdf) =>
        Regex.Replace(Regex.Replace(System.Text.Encoding.Latin1.GetString(pdf), @"/ID \[<[0-9A-F]+> <[0-9A-F]+>\]", "/ID"),
            @"/(CreationDate|ModDate) \(D:[^)]*\)", "/$1");

    private static async Task<ReadyEngines> WithWaitingEngine(string root, string latex, string scratch)
    {
        var ready = new ReadyEngines(root) { PerKey = 1 };
        // The first pass for a key finds none waiting (the caller compiles on demand) and starts one.
        Directory.CreateDirectory(scratch);
        (await ready.TryRunPassAsync("pdflatex", null, false, scratch, latex, 60)).Should().BeNull();
        for (var i = 0; i < 200 && ready.WaitingCount == 0; i++) await Task.Delay(100);
        ready.WaitingCount.Should().Be(1);
        await Task.Delay(1000);   // let it load its format and reach the pipe
        return ready;
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_pass_served_ahead_prints_the_same_PDF_and_leaves_the_files_in_the_compile_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ready-test-{Guid.NewGuid():N}");
        var cold = Path.Combine(root, "cold");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(cold);
        Directory.CreateDirectory(work);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(cold, "document.tex"), Doc);
            var (coldExit, _, _) = await TexProcessRunner.RunAsync("pdflatex",
                ReadyEngines.PassArguments(null, false, cold, Path.Combine(cold, "document.tex")), cold, 60);
            coldExit.Should().Be(0);

            using var ready = await WithWaitingEngine(root, Doc, Path.Combine(root, "first"));
            await File.WriteAllTextAsync(Path.Combine(work, "document.tex"), Doc);
            await File.WriteAllTextAsync(Path.Combine(work, "extra.txt"), "a file the compile brought");
            var served = await ready.TryRunPassAsync("pdflatex", null, false, work, Doc, 60);

            served.Should().NotBeNull();
            served!.Value.ExitCode.Should().Be(0);
            ready.Served.Should().Be(1);
            File.Exists(Path.Combine(work, "extra.txt")).Should().BeTrue("the compile's files come back");
            File.Exists(Path.Combine(work, "document.aux")).Should().BeTrue("what the pass wrote is in the compile's folder");
            (await File.ReadAllTextAsync(Path.Combine(work, "document.tex"))).Should().Be(Doc, "the .tex on disk is untouched");
            Comparable(await File.ReadAllBytesAsync(Path.Combine(work, "document.pdf")))
                .Should().Be(Comparable(await File.ReadAllBytesAsync(Path.Combine(cold, "document.pdf"))));
            Directory.EnumerateDirectories(root, ReadyEngines.DirPrefix + "*").Should().NotBeEmpty("another engine waits behind it");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task An_engine_that_cannot_start_gives_the_pass_back_without_waiting()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ready-test-{Guid.NewGuid():N}");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        try
        {
            using var ready = new ReadyEngines(root) { PerKey = 1 };
            await File.WriteAllTextAsync(Path.Combine(work, "document.tex"), Doc);
            // A format file that exists but isn't one ("Fatal format file error"): a missing one would fall back to
            // pdflatex.fmt and wait as usual.
            var missing = Path.Combine(root, "broken");
            await File.WriteAllTextAsync(missing + ".fmt", "not a format");
            (await ready.TryRunPassAsync("pdflatex", missing, false, work, Doc, 60)).Should().BeNull();
            await Task.Delay(3000);   // the engine started for this format exits: it can't load it
            var sw = System.Diagnostics.Stopwatch.StartNew();
            (await ready.TryRunPassAsync("pdflatex", missing, false, work, Doc, 60)).Should().BeNull();
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
            File.Exists(Path.Combine(work, "document.tex")).Should().BeTrue();
            ready.Served.Should().Be(0);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
