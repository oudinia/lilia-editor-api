using System.Diagnostics;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>Which checker a run is: each has its own memory allowance.</summary>
public enum EpubCheckTool { EpubCheck, Ace }

/// <summary>
/// One checker's run. <see cref="TimedOut"/>: stopped at the time limit. <see cref="OverMemory"/>: stopped by the kernel
/// because it went over its memory allowance (the scope's <c>MemoryMax</c>), never a silent crash.
/// </summary>
public sealed record EpubCheckRun(int Code, string Output, bool TimedOut, bool OverMemory, long Ms)
{
    /// <summary>Ace was run a second time after its first run wrote no report (<see cref="EpubCheckRunner.AceWithRetryAsync"/>).</summary>
    public bool Retried { get; init; }
}

/// <summary>
/// The machine's one check slot, with a bounded line of waiters (12 Dec 2026, the EPUB validator: an upload page must
/// answer "busy, try again in N s" rather than queue forever). The export gate and the validator share
/// <see cref="Machine"/>: a JVM and a headless Chromium are a few hundred MB each and the server has no swap.
/// </summary>
public sealed class EpubCheckQueue
{
    /// <summary>The server's slot: one book checked at a time, whoever asks.</summary>
    public static EpubCheckQueue Machine { get; } = new();

    private readonly SemaphoreSlim _slot = new(1, 1);
    private int _waiting;
    private int _running;
    // How long a check holds the slot, smoothed: the busy answer's "try again in N s". 30 s until the first check.
    private double _averageMs = 30_000;

    /// <summary>Checks waiting for the slot (not the one running).</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Whether a check holds the slot now.</summary>
    public bool Running => Volatile.Read(ref _running) > 0;

    /// <summary>
    /// When to try again, in seconds: the checks ahead (the one running and those waiting) times how long a check
    /// takes, at least 5 s and at most 10 minutes.
    /// </summary>
    public int RetryAfterSeconds
    {
        get
        {
            var ahead = Waiting + (Running ? 1 : 0);
            return (int)Math.Clamp(Math.Ceiling(Math.Max(1, ahead) * Volatile.Read(ref _averageMs) / 1000), 5, 600);
        }
    }

    /// <summary>
    /// The slot, or null: at once when <paramref name="maxWaiting"/> checks already wait (the line is full), or after
    /// <paramref name="maxWait"/>. Dispose the lease to give the slot back.
    /// </summary>
    public async Task<IDisposable?> EnterAsync(int maxWaiting, TimeSpan maxWait, CancellationToken ct)
    {
        // Free now: no line to join.
        if (_slot.Wait(0)) return Lease();
        if (Interlocked.Increment(ref _waiting) > Math.Max(0, maxWaiting))
        {
            Interlocked.Decrement(ref _waiting);
            return null;
        }
        try
        {
            return await _slot.WaitAsync(maxWait, ct) ? Lease() : null;
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    /// <summary>Whether a new check would be refused now with a line of <paramref name="maxWaiting"/>.</summary>
    public bool IsFull(int maxWaiting) => Running && Waiting >= Math.Max(0, maxWaiting);

    private IDisposable Lease()
    {
        Interlocked.Increment(ref _running);
        return new Held(this, Stopwatch.StartNew());
    }

    private void Release(long ms)
    {
        // A smoothed average (one part in four for the newest), so one odd book doesn't swing the answer.
        var next = Volatile.Read(ref _averageMs) * 0.75 + Math.Max(1000, ms) * 0.25;
        Volatile.Write(ref _averageMs, next);
        Interlocked.Decrement(ref _running);
        _slot.Release();
    }

    private sealed class Held(EpubCheckQueue queue, Stopwatch clock) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) queue.Release(clock.ElapsedMilliseconds);
        }
    }
}

