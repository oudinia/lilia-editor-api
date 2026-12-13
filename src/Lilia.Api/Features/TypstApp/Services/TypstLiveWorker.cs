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
/// <para><b>Budget</b> (13 Dec 2026, the audit's B3: one budget of 4 for the whole API, and idle open tabs kept their
/// compilers forever). At most <see cref="TypstLimits.MaxWarm"/> warm documents for the API and
/// <see cref="TypstLimits.MaxWarmPerUser"/> per person (the person whose join or edit started the compiler): starting
/// another stops that person's oldest one first, then the API's (killed by PID; it starts again on its next compile): an
/// idle one before one mid-compile, then the least recently active; a compiler being started counts already. A compiler
/// with no edit for <see cref="TypstLimits.IdleStop"/> stops even while a viewer is connected. A stopped document's
/// cached pages are dropped from the API's memory (the viewers keep theirs; the next edit or join compiles it again,
/// cold). A person has at most <see cref="TypstLimits.MaxOpenPerUser"/> documents open at once. A document is forgotten
/// <see cref="IdleAfterLastViewer"/> after its last viewer leaves.</para>
///
/// <para><b>Output</b> (the audit's B2). While a compile runs its <c>out/</c> folder is watched: a page file naming more
/// than <see cref="TypstLimits.MaxPages"/> pages, or more than <see cref="TypstLimits.MaxOutputMb"/> MB in the current
/// count's pages, stops
/// the watch and the document says "This document is over the Beta's limit of N pages"; no more than that many pages
/// are ever read into memory. A compile stopped by its memory cap (<see cref="TypstSandbox"/>) says "This document is
/// too large to preview".</para>
///
/// <para><b>Folders</b> (the audit's B7). At start-up the worker removes the document folders left in its own
/// <see cref="TypstSandbox.WorkRoot"/> (only folders named as it names them, written before this process started); a
/// document's folder is removed when its compiler stops. A compile whose folder went from under it (stopped meanwhile)
/// starts once more, cold, and never shows the error's text (a server path) to the person.</para>
/// </summary>
public sealed class TypstLiveWorker : IHostedService, IDisposable
{
    public static readonly TimeSpan IdleAfterLastViewer = TimeSpan.FromMinutes(2);
    /// <summary>How often a running compile's output is measured against the page and size limits.</summary>
    public static readonly TimeSpan OutputCheckEvery = TimeSpan.FromMilliseconds(100);
    /// <summary>A diagnostics list is complete when nothing more came for this long (see <see cref="TypstWatchOutput"/>).</summary>
    public static readonly TimeSpan DiagnosticsQuiet = TimeSpan.FromMilliseconds(20);
    public static readonly TimeSpan CompileTimeout = TimeSpan.FromSeconds(30);

