using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Hubs;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// The Typst app's Beta limits (13 Dec 2026, the audit's B1, B2, B3, B5, B7 at f61311dd), without Typst: the settings'
/// defaults, the systemd scope's command line, the per-instance work folder and its clean-up, the PDF's page count, and
/// a block's size against the hub's message limit.
/// </summary>
public class TypstLimitsTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Fact]
    public void The_defaults_are_the_betas()
    {
        var l = new TypstLimits(Config());
        (l.MemoryMaxMb, l.CpuQuotaPercent, l.TasksMax, l.Jobs).Should().Be((512, 100, 64, 2));
        (l.MaxPages, l.MaxOutputMb, l.MaxOutputBytes).Should().Be((300, 20, 20L * 1024 * 1024));
        (l.MaxWarm, l.MaxWarmPerUser, l.IdleStop, l.MaxOpenPerUser).Should().Be((6, 2, TimeSpan.FromMinutes(10), 3));
        (l.MaxBlocksPerDocument, l.MaxDocumentChars, l.MaxDocumentsPerUser).Should().Be((2000, 1_000_000, 50));
        l.SliceMemoryMaxMb.Should().Be(3072);
        l.CapWanted.Should().BeTrue();
        l.CapRequired.Should().BeFalse();
        new TypstLimits(Config(("TypstApp:Cap", "required"))).Should().Match<TypstLimits>(r => r.CapWanted && r.CapRequired);
        l.PagesMessage.Should().Be("This document is over the Beta's limit of 300 pages.");
        l.TooLargeMessage("preview").Should().StartWith("This document is too large to preview");

        var set = new TypstLimits(Config(("TypstApp:MemoryMaxMb", "256"), ("TypstApp:IdleStopMinutes", "0.5"), ("TypstApp:Cap", "none"),
            ("TypstApp:TasksMax", "1")));
        set.MemoryMaxMb.Should().Be(256);
        set.IdleStop.Should().Be(TimeSpan.FromSeconds(30));
        set.CapWanted.Should().BeFalse();
        set.TasksMax.Should().Be(8, "clamped: bubblewrap and Typst need a few tasks");
    }

    [Fact]
    public void Typst_runs_inside_a_capped_scope_with_its_jobs_limited()
    {
        var sandbox = new TypstSandbox(Config(("TypstApp:Binary", "/opt/fake/typst"), ("TypstApp:Sandbox", "none")), NullLogger<TypstSandbox>.Instance);
        sandbox.ScopeArguments("lilia-typst-watch-x").Should().Equal(
            "--user", "--scope", "--quiet", "--unit=lilia-typst-watch-x", "--slice=lilia-typst-default.slice",
            "-p", "MemoryMax=512M", "-p", "MemorySwapMax=0", "-p", "CPUQuota=100%", "-p", "TasksMax=64", "--");
        sandbox.ScopeArguments("u", TimeSpan.FromSeconds(60)).Should().ContainInOrder("-p", "RuntimeMaxSec=90", "--");
        // One slice per instance: production's and the test copy's scopes are capped apart.
        new TypstSandbox(Config(("urls", "http://localhost:5041")), NullLogger<TypstSandbox>.Instance).SliceName.Should().Be("lilia-typst-5041.slice");

        var psi = sandbox.Build("/tmp/w", ["watch", "--jobs", "2", "main.typ"], "lilia-typst-watch-x");
        psi.FileName.Should().Be("systemd-run");
        psi.ArgumentList.Should().ContainInOrder("--unit=lilia-typst-watch-x", "--", "/opt/fake/typst", "watch", "--jobs", "2", "main.typ");
        psi.Environment["PATH"].Should().Be("/usr/bin:/bin");
        psi.Environment.Keys.Should().NotContain(k => k.Contains("Connection", StringComparison.OrdinalIgnoreCase), "no API settings reach Typst");

        var bare = sandbox.Build("/tmp/w", ["compile"]);
        bare.FileName.Should().Be("/opt/fake/typst", "no scope: Typst itself");

        // In bubblewrap, systemd-run's two variables are unset for Typst.
        TypstSandbox.SandboxArguments("/tmp/w", "/opt/fake/typst").Should()
            .ContainInOrder("--unsetenv", "XDG_RUNTIME_DIR", "--unsetenv", "DBUS_SESSION_BUS_ADDRESS", "--unshare-all");
    }

    [Fact]
    public void The_work_folder_is_the_instances_own()
    {
        static string Root(params (string, string)[] v) => new TypstSandbox(Config(v), NullLogger<TypstSandbox>.Instance).WorkRoot;
        Root(("TypstApp:WorkRoot", "/tmp/typst-prod")).Should().Be("/tmp/typst-prod");
        Root(("TypstApp:Instance", "test copy!")).Should().Be(Path.Combine(Path.GetTempPath(), "typst-testcopy"));
        Root(("urls", "http://localhost:5041")).Should().Be(Path.Combine(Path.GetTempPath(), "typst-5041"));
        Root(("urls", "http://localhost:5001;https://localhost:5002")).Should().Be(Path.Combine(Path.GetTempPath(), "typst-5001"));
        Root().Should().Be(Path.Combine(Path.GetTempPath(), "typst-default"));
    }

    [Fact]
    public void Start_up_removes_only_the_folders_the_worker_makes()
    {
        var root = Path.Combine(Path.GetTempPath(), "typst-limits-tests", Guid.NewGuid().ToString("N"));
        var doc = Directory.CreateDirectory(Path.Combine(root, Guid.NewGuid().ToString("N"), "out")).Parent!.FullName;
        var once = Directory.CreateDirectory(Path.Combine(root, $"once-{Guid.NewGuid():N}")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "keep-me")).FullName;
        File.WriteAllText(Path.Combine(doc, "main.typ"), "x");
        File.WriteAllText(Path.Combine(root, "note.txt"), "x");
        try
        {
            var sandbox = new TypstSandbox(Config(("TypstApp:WorkRoot", root)), NullLogger<TypstSandbox>.Instance);
            using var worker = new TypstLiveWorker(sandbox, null!, new NoHub(), NullLogger<TypstLiveWorker>.Instance);
            worker.CleanWorkRoot().Should().Be(0, "written after this process started: another worker's (a test host's), kept");
            worker.CleanWorkRoot(olderThan: DateTime.UtcNow.AddMinutes(1)).Should().Be(2);
            Directory.Exists(doc).Should().BeFalse();
            Directory.Exists(once).Should().BeFalse();
            Directory.Exists(other).Should().BeTrue();
            File.Exists(Path.Combine(root, "note.txt")).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void A_pdfs_pages_are_its_page_objects_not_the_outline()
    {
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7 1 0 obj <</Type/Pages/Count 3>> 2 0 obj <</Type/Page>> 3 0 obj <</Type /Page /Parent 1 0 R>> "
            + "4 0 obj <</Type/Page>> 5 0 obj <</Type/Outlines/Count 40>>");
        TypstSandbox.CountPdfPages(pdf).Should().Be(3);
        TypstSandbox.CountPdfPages("%PDF-"u8).Should().Be(0);
    }

    [Fact]
    public void A_block_at_its_limit_fits_in_one_hub_message()
    {
        TypstDocumentStore.SourceTooLong(new string('a', TypstDocumentStore.MaxSourceLength)).Should().BeFalse("200,000 ASCII characters are 195 KB");
        TypstDocumentStore.SourceTooLong(new string('a', TypstDocumentStore.MaxSourceLength + 1)).Should().BeTrue();
        TypstDocumentStore.SourceTooLong(new string('é', 100_000)).Should().BeFalse("200,000 bytes");
        TypstDocumentStore.SourceTooLong(new string('中', 70_000)).Should().BeTrue("210,000 bytes, over 200 KB");
        // The largest block, its JSON envelope and room for escapes fit in what the hub takes.
        (TypstDocumentStore.MaxSourceBytes + 16 * 1024).Should().BeLessThan(TypstHub.MaximumReceiveMessageSize);
    }

    private sealed class NoHub : IHubContext<TypstHub>
    {
        public IHubClients Clients => throw new NotSupportedException();
        public IGroupManager Groups => throw new NotSupportedException();
    }
}