/// <summary>
/// Runs EPUBCheck and Ace as child processes that can't hurt the server (12 Dec 2026, EPUB validator step 1).
///
/// <para><b>The cap.</b> Each run is started inside its own transient systemd scope of the user's systemd instance
/// (<c>systemd-run --user --scope</c>; no sudo: the user manager has the <c>memory</c>, <c>cpu</c> and <c>pids</c>
/// controllers delegated, and the API itself runs in a scope of it). The scope sets a hard memory limit
/// (<c>MemoryMax</c>, no swap), a CPU ceiling (<c>CPUQuota</c>), a low CPU weight (the API wins when the processor is
/// contended), a thread/process limit (<c>TasksMax</c>) and a time limit (<c>RuntimeMaxSec</c>, the timeout plus 30 s: a
/// backstop that holds even if the API dies mid-check). The limit covers every process the checker starts (Ace's
/// Chromium included), because they are all in the scope's cgroup. Over the limit the kernel's OOM killer stops the
/// checker and systemd stops the rest of its scope; the scope's result (<c>oom-kill</c>) says so, and the run is
/// reported as <see cref="EpubCheckRun.OverMemory"/>.</para>
///
/// <para>Measured on this server (12 Dec 2026, Gutenberg books from 190 KB to 25 MB): EPUBCheck peaks at 340 to 385 MB
/// (Java's heap is capped at 512 MB), Ace at 340 to 555 MB; Ace on a maths book's full MathML reached 1.7 GB, which is
/// why it reads a copy with the formulas reduced (<see cref="EpubV2Gate.AceCopy"/>). Defaults: EPUBCheck 1,024 MB, Ace
/// 2,048 MB, 300 % CPU each (three of the eight cores), 512 tasks.</para>
///
/// <para>Settings (all <c>EpubExport:</c>): <c>CheckCap</c> (<c>auto</c>, the default: the systemd scope when the
/// user's systemd answers, else uncapped with a warning; <c>none</c>: never), <c>EpubCheckMemoryMB</c>,
/// <c>AceMemoryMB</c>, <c>CheckCpuPercent</c>, <c>CheckTasksMax</c>, <c>CheckTimeoutSeconds</c> (180).</para>
/// </summary>
public sealed class EpubCheckRunner
{
    private readonly IConfiguration _config;
    private readonly ILogger<EpubCheckRunner> _logger;

    public EpubCheckRunner(IConfiguration config, ILogger<EpubCheckRunner> logger, EpubCheckQueue? queue = null)
    {
        _config = config;
        _logger = logger;
        Queue = queue ?? EpubCheckQueue.Machine;
    }

    /// <summary>The slot this runner's checks take (<see cref="EpubCheckQueue.Machine"/> unless a test gives its own).</summary>
    public EpubCheckQueue Queue { get; }

    private static string Home => Environment.GetEnvironmentVariable("HOME") ?? "";
    public string JavaPath => _config["EpubExport:JavaPath"] is { Length: > 0 } p ? p : Path.Combine(Home, ".local/opt/jre/bin/java");
    public string EpubCheckJar => _config["EpubExport:EpubCheckJar"] is { Length: > 0 } p ? p : Path.Combine(Home, ".local/opt/epubcheck-5.4.0/epubcheck.jar");
    // ace-puppeteer: Ace's headless runner. The default "ace" runs in Electron, which needs an X display; the API's
    // service has none (Electron stops with "Missing X server or $DISPLAY").
    public string AcePath => _config["EpubExport:AcePath"] is { Length: > 0 } p ? p : Path.Combine(Home, ".local/bin/ace-puppeteer");

    /// <summary>A checker's time limit: <c>EpubExport:CheckTimeoutSeconds</c>, 180 s by default.</summary>
    public TimeSpan Timeout => TimeSpan.FromSeconds(Math.Clamp(_config.GetValue<int?>("EpubExport:CheckTimeoutSeconds") ?? 180, 1, 600));

    public int MemoryMegabytes(EpubCheckTool tool) => tool == EpubCheckTool.Ace
        ? Math.Clamp(_config.GetValue<int?>("EpubExport:AceMemoryMB") ?? 2048, 64, 16384)
        : Math.Clamp(_config.GetValue<int?>("EpubExport:EpubCheckMemoryMB") ?? 1024, 64, 16384);

    public int CpuPercent => Math.Clamp(_config.GetValue<int?>("EpubExport:CheckCpuPercent") ?? 300, 10, 6400);
    public int TasksMax => Math.Clamp(_config.GetValue<int?>("EpubExport:CheckTasksMax") ?? 512, 16, 65536);

    /// <summary>Whether the cap is wanted at all (<c>EpubExport:CheckCap</c> not <c>none</c>).</summary>
    private bool CapWanted => !string.Equals(_config["EpubExport:CheckCap"], "none", StringComparison.OrdinalIgnoreCase);

    // Asked once per process: whether `systemd-run --user --scope` works here.
    private static readonly Lazy<Task<bool>> SystemdUser = new(ProbeSystemdAsync);

    /// <summary>Whether runs are capped on this server: <c>EpubExport:CheckCap</c> allows it and the user's systemd answers.</summary>
    public async Task<bool> CapAvailableAsync() => CapWanted && await SystemdUser.Value;

    /// <summary>The cap in a line, for the logs and the validator's answer: "systemd scope: EPUBCheck 1024 MB, Ace 2048 MB, 300% CPU".</summary>
    public async Task<string> DescribeCapAsync() => await CapAvailableAsync()
        ? $"systemd scope: EPUBCheck {MemoryMegabytes(EpubCheckTool.EpubCheck)} MB, Ace {MemoryMegabytes(EpubCheckTool.Ace)} MB, {CpuPercent}% CPU, {Timeout.TotalSeconds:0} s"
        : $"none (time limit only: {Timeout.TotalSeconds:0} s)";

