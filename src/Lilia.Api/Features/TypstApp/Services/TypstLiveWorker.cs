using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>
/// The Typst worker of PoC 1 (12 Dec 2026, Lilia for Typst; design: lilia-docs/reports/2026-12-12-typst-architecture-v2.md,
/// "The Typst worker", phase 1). One warm <c>typst watch</c> per open document, in bubblewrap (<see cref="TypstSandbox"/>),
/// in <c>&lt;WorkRoot&gt;/&lt;docId&gt;/</c>, writing SVG pages to <c>out/{p}-{t}.svg</c> with <c>--diagnostic-format short</c>.
///
/// <para><b>A compile</b> (<see cref="RequestCompile"/>, after an edit is committed): the blocks are read back from Postgres,
/// joined into <c>main.typ</c> (<see cref="TypstJoinMap"/>), written atomically (a temporary file renamed over it, so
/// Typst never reads half a file), and the worker waits for the watch's status line (<see cref="TypstWatchOutput"/>).
/// Then the pages are read back and hashed, and each viewer gets the pages whose hash changed since the last
/// <c>TypstCompiled</c> it received. <c>compileMs</c> runs from the write to having the pages. Typst's watch waits
/// about 100 ms after a file changes before compiling (measured: "compiling" 102–145 ms after the write); that wait
/// is inside <c>compileMs</c>.</para>
///
/// <para><b>Page count.</b> The page name carries the count (<c>{t}</c>): when the count changes Typst writes every
/// page under the new names; when it doesn't, only the pages that changed. So the newest page file names the current
/// count, and files of other counts are stale and removed (a document that shrank would otherwise keep its old last
/// pages on disk).</para>
///
/// <para><b>Debounce.</b> One compile per document at a time; edits committed meanwhile set one pending compile
/// (never more), which runs when the current one ends and includes all of them.</para>
///
/// <para><b>Budget.</b> At most <see cref="MaxWarm"/> warm documents: starting another stops the least recently edited
/// one (killed by PID; it starts again on its next compile). A document's process stops
/// <see cref="IdleAfterLastViewer"/> after its last viewer leaves.</para>
/// </summary>
public sealed class TypstLiveWorker : IHostedService, IDisposable
{
    public const int MaxWarm = 4;
    public static readonly TimeSpan IdleAfterLastViewer = TimeSpan.FromMinutes(2);
    /// <summary>A diagnostics list is complete when nothing more came for this long (see <see cref="TypstWatchOutput"/>).</summary>
    public static readonly TimeSpan DiagnosticsQuiet = TimeSpan.FromMilliseconds(20);
    public static readonly TimeSpan CompileTimeout = TimeSpan.FromSeconds(30);

    private readonly TypstSandbox _sandbox;
    private readonly IServiceScopeFactory _scopes;
    private readonly IHubContext<TypstHub> _hub;
    private readonly ILogger<TypstLiveWorker> _logger;
    private readonly ConcurrentDictionary<Guid, LiveDoc> _docs = new();
    private readonly object _budget = new();
    private Timer? _sweep;

    public TypstLiveWorker(TypstSandbox sandbox, IServiceScopeFactory scopes, IHubContext<TypstHub> hub, ILogger<TypstLiveWorker> logger)
    {
        _sandbox = sandbox;
        _scopes = scopes;
        _hub = hub;
        _logger = logger;
    }