/// <summary>
/// The PDF's one-off compile against the limits, with a stand-in for Typst (a script that writes what the test needs):
/// over the memory cap in a real systemd scope (when the user's systemd answers here), over the pages, over the size.
/// </summary>
public class TypstSandboxLimitsTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "typst-limits-tests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string FakeTypst(string python)
    {
        var path = Path.Combine(_dir, "fake-typst");
        File.WriteAllText(path, "#!/usr/bin/python3\nimport sys\nout = sys.argv[-1]\n" + python + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        return path;
    }

    private TypstSandbox Sandbox(string binary, params (string Key, string Value)[] more)
    {
        var values = new List<KeyValuePair<string, string?>>
        {
            new("TypstApp:Binary", binary), new("TypstApp:WorkRoot", Path.Combine(_dir, "work")),
            new("TypstApp:Sandbox", File.Exists("/usr/bin/bwrap") ? "bwrap" : "none"),
        };
        values.AddRange(more.Select(m => new KeyValuePair<string, string?>(m.Key, m.Value)));
        return new TypstSandbox(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), NullLogger<TypstSandbox>.Instance);
    }

    [Fact]
    public async Task Over_the_memory_cap_the_compile_is_stopped_and_says_the_document_is_too_large()
    {
        var sandbox = Sandbox(FakeTypst("b = b'x' * (300 * 1024 * 1024)\nopen(out, 'wb').write(b'%PDF-')"), ("TypstApp:MemoryMaxMb", "64"));
        if (!await sandbox.CapAvailableAsync())
            return; // no user systemd here (a container): the cap can't be shown, Typst runs uncapped and logs it
        var result = await sandbox.CompileOnceAsync("x", "pdf", TimeSpan.FromSeconds(60), CancellationToken.None);
        result.Output.Should().BeNull();
        result.Code.Should().Be(TypstLimitCodes.TooLarge);
        result.Failure.Should().Be("This document is too large to export: it needs more than the Beta's 64 MB of memory.");
        Directory.GetDirectories(Path.Combine(_dir, "work")).Should().BeEmpty("the one-off folder is removed");
    }

    [Fact]
    public async Task Within_the_cap_the_pdf_comes_through_the_scope()
    {
        var sandbox = Sandbox(FakeTypst("open(out, 'wb').write(b'%PDF-1.7 <</Type/Page>>')"));
        var result = await sandbox.CompileOnceAsync("x", "pdf", TimeSpan.FromSeconds(60), CancellationToken.None);
        result.Failure.Should().BeNull();
        Encoding.ASCII.GetString(result.Output!).Should().StartWith("%PDF-");
    }

    [Fact]
    public async Task With_the_cap_required_and_no_systemd_nothing_is_compiled()
    {
        var script = FakeTypst("open(out, 'wb').write(b'%PDF-1.7 <</Type/Page>>')");
        var required = Sandbox(script, ("TypstApp:Cap", "required"));
        required.SystemdAvailable = () => Task.FromResult(false);
        var refused = await required.CompileOnceAsync("x", "pdf", TimeSpan.FromSeconds(60), CancellationToken.None);
        refused.Output.Should().BeNull();
        refused.Code.Should().Be(TypstLimitCodes.CapUnavailable);
        refused.Failure.Should().Be(TypstLimits.CapUnavailableMessage);

        var auto = Sandbox(script);
        auto.SystemdAvailable = () => Task.FromResult(false);
        (await auto.CompileOnceAsync("x", "pdf", TimeSpan.FromSeconds(60), CancellationToken.None)).Output.Should().NotBeNull("auto: uncapped, with a warning");
    }

    [Fact]
    public async Task A_pdf_over_the_pages_or_the_size_is_refused()
    {
        var pages = Sandbox(FakeTypst("open(out, 'wb').write(b'%PDF-' + b' <</Type/Page>>' * 6)"), ("TypstApp:MaxPages", "5"), ("TypstApp:Cap", "none"));
        var tooMany = await pages.CompileOnceAsync("x", "pdf", TimeSpan.FromSeconds(60), CancellationToken.None);
        tooMany.Output.Should().BeNull();
        tooMany.Code.Should().Be(TypstLimitCodes.PageLimit);
        tooMany.Failure.Should().Be("This document is over the Beta's limit of 5 pages.");

        var big = Sandbox(FakeTypst("open(out, 'wb').write(b'%PDF-' + b'x' * (2 * 1024 * 1024))"), ("TypstApp:MaxOutputMb", "1"), ("TypstApp:Cap", "none"));
        var tooBig = await big.CompileOnceAsync("x", "pdf", TimeSpan.FromSeconds(60), CancellationToken.None);
        tooBig.Output.Should().BeNull();
        tooBig.Code.Should().Be(TypstLimitCodes.OutputLimit);
    }
}