    /// <summary>EPUBCheck on <paramref name="epubPath"/>, its JSON report written to <paramref name="jsonPath"/>.</summary>
    public Task<EpubCheckRun> EpubCheckAsync(string epubPath, string jsonPath, CancellationToken ct) =>
        RunAsync(EpubCheckTool.EpubCheck, JavaPath, ct, "-Xmx512m", "-Xss4m", "-jar", EpubCheckJar, epubPath, "--json", jsonPath);

    /// <summary>
    /// How long Ace waits for its headless Chromium to start, in milliseconds: <c>EpubExport:AceLaunchTimeoutMs</c>,
    /// 30,000 by default (Ace's own default is 5,000; see <see cref="AceAsync"/>).
    /// </summary>
    public int AceLaunchTimeoutMs => Math.Clamp(_config.GetValue<int?>("EpubExport:AceLaunchTimeoutMs") ?? 30_000, 1_000, 120_000);

    /// <summary>
    /// Ace on <paramref name="epubPath"/>, its report written into <paramref name="outDir"/> (<c>report.json</c>).
    ///
    /// <para>12 Dec 2026, the tester's 503 "Ace wrote no report", passed on the retry. Ace's puppeteer runner gives
    /// Chromium 5 s to start (<c>ACE_TIMEOUT_INITIAL</c>, its default 5,000 ms); here Chromium starts at a tenth of the
    /// API's CPU weight, beside EPUBCheck's JVM (25 to 35 s of CPU), and cold after a restart, so a launch can miss
    /// those 5 s: Ace then stops with exit 1 and no report, and the next run, with Chromium in the page cache, passes.
    /// Now it has <see cref="AceLaunchTimeoutMs"/>. Ace ran with <c>-s</c> (silent), so its reason only went to its own
    /// log in <c>~/.local/state/DAISY Ace/</c>, which Ace deletes after a few minutes: now it writes to its output,
    /// which the run keeps and <see cref="AceWithRetryAsync"/> logs when no report comes.</para>
    /// </summary>
    public Task<EpubCheckRun> AceAsync(string epubPath, string outDir, CancellationToken ct) =>
        RunAsync(EpubCheckTool.Ace, AcePath, ct, new Dictionary<string, string> { ["ACE_TIMEOUT_INITIAL"] = AceLaunchTimeoutMs.ToString() },
            "-f", "-o", outDir, epubPath);

    /// <summary>
    /// Ace, run once more when it ends without a report and was neither stopped at the time limit nor over its memory
    /// (a crash, a browser that didn't start): its reason is logged, and a second failure is the answer. A run past the
    /// time limit or the memory is not repeated: the same book would do the same.
    /// </summary>
    public async Task<EpubCheckRun> AceWithRetryAsync(string epubPath, string outDir, CancellationToken ct)
    {
        var report = Path.Combine(outDir, "report.json");
        var first = await AceAsync(epubPath, outDir, ct);
        if (first.TimedOut || first.OverMemory || File.Exists(report)) return first;
        _logger.LogWarning("[EpubCheck] Ace wrote no report (exit {Code}, {Ms} ms), running it once more: {Output}", first.Code, first.Ms, Tail(first.Output));
        var second = await AceAsync(epubPath, outDir, ct);
        if (!second.TimedOut && !second.OverMemory && !File.Exists(report))
            _logger.LogWarning("[EpubCheck] Ace wrote no report again (exit {Code}, {Ms} ms): {Output}", second.Code, second.Ms, Tail(second.Output));
        return second with { Ms = first.Ms + second.Ms, Retried = true };
    }