    /// <summary>For the tests and the logs: the documents with a running <c>typst watch</c>.</summary>
    public IReadOnlyList<(Guid DocId, int Pid)> Warm =>
        _docs.Values.Select(d => (d.DocId, d.Pid)).Where(x => x.Pid > 0).ToList();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sweep = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sweep?.Dispose();
        foreach (var d in _docs.Values) d.StopProcess("API stopping");
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _sweep?.Dispose();
        foreach (var d in _docs.Values) d.StopProcess("disposed");
    }

    /// <summary>
    /// A viewer joins: the document is compiled if it has no result yet, then this connection gets the whole result
    /// (every page) as a <c>TypstCompiled</c>; later compiles send it only the pages that changed.
    /// </summary>
    public async Task JoinAsync(Guid docId, string connectionId, CancellationToken ct = default)
    {
        LiveDoc doc;
        // A document the sweep has just taken out is not joined: a new one is made.
        while (!(doc = _docs.GetOrAdd(docId, id => new LiveDoc(this, id))).AddViewer(connectionId))
            _docs.TryRemove(new KeyValuePair<Guid, LiveDoc>(docId, doc));
        await doc.FirstResultAsync(ct);
        await doc.SendFullAsync(connectionId);
    }

    public void Leave(Guid docId, string connectionId)
    {
        if (_docs.TryGetValue(docId, out var doc)) doc.RemoveViewer(connectionId);
    }

    /// <summary>A connection closed: it leaves every document it viewed.</summary>
    public void LeaveAll(string connectionId)
    {
        foreach (var doc in _docs.Values) doc.RemoveViewer(connectionId);
    }

    /// <summary>
    /// Compile the document again (its blocks as committed). Does nothing for a document nobody has open. While a
    /// compile runs, this only marks one more as pending.
    /// </summary>
    public void RequestCompile(Guid docId, string? clientEditId, bool edited = false)
    {
        if (_docs.TryGetValue(docId, out var doc)) doc.Request(clientEditId, edited);
    }

    private void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var doc in _docs.Values)
        {
            if (doc.ViewerlessSince is { } since && now - since >= IdleAfterLastViewer && doc.TryRetire())
            {
                _docs.TryRemove(doc.DocId, out _);
                doc.StopProcess("no viewer for 2 minutes");
                doc.DeleteFolder();
            }
        }
    }

    /// <summary>Room for one more warm document: the least recently edited other one is stopped when the budget is full.</summary>
    private void MakeRoomFor(LiveDoc starting)
    {
        lock (_budget)
        {
            var warm = _docs.Values.Where(d => d != starting && d.Pid > 0).ToList();
            while (warm.Count >= MaxWarm)
            {
                var victim = warm.OrderBy(d => d.LastEditAt).First();
                _logger.LogInformation("[TypstApp] {Warm} documents warm: stopping {DocId} (least recently edited)", warm.Count, victim.DocId);
                victim.StopProcess("budget");
                warm.Remove(victim);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------------------

    private sealed record PageFile(int Index, string Path, DateTime Mtime, long Size, string Hash, string Svg);

    private sealed record Result(int PageCount, IReadOnlyList<PageFile> Pages, IReadOnlyList<TypstDiagnostic> Diagnostics);

    private static readonly Regex PageName = new(@"^(?<p>\d+)-(?<t>\d+)\.svg$", RegexOptions.Compiled);

    /// <summary>One open document: its folder, its <c>typst watch</c>, its last result and its viewers.</summary>
    private sealed class LiveDoc
    {
        private readonly TypstLiveWorker _w;
        public Guid DocId { get; }
        private readonly string _dir;
        private readonly string _out;

        private readonly object _gate = new();
        private readonly Dictionary<string, string[]?> _viewers = new(); // connection → hashes it was last sent (null: not yet)
        private bool _running, _pending, _retired;
        private string? _pendingEditId;
        private TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly SemaphoreSlim _send = new(1, 1);
        private Result _result = new(0, [], []);

        // The process and what it prints.
        private Process? _proc;
        private TaskCompletionSource<TypstWatchCompletion>? _awaiting;
        private long _lastLineTicks;
        private string? _written; // the main.typ the running watch last compiled
        private readonly Dictionary<int, PageFile> _pageCache = new();

        public DateTime LastEditAt { get; private set; } = DateTime.MinValue;
        public DateTime? ViewerlessSince { get; private set; }
        public int Pid { get { var p = _proc; try { return p is { HasExited: false } ? p.Id : 0; } catch { return 0; } } }

        public LiveDoc(TypstLiveWorker w, Guid docId)
        {
            _w = w;
            DocId = docId;
            _dir = Path.Combine(w._sandbox.WorkRoot, docId.ToString("N"));
            _out = Path.Combine(_dir, "out");
        }

        public bool AddViewer(string connectionId)
        {
            lock (_gate)
            {
                if (_retired) return false;
                _viewers.TryAdd(connectionId, null);
                ViewerlessSince = null;
                return true;
            }
        }

        public void RemoveViewer(string connectionId)
        {
            lock (_gate)
            {
                if (_viewers.Remove(connectionId) && _viewers.Count == 0) ViewerlessSince = DateTime.UtcNow;
            }
        }

        /// <summary>Taken out of the worker by the sweep: only while nobody views it and nothing runs.</summary>
        public bool TryRetire()
        {
            lock (_gate)
            {
                if (_viewers.Count > 0 || _running) return false;
                _retired = true;
                return true;
            }
        }

        public Task FirstResultAsync(CancellationToken ct)
        {
            Task first;
            lock (_gate) first = _first.Task;
            if (!first.IsCompleted) Request(null, edited: false);
            return first.WaitAsync(CompileTimeout + TimeSpan.FromSeconds(5), ct);
        }

        public void Request(string? clientEditId, bool edited)
        {
            lock (_gate)
            {
                if (_retired) return;
                if (edited) LastEditAt = DateTime.UtcNow;
                if (clientEditId is not null) _pendingEditId = clientEditId;
                if (_running)
                {
                    _pending = true; // one pending compile at most: it will include every edit committed until it starts
                    return;
                }
                _running = true;
            }
            _ = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            while (true)
            {
                string? editId;
                lock (_gate)
                {
                    editId = _pendingEditId;
                    _pendingEditId = null;
                    _pending = false;
                }
                try
                {
                    await CompileOnceAsync(editId);
                }
                catch (Exception ex)
                {
                    _w._logger.LogWarning(ex, "[TypstApp] compile of {DocId} failed", DocId);
                    _result = _result with { Diagnostics = [new TypstDiagnostic(null, 0, 0, "error", "The preview could not be made: " + ex.Message)] };
                    await BroadcastAsync(editId, 0);
                }
                finally
                {
                    lock (_gate) _first.TrySetResult();
                }
                lock (_gate)
                {
                    if (!_pending)
                    {
                        _running = false;
                        return;
                    }
                }
            }
        }

        private async Task CompileOnceAsync(string? editId)
        {
            (string Title, TypstJoinMap Map)? joined;
            using (var scope = _w._scopes.CreateScope())
                joined = await scope.ServiceProvider.GetRequiredService<TypstDocumentStore>().JoinAsync(DocId);
            if (joined is not { } j)
            {
                _result = new Result(0, [], [new TypstDiagnostic(null, 0, 0, "error", "This document no longer exists.")]);
                await BroadcastAsync(editId, 0);
                return;
            }
            var map = j.Map;
            var clock = Stopwatch.StartNew();
            TypstWatchCompletion? done = null;
            if (_proc is null || _proc.HasExited)
            {
                done = await StartProcessAsync(map.Text);
            }
            else if (!string.Equals(_written, map.Text, StringComparison.Ordinal))
            {
                var waiter = Arm();
                await WriteMainAsync(map.Text);
                done = await WaitAsync(waiter);
            }
            // else: the same text as compiled last (an edit that changed nothing, or a block re-saved): nothing to do.

            if (done is not null)
            {
                var pages = done.WrotePages ? ReadPages() : _result.Pages;
                _result = new Result(pages.Count, pages, TypstWatchOutput.Place(done.Diagnostics, map));
            }
            var ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            await BroadcastAsync(editId, ms);
        }

        // ---- the process ------------------------------------------------------------------------------------------

        private async Task<TypstWatchCompletion> StartProcessAsync(string text)
        {
            StopProcess(null);
            _w.MakeRoomFor(this);
            if (Directory.Exists(_out)) Directory.Delete(_out, recursive: true);
            Directory.CreateDirectory(_out);
            _pageCache.Clear();
            await WriteMainAsync(text);
            var psi = _w._sandbox.Build(_dir, [
                "watch", "--diagnostic-format", "short", "--no-serve", "--no-reload", "--root", _dir,
                "main.typ", "out/{p}-{t}.svg",
            ]);
            var waiter = Arm();
            var proc = await _w._sandbox.StartAsync(psi);
            _proc = proc;
            _w._logger.LogInformation("[TypstApp] typst watch for {DocId}: pid {Pid}", DocId, proc.Id);
            _ = ReadOutputAsync(proc, new TypstWatchOutput());
            _ = proc.StandardOutput.ReadToEndAsync();
            return await WaitAsync(waiter);
        }

        private TaskCompletionSource<TypstWatchCompletion> Arm()
        {
            var t = new TaskCompletionSource<TypstWatchCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _awaiting = t;
            return t;
        }

        private async Task<TypstWatchCompletion> WaitAsync(TaskCompletionSource<TypstWatchCompletion> waiter)
        {
            try
            {
                return await waiter.Task.WaitAsync(CompileTimeout);
            }
            catch (TimeoutException)
            {
                StopProcess("no answer in 30 s");
                return new TypstWatchCompletion(TypstWatchStatus.Errors,
                    [new TypstRawDiagnostic(null, 0, 0, "error", $"Typst did not finish within {CompileTimeout.TotalSeconds:0} s")]);
            }
        }

        private async Task WriteMainAsync(string text)
        {
            Directory.CreateDirectory(_dir);
            var tmp = Path.Combine(_dir, ".main.typ.tmp");
            await File.WriteAllTextAsync(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, Path.Combine(_dir, "main.typ"), overwrite: true);
            _written = text;
        }

        private async Task ReadOutputAsync(Process proc, TypstWatchOutput parser)
        {
            try
            {
                while (await proc.StandardError.ReadLineAsync() is { } line)
                {
                    Interlocked.Exchange(ref _lastLineTicks, Environment.TickCount64);
                    IReadOnlyList<TypstWatchCompletion> ended;
                    bool collecting;
                    lock (parser)
                    {
                        ended = parser.Feed(line);
                        collecting = parser.Collecting;
                    }
                    if (!ReferenceEquals(_proc, proc)) continue; // a process being stopped: its last words count for nothing
                    foreach (var e in ended) Complete(e);
                    if (collecting) _ = FlushWhenQuietAsync(proc, parser);
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
            // The process ended (stopped by us, or it died): whoever waits gets an answer now, not at the timeout.
            if (ReferenceEquals(_proc, proc))
                Complete(new TypstWatchCompletion(TypstWatchStatus.Errors, [new TypstRawDiagnostic(null, 0, 0, "error", "Typst stopped")]));
        }

        /// <summary>Diagnostics follow the status line with nothing to close them: the list is complete once quiet.</summary>
        private async Task FlushWhenQuietAsync(Process proc, TypstWatchOutput parser)
        {
            while (true)
            {
                await Task.Delay(DiagnosticsQuiet);
                var quietFor = Environment.TickCount64 - Interlocked.Read(ref _lastLineTicks);
                if (quietFor < DiagnosticsQuiet.TotalMilliseconds) continue;
                TypstWatchCompletion? done;
                lock (parser) done = parser.Flush();
                if (done is not null && ReferenceEquals(_proc, proc)) Complete(done);
                return;
            }
        }

        private void Complete(TypstWatchCompletion done)
        {
            TaskCompletionSource<TypstWatchCompletion>? waiter;
            lock (_gate)
            {
                waiter = _awaiting;
                _awaiting = null;
            }
            waiter?.TrySetResult(done); // a compile nobody waited for (none expected) is dropped
        }

        public void StopProcess(string? why)
        {
            var proc = _proc;
            _proc = null;
            _written = null;
            if (proc is null) return;
            try
            {
                if (!proc.HasExited)
                {
                    var pid = proc.Id;
                    proc.Kill(entireProcessTree: true); // by PID
                    if (why is not null) _w._logger.LogInformation("[TypstApp] typst watch for {DocId} (pid {Pid}) stopped: {Why}", DocId, pid, why);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            finally
            {
                proc.Dispose();
            }
            // A compile waiting on it (the budget stopped this document mid-compile) is answered now, not at the timeout.
            Complete(new TypstWatchCompletion(TypstWatchStatus.Errors,
                [new TypstRawDiagnostic(null, 0, 0, "error", "The preview was paused; it resumes with the next edit.")]));
        }

        public void DeleteFolder()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        // ---- pages ------------------------------------------------------------------------------------------------

        private IReadOnlyList<PageFile> ReadPages()
        {
            var files = new DirectoryInfo(_out).GetFiles("*.svg")
                .Select(f => (File: f, M: PageName.Match(f.Name)))
                .Where(x => x.M.Success)
                .Select(x => (x.File, P: int.Parse(x.M.Groups["p"].Value), T: int.Parse(x.M.Groups["t"].Value)))
                .ToList();
            if (files.Count == 0) return [];
            // The newest file names the current count; a count change rewrites every page under its new name.
            var count = files.MaxBy(f => f.File.LastWriteTimeUtc).T;
            foreach (var stale in files.Where(f => f.T != count))
                try { stale.File.Delete(); } catch { /* next time */ }
            var pages = new List<PageFile>(count);
            foreach (var f in files.Where(f => f.T == count).OrderBy(f => f.P))
            {
                var index = f.P - 1;
                if (_pageCache.TryGetValue(index, out var known) && known.Path == f.File.FullName
                    && known.Mtime == f.File.LastWriteTimeUtc && known.Size == f.File.Length)
                {
                    pages.Add(known);
                    continue;
                }
                var bytes = File.ReadAllBytes(f.File.FullName);
                var hash = Convert.ToHexString(SHA256.HashData(bytes))[..20].ToLowerInvariant();
                var page = new PageFile(index, f.File.FullName, f.File.LastWriteTimeUtc, f.File.Length, hash, Encoding.UTF8.GetString(bytes));
                _pageCache[index] = page;
                pages.Add(page);
            }
            foreach (var gone in _pageCache.Keys.Where(k => k >= count).ToList()) _pageCache.Remove(gone);
            return pages;
        }

        // ---- sending ----------------------------------------------------------------------------------------------

        /// <summary>Every viewer that has had its first full result gets what changed for it.</summary>
        private async Task BroadcastAsync(string? editId, double compileMs)
        {
            await _send.WaitAsync();
            try
            {
                var result = _result;
                List<(string Conn, string[]? Had)> viewers;
                lock (_gate) viewers = _viewers.Select(v => (v.Key, v.Value)).ToList();
                foreach (var (conn, had) in viewers)
                {
                    if (had is null) continue; // joining: SendFullAsync sends it everything
                    var changed = result.Pages.Where(p => p.Index >= had.Length || had[p.Index] != p.Hash).ToList();
                    await SendAsync(conn, result, changed, editId, compileMs);
                }
            }
            finally
            {
                _send.Release();
            }
        }

        public async Task SendFullAsync(string connectionId)
        {
            await _send.WaitAsync();
            try
            {
                lock (_gate)
                    if (!_viewers.ContainsKey(connectionId)) return; // left meanwhile
                await SendAsync(connectionId, _result, _result.Pages, null, 0);
            }
            finally
            {
                _send.Release();
            }
        }

        private async Task SendAsync(string conn, Result result, IReadOnlyList<PageFile> pages, string? editId, double compileMs)
        {
            lock (_gate)
                if (_viewers.ContainsKey(conn)) _viewers[conn] = result.Pages.Select(p => p.Hash).ToArray();
            var message = new TypstCompiled(DocId, editId, compileMs, result.PageCount,
                pages.Select(p => new TypstPage(p.Index, p.Hash, p.Svg)).ToList(), result.Diagnostics);
            try
            {
                await _w._hub.Clients.Client(conn).SendAsync(TypstHubEvents.Compiled, message);
            }
            catch (Exception ex)
            {
                _w._logger.LogDebug(ex, "[TypstApp] could not send to {Connection}", conn);
            }
        }
    }
}