/// <summary>
/// The live worker's limits with a stand-in for <c>typst watch</c> (a shell script: one page per <c>#pagebreak()</c>
/// plus one, written as Typst names them, then the status line; a big page for "BIG"): the page and size caps stop the
/// watch and say so on the document, the per-person and API budgets, the idle stop with a viewer connected, and the
/// folder removed with the compiler.
/// </summary>
public class TypstLiveWorkerLimitsTests : IntegrationTestBase, IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "typst-limits-tests", Guid.NewGuid().ToString("N"))).FullName;

    public TypstLiveWorkerLimitsTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private const string FakeWatch = """
        #!/bin/bash
        # A stand-in for `typst watch … main.typ out/{p}-{t}.svg`: a compile each time main.typ changes.
        last=""
        while true; do
          sum=$(cksum < main.typ 2>/dev/null)
          if [ -n "$sum" ] && [ "$sum" != "$last" ]; then
            last="$sum"
            n=$(( $(grep -o '#pagebreak()' main.typ | wc -l) + 1 ))
            echo "[00:00:00] compiling ..." >&2
            for ((i=1; i<=n; i++)); do
              if grep -q BIG main.typ; then head -c 2000000 /dev/zero | tr '\0' 'x' > "out/$i-$n.svg"
              elif grep -q MED main.typ; then { echo "<svg>$i/$n $sum"; head -c 400000 /dev/zero | tr '\0' 'x'; } > "out/$i-$n.svg"
              else echo "<svg>$i/$n $sum</svg>" > "out/$i-$n.svg"; fi
              if [ "$n" -gt 20 ]; then sleep 0.05; fi
            done
            echo "[00:00:00] compiled successfully in 1.00 ms" >&2
          fi
          sleep 0.03
        done
        """;

    private (TypstLiveWorker Worker, RecordingHub Hub, string Root) NewWorker(params (string Key, string Value)[] more) => NewWorker(null, more);

    private (TypstLiveWorker Worker, RecordingHub Hub, string Root) NewWorker(Action<TypstSandbox>? setUp, params (string Key, string Value)[] more)
    {
        var script = Path.Combine(_dir, "fake-typst");
        if (!File.Exists(script))
        {
            File.WriteAllText(script, FakeWatch.Replace("\r\n", "\n") + "\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var root = Path.Combine(_dir, "work-" + Guid.NewGuid().ToString("N")[..6]);
        var values = new Dictionary<string, string?>
        {
            ["TypstApp:Binary"] = script, ["TypstApp:Sandbox"] = "none", ["TypstApp:Cap"] = "none", ["TypstApp:WorkRoot"] = root,
        };
        foreach (var (key, value) in more) values[key] = value; // a test's own settings win
        var sandbox = new TypstSandbox(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), NullLogger<TypstSandbox>.Instance);
        setUp?.Invoke(sandbox);
        var hub = new RecordingHub();
        var worker = new TypstLiveWorker(sandbox, Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), hub, NullLogger<TypstLiveWorker>.Instance);
        return (worker, hub, root);
    }

    private async Task<(Guid Id, TypstBlockDto Para)> NewDocAsync(string user, string title)
    {
        using var scope = Fixture.Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
        var id = await store.CreateAsync(user, title, "0.15.1");
        return (id, (await store.GetAsync(id))!.Blocks[1]);
    }

    private async Task<int> EditAsync(Guid id, Guid block, int rev, string source, string user)
    {
        using var scope = Fixture.Factory.Services.CreateScope();
        var commit = await scope.ServiceProvider.GetRequiredService<TypstDocumentStore>().CommitEditAsync(id, block, rev, source, user);
        commit.Outcome.Should().Be(TypstCommitOutcome.Committed);
        return commit.Rev;
    }

    [Fact]
    public async Task Past_the_pages_or_the_size_the_watch_stops_and_the_document_says_so()
    {
        await SeedUserAsync("tl_pages");
        var (worker, hub, root) = NewWorker(("TypstApp:MaxPages", "5"), ("TypstApp:MaxOutputMb", "1"));
        using var _ = worker;
        var (id, para) = await NewDocAsync("tl_pages", "Pages");
        await worker.JoinAsync(id, "c1", "tl_pages");
        (await hub.NextAsync("c1")).PageCount.Should().Be(1);
        Directory.Exists(Path.Combine(root, id.ToString("N"))).Should().BeTrue();

        // 50 pages, written slowly: the guard sees "-50.svg" mid-compile and stops the watch.
        var rev = await EditAsync(id, para.Id, 1, string.Concat(Enumerable.Repeat("Page. #pagebreak()\n", 49)) + "Last.", "tl_pages");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        worker.RequestCompile(id, "e1", edited: true, "tl_pages");
        var over = await hub.NextAsync("c1");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "stopped by the guard, not at the 30 s timeout");
        over.ClientEditId.Should().Be("e1");
        over.Diagnostics.Should().ContainSingle().Which.Message.Should().Be("This document is over the Beta's limit of 5 pages.");
        over.Diagnostics[0].BlockId.Should().BeNull();
        over.PageCount.Should().Be(1, "the last good pages stay");
        over.Pages.Should().BeEmpty();
        worker.Warm.Should().BeEmpty("the watch was stopped");
        Directory.Exists(Path.Combine(root, id.ToString("N"))).Should().BeFalse("its folder goes with it");

        // Back within the limit: a fresh compiler, two pages.
        rev = await EditAsync(id, para.Id, rev, "One. #pagebreak()\nTwo.", "tl_pages");
        worker.RequestCompile(id, "e2", edited: true, "tl_pages");
        var two = await hub.NextAsync("c1");
        two.PageCount.Should().Be(2);
        two.Diagnostics.Should().BeEmpty();
        worker.Warm.Should().ContainSingle();

        // 2 MB of pages against a 1 MB limit.
        await EditAsync(id, para.Id, rev, "BIG", "tl_pages");
        worker.RequestCompile(id, "e3", edited: true, "tl_pages");
        var big = await hub.NextAsync("c1");
        big.Diagnostics.Should().ContainSingle().Which.Message.Should().Be("This document's pages are over the Beta's limit of 1 MB.");
        big.PageCount.Should().Be(2);
        worker.Warm.Should().BeEmpty();
    }

    /// <summary>
    /// Review of API #830: a page added rewrites every page under the new count's names while the old count's files are
    /// still there; only the current count's pages are measured (1 × 400 KB, then 2 × 400 KB, under 1 MB, was stopped).
    /// </summary>
    [Fact]
    public async Task Only_the_current_page_counts_files_are_measured()
    {
        await SeedUserAsync("tl_stale");
        var (worker, hub, _) = NewWorker(("TypstApp:MaxOutputMb", "1"));
        using var _w = worker;
        var (id, para) = await NewDocAsync("tl_stale", "Stale");
        await worker.JoinAsync(id, "c", "tl_stale");
        await hub.NextAsync("c");

        var rev = await EditAsync(id, para.Id, 1, "MED", "tl_stale");
        worker.RequestCompile(id, "one", edited: true, "tl_stale");
        var one = await hub.NextAsync("c");
        (one.PageCount, one.Diagnostics.Count).Should().Be((1, 0));

        rev = await EditAsync(id, para.Id, rev, "MED #pagebreak()\nMED", "tl_stale");
        worker.RequestCompile(id, "two", edited: true, "tl_stale");
        var two = await hub.NextAsync("c");
        two.Diagnostics.Should().BeEmpty("800 KB in the current pages; the old count's 400 KB page doesn't count");
        two.PageCount.Should().Be(2);
        worker.Warm.Should().ContainSingle();

        await EditAsync(id, para.Id, rev, "MED #pagebreak()\nMED #pagebreak()\nMED", "tl_stale");
        worker.RequestCompile(id, "three", edited: true, "tl_stale");
        var three = await hub.NextAsync("c");
        three.Diagnostics.Should().ContainSingle().Which.Message.Should().Be("This document's pages are over the Beta's limit of 1 MB.");
        three.PageCount.Should().Be(2);
    }

    [Fact]
    public async Task A_person_and_a_connection_have_at_most_their_documents_open()
    {
        await SeedUserAsync("tl_open");
        var (worker, hub, _) = NewWorker(("TypstApp:MaxOpenPerUser", "2"));
        using var _w = worker;
        var docs = new List<Guid>();
        for (var i = 0; i < 3; i++) docs.Add((await NewDocAsync("tl_open", $"O{i}")).Id);

        await worker.JoinAsync(docs[0], "tab-a", "tl_open");
        await worker.JoinAsync(docs[1], "tab-b", "tl_open");
        await worker.JoinAsync(docs[1], "tab-c", "tl_open"); // the same document again: not one more
        var third = () => worker.JoinAsync(docs[2], "tab-d", "tl_open");
        (await third.Should().ThrowAsync<TypstLimitException>()).Which.Error.Should().Be(
            new TypstLimitError(TypstLimitCodes.OpenLimit, "You have the Beta's limit of 2 Typst documents open: close one to open another.", 2));

        worker.Leave(docs[0], "tab-a");
        await worker.JoinAsync(docs[2], "tab-d", "tl_open");
        (await hub.NextAsync("tab-d")).PageCount.Should().Be(1);

        // Without a person, the connection is what counts.
        await worker.JoinAsync(docs[0], "anon", null);
        await worker.JoinAsync(docs[1], "anon", null);
        await worker.Awaiting(w => w.JoinAsync(docs[2], "anon", null)).Should().ThrowAsync<TypstLimitException>();
    }

    [Fact]
    public async Task With_the_cap_required_and_no_systemd_the_preview_says_so_and_runs_nothing()
    {
        await SeedUserAsync("tl_required");
        var (worker, hub, _) = NewWorker(s => s.SystemdAvailable = () => Task.FromResult(false), ("TypstApp:Cap", "required"));
        using var _w = worker;
        var (id, _) = await NewDocAsync("tl_required", "Required");
        await worker.JoinAsync(id, "c", "tl_required");
        var compiled = await hub.NextAsync("c");
        compiled.Diagnostics.Should().ContainSingle().Which.Message.Should().Be(TypstLimits.CapUnavailableMessage);
        compiled.PageCount.Should().Be(0);
        worker.Warm.Should().BeEmpty();
    }

    [Fact]
    public async Task A_person_keeps_at_most_their_share_of_warm_compilers_and_the_api_its_total()
    {
        await SeedUserAsync("tl_ann");
        await SeedUserAsync("tl_bob");
        var (worker, hub, _) = NewWorker(("TypstApp:MaxWarmPerUser", "2"), ("TypstApp:MaxWarm", "3"));
        using var _w = worker;
        var docs = new List<Guid>();
        for (var i = 0; i < 5; i++) docs.Add((await NewDocAsync(i < 3 ? "tl_ann" : "tl_bob", $"D{i}")).Id);

        async Task Join(int i, string user)
        {
            await worker.JoinAsync(docs[i], $"c{i}-{Guid.NewGuid():N}", user);
            await Task.Delay(20); // distinct start times: the budget stops the least recently active
        }
        IEnumerable<Guid> Warm() => worker.Warm.Select(w => w.DocId);

        await Join(0, "tl_ann");
        await Join(1, "tl_ann");
        Warm().Should().BeEquivalentTo([docs[0], docs[1]]);
        await Join(2, "tl_ann");
        Warm().Should().BeEquivalentTo([docs[1], docs[2]], "Ann's third stops her oldest, nobody else's");
        await Join(3, "tl_bob");
        Warm().Should().BeEquivalentTo([docs[1], docs[2], docs[3]], "Bob has his own share");
        await Join(4, "tl_bob");
        Warm().Should().BeEquivalentTo([docs[2], docs[3], docs[4]], "the API's total of 3: the oldest of all stops");

        // A stopped document's viewers still have its pages; joining it again starts it again, cold.
        await worker.JoinAsync(docs[0], "again", "tl_ann");
        (await hub.NextAsync("again")).PageCount.Should().Be(1);
        await WaitUntil(() => Warm().Contains(docs[0]));
        Warm().Should().BeEquivalentTo([docs[3], docs[4], docs[0]], "the API's oldest (Ann's D2) made room");
    }

    [Fact]
    public async Task A_compiler_with_no_edit_stops_even_with_a_viewer_and_the_next_edit_starts_it()
    {
        await SeedUserAsync("tl_idle");
        var (worker, hub, root) = NewWorker(("TypstApp:IdleStopMinutes", "10"));
        using var _ = worker;
        var (id, para) = await NewDocAsync("tl_idle", "Idle");
        await worker.JoinAsync(id, "viewer", "tl_idle");
        (await hub.NextAsync("viewer")).PageCount.Should().Be(1);
        worker.Warm.Should().ContainSingle();

        worker.Sweep(DateTime.UtcNow.AddMinutes(5));
        worker.Warm.Should().ContainSingle("5 minutes is within the 10");
        worker.Sweep(DateTime.UtcNow.AddMinutes(11));
        worker.Warm.Should().BeEmpty("10 minutes without an edit, viewer or not");
        Directory.Exists(Path.Combine(root, id.ToString("N"))).Should().BeFalse();

        // Its pages were dropped from the API's memory: a new viewer waits for a fresh compile (cold), and the viewer
        // already there is sent nothing it doesn't have.
        await worker.JoinAsync(id, "late", "tl_idle");
        var late = await hub.NextAsync("late");
        late.PageCount.Should().Be(1);
        late.Pages.Should().ContainSingle();
        worker.Warm.Should().ContainSingle();
        var same = await hub.NextAsync("viewer");
        (same.PageCount, same.Pages.Count).Should().Be((1, 0));
        worker.Sweep(DateTime.UtcNow.AddMinutes(11));
        worker.Warm.Should().BeEmpty();

        await EditAsync(id, para.Id, 1, "Now. #pagebreak()\nTwo pages.", "tl_idle");
        worker.RequestCompile(id, "e1", edited: true, "tl_idle");
        var after = await hub.NextAsync("viewer");
        after.ClientEditId.Should().Be("e1");
        after.PageCount.Should().Be(2);
        worker.Warm.Should().ContainSingle();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        condition().Should().BeTrue();
    }

    /// <summary>A hub context that records what each connection was sent.</summary>
    internal sealed class RecordingHub : IHubContext<TypstHub>
    {
        private readonly ConcurrentDictionary<string, System.Threading.Channels.Channel<TypstCompiled>> _sent = new();

        public RecordingHub() => Clients = new RecordingClients(this);

        internal System.Threading.Channels.Channel<TypstCompiled> Of(string conn) =>
            _sent.GetOrAdd(conn, _ => System.Threading.Channels.Channel.CreateUnbounded<TypstCompiled>());

        public async Task<TypstCompiled> NextAsync(string conn) =>
            await Of(conn).Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(40));

        public IHubClients Clients { get; }
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class RecordingClients(RecordingHub hub) : IHubClients
    {
        public IClientProxy Client(string connectionId) => new Proxy(hub, connectionId);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    private sealed class Proxy(RecordingHub hub, string conn) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            hub.Of(conn).Writer.TryWrite((TypstCompiled)args[0]!);
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// The content limits through the routes and the hub (13 Dec 2026, B3 and B5): documents per person, blocks and
/// characters per document, each with its code; and a 200,000-character block edited through <c>/hubs/typst</c> in one
/// message (SignalR's default would have refused it at 32 KB), spoken in SignalR's own JSON protocol over long polling.
/// </summary>
public class TypstContentLimitsApiTests : IntegrationTestBase
{
    public TypstContentLimitsApiTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private WebApplicationFactory<Program> On(params (string Key, string Value)[] settings) =>
        Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting(TypstAppSetting.Name, "true");
            // Its own work folder: hosts running side by side never share one.
            b.UseSetting("TypstApp:WorkRoot", Path.Combine(Path.GetTempPath(), "typst-limits-tests", "host-" + Guid.NewGuid().ToString("N")));
            foreach (var (key, value) in settings) b.UseSetting(key, value);
        });

    private static HttpClient As(WebApplicationFactory<Program> factory, string userId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        return client;
    }

    private static async Task<(string Code, long Limit)> LimitOf(HttpResponseMessage response)
    {
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetString().Should().NotBeNullOrEmpty();
        return (body.GetProperty("code").GetString()!, body.GetProperty("limit").GetInt64());
    }

    [Fact]
    public async Task Documents_blocks_and_characters_are_capped_with_their_codes()
    {
        await SeedUserAsync("tl_caps");
        await using var on = On(("TypstApp:MaxDocumentsPerUser", "2"), ("TypstApp:MaxBlocksPerDocument", "3"), ("TypstApp:MaxDocumentChars", "500"));
        using var client = As(on, "tl_caps");

        var first = await client.PostAsJsonAsync("/api/typst/documents", new { title = "One" });
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.PostAsJsonAsync("/api/typst/documents", new { title = "Two" })).StatusCode.Should().Be(HttpStatusCode.Created);
        var third = await client.PostAsJsonAsync("/api/typst/documents", new { title = "Three" });
        third.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await LimitOf(third)).Should().Be((TypstLimitCodes.DocumentLimit, 2L));

        var id = (await first.Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;
        // 500 characters at most: the starter blocks hold about 60.
        var tooLong = await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { source = new string('a', 480) });
        tooLong.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await LimitOf(tooLong)).Should().Be((TypstLimitCodes.DocumentTooLong, 500L));

        // Three blocks at most: the two starters and one more.
        (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { source = "Third." })).StatusCode.Should().Be(HttpStatusCode.OK);
        var fourth = await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { source = "Fourth." });
        fourth.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await LimitOf(fourth)).Should().Be((TypstLimitCodes.BlockLimit, 3L));

        await using var db = CreateDbContext();
        (await db.TypstBlocks.CountAsync(b => b.DocumentId == id)).Should().Be(3, "nothing refused was written");
    }

    [Fact]
    public async Task An_edit_that_does_not_lengthen_its_block_is_never_refused()
    {
        await SeedUserAsync("tl_shrink");
        await using var on = On(("TypstApp:MaxDocumentChars", "100"));
        using var scope = on.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
        var id = await store.CreateAsync("tl_shrink", "S", "0.15.1");
        var para = (await store.GetAsync(id))!.Blocks[1];
        // Over the limit already (written past the check, as a lowered limit would leave it).
        (await store.CommitEditAsync(id, para.Id, 1, new string('a', 150), "tl_shrink")).Outcome.Should().Be(TypstCommitOutcome.Committed);
        (await store.CheckEditAsync(id, para.Id, 140)).Should().BeNull("shorter: allowed, even over the limit");
        (await store.CheckEditAsync(id, para.Id, 150)).Should().BeNull("the same length");
        (await store.CheckEditAsync(id, para.Id, 151))!.Code.Should().Be(TypstLimitCodes.DocumentTooLong);
    }

    [Fact]
    public async Task A_block_over_200_KB_is_refused_with_its_code()
    {
        await SeedUserAsync("tl_block");
        await using var on = On();
        using var client = As(on, "tl_block");
        var id = (await (await client.PostAsJsonAsync("/api/typst/documents", new { title = "B" })).Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;
        var response = await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { source = new string('中', 70_000) });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await LimitOf(response)).Code.Should().Be(TypstLimitCodes.BlockTooLong);
    }

    [Fact]
    public async Task The_hub_takes_a_200_KB_block_in_one_message_and_applies_the_character_cap()
    {
        await SeedUserAsync("tl_hub");
        await using var on = On(("TypstApp:MaxDocumentChars", "250000"));
        on.Services.GetRequiredService<IOptions<HubOptions<TypstHub>>>().Value.MaximumReceiveMessageSize.Should().Be(256 * 1024);
        using var client = As(on, "tl_hub");
        var id = (await (await client.PostAsJsonAsync("/api/typst/documents", new { title = "Hub" })).Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;
        var blocks = (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!.Blocks;
        var (heading, para) = (blocks[0], blocks[1]);

        var hub = await HubSession.OpenAsync(client);
        var big = new string('a', TypstDocumentStore.MaxSourceLength);
        var ok = await hub.InvokeAsync("EditTypstBlock", id.ToString(), para.Id.ToString(), 1, big, "e1");
        ok.Closed.Should().BeFalse("a 200,000-character block fits in one message");
        ok.Error.Should().BeNull();
        ok.Events.Should().Contain(TypstHubEvents.EditAck);
        await using (var db = CreateDbContext())
            (await db.TypstBlocks.AsNoTracking().SingleAsync(b => b.Id == para.Id)).Source.Should().HaveLength(TypstDocumentStore.MaxSourceLength);

        // 200,000 + 60,000 characters: over the document's 250,000.
        var over = await hub.InvokeAsync("EditTypstBlock", id.ToString(), heading.Id.ToString(), 1, new string('b', 60_000), "e2");
        over.Error.Should().Contain(TypstLimitCodes.DocumentTooLong);
        await using (var db = CreateDbContext())
            (await db.TypstBlocks.AsNoTracking().SingleAsync(b => b.Id == heading.Id)).Rev.Should().Be(1, "nothing written");

        // A message over 256 KB closes the connection; nothing is written.
        var huge = await hub.InvokeAsync("EditTypstBlock", id.ToString(), heading.Id.ToString(), 1, new string('c', 300_000), "e3");
        huge.Closed.Should().BeTrue();
        await using (var db = CreateDbContext())
            (await db.TypstBlocks.AsNoTracking().SingleAsync(b => b.Id == heading.Id)).Rev.Should().Be(1);
    }

    /// <summary>SignalR's JSON hub protocol over long polling, by hand (the test project has no SignalR client).</summary>
    private sealed class HubSession
    {
        private const char Rs = '\u001e';
        private readonly HttpClient _client;
        private readonly string _url;
        private int _next;

        private HubSession(HttpClient client, string token)
        {
            _client = client;
            _url = $"/hubs/typst?id={Uri.EscapeDataString(token)}";
        }

        public static async Task<HubSession> OpenAsync(HttpClient client)
        {
            var negotiate = await client.PostAsync("/hubs/typst/negotiate?negotiateVersion=1", null);
            negotiate.StatusCode.Should().Be(HttpStatusCode.OK);
            var token = JsonDocument.Parse(await negotiate.Content.ReadAsStringAsync()).RootElement.GetProperty("connectionToken").GetString()!;
            var session = new HubSession(client, token);
            (await client.GetAsync(session._url)).StatusCode.Should().Be(HttpStatusCode.OK); // the first poll starts the transport
            (await client.PostAsync(session._url, new StringContent("{\"protocol\":\"json\",\"version\":1}" + Rs))).EnsureSuccessStatusCode();
            var handshake = await session.PollAsync();
            handshake.Should().ContainSingle().Which.Should().Be("{}", "the handshake is accepted");
            return session;
        }

        /// <summary>Messages of one poll; null when the connection is closed.</summary>
        private async Task<List<string>?> PollAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var response = await _client.GetAsync(_url, cts.Token);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            var text = await response.Content.ReadAsStringAsync(cts.Token);
            return text.Split(Rs, StringSplitOptions.RemoveEmptyEntries).ToList();
        }

        public sealed record Outcome(bool Closed, string? Error, List<string> Events);

        public async Task<Outcome> InvokeAsync(string target, params object[] args)
        {
            var id = (++_next).ToString();
            var message = JsonSerializer.Serialize(new { type = 1, invocationId = id, target, arguments = args }) + Rs;
            var post = await _client.PostAsync(_url, new StringContent(message, Encoding.UTF8, "text/plain"));
            var events = new List<string>();
            if (!post.IsSuccessStatusCode) return new Outcome(true, null, events);
            for (var i = 0; i < 10; i++)
            {
                if (await PollAsync() is not { } messages) return new Outcome(true, null, events);
                foreach (var m in messages)
                {
                    var root = JsonDocument.Parse(m).RootElement;
                    switch (root.GetProperty("type").GetInt32())
                    {
                        case 1:
                            events.Add(root.GetProperty("target").GetString()!);
                            break;
                        case 3 when root.GetProperty("invocationId").GetString() == id:
                            return new Outcome(false, root.TryGetProperty("error", out var e) ? e.GetString() : null, events);
                        case 7:
                            return new Outcome(true, root.TryGetProperty("error", out var c) ? c.GetString() : null, events);
                    }
                }
            }
            throw new TimeoutException("no completion");
        }
    }
}