    /// <summary>The end of a checker's output, on one line, for a log.</summary>
    internal static string Tail(string output, int max = 600)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(output ?? "", @"\x1B\[[0-9;]*m", "").Trim();
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\n\s*", " | ");
        return text.Length == 0 ? "(no output)" : text.Length <= max ? text : "…" + text[^max..];
    }

    /// <summary>
    /// The command line that starts <paramref name="file"/> inside its capped scope named <paramref name="unit"/>
    /// (without the program itself, which is <c>systemd-run</c>). Public for the tests.
    /// </summary>
    public IReadOnlyList<string> ScopeArguments(EpubCheckTool tool, string unit, string file, IEnumerable<string> args)
    {
        var list = new List<string>
        {
            "--user", "--scope", "--quiet", $"--unit={unit}",
            "-p", $"MemoryMax={MemoryMegabytes(tool)}M",
            "-p", "MemorySwapMax=0",
            "-p", $"CPUQuota={CpuPercent}%",
            // A tenth of the API's share: when the processor is contended, the API answers first.
            "-p", "CPUWeight=10",
            "-p", $"TasksMax={TasksMax}",
            "-p", $"RuntimeMaxSec={(int)Timeout.TotalSeconds + 30}",
            "--", file,
        };
        list.AddRange(args);
        return list;
    }

    /// <summary>One checker run, capped when the server allows (see the class's summary), stopped at <see cref="Timeout"/>.</summary>
    public Task<EpubCheckRun> RunAsync(EpubCheckTool tool, string file, CancellationToken ct, params string[] args) =>
        RunAsync(tool, file, ct, null, args);

    /// <summary>The same, with <paramref name="environment"/> added to the checker's (otherwise reduced) environment.</summary>
    public async Task<EpubCheckRun> RunAsync(EpubCheckTool tool, string file, CancellationToken ct, IReadOnlyDictionary<string, string>? environment,
        params string[] args)
    {
        var clock = Stopwatch.StartNew();
        var capped = await CapAvailableAsync();
        if (!capped && CapWanted)
            _logger.LogWarning("[EpubCheck] {Tool} runs without a memory cap: the user's systemd (systemd-run --user) isn't available", tool);
        var unit = $"lilia-epubcheck-{(tool == EpubCheckTool.Ace ? "ace" : "epubcheck")}-{Guid.NewGuid():N}";
        var psi = new ProcessStartInfo(capped ? "systemd-run" : file)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in capped ? ScopeArguments(tool, unit, file, args) : args) psi.ArgumentList.Add(a);
        // The checkers need nothing of the API's settings: no keys or connection strings in their environment. The
        // user's systemd is reached through XDG_RUNTIME_DIR and the session bus (no secrets in either).
        foreach (var key in psi.Environment.Keys.ToList())
            if (key is not ("PATH" or "HOME" or "LANG" or "TMPDIR" or "JAVA_HOME" or "USER" or "XDG_RUNTIME_DIR" or "DBUS_SESSION_BUS_ADDRESS"))
                psi.Environment.Remove(key);
        if (Path.GetDirectoryName(file) is { Length: > 0 } dir)
            psi.Environment["PATH"] = dir + Path.PathSeparator + (psi.Environment.TryGetValue("PATH", out var path) ? path : "/usr/bin:/bin");
        // systemd-run --scope runs the checker as its own child, so the environment set here reaches it.
        foreach (var (key, value) in environment ?? new Dictionary<string, string>()) psi.Environment[key] = value;

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            await p.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* gone */ }
            // A process that left the tree (Chromium's helpers can) is still in the scope: stopping it ends them all.
            if (capped) await SystemctlAsync("stop", unit + ".scope");
            if (ct.IsCancellationRequested) throw;
            _logger.LogWarning("[EpubCheck] {Tool} was stopped after {Seconds} s", tool, Timeout.TotalSeconds);
            return new EpubCheckRun(-1, "", true, false, clock.ElapsedMilliseconds);
        }
        var output = (await stdout) + (await stderr);
        if (capped && p.ExitCode != 0)
        {
            // Why the scope ended: "oom-kill" (over its memory), "timeout" (RuntimeMaxSec), or "success" (the checker's
            // own exit code: EPUBCheck answers 1 when the book has errors). A failed scope stays listed until reset.
            var result = (await SystemctlAsync("show", unit + ".scope", "-p", "Result", "--value")).Trim();
            if (result is "oom-kill" or "timeout")
            {
                await SystemctlAsync("reset-failed", unit + ".scope");
                _logger.LogWarning("[EpubCheck] {Tool} was stopped by its scope: {Result} (memory cap {Mb} MB)", tool, result, MemoryMegabytes(tool));
                return new EpubCheckRun(p.ExitCode, output, result == "timeout", result == "oom-kill", clock.ElapsedMilliseconds);
            }
        }
        return new EpubCheckRun(p.ExitCode, output, false, false, clock.ElapsedMilliseconds);
    }

    private static async Task<string> SystemctlAsync(params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("systemctl") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("--user");
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await p.WaitForExitAsync(cts.Token);
            return await output;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return "";
        }
    }

    private static async Task<bool> ProbeSystemdAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"))) return false;
        try
        {
            var psi = new ProcessStartInfo("systemd-run") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "--user", "--scope", "--quiet", $"--unit=lilia-epubcheck-probe-{Guid.NewGuid():N}", "-p", "MemoryMax=64M", "--", "true" })
                psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return false;
        }
    }
}
