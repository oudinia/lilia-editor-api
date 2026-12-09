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
    public async Task An_instance_serves_only_the_measured_engines_unless_told_otherwise()
    {
        // XeLaTeX was tried through Serves (ReadyEnginesProofTests); the default, and Shared, keep the two measured.
        var root = Path.Combine(Path.GetTempPath(), $"ready-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var ready = new ReadyEngines(root);
            ready.Serves.Should().BeEquivalentTo(ReadyEngines.Engines);
            (await ready.TryRunPassAsync("xelatex", null, false, root, Doc, 5)).Should().BeNull();
            ready.WaitingCount.Should().Be(0, "nothing is started for an engine it doesn't serve");
            ready.Missed.Should().Be(0);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void Off_unless_asked_for()
    {
        // The test run sets neither LILIA_READY_ENGINES nor the sandbox.
        if (!ReadyEngines.Requested) ReadyEngines.Shared.Should().BeNull();
    }

    private const string Doc = "\\documentclass{article}\n\\begin{document}\nHello, ready engine. \\label{a}See~\\ref{a}.\n\\end{document}\n";

    /// <summary>The PDF without what depends on the clock and the output path (the /ID, the dates), as a short hash
    /// (pdfTeX writes <c>/ID [&lt;…&gt; &lt;…&gt;]</c>, LuaTeX <c>/ID [ &lt;…&gt; &lt;…&gt; ]</c>).</summary>
    private static string Comparable(byte[] pdf) => ReadyEnginesProofTests.Normalised(pdf);

    /// <summary>A log's last lines, braces out (FluentAssertions reads them as placeholders).</summary>
    private static string Tail(string log) =>
        string.Join(" / ", log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).TakeLast(6))
            .Replace("{", "(").Replace("}", ")");

    /// <summary>
    /// What the API does at boot before any compile (its sandbox self-test). In the test host the first process
    /// started in the sandbox often exits 137 after finishing its work (seen 8 Dec 2026; the API's self-test requires
    /// 0 and passes, so it looks like the test host's).
    /// </summary>
    private static async Task AsTheApiBoots()
    {
        if (TexProcessRunner.Sandboxed) await TexProcessRunner.SandboxSelfTestAsync();
    }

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
        await AsTheApiBoots();
        var root = Path.Combine(Path.GetTempPath(), $"ready-test-{Guid.NewGuid():N}");
        var cold = Path.Combine(root, "cold");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(cold);
        Directory.CreateDirectory(work);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(cold, "document.tex"), Doc);
            var coldArgs = ReadyEngines.PassArguments(null, false, cold, Path.Combine(cold, "document.tex"));
            var (coldExit, coldOut, coldErr) = await TexProcessRunner.RunAsync("pdflatex", coldArgs, cold, 60);
            // The test host now and then SIGKILLs a sandboxed process early in the run after it finished (137, 8 Dec
            // 2026: not seen in the API, whose boot self-test requires 0). Once more: the comparison is the point here.
            // From an empty folder: the killed run may have written its .aux, and a second pass prints the \ref.
            var retried = coldExit == 137;
            if (retried)
            {
                foreach (var f in Directory.EnumerateFiles(cold).Where(f => Path.GetFileName(f) != "document.tex").ToList()) File.Delete(f);
                (coldExit, coldOut, coldErr) = await TexProcessRunner.RunAsync("pdflatex", coldArgs, cold, 60);
            }
            coldExit.Should().Be(0, (coldOut + coldErr).Replace("{", "(").Replace("}", ")"));   // the log, if not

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
                .Should().Be(Comparable(await File.ReadAllBytesAsync(Path.Combine(cold, "document.pdf"))),
                    $"the on-demand control {(retried ? "was killed (137) once and ran again" : "ran once")}; the served pass's log: "
                    + Tail(served.Value.Stdout) + "; the control's: " + Tail(coldOut));
            Directory.EnumerateDirectories(root, ReadyEngines.DirPrefix + "*").Should().NotBeEmpty("another engine waits behind it");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// The proof run (8 Dec 2026): a LuaLaTeX document's second pass on demand loads its fonts from the cache the first
    /// pass wrote in the compile's folder (.texmf-var), and a font read from the cache maps an Arabic glyph to U+0646
    /// where one read fresh maps it to U+FEE5. Engines started ahead have their own .texmf-var, so the caches now
    /// travel with the compile's files, and come back with what the pass added.
    /// </summary>
    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_second_pass_served_ahead_reads_the_font_cache_the_first_wrote()
    {
        await AsTheApiBoots();
        var src = Path.Combine(AppContext.BaseDirectory, "Fixtures", "tester-files", "stress-rtl-language-switches-2026-12-04.tex");
        var latex = await File.ReadAllTextAsync(src);
        var root = Path.Combine(Path.GetTempPath(), $"ready-test-{Guid.NewGuid():N}");
        var cold = Path.Combine(root, "cold");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(cold);
        Directory.CreateDirectory(work);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(cold, "document.tex"), latex);
            var args = ReadyEngines.PassArguments(null, true, cold, Path.Combine(cold, "document.tex"));
            for (var pass = 0; pass < 2; pass++) await TexProcessRunner.RunAsync("lualatex", args, cold, 120);

            using var ready = new ReadyEngines(root) { PerKey = 1 };
            Directory.CreateDirectory(Path.Combine(root, "first"));
            (await ready.TryRunPassAsync("lualatex", null, true, Path.Combine(root, "first"), latex, 120)).Should().BeNull();
            await File.WriteAllTextAsync(Path.Combine(work, "document.tex"), latex);
            for (var pass = 0; pass < 2; pass++)
            {
                for (var i = 0; i < 200 && ready.WaitingCount == 0; i++) await Task.Delay(100);
                await Task.Delay(1500);
                (await ready.TryRunPassAsync("lualatex", null, true, work, latex, 120)).Should().NotBeNull($"pass {pass + 1} is served ahead");
                if (pass == 0 && TexProcessRunner.Sandboxed)   // outside it luaotfload writes to the tree's own cache
                    Directory.EnumerateFiles(Path.Combine(work, ".texmf-var"), "*", SearchOption.AllDirectories)
                        .Should().NotBeEmpty("the cache the pass wrote comes back to the compile's folder");
            }
            Comparable(await File.ReadAllBytesAsync(Path.Combine(work, "document.pdf")))
                .Should().Be(Comparable(await File.ReadAllBytesAsync(Path.Combine(cold, "document.pdf"))));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// The proof run (8 Dec 2026): a served LuaLaTeX pass was killed halfway (137, SIGKILL from outside), and the
    /// compile went on from its half-written .out, one pass short. A killed pass now gives its files back as it found
    /// them and the caller runs it on demand. <c>os.exit(137)</c> exits with the code a SIGKILL gives.
    /// </summary>
    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_served_pass_killed_from_outside_is_run_again_on_demand_from_the_files_it_found()
    {
        await AsTheApiBoots();
        const string killed = "\\documentclass{article}\n\\begin{document}\nHalf a pass.\n\\makeatletter\\immediate\\write\\@auxout{\\string\\gdef\\string\\halfwritten{}}\\makeatother\n\\directlua{os.exit(137)}\n\\end{document}\n";
        var root = Path.Combine(Path.GetTempPath(), $"ready-test-{Guid.NewGuid():N}");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(work);
        try
        {
            using var ready = new ReadyEngines(root) { PerKey = 1 };
            Directory.CreateDirectory(Path.Combine(root, "first"));
            (await ready.TryRunPassAsync("lualatex", null, false, Path.Combine(root, "first"), killed, 60)).Should().BeNull();
            for (var i = 0; i < 200 && ready.WaitingCount == 0; i++) await Task.Delay(100);
            await Task.Delay(1500);

            const string kept = "\\relax\n% what the last pass wrote\n";
            await File.WriteAllTextAsync(Path.Combine(work, "document.tex"), killed);
            await File.WriteAllTextAsync(Path.Combine(work, "document.aux"), kept);
            await File.WriteAllTextAsync(Path.Combine(work, "extra.txt"), "a file the compile brought");
            var failedBefore = ready.Failed;

            (await ready.TryRunPassAsync("lualatex", null, false, work, killed, 60)).Should().BeNull("the caller runs it on demand");
            ready.Failed.Should().Be(failedBefore + 1);
            ready.Served.Should().Be(0);
            (await File.ReadAllTextAsync(Path.Combine(work, "document.aux"))).Should().Be(kept, "the killed pass's half-written .aux is gone");
            File.Exists(Path.Combine(work, "document.log")).Should().BeFalse("what the killed pass wrote is gone");
            File.Exists(Path.Combine(work, "extra.txt")).Should().BeTrue("the compile's files come back");
            (await File.ReadAllTextAsync(Path.Combine(work, "document.tex"))).Should().Be(killed);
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
        await AsTheApiBoots();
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

    // The restore after a killed pass (review of #790, 9 Dec 2026): it runs in TryRunPassAsync's finally, so it must
    // never throw, and a file it can't put back must not stay half-written.
    [Fact]
    public void A_killed_pass_s_files_go_back_even_over_a_read_only_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ready-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var aux = Path.Combine(dir, "document.aux");
            File.WriteAllText(aux, "half written");
            File.SetUnixFileMode(aux, UnixFileMode.UserRead);   // writing over it throws UnauthorizedAccessException
            File.WriteAllText(Path.Combine(dir, "document.log"), "the killed pass's log");
            File.WriteAllText(Path.Combine(dir, "document.tex"), "the document");
            File.WriteAllText(Path.Combine(dir, "extra.txt"), "a file the compile brought");

            ReadyEngines.RestorePassFiles(dir, new() { ["document.aux"] = "\\relax\n"u8.ToArray() });

            File.ReadAllText(aux).Should().Be("\\relax\n");
            File.Exists(Path.Combine(dir, "document.log")).Should().BeFalse("the killed pass wrote it");
            File.ReadAllText(Path.Combine(dir, "document.tex")).Should().Be("the document");
            File.Exists(Path.Combine(dir, "extra.txt")).Should().BeTrue();
            Directory.EnumerateFiles(dir, "*.restore").Should().BeEmpty();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void A_file_that_cannot_be_put_back_neither_throws_nor_stops_the_others()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ready-restore-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // A folder where document.out should go: no file can be renamed over it, nor deleted as a file.
            Directory.CreateDirectory(Path.Combine(dir, "document.out", "inside"));
            File.WriteAllText(Path.Combine(dir, "document.aux"), "half written");
            var snapshot = new Dictionary<string, byte[]>
            {
                ["document.out"] = "\\BOOKMARK\n"u8.ToArray(),
                ["document.aux"] = "\\relax\n"u8.ToArray(),
                ["document.toc"] = "\\contentsline\n"u8.ToArray(),
            };

            var restore = () => ReadyEngines.RestorePassFiles(dir, snapshot);

            restore.Should().NotThrow();
            File.ReadAllText(Path.Combine(dir, "document.aux")).Should().Be("\\relax\n");
            File.ReadAllText(Path.Combine(dir, "document.toc")).Should().Be("\\contentsline\n");
            Directory.Exists(Path.Combine(dir, "document.out")).Should().BeTrue("left as it was");
            Directory.EnumerateFiles(dir, "*.restore").Should().BeEmpty();
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void A_restore_into_a_folder_that_is_gone_does_not_throw()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ready-restore-{Guid.NewGuid():N}", "gone");
        var restore = () => ReadyEngines.RestorePassFiles(dir, new() { ["document.aux"] = "\\relax\n"u8.ToArray() });
        restore.Should().NotThrow();
    }
}
