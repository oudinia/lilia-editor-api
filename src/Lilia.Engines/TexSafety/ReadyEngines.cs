using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Lilia.Engines.TexSafety;

/// <summary>
/// Engines started ahead (#318, 8 Dec 2026). A compile pass used to start its engine when the request came: the
/// process, then the format (Lilia's preamble, <c>DocumentFormats</c>), then the document. Here a few engines are
/// started before the request, each in its own empty folder, in the same sandbox and with the same arguments as a
/// pass started on demand. Each one loads its format and waits: its input, <c>document.tex</c>, is a named pipe,
/// which the engine opens and blocks on. A pass takes a waiting engine, moves the compile's files into its folder,
/// writes the .tex into the pipe and waits for it to finish; then the files move back. One engine serves one pass
/// and exits, and another is started behind it.
///
/// <para>Measured on the dev machine, production's sandbox, C-003 with pdflatex: a pass of 0.63 s took 0.37 s, and
/// every PDF was byte-identical to the pass started on demand in the same folder (research-corpus pool-bench.py).
/// pdfTeX's /ID holds the output folder's path, which was already different for every compile.</para>
///
/// <para>Nothing is kept per user or per document: an engine knows only its format, which documents with the same
/// settings share, and it knows nothing of the document before the request. Waiting engines take no compile slot
/// (they are idle); the pass that uses one runs inside its caller's slot, as before.</para>
///
/// <para>Limits: <see cref="PerKey"/> waiting engines per (engine, format, tolerant), for the
/// <see cref="MaxKeys"/> most recently used; a key not used for <see cref="IdleAfter"/> is dropped. An engine
/// waiting longer than <see cref="MaxAge"/>, or since another UTC day, is replaced: TeX reads the clock when it
/// starts, so the PDF's dates and <c>\today</c> are the engine's start (at most <see cref="MaxAge"/> early).</para>
///
/// <para>Off unless <c>LILIA_READY_ENGINES=on</c>, and only in the bwrap sandbox (see <see cref="Shared"/>). pdflatex and lualatex only (the two measured). Any failure of
/// the engine started ahead (it exited, the pipe failed) gives the pass back to the caller, which runs it as
/// before; an error of the document itself is the pass's result, as on demand.</para>
/// </summary>
public sealed class ReadyEngines : IDisposable
{
    public const string DirPrefix = "lilia-ready-";
    public int PerKey { get; init; } = 2;
    public int MaxKeys { get; init; } = 4;
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan IdleAfter { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>The engines this class serves: the ones measured byte-identical to an on-demand pass.</summary>
    public static readonly IReadOnlySet<string> Engines = new HashSet<string>(StringComparer.Ordinal) { "pdflatex", "lualatex" };

    /// <summary>LILIA_READY_ENGINES=on.</summary>
    public static bool Requested => Environment.GetEnvironmentVariable("LILIA_READY_ENGINES") is "on" or "true" or "1";

    /// <summary>
    /// On when asked for, on Linux, in the bwrap sandbox only: bubblewrap's --die-with-parent stops the waiting
    /// engines if the API dies. Outside it (or run as another user through setpriv) an engine would outlive a crashed
    /// API, blocked on its pipe.
    /// </summary>
    public static ReadyEngines? Shared { get; } =
        Requested && OperatingSystem.IsLinux() && TexProcessRunner.Sandboxed
        && !(Environment.UserName == "root" && !string.IsNullOrEmpty(TexProcessRunner.RunAs))
            ? new ReadyEngines(Path.GetTempPath())
            : null;

    public sealed record Key(string Engine, string? Format, bool Tolerant);

    /// <summary>
    /// A pass's arguments, the same for an engine started on demand and one started ahead (only the folder
    /// differs). <paramref name="format"/>: the preamble format's path without .fmt, or null.
    /// </summary>
    public static string PassArguments(string? format, bool tolerant, string dir, string texPath)
    {
        var halt = tolerant ? "" : "-halt-on-error ";
        return format is null
            ? $"-interaction=nonstopmode {halt}--no-shell-escape -output-directory {dir} {texPath}"
            : $"-interaction=nonstopmode {halt}--no-shell-escape \"-fmt={format}\" -output-directory {dir} {texPath}";
    }

    /// <summary>
    /// Can this .tex be given through the pipe? The engine started ahead does not read the first line for a
    /// <c>%&amp;</c> format line (-no-parse-first-line: reading it would take the pipe's first line), so a .tex
    /// that starts with one is compiled on demand.
    /// </summary>
    public static bool Fits(string engine, string latex) =>
        Engines.Contains(engine) && !latex.StartsWith("%&", StringComparison.Ordinal);

    private sealed class Waiting
    {
        public required string Dir { get; init; }
        public required Process Process { get; init; }
        public required DateTime Started { get; init; }
        public readonly StringBuilder Stdout = new();
        public readonly StringBuilder Stderr = new();
        public string Pipe => Path.Combine(Dir, "document.tex");
    }

    private readonly string _root;
    private readonly ConcurrentDictionary<Key, ConcurrentQueue<Waiting>> _waiting = new();
    private readonly ConcurrentDictionary<Key, DateTime> _used = new();
    private readonly ConcurrentDictionary<Key, int> _starting = new();
    private readonly Timer _sweep;
    private int _disposed;

    /// <summary>Counters for the log and the tests.</summary>
    public long Served, Missed, Failed;

    public ReadyEngines(string root)
    {
        _root = root;
        // Folders left by an earlier run of the API (its engines died with it: --die-with-parent).
        try
        {
            foreach (var d in Directory.EnumerateDirectories(root, DirPrefix + "*"))
                try { Directory.Delete(d, true); } catch { /* another process's, or gone */ }
        }
        catch { /* no temp directory listing: nothing to clean */ }
        _sweep = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>
    /// Run one pass with an engine started ahead, in <paramref name="workDir"/>'s files. Null when none was waiting
    /// for this key (one is started for the next pass) or it could not serve: the caller runs the pass as before.
    /// </summary>
    public async Task<(int ExitCode, string Stdout, string Stderr)?> TryRunPassAsync(
        string engine, string? format, bool tolerant, string workDir, string latex, int timeoutSeconds, CancellationToken ct = default)
    {
        if (!Fits(engine, latex) || Volatile.Read(ref _disposed) != 0) return null;
        var key = new Key(engine, format, tolerant);
        _used[key] = DateTime.UtcNow;
        var w = Take(key);
        Refill(key);
        if (w is null)
        {
            Interlocked.Increment(ref Missed);
            return null;
        }

        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(workDir))
            {
                var name = Path.GetFileName(entry);
                if (SandboxOwn(name)) continue;
                var target = Path.Combine(w.Dir, name);
                if (Directory.Exists(entry)) Directory.Move(entry, target);
                else File.Move(entry, target);
            }
            if (!string.IsNullOrEmpty(TexProcessRunner.RunAs) && Environment.UserName == "root")
                TexProcessRunner.MakeWritable(w.Dir);

            // The engine must be reading the pipe: one that died, or never got there, is not this document's error.
            var pipe = OpenPipe(w, ct);
            if (pipe is null) throw new IOException("the engine started ahead is not reading its input");
            var bytes = new UTF8Encoding(false).GetBytes(latex);
            var write = Task.Run(() =>
            {
                try
                {
                    using (pipe) pipe.Write(bytes, 0, bytes.Length);
                }
                catch (IOException) { /* the engine stopped reading (an error with -halt-on-error): its exit says so */ }
            });

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var either = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
            try
            {
                await w.Process.WaitForExitAsync(either.Token);
            }
            catch (OperationCanceledException)
            {
                Stop(w);
                if (ct.IsCancellationRequested) throw new OperationCanceledException("The caller cancelled the process.", ct);
                throw new TimeoutException($"Process timed out after {timeoutSeconds}s");
            }
            await Task.WhenAny(write, Task.Delay(1000));
            Interlocked.Increment(ref Served);
            return (w.Process.ExitCode, w.Stdout.ToString(), w.Stderr.ToString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // The engine started ahead failed, not the document: the files go back, the caller compiles on demand.
            Interlocked.Increment(ref Failed);
            Stop(w);
            return null;
        }
        finally
        {
            MoveBack(w.Dir, workDir);
            w.Process.Dispose();
            try { Directory.Delete(w.Dir, true); } catch { /* best effort */ }
        }
    }

    private const int O_WRONLY = 1, O_NONBLOCK = 0x800, F_GETFL = 3, F_SETFL = 4, ENXIO = 6;
    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fcntl(int fd, int cmd, int arg);

    /// <summary>
    /// The pipe, opened for writing once the engine has opened it for reading (it may still be loading its format:
    /// up to 10 s), or null if the engine exited first. Opened without blocking, so a dead engine can't hang it.
    /// </summary>
    private static FileStream? OpenPipe(Waiting w, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var fd = open(w.Pipe, O_WRONLY | O_NONBLOCK);
            if (fd >= 0)
            {
                fcntl(fd, F_SETFL, fcntl(fd, F_GETFL, 0) & ~O_NONBLOCK);
                return new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(fd, ownsHandle: true), FileAccess.Write, 1);
            }
            if (Marshal.GetLastWin32Error() != ENXIO || w.Process.HasExited || sw.Elapsed > TimeSpan.FromSeconds(10)
                || ct.IsCancellationRequested) return null;
            Thread.Sleep(5);
        }
    }

    /// <summary>The pipe and the folders the sandbox makes in the work directory itself stay where they are.</summary>
    private static bool SandboxOwn(string name) => name is "document.tex" or ".texmf-var" or ".texmf-config";

    /// <summary>Everything in the engine's folder goes back to the compile's: its files and what the pass wrote.</summary>
    private static void MoveBack(string from, string to)
    {
        if (!Directory.Exists(from)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            var name = Path.GetFileName(entry);
            if (SandboxOwn(name)) continue;
            var target = Path.Combine(to, name);
            try
            {
                if (Directory.Exists(entry))
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    Directory.Move(entry, target);
                }
                else File.Move(entry, target, overwrite: true);
            }
            catch { /* the compile reads what it finds, as after a pass on demand that wrote nothing */ }
        }
    }

    private Waiting? Take(Key key)
    {
        if (!_waiting.TryGetValue(key, out var q)) return null;
        while (q.TryDequeue(out var w))
        {
            if (Usable(w)) return w;
            Kill(w);
        }
        return null;
    }

    private bool Usable(Waiting w)
    {
        try
        {
            return !w.Process.HasExited && DateTime.UtcNow - w.Started < MaxAge && w.Started.Date == DateTime.UtcNow.Date;
        }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Start engines for <paramref name="key"/> until <see cref="PerKey"/> wait, in the background.</summary>
    private void Refill(Key key)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        DropOldestKeys(key);
        var q = _waiting.GetOrAdd(key, _ => new ConcurrentQueue<Waiting>());
        var need = PerKey - q.Count - _starting.GetValueOrDefault(key);
        for (var i = 0; i < need; i++)
        {
            _starting.AddOrUpdate(key, 1, (_, n) => n + 1);
            _ = Task.Run(() =>
            {
                try
                {
                    var w = Start(key);
                    if (w is not null)
                    {
                        if (Volatile.Read(ref _disposed) != 0 || !_used.ContainsKey(key)) Kill(w);
                        else q.Enqueue(w);
                    }
                }
                finally { _starting.AddOrUpdate(key, 0, (_, n) => Math.Max(0, n - 1)); }
            });
        }
    }

    private void DropOldestKeys(Key keep)
    {
        while (_used.Count > MaxKeys)
        {
            var oldest = _used.Where(kv => kv.Key != keep).OrderBy(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
            if (oldest is null) break;
            Drop(oldest);
        }
    }

    private void Drop(Key key)
    {
        _used.TryRemove(key, out _);
        if (_waiting.TryRemove(key, out var q))
            while (q.TryDequeue(out var w)) Kill(w);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo(string path, uint mode);

    private Waiting? Start(Key key)
    {
        var dir = Path.Combine(_root, DirPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var pipe = Path.Combine(dir, "document.tex");
            if (mkfifo(pipe, Convert.ToUInt32("600", 8)) != 0) throw new IOException($"mkfifo failed ({Marshal.GetLastWin32Error()})");
            var runAs = TexProcessRunner.RunAs;
            var isRoot = Environment.UserName == "root";
            if (!string.IsNullOrEmpty(runAs) && isRoot)
            {
                File.SetUnixFileMode(pipe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
                TexProcessRunner.MakeWritable(dir);
            }
            var sandbox = TexProcessRunner.Sandboxed && !(isRoot && !string.IsNullOrEmpty(runAs));
            var args = "-no-parse-first-line " + PassArguments(key.Format, key.Tolerant, dir, pipe);
            var process = new Process
            {
                StartInfo = TexProcessRunner.Build(key.Engine, args, dir, runAs, isRoot, sandbox, sandbox ? TexProcessRunner.SandboxReadOnly : null),
            };
            var w = new Waiting { Dir = dir, Process = process, Started = DateTime.UtcNow };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (w.Stdout) w.Stdout.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (w.Stderr) w.Stderr.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return w;
        }
        catch
        {
            Interlocked.Increment(ref Failed);
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
            return null;
        }
    }

    /// <summary>Stop the engine; its folder (and any compile files in it) stays.</summary>
    private static void Stop(Waiting w)
    {
        try { if (!w.Process.HasExited) w.Process.Kill(true); } catch { /* already gone */ }
        try { w.Process.WaitForExit(2000); } catch { /* not started */ }
    }

    /// <summary>Stop a waiting engine that holds no compile's files, and remove its folder.</summary>
    private static void Kill(Waiting w)
    {
        Stop(w);
        w.Process.Dispose();
        try { Directory.Delete(w.Dir, true); } catch { /* best effort */ }
    }

    /// <summary>Every 30 s: drop keys nobody used lately, replace engines that waited too long.</summary>
    internal void Sweep()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        foreach (var (key, used) in _used.ToArray())
        {
            if (DateTime.UtcNow - used > IdleAfter)
            {
                Drop(key);
                continue;
            }
            if (!_waiting.TryGetValue(key, out var q)) continue;
            var keep = new List<Waiting>();
            while (q.TryDequeue(out var w))
                if (Usable(w)) keep.Add(w);
                else Kill(w);
            foreach (var w in keep) q.Enqueue(w);
            Refill(key);
        }
    }

    /// <summary>How many engines wait, for the log and the tests.</summary>
    public int WaitingCount => _waiting.Values.Sum(q => q.Count);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _sweep.Dispose();
        foreach (var key in _waiting.Keys.ToList()) Drop(key);
    }
}
