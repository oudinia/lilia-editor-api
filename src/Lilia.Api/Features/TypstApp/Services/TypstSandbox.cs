using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>The result of a one-off <c>typst compile</c> (the PDF download).</summary>
public sealed record TypstOnceResult(byte[]? Output, IReadOnlyList<TypstRawDiagnostic> Diagnostics, string? Failure, long Ms);

/// <summary>
/// Runs Typst inside bubblewrap (12 Dec 2026, Lilia for Typst PoC 1), as <c>TexProcessRunner</c> runs TeX: no network
/// (<c>--unshare-all</c>), its own process list, a file system of only /usr, the font configuration and cache
/// (read-only), the Typst binary (read-only, at <c>/opt/typst/typst</c>) and its own work directory (the one writable
/// place), an empty /tmp, no capabilities, and <c>--die-with-parent</c>. A document can read nothing of the API's,
/// and <c>#import "@preview/…"</c> fails ("failed to download package"): packages are PoC 2's allow-list.
///
/// <para>Settings (all optional): <c>TypstApp:Binary</c> (else where <c>TypstCompileService</c> finds it),
/// <c>TypstApp:Bwrap</c> (/usr/bin/bwrap), <c>TypstApp:WorkRoot</c> (the temp folder's <c>typst-poc</c>),
/// <c>TypstApp:Sandbox</c> ("bwrap"; "none" runs Typst bare, for a machine without bubblewrap, and logs a warning).</para>
///
/// <para><b>Started from one long-lived thread.</b> <c>--die-with-parent</c> is Linux's parent-death signal, which
/// fires when the <i>thread</i> that started the process ends, not the process. .NET starts a process on the calling
/// thread, and the thread pool retires idle threads: a warm <c>typst watch</c> started from a pool thread could be
/// killed minutes later for no reason. Every Typst process here is started by <see cref="Spawner"/>'s own thread,
/// which lives as long as the API.</para>
/// </summary>
public sealed class TypstSandbox
{
    public const string BinaryInSandbox = "/opt/typst/typst";

    private readonly IConfiguration _config;
    private readonly ILogger<TypstSandbox> _logger;

    public TypstSandbox(IConfiguration config, ILogger<TypstSandbox> logger)
    {
        _config = config;
        _logger = logger;
    }

    public string? Binary => _config["TypstApp:Binary"] is { Length: > 0 } b ? b : Lilia.Api.Services.TypstCompileService.ResolveBinary();
    public string Bwrap => _config["TypstApp:Bwrap"] is { Length: > 0 } b ? b : "/usr/bin/bwrap";
    public bool Sandboxed => !string.Equals(_config["TypstApp:Sandbox"], "none", StringComparison.OrdinalIgnoreCase);
    public string WorkRoot => _config["TypstApp:WorkRoot"] is { Length: > 0 } r ? r : Path.Combine(Path.GetTempPath(), "typst-poc");

    /// <summary>The process for <c>typst &lt;args&gt;</c> in <paramref name="workDir"/>, sandboxed unless set to "none".</summary>
    public ProcessStartInfo Build(string workDir, IEnumerable<string> typstArgs)
    {
        var binary = Binary ?? throw new InvalidOperationException("Typst is not installed (set TypstApp:Binary or TYPST_BINARY)");
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workDir,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (Sandboxed)
        {
            if (!File.Exists(Bwrap)) throw new InvalidOperationException($"bubblewrap not found at {Bwrap}");
            psi.FileName = Bwrap;
            foreach (var a in SandboxArguments(workDir, binary)) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add(binary.StartsWith("/usr/", StringComparison.Ordinal) ? binary : BinaryInSandbox);
        }
        else
        {
            _logger.LogWarning("[TypstApp] Typst runs WITHOUT the sandbox (TypstApp:Sandbox=none)");
            psi.FileName = binary;
        }
        foreach (var a in typstArgs) psi.ArgumentList.Add(a);

        psi.Environment.Clear();
        psi.Environment["PATH"] = "/usr/bin:/bin";
        psi.Environment["HOME"] = workDir;
        psi.Environment["LANG"] = "C.UTF-8";
        return psi;
    }

