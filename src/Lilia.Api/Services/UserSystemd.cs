using System.Diagnostics;

namespace Lilia.Api.Services;

/// <summary>
/// The user's own systemd (<c>systemd-run --user --scope</c>, <c>systemctl --user</c>), which caps a child process's
/// memory, CPU and tasks without sudo: the user manager has the <c>memory</c>, <c>cpu</c> and <c>pids</c> controllers
/// delegated, and the API itself runs in a scope of it. First written for EPUBCheck and Ace (12 Dec 2026,
/// <see cref="Lilia.Api.Features.EpubExport.Services.EpubCheckRunner"/>); shared with Typst's sandbox (13 Dec 2026,
/// <see cref="Lilia.Api.Features.TypstApp.Services.TypstSandbox"/>, the Beta's resource limits).
///
/// <para>Measured on this server (13 Dec 2026, systemd 255): <c>systemd-run --scope</c> execs the command (the process
/// started is the command itself, so killing it by PID ends the scope); a scope whose processes ended normally or were
/// killed by us is gone at once; a scope over its <c>MemoryMax</c> is stopped (the default <c>OOMPolicy=stop</c>: the
/// command ends with SIGTERM, exit 143) and stays listed as failed with <c>Result=oom-kill</c> until reset.</para>
/// </summary>
public static class UserSystemd
{
    // Asked once per process: whether `systemd-run --user --scope` works here.
    private static readonly Lazy<Task<bool>> Probe = new(ProbeAsync);

    /// <summary>Whether <c>systemd-run --user --scope</c> answers on this machine (asked once per process).</summary>
    public static Task<bool> AvailableAsync() => Probe.Value;

    /// <summary><c>systemctl --user &lt;args&gt;</c>'s output; empty when it fails or takes over 10 s.</summary>
    public static async Task<string> SystemctlAsync(params string[] args)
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

    /// <summary>
    /// Why the scope <paramref name="unit"/> (without <c>.scope</c>) failed: "oom-kill" (over its memory), "timeout"
    /// (<c>RuntimeMaxSec</c>), …; empty when it ended normally (such a scope is already gone). A failed scope is reset,
    /// so it doesn't stay listed.
    /// </summary>
    public static async Task<string> FailedResultAsync(string unit)
    {
        var result = (await SystemctlAsync("show", unit + ".scope", "-p", "Result", "--value")).Trim();
        if (result is "" or "success") return "";
        await SystemctlAsync("reset-failed", unit + ".scope");
        return result;
    }

    private static async Task<bool> ProbeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"))) return false;
        try
        {
            var psi = new ProcessStartInfo("systemd-run") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var a in new[] { "--user", "--scope", "--quiet", $"--unit=lilia-scope-probe-{Guid.NewGuid():N}", "-p", "MemoryMax=64M", "--", "true" })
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
