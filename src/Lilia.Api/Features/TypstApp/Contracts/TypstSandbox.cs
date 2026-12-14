using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>
/// The result of a one-off <c>typst compile</c> (the PDF download). <c>Code</c>: one of <see cref="TypstLimitCodes"/>
/// when a Beta limit stopped it (memory, pages, size), else null.
/// </summary>
public sealed record TypstOnceResult(byte[]? Output, IReadOnlyList<TypstRawDiagnostic> Diagnostics, string? Failure, long Ms, string? Code = null);

/// <summary><c>TypstApp:Cap</c> is <c>required</c> and the cap isn't available: Typst is not started (its message is the user's).</summary>
public sealed class TypstCapUnavailableException() : InvalidOperationException(TypstLimits.CapUnavailableMessage);

/// <summary>
/// Runs Typst inside bubblewrap (12 Dec 2026, Lilia for Typst PoC 1), as <c>TexProcessRunner</c> runs TeX: no network
/// (<c>--unshare-all</c>), its own process list, a file system of only /usr, the font configuration and cache
/// (read-only), the Typst binary (read-only, at <c>/opt/typst/typst</c>) and its own work directory (the one writable
/// place), an empty /tmp, no capabilities, and <c>--die-with-parent</c>. A document can read nothing of the API's,
/// and <c>#import "@preview/…"</c> fails ("failed to download package"): packages are PoC 2's allow-list.
///
/// <para>Settings (all optional): <c>TypstApp:Binary</c> (else where <c>TypstCompileService</c> finds it),
/// <c>TypstApp:Bwrap</c> (/usr/bin/bwrap), <c>TypstApp:WorkRoot</c> (see <see cref="WorkRoot"/>),
/// <c>TypstApp:Sandbox</c> ("bwrap"; "none" runs Typst bare, for a machine without bubblewrap, and logs a warning), and
/// the limits (<see cref="TypstLimits"/>).</para>
///
/// <para><b>Capped</b> (13 Dec 2026, the audit's B1): bubblewrap has no memory or CPU limit, and production shares a
/// swapless server, so every Typst process is started inside its own transient scope of the user's systemd
/// (<c>systemd-run --user --scope</c>, as <c>EpubCheckRunner</c> runs EPUBCheck; <see cref="Lilia.Api.Services.UserSystemd"/>):
/// <c>MemoryMax</c> (no swap), <c>CPUQuota</c> and <c>TasksMax</c> from <see cref="TypstLimits"/>, and Typst itself gets
/// <c>--jobs</c>. Over the memory the kernel stops Typst and the scope's result says <c>oom-kill</c>
/// (<see cref="EndedOverMemoryAsync"/>): the document shows "This document is too large to preview", nothing else is
/// touched. <c>systemd-run --scope</c> execs bubblewrap, so the process started is still bubblewrap: its PID, its
/// <c>--die-with-parent</c> and the kill by PID are unchanged. Every scope of this instance is in one slice
/// (<see cref="SliceName"/>), given its own memory cap and a lower CPU weight once, before the first scope
/// (<c>systemctl --user set-property --runtime</c>): a handful of documents can't take more than the slice together.
/// Without the user's systemd (no <c>XDG_RUNTIME_DIR</c>, a container) Typst runs uncapped and a warning is logged,
/// unless <c>TypstApp:Cap</c> is <c>required</c>: then it doesn't run (<see cref="TypstCapUnavailableException"/>).</para>
///
/// <para><b>Started from one long-lived thread.</b> <c>--die-with-parent</c> is Linux's parent-death signal, which
/// fires when the <i>thread</i> that started the process ends, not the process. .NET starts a process on the calling
/// thread, and the thread pool retires idle threads: a warm <c>typst watch</c> started from a pool thread could be
/// killed minutes later for no reason. Every Typst process here is started by <see cref="Spawner"/>'s own thread,
/// which lives as long as the API.</para>
/// </summary>
// In Contracts/ (14 Dec 2026): Services/TypstCompileService, outside the slice, takes it (B6), and SliceBoundaryTests
// counts a type used across a slice's edge as its contract. Its namespace is unchanged.
public sealed class TypstSandbox
{
    public const string BinaryInSandbox = "/opt/typst/typst";

