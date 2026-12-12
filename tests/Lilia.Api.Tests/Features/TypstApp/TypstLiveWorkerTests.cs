using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Hubs;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// The Typst worker with the real Typst 0.15.1, in bubblewrap (12 Dec 2026, Lilia for Typst PoC 1): a viewer joins and
/// gets every page; an edit committed to Postgres is compiled and only the changed pages come back; an error lands on
/// its block with the line within the block; the page count follows the document; the PDF download compiles. Needs
/// Typst and bubblewrap: RequiresTeX (the nightly's set, not CI's).
/// </summary>
public class TypstLiveWorkerTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public TypstLiveWorkerTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task Join_edit_error_and_fix_with_the_real_typst()
    {
        await SeedUserAsync("typst_live");
        var root = Path.Combine(Path.GetTempPath(), "typst-poc-tests", Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("TypstApp:WorkRoot", root)]).Build();
        var sandbox = new TypstSandbox(config, NullLogger<TypstSandbox>.Instance);
        var hub = new RecordingHub();
        using var worker = new TypstLiveWorker(sandbox, Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), hub,
            NullLogger<TypstLiveWorker>.Instance);
        try
        {
            using var scope = Fixture.Factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
            var id = await store.CreateAsync("typst_live", "Live", "0.15.1");
            var blocks = (await store.GetAsync(id))!.Blocks;
            var para = blocks[1];

            // Join: every page, no diagnostics.
            await worker.JoinAsync(id, "conn-1");
            var joined = await hub.NextAsync("conn-1");
            joined.PageCount.Should().Be(1);
            joined.Pages.Should().ContainSingle().Which.Index.Should().Be(0);
            joined.Pages[0].Svg.Should().StartWith("<svg");
            joined.Diagnostics.Should().BeEmpty();
            joined.ClientEditId.Should().BeNull();
            worker.Warm.Should().ContainSingle(w => w.DocId == id && w.Pid > 0);

            // An error on the paragraph's second line: no pages (the last good ones stay), the error on its block.
            (await store.CommitEditAsync(id, para.Id, 1, "Fine line.\nBroken #let = 3 here.", "typst_live")).Rev.Should().Be(2);
            worker.RequestCompile(id, "edit-1", edited: true);
            var broken = await hub.NextAsync("conn-1");
            broken.ClientEditId.Should().Be("edit-1");
            broken.Pages.Should().BeEmpty();
            broken.PageCount.Should().Be(1);
            // Typst reports "expected pattern" at column 11 counting from 0, shown as 12, then "expected semicolon or line break": both on the block's line 2.
            broken.Diagnostics.Should().NotBeEmpty().And.OnlyContain(x => x.BlockId == para.Id && x.Line == 2 && x.Severity == "error");
            broken.Diagnostics[0].Message.Should().Be("expected pattern");
            broken.Diagnostics[0].Column.Should().Be(12);

            // Fixed, and two pages now: both pages come (the count changed), no diagnostics.
            (await store.CommitEditAsync(id, para.Id, 2, "Fine line.\n#pagebreak()\nPage two.", "typst_live")).Rev.Should().Be(3);
            worker.RequestCompile(id, "edit-2", edited: true);
            var two = await hub.NextAsync("conn-1");
            two.ClientEditId.Should().Be("edit-2");
            two.PageCount.Should().Be(2);
            two.Pages.Select(p => p.Index).Should().Equal(0, 1);
            two.Diagnostics.Should().BeEmpty();
            two.CompileMs.Should().BeGreaterThan(0);

            // A change on page two only: only page two comes back.
            (await store.CommitEditAsync(id, para.Id, 3, "Fine line.\n#pagebreak()\nPage two, changed.", "typst_live")).Rev.Should().Be(4);
            worker.RequestCompile(id, "edit-3", edited: true);
            var onlyTwo = await hub.NextAsync("conn-1");
            onlyTwo.PageCount.Should().Be(2);
            onlyTwo.Pages.Select(p => p.Index).Should().Equal(1);
            onlyTwo.Pages[0].Hash.Should().NotBe(two.Pages[1].Hash);

            // Back to one page: the count says so and the stale page file is gone.
            (await store.CommitEditAsync(id, para.Id, 4, "One page again.", "typst_live")).Rev.Should().Be(5);
            worker.RequestCompile(id, "edit-4", edited: true);
            var one = await hub.NextAsync("conn-1");
            one.PageCount.Should().Be(1);
            Directory.GetFiles(Path.Combine(root, id.ToString("N"), "out"), "*.svg").Should().ContainSingle();

            // A second viewer gets everything; the first doesn't hear about it.
            await worker.JoinAsync(id, "conn-2");
            (await hub.NextAsync("conn-2")).Pages.Should().HaveCount(1);
            hub.Pending("conn-1").Should().Be(0);

            // The PDF download: the same sandbox, a one-off compile.
            var joinedText = (await store.JoinAsync(id))!.Value.Map.Text;
            var pdf = await sandbox.CompileOnceAsync(joinedText, "pdf", TimeSpan.FromSeconds(60), CancellationToken.None);
            pdf.Output.Should().NotBeNull(pdf.Failure);
            System.Text.Encoding.ASCII.GetString(pdf.Output!, 0, 5).Should().Be("%PDF-");

            // No network in the sandbox: a package can't be downloaded.
            var package = await sandbox.CompileOnceAsync("#import \"@preview/cetz:0.3.4\"\n", "pdf", TimeSpan.FromSeconds(60), CancellationToken.None);
            package.Output.Should().BeNull();
            package.Diagnostics.Should().Contain(x => x.Message.Contains("package"));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Warm.Should().BeEmpty();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// Measured, not asserted (a shared server's timings vary): a 10-page document, ten one-word edits, the guarded
    /// commit and the compile each time. The numbers go to the test output for the PR.
    /// </summary>
    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task Ten_page_document_timings()
    {
        await SeedUserAsync("typst_timing");
        var root = Path.Combine(Path.GetTempPath(), "typst-poc-tests", Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("TypstApp:WorkRoot", root)]).Build();
        var sandbox = new TypstSandbox(config, NullLogger<TypstSandbox>.Instance);
        var hub = new RecordingHub();
        using var worker = new TypstLiveWorker(sandbox, Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), hub,
            NullLogger<TypstLiveWorker>.Instance);
        try
        {
            using var scope = Fixture.Factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
            var id = await store.CreateAsync("typst_timing", "Ten pages", "0.15.1");
            var lorem = string.Concat(Enumerable.Repeat("lorem ipsum dolor sit amet ", 25));
            var after = (await store.GetAsync(id))!.Blocks[^1].Id;
            var target = Guid.Empty;
            for (var s = 1; s <= 30; s++)
            {
                var h = await store.AddBlockAsync(id, after, "heading", $"= Section {s}", "typst_timing");
                var p = await store.AddBlockAsync(id, h!.Id, "paragraph", $"Paragraph {s} with $x^{s} + y$ and {lorem}", "typst_timing");
                var e = await store.AddBlockAsync(id, p!.Id, "equation", "$ sum_(i=1)^n i = n(n+1)/2 $", "typst_timing");
                after = e!.Id;
                if (s == 15) target = p.Id;
            }
            await worker.JoinAsync(id, "c");
            var first = await hub.NextAsync("c");
            _out.WriteLine($"pages: {first.PageCount}");
            first.PageCount.Should().BeGreaterThanOrEqualTo(8);

            var rev = 1;
            var commits = new List<double>();
            var compiles = new List<double>();
            var roundTrips = new List<double>();
            for (var i = 0; i < 10; i++)
            {
                var clock = Stopwatch.StartNew();
                var commit = await store.CommitEditAsync(id, target, rev, $"Paragraph 15 with $x^15 + y$ and word{i} {lorem}", "typst_timing");
                commit.Outcome.Should().Be(TypstCommitOutcome.Committed);
                rev = commit.Rev;
                worker.RequestCompile(id, $"e{i}", edited: true);
                var compiled = await hub.NextAsync("c");
                clock.Stop();
                commits.Add(commit.CommitMs);
                compiles.Add(compiled.CompileMs);
                roundTrips.Add(clock.Elapsed.TotalMilliseconds);
                _out.WriteLine($"edit {i}: commitMs {commit.CommitMs:0.0}, compileMs {compiled.CompileMs:0.0}, pages sent {compiled.Pages.Count}/{compiled.PageCount}, server total {clock.Elapsed.TotalMilliseconds:0.0} ms");
                await Task.Delay(150);
            }
            static string Med(List<double> xs) => xs.OrderBy(x => x).ElementAt(xs.Count / 2).ToString("0.0");
            _out.WriteLine($"median commitMs {Med(commits)}, compileMs {Med(compiles)}, server total {Med(roundTrips)} (min {compiles.Min():0.0}, max {compiles.Max():0.0})");
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>A hub context that records what each connection was sent.</summary>
    private sealed class RecordingHub : IHubContext<TypstHub>
    {
        private readonly ConcurrentDictionary<string, System.Threading.Channels.Channel<TypstCompiled>> _sent = new();

        public RecordingHub() => Clients = new RecordingClients(this);

        internal System.Threading.Channels.Channel<TypstCompiled> Of(string conn) =>
            _sent.GetOrAdd(conn, _ => System.Threading.Channels.Channel.CreateUnbounded<TypstCompiled>());

        public async Task<TypstCompiled> NextAsync(string conn) =>
            await Of(conn).Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(40));

        public int Pending(string conn) => Of(conn).Reader.Count;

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
            method.Should().Be(TypstHubEvents.Compiled);
            hub.Of(conn).Writer.TryWrite((TypstCompiled)args[0]!);
            return Task.CompletedTask;
        }
    }
}