    /// <summary>bubblewrap's options (see the class comment). <paramref name="binary"/> is bound in unless under /usr.</summary>
    public static IReadOnlyList<string> SandboxArguments(string workDir, string binary)
    {
        var a = new List<string>
        {
            "--ro-bind", "/usr", "/usr",
            "--symlink", "usr/lib", "/lib", "--symlink", "usr/lib64", "/lib64",
            "--symlink", "usr/bin", "/bin", "--symlink", "usr/sbin", "/sbin",
            "--ro-bind-try", "/etc/fonts", "/etc/fonts",
            "--ro-bind-try", "/var/cache/fontconfig", "/var/cache/fontconfig",
        };
        if (!binary.StartsWith("/usr/", StringComparison.Ordinal)) a.AddRange(["--ro-bind", binary, BinaryInSandbox]);
        a.AddRange([
            "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp",
            "--bind", workDir, workDir,
            "--chdir", workDir,
            "--unshare-all", "--die-with-parent", "--new-session", "--cap-drop", "ALL",
        ]);
        return a;
    }

    /// <summary>Starts the process from the spawner's thread (see the class comment).</summary>
    public Task<Process> StartAsync(ProcessStartInfo psi) => Spawner.StartAsync(psi);

    /// <summary>
    /// A one-off <c>typst compile main.typ out.&lt;format&gt;</c> of <paramref name="text"/> in a fresh folder, removed
    /// after (the PDF download). Takes one of Typst's compile slots, as every other Typst compile does.
    /// </summary>
    public async Task<TypstOnceResult> CompileOnceAsync(string text, string format, TimeSpan timeout, CancellationToken ct)
    {
        var dir = Path.Combine(WorkRoot, $"once-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "main.typ"), text, new UTF8Encoding(false), ct);
            ct = Lilia.Engines.CompileSlots.With(ct);
            using var slot = await Lilia.Engines.CompileSlots.EnterTypstAsync(ct);
            var clock = Stopwatch.StartNew();
            var psi = Build(dir, ["compile", "--diagnostic-format", "short", "--root", dir, "main.typ", $"out.{format}"]);
            using var proc = await StartAsync(psi);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            _ = proc.StandardOutput.ReadToEndAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                await proc.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* gone */ }
                if (ct.IsCancellationRequested) throw;
                return new TypstOnceResult(null, [], $"Typst took longer than {timeout.TotalSeconds:0} s", clock.ElapsedMilliseconds);
            }
            var diagnostics = (await stderr).Split('\n').Select(TypstWatchOutput.ParseDiagnostic).OfType<TypstRawDiagnostic>().ToList();
            var output = Path.Combine(dir, $"out.{format}");
            if (proc.ExitCode != 0 || !File.Exists(output))
                return new TypstOnceResult(null, diagnostics, $"Typst stopped with code {proc.ExitCode}", clock.ElapsedMilliseconds);
            return new TypstOnceResult(await File.ReadAllBytesAsync(output, ct), diagnostics, null, clock.ElapsedMilliseconds);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>The one thread every Typst process of this slice is started from.</summary>
    private static class Spawner
    {
        private static readonly BlockingCollection<(ProcessStartInfo Psi, TaskCompletionSource<Process> Done)> Queue = new();

        static Spawner()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "typst-spawner" };
            thread.Start();
        }

        public static Task<Process> StartAsync(ProcessStartInfo psi)
        {
            var done = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
            Queue.Add((psi, done));
            return done.Task;
        }

        private static void Run()
        {
            foreach (var (psi, done) in Queue.GetConsumingEnumerable())
            {
                try
                {
                    var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    p.Start();
                    done.SetResult(p);
                }
                catch (Exception ex)
                {
                    done.SetException(ex);
                }
            }
        }
    }
}