    private readonly IConfiguration _config;
    private readonly ILogger<TypstSandbox> _logger;
    private int _warnedUncapped;

    public TypstSandbox(IConfiguration config, ILogger<TypstSandbox> logger)
    {
        _config = config;
        _logger = logger;
        Limits = new TypstLimits(config);
        _slice = new Lazy<Task>(PrepareSliceAsync);
    }

    private readonly Lazy<Task> _slice;

    /// <summary>The slice every Typst scope of this instance goes in: <c>lilia-typst-&lt;instance&gt;.slice</c>.</summary>
    public string SliceName => $"lilia-typst-{InstanceName(_config)}.slice";

    /// <summary>The slice's own cap, set once (runtime only: gone at reboot, set again at the next start).</summary>
    private async Task PrepareSliceAsync()
    {
        var output = await Lilia.Api.Services.UserSystemd.SystemctlAsync("set-property", "--runtime", SliceName,
            $"MemoryMax={Limits.SliceMemoryMaxMb}M", "MemorySwapMax=0", "CPUWeight=50");
        _logger.LogInformation("[TypstApp] Typst's scopes go in {Slice}: {Mb} MB together, CPU weight 50{Output}", SliceName,
            Limits.SliceMemoryMaxMb, output.Length > 0 ? " (" + output.Trim() + ")" : "");
    }

    /// <summary>The Beta's limits (memory, pages, warm compilers, content), read from the same settings.</summary>
    public TypstLimits Limits { get; }

    public string? Binary => _config["TypstApp:Binary"] is { Length: > 0 } b ? b : Lilia.Api.Services.TypstCompileService.ResolveBinary();
    public string Bwrap => _config["TypstApp:Bwrap"] is { Length: > 0 } b ? b : "/usr/bin/bwrap";
    public bool Sandboxed => !string.Equals(_config["TypstApp:Sandbox"], "none", StringComparison.OrdinalIgnoreCase);

    /// <summary>Where the sandbox shows the extra fonts (<see cref="FontBinds"/>); Typst is pointed there by <c>TYPST_FONT_PATHS</c>.</summary>
    public const string FontsInSandbox = "/opt/fonts";

    /// <summary>
    /// The TeX Live font folders Typst also needs (13 Dec 2026, review of API #831): bare, Typst saw Amiri and STIX Two
    /// through <c>~/.local/share/fonts</c> (links into TeX Live) and set Arabic and Persian in Amiri; in the sandbox it saw
    /// only /usr and fell back to DejaVu Sans. Each folder (resolved to its real path: the links' targets) is bound
    /// read-only at <c>/opt/fonts/&lt;name&gt;</c>. <c>TypstApp:FontRoot</c> names TeX Live's <c>texmf-dist/fonts</c>
    /// folder; else the usual installs are tried. A folder that isn't there is left out.
    /// </summary>
    public IReadOnlyList<(string Source, string Target)> FontBinds => _fontBinds ??= FindFontBinds(_config["TypstApp:FontRoot"]);
    private IReadOnlyList<(string Source, string Target)>? _fontBinds;

    internal static readonly (string Folder, string Name)[] FontFolders =
    [
        ("truetype/public/amiri", "amiri"),
        ("opentype/public/stix2-otf", "stix2"),
    ];