    private readonly TypstSandbox _sandbox;
    private readonly IServiceScopeFactory _scopes;
    private readonly IHubContext<TypstHub> _hub;
    private readonly ILogger<TypstLiveWorker> _logger;
    private readonly ConcurrentDictionary<Guid, LiveDoc> _docs = new();
    private TypstLimits Limits => _sandbox.Limits;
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
        CleanWorkRoot();
        _sweep = new Timer(_ => Sweep(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
        return Task.CompletedTask;
    }

    /// <summary>The names this worker gives its folders: a document's id (32 hex digits) or a PDF's <c>once-&lt;id&gt;</c>.</summary>
    private static readonly Regex OwnFolder = new("^(?:once-)?[0-9a-f]{32}$", RegexOptions.Compiled);

    /// <summary>
    /// Removes the folders a previous run of this instance left in <see cref="TypstSandbox.WorkRoot"/>: only folders named
    /// as this worker names them, whatever else the root holds, and only those last written before
    /// <paramref name="olderThan"/> (by default this process's start: another worker of the same process, a test host,
    /// keeps its folders). Returns how many.
    /// </summary>
    internal int CleanWorkRoot(DateTime? olderThan = null)
    {
        var root = _sandbox.WorkRoot;
        var before = olderThan ?? Process.GetCurrentProcess().StartTime.ToUniversalTime();
        var removed = 0;
        try
        {
            if (!Directory.Exists(root)) return 0;
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!OwnFolder.IsMatch(Path.GetFileName(dir)) || Directory.GetLastWriteTimeUtc(dir) >= before) continue;
                try
                {
                    Directory.Delete(dir, recursive: true);
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (removed > 0) _logger.LogInformation("[TypstApp] removed {Count} folders left in {Root}", removed, root);
        return removed;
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
    public Task JoinAsync(Guid docId, string connectionId, CancellationToken ct = default) => JoinAsync(docId, connectionId, null, ct);

    /// <summary>
    /// The same, for the person <paramref name="userId"/>: a compiler this join starts counts in their budget.
    /// <para>A person (or, without one, a connection) has at most <see cref="TypstLimits.MaxOpenPerUser"/> documents open
    /// at once (13 Dec 2026, review of API #830: each open document keeps its pages in the API's memory): one more is
    /// refused with <see cref="TypstLimitException"/> (<see cref="TypstLimitCodes.OpenLimit"/>).</para>
    /// </summary>
    public async Task JoinAsync(Guid docId, string connectionId, string? userId, CancellationToken ct = default)
    {
        LiveDoc doc;
        lock (_budget)
        {
            var max = Limits.MaxOpenPerUser;
            var open = _docs.Values.Count(d => d.DocId != docId && d.IsViewedBy(connectionId, userId));
            if (open >= max) throw new TypstLimitException(new TypstLimitError(TypstLimitCodes.OpenLimit, Limits.OpenMessage, max));
            // A document the sweep has just taken out is not joined: a new one is made.
            while (!(doc = _docs.GetOrAdd(docId, id => new LiveDoc(this, id))).AddViewer(connectionId, userId))
                _docs.TryRemove(new KeyValuePair<Guid, LiveDoc>(docId, doc));
        }
        await doc.FirstResultAsync(userId, ct);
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
    /// <paramref name="message"/> as <paramref name="method"/> to every connection viewing the document (13 Dec 2026,
    /// review of #829: <c>TypstStructureChanged</c>): the document's group, the same connections <c>TypstCompiled</c>
    /// goes to. Nobody viewing: nothing sent. A failed send is logged, never thrown: the change is already committed.
    /// </summary>
    public async Task SendToViewersAsync(Guid docId, string method, object message)
    {
        if (!_docs.TryGetValue(docId, out var doc)) return;
        var viewers = doc.ViewerConnections();
        if (viewers.Count == 0) return;
        try
        {
            await _hub.Clients.Clients(viewers).SendAsync(method, message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[TypstApp] could not send {Method} for {DocId}", method, docId);
        }
    }

    /// <summary>For the tests: whether this connection views the document.</summary>
    internal bool IsViewing(Guid docId, string connectionId) =>
        _docs.TryGetValue(docId, out var doc) && doc.ViewerConnections().Contains(connectionId);

    /// <summary>
    /// Compile the document again (its blocks as committed). Does nothing for a document nobody has open. While a
    /// compile runs, this only marks one more as pending.
    /// </summary>
    public void RequestCompile(Guid docId, string? clientEditId, bool edited = false, string? userId = null)
    {
        if (_docs.TryGetValue(docId, out var doc)) doc.Request(clientEditId, edited, userId);
    }

    internal void Sweep() => Sweep(DateTime.UtcNow);

    /// <summary>
    /// Every 15 s: a document nobody has viewed for <see cref="IdleAfterLastViewer"/> is forgotten (its compiler stopped,
    /// its folder removed); a compiler with no edit for <see cref="TypstLimits.IdleStop"/> is stopped, viewers or not.
    /// </summary>
    internal void Sweep(DateTime now)
    {
        var idle = Limits.IdleStop;
        foreach (var doc in _docs.Values)
        {
            if (doc.ViewerlessSince is { } since && now - since >= IdleAfterLastViewer && doc.TryRetire())
            {
                _docs.TryRemove(doc.DocId, out _);
                doc.StopProcess("no viewer for 2 minutes");
                doc.DeleteFolder();
            }
            else if (doc.Pid > 0 && now - doc.LastActiveAt >= idle)
            {
                doc.TryIdleStop(now, idle);
            }
        }
    }

    /// <summary>
    /// Room for one more warm document, <paramref name="starting"/> (already reserved: a compiler being started counts
    /// before its process exists). When its person (<see cref="LiveDoc.StartedBy"/>) already has
    /// <see cref="TypstLimits.MaxWarmPerUser"/>, one of theirs is stopped; then, when the API has
    /// <see cref="TypstLimits.MaxWarm"/>, one of all. The one stopped is idle rather than mid-compile, then the least
    /// recently active; its cached pages are dropped (<see cref="LiveDoc.Cool"/>).
    /// </summary>
    private void MakeRoomFor(LiveDoc starting)
    {
        lock (_budget)
        {
            var warm = _docs.Values.Where(d => d != starting && d.IsWarm).ToList();
            static LiveDoc? Victim(IEnumerable<LiveDoc> from) =>
                from.Where(d => d.Pid > 0).OrderBy(d => d.Compiling).ThenBy(d => d.LastActiveAt).FirstOrDefault();
            if (starting.StartedBy is { } user)
            {
                var mine = warm.Where(d => d.StartedBy == user).ToList();
                while (mine.Count >= Limits.MaxWarmPerUser && Victim(mine) is { } victim)
                {
                    _logger.LogInformation("[TypstApp] {User} has {Warm} documents warm: stopping {DocId}", user, mine.Count, victim.DocId);
                    victim.Cool("the person's budget");
                    mine.Remove(victim);
                    warm.Remove(victim);
                }
            }
            while (warm.Count >= Limits.MaxWarm && Victim(warm) is { } victim)
            {
                _logger.LogInformation("[TypstApp] {Warm} documents warm: stopping {DocId}", warm.Count, victim.DocId);
                victim.Cool("budget");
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
        private readonly Dictionary<string, string> _viewerUsers = new(); // connection → its person, when known
        private bool _running, _pending, _retired;
        private string? _pendingEditId;
        private string? _requestedBy; // the person whose join or edit asked for the newest compile
        private TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly SemaphoreSlim _send = new(1, 1);
        private Result _result = new(0, [], []);

        // The process and what it prints.
        private Process? _proc;
        private string? _unit; // the running process's systemd scope (null: uncapped)
        private TaskCompletionSource<TypstWatchCompletion>? _awaiting;
        private long _lastLineTicks;
        private string? _written; // the main.typ the running watch last compiled
        private readonly Dictionary<int, PageFile> _pageCache = new();

        /// <summary>When its compiler last started or it was last edited (the budget's and the idle stop's clock).</summary>
        public DateTime LastActiveAt { get; private set; } = DateTime.MinValue;
        /// <summary>The person whose join or edit started the running compiler: whose budget it counts in.</summary>
        public string? StartedBy { get; private set; }
        public DateTime? ViewerlessSince { get; private set; }
        public int Pid { get { var p = _proc; try { return p is { HasExited: false } ? p.Id : 0; } catch { return 0; } } }
        /// <summary>A compiler is being started (counted in the budget before its process exists).</summary>
        private volatile bool _reserved;
        /// <summary>Counts in the budget: its compiler runs or is being started.</summary>
        public bool IsWarm => _reserved || Pid > 0;
        /// <summary>A compile is running (the budget prefers to stop an idle document).</summary>
        public bool Compiling { get { lock (_gate) return _running; } }

        /// <summary>Whether <paramref name="connectionId"/>, or the person <paramref name="userId"/>, has this document open.</summary>
        public bool IsViewedBy(string connectionId, string? userId)
        {
            lock (_gate)
                return _viewers.ContainsKey(connectionId) || (userId is not null && _viewerUsers.ContainsValue(userId));
        }

        public LiveDoc(TypstLiveWorker w, Guid docId)
        {
            _w = w;
            DocId = docId;
            _dir = Path.Combine(w._sandbox.WorkRoot, docId.ToString("N"));
            _out = Path.Combine(_dir, "out");
        }

        public bool AddViewer(string connectionId, string? userId)
        {
            lock (_gate)
            {
                if (_retired) return false;
                _viewers.TryAdd(connectionId, null);
                if (userId is not null) _viewerUsers[connectionId] = userId;
                ViewerlessSince = null;
                return true;
            }
        }

        public void RemoveViewer(string connectionId)
        {
            lock (_gate)
            {
                _viewerUsers.Remove(connectionId);
                if (_viewers.Remove(connectionId) && _viewers.Count == 0) ViewerlessSince = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Stops the compiler of a document nobody has edited for <paramref name="idle"/> (the sweep; checked again here,
        /// as an edit may have come since), unless a compile is running.
        /// </summary>
        public bool TryIdleStop(DateTime now, TimeSpan idle)
        {
            lock (_gate)
            {
                if (_running || _retired || now - LastActiveAt < idle) return false;
                Cool($"no edit for {idle.TotalMinutes:0.##} minutes");
                return true;
            }
        }

        /// <summary>
        /// Stops the compiler (idle, budget) and, unless a compile is running, drops the cached pages (13 Dec 2026, review
        /// of API #830: a stopped document kept up to MaxOutputMb of SVG in the API's memory). The viewers keep their
        /// pages; their next compile sends only what changed from what they hold, and a join waits for a fresh compile.
        /// </summary>
        public void Cool(string why)
        {
            lock (_gate)
            {
                StopProcess(why);
                if (_running) return; // its compile ends with a result of its own; the idle sweep cools it later
                _result = new Result(0, [], []);
                _pageCache.Clear();
                if (_first.Task.IsCompleted) _first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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

        /// <summary>
        /// The first result, compiled for this join if there is none yet; a document whose compiler was stopped (idle,
        /// budget, a limit) is compiled again for the join, cold (the joiner gets the last result at once meanwhile).
        /// </summary>
        public Task FirstResultAsync(string? userId, CancellationToken ct)
        {
            Task first;
            lock (_gate) first = _first.Task;
            if (!first.IsCompleted || Pid == 0) Request(null, edited: false, userId);
            return first.WaitAsync(CompileTimeout + TimeSpan.FromSeconds(5), ct);
        }

        public void Request(string? clientEditId, bool edited, string? userId = null)
        {
            lock (_gate)
            {
                if (_retired) return;
                if (edited) LastActiveAt = DateTime.UtcNow;
                if (userId is not null) _requestedBy = userId;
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
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Its folder went from under it (the budget or the idle stop removed it mid-compile): once more, cold.
                    _w._logger.LogInformation("[TypstApp] compile of {DocId} lost its folder ({Error}): starting again", DocId, ex.GetType().Name);
                    try
                    {
                        StopProcess(null);
                        await CompileOnceAsync(editId);
                    }
                    catch (Exception again)
                    {
                        await FailAsync(editId, again);
                    }
                }
                catch (Exception ex)
                {
                    await FailAsync(editId, ex);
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

        /// <summary>
        /// A compile that failed for a reason of the server's: logged in full, and the document says so in a sentence of
        /// its own (never the exception's text, which can hold a server path), or the cap's own message.
        /// </summary>
        private async Task FailAsync(string? editId, Exception ex)
        {
            _w._logger.LogWarning(ex, "[TypstApp] compile of {DocId} failed", DocId);
            var message = ex is TypstCapUnavailableException ? ex.Message : "The preview could not be made; it will try again with the next edit.";
            _result = _result with { Diagnostics = [new TypstDiagnostic(null, 0, 0, "error", message)] };
            await BroadcastAsync(editId, 0);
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
                var diagnostics = TypstWatchOutput.Place(done.Diagnostics, map);
                if (done.WrotePages && OverLimit() is { } over)
                {
                    // Finished between two checks of the guard: the same answer, and the pages are not read.
                    StopProcess(over);
                    _result = _result with { Diagnostics = [new TypstDiagnostic(null, 0, 0, "error", over)] };
                }
                else
                {
                    var pages = done.WrotePages ? ReadPages() : _result.Pages;
                    _result = new Result(pages.Count, pages, diagnostics);
                }
            }
            var ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            await BroadcastAsync(editId, ms);
        }

        // ---- the process ------------------------------------------------------------------------------------------

        private async Task<TypstWatchCompletion> StartProcessAsync(string text)
        {
            StopProcess(null);
            lock (_gate) StartedBy = _requestedBy ?? _viewerUsers.Values.FirstOrDefault();
            LastActiveAt = DateTime.UtcNow;
            _reserved = true;
            Process proc;
            string? unit;
            TaskCompletionSource<TypstWatchCompletion> waiter;
            try
            {
                _w.MakeRoomFor(this);
                if (Directory.Exists(_out)) Directory.Delete(_out, recursive: true);
                Directory.CreateDirectory(_out);
                _pageCache.Clear();
                await WriteMainAsync(text);
                unit = await _w._sandbox.NewScopeUnitAsync("watch");
                var psi = _w._sandbox.Build(_dir, [
                    "watch", "--jobs", _w.Limits.Jobs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--diagnostic-format", "short", "--no-serve", "--no-reload", "--root", _dir,
                    "main.typ", "out/{p}-{t}.svg",
                ], unit);
                waiter = Arm();
                proc = await _w._sandbox.StartAsync(psi);
                _proc = proc;
                _unit = unit;
            }
            finally
            {
                _reserved = false;
            }
            _w._logger.LogInformation("[TypstApp] typst watch for {DocId}: pid {Pid}{Scope}", DocId, proc.Id, unit is null ? " (uncapped)" : $" in {unit}");
            _ = ReadOutputAsync(proc, unit, new TypstWatchOutput());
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
            using var done = new CancellationTokenSource();
            _ = GuardOutputAsync(waiter, done.Token);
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
            finally
            {
                done.Cancel();
            }
        }

        /// <summary>
        /// While a compile runs: its pages are measured every <see cref="OutputCheckEvery"/>; past a limit the compile is
        /// answered with the limit's sentence and the watch is stopped (its folder removed with it).
        /// </summary>
        private async Task GuardOutputAsync(TaskCompletionSource<TypstWatchCompletion> waiter, CancellationToken ct)
        {
            try
            {
                while (!waiter.Task.IsCompleted)
                {
                    await Task.Delay(OutputCheckEvery, ct);
                    if (OverLimit() is not { } over) continue;
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_awaiting, waiter)) return; // the compile ended first: CompileOnceAsync measures again
                        _awaiting = null;
                    }
                    // Stopped before the compile is answered, so its next compile can't start a process this would stop.
                    StopProcess(over);
                    waiter.TrySetResult(new TypstWatchCompletion(TypstWatchStatus.Errors, [new TypstRawDiagnostic(null, 0, 0, "error", over)]));
                    return;
                }
            }
            catch (OperationCanceledException) { }
        }

        /// <summary>
        /// The limit the pages in <c>out/</c> are past, as the document says it, or null: a page file naming more than
        /// <see cref="TypstLimits.MaxPages"/> pages (Typst puts the count in every name), or more than
        /// <see cref="TypstLimits.MaxOutputMb"/> MB in the pages of the current count. Only the current count's (the newest
        /// file's): when the count changes Typst writes every page under the new names, and the old count's files stay
        /// until <see cref="ReadPages"/> removes them (review of API #830: counting them stopped a document over half the
        /// limit when a page was added).
        /// </summary>
        private string? OverLimit()
        {
            var limits = _w.Limits;
            var files = new List<(int T, DateTime Mtime, long Size)>();
            try
            {
                foreach (var f in new DirectoryInfo(_out).EnumerateFiles("*.svg"))
                {
                    var m = PageName.Match(f.Name);
                    if (!m.Success || !int.TryParse(m.Groups["t"].Value, out var t)) continue;
                    if (t > limits.MaxPages) return limits.PagesMessage;
                    try { files.Add((t, f.LastWriteTimeUtc, f.Length)); } catch (FileNotFoundException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (files.Count == 0) return null;
            var current = files.MaxBy(f => f.Mtime).T;
            return files.Where(f => f.T == current).Sum(f => f.Size) > limits.MaxOutputBytes ? limits.OutputMessage : null;
        }

        private async Task WriteMainAsync(string text)
        {
            Directory.CreateDirectory(_dir);
            var tmp = Path.Combine(_dir, ".main.typ.tmp");
            await File.WriteAllTextAsync(tmp, text, new UTF8Encoding(false));
            File.Move(tmp, Path.Combine(_dir, "main.typ"), overwrite: true);
            _written = text;
        }

        private async Task ReadOutputAsync(Process proc, string? unit, TypstWatchOutput parser)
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
            // The process ended (stopped by us, or it died): whoever waits gets an answer now, not at the timeout. Its
            // scope says whether it was the memory cap (a failed scope is reset either way, so none stays listed).
            var overMemory = await _w._sandbox.EndedOverMemoryAsync(unit);
            if (!ReferenceEquals(_proc, proc)) return;
            if (overMemory)
                _w._logger.LogWarning("[TypstApp] typst watch for {DocId} went over its {Mb} MB memory cap", DocId, _w.Limits.MemoryMaxMb);
            Complete(new TypstWatchCompletion(TypstWatchStatus.Errors,
                [new TypstRawDiagnostic(null, 0, 0, "error", overMemory ? _w.Limits.TooLargeMessage("preview") : "Typst stopped")]));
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

        /// <summary>
        /// Stops the compiler (by PID) and removes the document's folder (13 Dec 2026, B7: nothing is left behind; the
        /// next compile starts with a fresh folder). <paramref name="why"/> null: a restart, not logged.
        /// </summary>
        public void StopProcess(string? why)
        {
            var proc = _proc;
            _proc = null;
            _unit = null;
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
            if (why is not null) DeleteFolder();
        }

        public void DeleteFolder()
        {
            try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }

        // ---- pages ------------------------------------------------------------------------------------------------

        private IReadOnlyList<PageFile> ReadPages()
        {
            if (!Directory.Exists(_out)) return _result.Pages; // stopped meanwhile (the budget): its folder is gone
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
            // Never more than the Beta's pages or bytes in memory (the guard stops a compile past them first).
            var limits = _w.Limits;
            var budget = limits.MaxOutputBytes;
            var pages = new List<PageFile>(Math.Min(count, limits.MaxPages));
            foreach (var f in files.Where(f => f.T == count).OrderBy(f => f.P).Take(limits.MaxPages))
            {
                if ((budget -= f.File.Length) < 0) break;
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

        /// <summary>The connections viewing this document now.</summary>
        public IReadOnlyList<string> ViewerConnections()
        {
            lock (_gate) return _viewers.Keys.ToList();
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