    internal static IReadOnlyList<(string Source, string Target)> FindFontBinds(string? configured)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new[]
        {
            configured,
            string.IsNullOrEmpty(home) ? null : Path.Combine(home, "texlive", "current", "texmf-dist", "fonts"),
            "/usr/share/texlive/texmf-dist/fonts",
            "/usr/share/texmf/fonts",
        };
        var binds = new List<(string, string)>();
        foreach (var (folder, name) in FontFolders)
        {
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                var dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                binds.Add((RealPath(dir), $"{FontsInSandbox}/{name}"));
                break;
            }
        }
        return binds;
    }

    /// <summary>The path with every link on the way resolved (a bind mount of a link would show the link, not the folder).</summary>
    internal static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var parts = full.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "/";
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            for (var hops = 0; hops < 40 && new FileInfo(current) is { LinkTarget: { } target }; hops++)
                current = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(Path.GetDirectoryName(current)!, target));
        }
        return current;
    }


    /// <summary>
    /// Where the documents' folders go (13 Dec 2026, the audit's B7: production and the test copy both used
    /// <c>/tmp/typst-poc</c>, and nothing cleaned it). <c>TypstApp:WorkRoot</c> when set (the restart scripts set
    /// <c>/tmp/typst-prod</c> and <c>/tmp/typst-test</c>); else one folder per instance: <c>typst-&lt;TypstApp:Instance&gt;</c>,
    /// else <c>typst-&lt;port&gt;</c> from the API's <c>--urls</c>, else <c>typst-default</c>, in the temp folder. The
    /// worker empties its own folders there at start-up and when a compiler stops (<see cref="TypstLiveWorker"/>).
    /// </summary>
    public string WorkRoot => _config["TypstApp:WorkRoot"] is { Length: > 0 } r ? r : Path.Combine(Path.GetTempPath(), "typst-" + InstanceName(_config));

    internal static string InstanceName(IConfiguration config)
    {
        static string Safe(string s) => new(s.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (config["TypstApp:Instance"] is { Length: > 0 } name && Safe(name) is { Length: > 0 } safe) return safe;
        var urls = config["urls"] ?? config["ASPNETCORE_URLS"];
        if (urls is not null && System.Text.RegularExpressions.Regex.Match(urls, @":(\d{2,5})(?:/|;|$)") is { Success: true } port)
            return port.Groups[1].Value;
        return "default";
    }

    /// <summary>
    /// The process for <c>typst &lt;args&gt;</c> in <paramref name="workDir"/>, sandboxed unless set to "none", and inside
    /// the capped systemd scope <paramref name="scopeUnit"/> when one is given (<see cref="NewScopeUnitAsync"/>).
    /// <paramref name="runtimeMax"/>: the scope's own time limit, a backstop for a one-off compile (none for a watch).
    /// </summary>
    public ProcessStartInfo Build(string workDir, IEnumerable<string> typstArgs, string? scopeUnit = null, TimeSpan? runtimeMax = null)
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
        var command = new List<string>();
        if (Sandboxed)
        {
            if (!File.Exists(Bwrap)) throw new InvalidOperationException($"bubblewrap not found at {Bwrap}");
            command.Add(Bwrap);
            command.AddRange(SandboxArguments(workDir, binary, FontBinds));
            command.Add("--");
            command.Add(binary.StartsWith("/usr/", StringComparison.Ordinal) ? binary : BinaryInSandbox);
        }
        else
        {
            _logger.LogWarning("[TypstApp] Typst runs WITHOUT the sandbox (TypstApp:Sandbox=none)");
            command.Add(binary);
        }
        command.AddRange(typstArgs);

        if (scopeUnit is not null)
        {
            psi.FileName = "systemd-run";
            foreach (var a in ScopeArguments(scopeUnit, runtimeMax)) psi.ArgumentList.Add(a);
            foreach (var a in command) psi.ArgumentList.Add(a);
        }
        else
        {
            psi.FileName = command[0];
            foreach (var a in command.Skip(1)) psi.ArgumentList.Add(a);
        }

        psi.Environment.Clear();
        psi.Environment["PATH"] = "/usr/bin:/bin";
        psi.Environment["HOME"] = workDir;
        psi.Environment["LANG"] = "C.UTF-8";
        // The TeX Live fonts bound in (FontBinds), searched recursively: as `--font-path /opt/fonts`, for every command.
        if (Sandboxed && FontBinds.Count > 0) psi.Environment["TYPST_FONT_PATHS"] = FontsInSandbox;
        if (scopeUnit is not null)
        {
            // systemd-run reaches the user's manager through these (no secrets in either); bubblewrap unsets them for Typst.
            foreach (var key in new[] { "XDG_RUNTIME_DIR", "DBUS_SESSION_BUS_ADDRESS" })
                if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value) psi.Environment[key] = value;
        }
        return psi;
    }

    /// <summary>
    /// <c>systemd-run</c>'s arguments for the scope <paramref name="unit"/>, up to and including <c>--</c> (the command
    /// follows). Public for the tests.
    /// </summary>
    public IReadOnlyList<string> ScopeArguments(string unit, TimeSpan? runtimeMax = null)
    {
        var a = new List<string>
        {
            "--user", "--scope", "--quiet", $"--unit={unit}", $"--slice={SliceName}",
            "-p", $"MemoryMax={Limits.MemoryMaxMb}M",
            "-p", "MemorySwapMax=0",
            "-p", $"CPUQuota={Limits.CpuQuotaPercent}%",
            "-p", $"TasksMax={Limits.TasksMax}",
        };
        if (runtimeMax is { } max) a.AddRange(["-p", $"RuntimeMaxSec={(int)Math.Ceiling(max.TotalSeconds) + 30}"]);
        a.Add("--");
        return a;
    }

    /// <summary>Whether Typst runs capped here: <c>TypstApp:Cap</c> allows it and the user's systemd answers.</summary>
    public async Task<bool> CapAvailableAsync() => Limits.CapWanted && await SystemdAvailable();

    /// <summary>Whether the user's systemd answers (<see cref="Lilia.Api.Services.UserSystemd.AvailableAsync"/>; a test can say it doesn't).</summary>
    internal Func<Task<bool>> SystemdAvailable { get; set; } = Lilia.Api.Services.UserSystemd.AvailableAsync;

    /// <summary>
    /// A new scope name for one Typst process (<c>lilia-typst-&lt;kind&gt;-&lt;guid&gt;</c>, its slice prepared), or null when
    /// the cap isn't available (logged once). <see cref="TypstCapUnavailableException"/> when it isn't and the cap is required.
    /// </summary>
    public async Task<string?> NewScopeUnitAsync(string kind)
    {
        if (await CapAvailableAsync())
        {
            await _slice.Value;
            return $"lilia-typst-{kind}-{Guid.NewGuid():N}";
        }
        if (Limits.CapRequired)
        {
            _logger.LogError("[TypstApp] Typst refused: TypstApp:Cap=required and the user's systemd (systemd-run --user) isn't available");
            throw new TypstCapUnavailableException();
        }
        if (Limits.CapWanted && Interlocked.Exchange(ref _warnedUncapped, 1) == 0)
            _logger.LogWarning("[TypstApp] Typst runs without a memory cap: the user's systemd (systemd-run --user) isn't available");
        return null;
    }

    /// <summary>Whether the scope <paramref name="unit"/> ended over its memory (and resets it if it failed).</summary>
    public async Task<bool> EndedOverMemoryAsync(string? unit) =>
        unit is not null && await Lilia.Api.Services.UserSystemd.FailedResultAsync(unit) == "oom-kill";

    /// <summary>bubblewrap's options (see the class comment). <paramref name="binary"/> is bound in unless under /usr.</summary>
    public static IReadOnlyList<string> SandboxArguments(string workDir, string binary, IReadOnlyList<(string Source, string Target)>? fonts = null)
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
        foreach (var (source, target) in fonts ?? []) a.AddRange(["--ro-bind-try", source, target]);
        a.AddRange([
            "--proc", "/proc", "--dev", "/dev", "--tmpfs", "/tmp",
            "--bind", workDir, workDir,
            "--chdir", workDir,
            // Set for systemd-run only (see Build): Typst has no use for them.
            "--unsetenv", "XDG_RUNTIME_DIR", "--unsetenv", "DBUS_SESSION_BUS_ADDRESS",
            "--unshare-all", "--die-with-parent", "--new-session", "--cap-drop", "ALL",
        ]);
        return a;
    }

    /// <summary>Starts the process from the spawner's thread (see the class comment).</summary>
    public Task<Process> StartAsync(ProcessStartInfo psi) => Spawner.StartAsync(psi);

    /// <summary>
    /// A one-off <c>typst compile main.typ out.&lt;format&gt;</c> of <paramref name="text"/> in a fresh folder, removed
    /// after (the PDF download). Takes one of Typst's compile slots, as every other Typst compile does. Capped as the
    /// live preview is (13 Dec 2026): its own scope, <c>--jobs</c>, and an output over <see cref="TypstLimits.MaxOutputMb"/>
    /// or (a PDF) over <see cref="TypstLimits.MaxPages"/> pages is refused without being read into memory whole.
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
            string? unit;
            try
            {
                unit = await NewScopeUnitAsync("once");
            }
            catch (TypstCapUnavailableException ex)
            {
                return new TypstOnceResult(null, [], ex.Message, clock.ElapsedMilliseconds, TypstLimitCodes.CapUnavailable);
            }
            var psi = Build(dir, ["compile", "--jobs", Limits.Jobs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--diagnostic-format", "short", "--root", dir, "main.typ", $"out.{format}"], unit, timeout);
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
            if (proc.ExitCode != 0 && await EndedOverMemoryAsync(unit))
            {
                _logger.LogWarning("[TypstApp] a {Format} compile went over its {Mb} MB memory cap", format, Limits.MemoryMaxMb);
                return new TypstOnceResult(null, diagnostics, Limits.TooLargeMessage("export"), clock.ElapsedMilliseconds, TypstLimitCodes.TooLarge);
            }
            if (proc.ExitCode != 0 || !File.Exists(output))
                return new TypstOnceResult(null, diagnostics, $"Typst stopped with code {proc.ExitCode}", clock.ElapsedMilliseconds);
            if (new FileInfo(output).Length > Limits.MaxOutputBytes)
                return new TypstOnceResult(null, diagnostics, Limits.OutputMessage, clock.ElapsedMilliseconds, TypstLimitCodes.OutputLimit);
            var bytes = await File.ReadAllBytesAsync(output, ct);
            if (format == "pdf" && CountPdfPages(bytes) > Limits.MaxPages)
                return new TypstOnceResult(null, diagnostics, Limits.PagesMessage, clock.ElapsedMilliseconds, TypstLimitCodes.PageLimit);
            return new TypstOnceResult(bytes, diagnostics, null, clock.ElapsedMilliseconds);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// The pages of a PDF: its page objects (<c>/Type/Page</c>, not <c>/Pages</c>), as Typst 0.15 writes them, plain
    /// (measured: a 3-page export holds three <c>/Type/Page</c> and one <c>/Type/Pages</c>). Not the page tree's
    /// <c>/Count</c>: the outline's entries have one too. Typst's <c>--pages</c> can't cap the export instead: it turns the
    /// PDF's tags (accessibility) off.
    /// </summary>
    internal static int CountPdfPages(ReadOnlySpan<byte> pdf)
    {
        var count = 0;
        foreach (var marker in new[] { "/Type/Page"u8.ToArray(), "/Type /Page"u8.ToArray() })
        {
            var rest = pdf;
            while (rest.IndexOf(marker) is var i and >= 0)
            {
                rest = rest[(i + marker.Length)..];
                if (rest.Length == 0 || !char.IsAsciiLetter((char)rest[0])) count++;
            }
        }
        return count;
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
