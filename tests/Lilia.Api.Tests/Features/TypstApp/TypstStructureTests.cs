using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using FluentAssertions;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// Adds, moves and deletes of Typst blocks against the test Postgres (13 Dec 2026, review of #829): run in parallel
/// they no longer give two blocks one key (the document's row is locked for each); a tie left from before is re-keyed
/// when met; 1,000 moves into one gap keep every key short; and every viewer of the document hears of each change
/// (<c>TypstStructureChanged</c> on <c>/hubs/typst</c>), a second tab included. Since 14 Dec 2026 (review of web #835)
/// the REST answers of add, move and delete carry the same <c>structureRev</c> and <c>order</c> as the event, and a move
/// that changed nothing answers the current ones.
/// </summary>
public class TypstStructureTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public TypstStructureTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private WebApplicationFactory<Program> On() =>
        Fixture.Factory.WithWebHostBuilder(b => b.UseSetting(TypstAppSetting.Name, "true"));

    private static HttpClient As(WebApplicationFactory<Program> factory, string userId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        return client;
    }

    /// <summary>A document with <paramref name="blocks"/> blocks (the two starters and more), made through the store.</summary>
    private async Task<(Guid Id, List<Guid> Blocks)> DocAsync(string userId, int blocks)
    {
        using var scope = Fixture.Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
        var id = await store.CreateAsync(userId, "Order", "0.15.1");
        var ids = (await store.GetAsync(id))!.Blocks.Select(b => b.Id).ToList();
        while (ids.Count < blocks)
            ids.Add((await store.AddBlockAsync(id, ids[^1], "paragraph", $"Block {ids.Count}.", userId))!.Id);
        return (id, ids);
    }

    /// <summary>The blocks as stored, in the store's order (key byte by byte, then id), with their keys.</summary>
    private async Task<List<(Guid Id, string Key)>> StoredAsync(Guid docId)
    {
        await using var db = CreateDbContext();
        var rows = await db.TypstBlocks.AsNoTracking().Where(b => b.DocumentId == docId).Select(b => new { b.Id, b.SortKey }).ToListAsync();
        var list = rows.Select(r => (r.Id, r.SortKey)).ToList();
        list.Sort((x, y) => string.CompareOrdinal(x.SortKey, y.SortKey) is var c and not 0 ? c : x.Id.CompareTo(y.Id));
        return list;
    }

    private async Task<int> StructureRevAsync(Guid docId)
    {
        await using var db = CreateDbContext();
        return await db.TypstDocuments.AsNoTracking().Where(t => t.DocumentId == docId).Select(t => t.StructureRev).SingleAsync();
    }

    /// <summary>An add's or a move's answer.</summary>
    private static async Task<TypstBlockPlaced> PlacedAsync(HttpResponseMessage r)
    {
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await r.Content.ReadFromJsonAsync<TypstBlockPlaced>(Json))!;
    }

    /// <summary>The answer's revision and order are the document's as stored.</summary>
    private async Task AnswerIsStoredAsync(Guid docId, int structureRev, IReadOnlyList<Guid> order)
    {
        structureRev.Should().Be(await StructureRevAsync(docId), "the answer's structureRev is the stored one");
        order.Should().Equal((await StoredAsync(docId)).Select(b => b.Id), "the answer's order is the stored one");
    }

    private static void DistinctAndShort(List<(Guid Id, string Key)> stored)
    {
        stored.Select(b => b.Key).Should().OnlyHaveUniqueItems("no two blocks share a key");
        stored.Should().OnlyContain(b => FractionalKey.IsValid(b.Key) && b.Key.Length <= TypstBlockOrder.MaxKeyLength);
    }

    // The review's repro: 11 parallel "move to top", then 10 more, gave 12 blocks with 6 distinct keys.
    [Fact]
    public async Task Parallel_moves_to_the_top_leave_every_key_distinct()
    {
        await SeedUserAsync("typst_par_mover");
        var (id, blocks) = await DocAsync("typst_par_mover", 12);
        var rev0 = await StructureRevAsync(id);
        await using var on = On();
        using var client = As(on, "typst_par_mover");
        var worker = on.Services.GetRequiredService<TypstLiveWorker>();
        await using var tab = await HubClient.ConnectAsync(on, "typst_par_mover");
        await tab.JoinAsync(worker, id);
        Task<HttpResponseMessage> Move(Guid block, Guid? after) =>
            client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{block}/move", new { afterBlockId = after });

        var first = await Task.WhenAll(blocks.Skip(1).Select(b => Move(b, null)));
        first.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);
        var second = await Task.WhenAll(blocks.Skip(2).Select(b => Move(b, null)));
        second.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK);

        var stored = await StoredAsync(id);
        stored.Should().HaveCount(12);
        DistinctAndShort(stored);
        // What the web reads is what the keys say.
        var listed = (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!;
        listed.Blocks.Select(b => b.Id).Should().Equal(stored.Select(b => b.Id));
        var revN = await StructureRevAsync(id);
        listed.StructureRev.Should().Be(revN);

        // 14 Dec 2026 (review of web #835): every answer is an event's twin. Each change answered its own revision with
        // the order it committed (the moved block on top); a move that found its block already on top answered the
        // revision and order it found. So the answers' revisions are the events', and each answer's order is its event's.
        var answers = new List<TypstBlockPlaced>();
        foreach (var r in first.Concat(second)) answers.Add(await PlacedAsync(r));
        var events = new Dictionary<int, TypstStructureChanged>();
        for (var i = rev0; i < revN; i++)
        {
            var e = await tab.NextStructureAsync();
            events[e.StructureRev] = e;
        }
        events.Keys.Should().BeEquivalentTo(Enumerable.Range(rev0 + 1, revN - rev0), "one event per revision");
        answers.Select(a => a.StructureRev).Distinct().Should().BeEquivalentTo(events.Keys, "each answer names an event's revision");
        foreach (var a in answers)
        {
            a.Order.Should().Equal(events[a.StructureRev].Order, $"the answer at revision {a.StructureRev} has its event's order");
            a.Order[0].Should().Be(a.Id, "a move to the top answers an order with the block on top");
        }
        var changed = answers.Where(a => events[a.StructureRev].BlockId == a.Id).ToList();
        changed.Select(a => a.StructureRev).Should().OnlyHaveUniqueItems().And.HaveCount(revN - rev0);
        var newest = answers.MaxBy(a => a.StructureRev)!;
        await AnswerIsStoredAsync(id, newest.StructureRev, newest.Order);
    }

    // Adds after one block, all at once: each is placed after the others committed, none is lost, the revision counts each.
    [Fact]
    public async Task Parallel_adds_moves_and_deletes_lose_nothing_and_count_every_change()
    {
        await SeedUserAsync("typst_par_mixed");
        var (id, blocks) = await DocAsync("typst_par_mixed", 8);
        var rev0 = await StructureRevAsync(id);

        // Separate scopes: each its own DbContext and its own Postgres connection, so they really race.
        async Task<TypstStructureChange?> Run(Func<TypstDocumentStore, Task> act)
        {
            using var scope = Fixture.Factory.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
            await act(store);
            // The REST answer's values (Structure) are the event's (LastStructureChange) for every change.
            store.Structure.Should().NotBeNull("every add, move and delete here succeeds");
            if (store.LastStructureChange is { } c)
            {
                store.Structure!.StructureRev.Should().Be(c.StructureRev);
                store.Structure.Order.Should().Equal(c.Order);
            }
            return store.LastStructureChange;
        }
        var adds = Enumerable.Range(0, 20).Select(i => Run(s => s.AddBlockAsync(id, blocks[0], "paragraph", $"Added {i}.", "typst_par_mixed")));
        var moves = blocks.Skip(4).Select(b => Run(s => s.MoveBlockAsync(id, b, blocks[1])));
        var deletes = new[] { blocks[2], blocks[3] }.Select(b => Run(s => s.DeleteBlockAsync(id, b)));
        var changes = await Task.WhenAll(adds.Concat(moves).Concat(deletes));

        var stored = await StoredAsync(id);
        stored.Should().HaveCount(8 + 20 - 2);
        DistinctAndShort(stored);
        var made = changes.Where(c => c is not null).ToList();
        made.Count(c => c!.Change == "added").Should().Be(20);
        made.Count(c => c!.Change == "deleted").Should().Be(2);
        (await StructureRevAsync(id)).Should().Be(rev0 + made.Count, "one revision per change, none lost to a race");
        made.Select(c => c!.StructureRev).Should().OnlyHaveUniqueItems();
        // The newest change's order is the document's order.
        made.MaxBy(c => c!.StructureRev)!.Order.Should().Equal(stored.Select(b => b.Id));
        // Every add went right after block 0: the 20 new blocks follow it, before block 1.
        var order = stored.Select(b => b.Id).ToList();
        order[0].Should().Be(blocks[0]);
        order.IndexOf(blocks[1]).Should().Be(21);
    }

    // A tie written before the lock existed: "C after A" lands between A and B, and the tied run gets new keys.
    [Fact]
    public async Task A_tie_from_before_is_rekeyed_when_met_and_the_move_lands_where_asked()
    {
        await SeedUserAsync("typst_tie");
        var (id, blocks) = await DocAsync("typst_tie", 5);
        await using (var db = CreateDbContext())
        {
            // Blocks 1, 2 and 3 given one key, as two inserts at once could before.
            var tied = await db.TypstBlocks.Where(b => b.DocumentId == id && (b.Id == blocks[1] || b.Id == blocks[2] || b.Id == blocks[3])).ToListAsync();
            foreach (var b in tied) b.SortKey = "k";
            await db.SaveChangesAsync();
        }
        var stored = await StoredAsync(id);
        var before = stored.Select(b => b.Id).ToList(); // the order the web shows
        var rev = await StructureRevAsync(id);

        await using var on = On();
        using var client = As(on, "typst_tie");
        Task<HttpResponseMessage> Move(Guid block, Guid? after) =>
            client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{block}/move", new { afterBlockId = after });

        // The no-op beside a tie: the second tied block "after" the first, where it is shown. Nothing written.
        var noop = await PlacedAsync(await Move(before[2], before[1]));
        (await StructureRevAsync(id)).Should().Be(rev);
        noop.StructureRev.Should().Be(rev, "a no-op answers the current revision, not bumped");
        noop.Order.Should().Equal(before, "a no-op answers the current order, the tie's display order included");
        (await StoredAsync(id)).Count(b => b.Key == "k").Should().Be(3, "a no-op writes no key");

        // C (the last block) after the first tied block: directly after it, before the other two.
        var c = before[4];
        var moved = await PlacedAsync(await Move(c, before[1]));
        var after = await StoredAsync(id);
        moved.StructureRev.Should().Be(rev + 1);
        await AnswerIsStoredAsync(id, moved.StructureRev, moved.Order);
        after.Select(b => b.Id).Should().Equal(before[0], before[1], c, before[2], before[3]);
        DistinctAndShort(after);
        (await StructureRevAsync(id)).Should().Be(rev + 1);
        after[0].Key.Should().Be(stored[0].Key, "the block before the run keeps its key");
    }

    // The review's second finding, through Postgres: moves into one gap re-key the document before a key passes 64.
    [Fact]
    public async Task A_thousand_moves_into_the_same_gap_keep_keys_short_and_the_order_right()
    {
        await SeedUserAsync("typst_gap");
        var (id, blocks) = await DocAsync("typst_gap", 4);
        using var scope = Fixture.Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
        var expected = new List<Guid>(blocks);
        var rekeys = 0;
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            var moving = expected[1];
            (await store.MoveBlockAsync(id, moving, null)).Should().NotBeNull();
            if (store.LastStructureChange!.Rekeyed) rekeys++;
            expected.Remove(moving);
            expected.Insert(0, moving);
        }
        _out.WriteLine($"1000 moves in {clock.ElapsedMilliseconds} ms, {rekeys} re-keys");
        var stored = await StoredAsync(id);
        stored.Select(b => b.Id).Should().Equal(expected);
        DistinctAndShort(stored);
        rekeys.Should().BeGreaterThan(0, "1,000 moves into one gap pass 64 characters without a re-key");
    }

    // ---- the hub ------------------------------------------------------------------------------------------------

    // The review's third finding: another open tab kept its old block list. Now every viewer gets TypstStructureChanged.
    [Fact]
    public async Task Every_viewer_hears_of_an_add_a_move_and_a_delete_and_another_document_s_viewer_does_not()
    {
        await SeedUserAsync("typst_tabs");
        await SeedUserAsync("typst_tabs_other");
        var (id, blocks) = await DocAsync("typst_tabs", 3);
        var (other, _) = await DocAsync("typst_tabs_other", 2);
        await using var on = On();
        using var client = As(on, "typst_tabs");
        var worker = on.Services.GetRequiredService<TypstLiveWorker>();

        await using var tab1 = await HubClient.ConnectAsync(on, "typst_tabs");
        await using var tab2 = await HubClient.ConnectAsync(on, "typst_tabs");
        await using var elsewhere = await HubClient.ConnectAsync(on, "typst_tabs_other");
        await tab1.JoinAsync(worker, id);
        await tab2.JoinAsync(worker, id);
        await elsewhere.JoinAsync(worker, other);
        var rev = (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!.StructureRev;

        // A move, from tab 1's REST call: both tabs hear it, with the whole order.
        var moveAnswer = await PlacedAsync(await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{blocks[2]}/move", new { afterBlockId = (Guid?)null }));
        await AnswerIsStoredAsync(id, moveAnswer.StructureRev, moveAnswer.Order);
        foreach (var tab in new[] { tab1, tab2 })
        {
            var moved = await tab.NextStructureAsync();
            moved.DocId.Should().Be(id);
            moved.Change.Should().Be("moved");
            moved.BlockId.Should().Be(blocks[2]);
            moved.StructureRev.Should().Be(rev + 1);
            moved.Order.Should().Equal(blocks[2], blocks[0], blocks[1]);
            moved.Block!.Id.Should().Be(blocks[2]);
            moved.Rekeyed.Should().BeFalse();
            // The answer is the event's twin (14 Dec 2026, review of web #835).
            moveAnswer.StructureRev.Should().Be(moved.StructureRev);
            moveAnswer.Order.Should().Equal(moved.Order);
            moveAnswer.Should().BeEquivalentTo(moved.Block!, o => o.ExcludingMissingMembers());
        }

        // A move to where the block already is: nothing to hear (the next event is the add's, one revision on).
        // Its answer: the current revision and order, nothing bumped.
        var noopAnswer = await PlacedAsync(await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{blocks[2]}/move", new { afterBlockId = (Guid?)null }));
        noopAnswer.StructureRev.Should().Be(rev + 1);
        noopAnswer.Order.Should().Equal(moveAnswer.Order);
        await AnswerIsStoredAsync(id, noopAnswer.StructureRev, noopAnswer.Order);

        // An add: the new block comes whole, so the other tab can show it without a reload.
        var added = await PlacedAsync(await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks",
            new { afterBlockId = blocks[0], kind = "equation", source = "$ e^(i pi) + 1 = 0 $" }));
        await AnswerIsStoredAsync(id, added.StructureRev, added.Order);
        var heardAdd = await tab2.NextStructureAsync();
        heardAdd.Change.Should().Be("added");
        heardAdd.StructureRev.Should().Be(rev + 2);
        added.Should().BeEquivalentTo(heardAdd.Block!, o => o.ExcludingMissingMembers());
        heardAdd.Order.Should().Equal(blocks[2], blocks[0], added.Id, blocks[1]);
        added.StructureRev.Should().Be(heardAdd.StructureRev);
        added.Order.Should().Equal(heardAdd.Order);

        // A delete: no block, the order without it.
        var deleteResponse = await client.DeleteAsync($"/api/typst/documents/{id}/blocks/{blocks[0]}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var deleted = (await deleteResponse.Content.ReadFromJsonAsync<TypstBlockDeleted>(Json))!;
        await AnswerIsStoredAsync(id, deleted.StructureRev, deleted.Order);
        var heardDelete = await tab2.NextStructureAsync();
        heardDelete.Change.Should().Be("deleted");
        heardDelete.BlockId.Should().Be(blocks[0]);
        heardDelete.Block.Should().BeNull();
        heardDelete.StructureRev.Should().Be(rev + 3);
        heardDelete.Order.Should().Equal(blocks[2], added.Id, blocks[1]);
        deleted.StructureRev.Should().Be(heardDelete.StructureRev);
        deleted.Order.Should().Equal(heardDelete.Order);

        // Tab 1 heard the same three, in order.
        (await tab1.NextStructureAsync()).StructureRev.Should().Be(rev + 2);
        (await tab1.NextStructureAsync()).StructureRev.Should().Be(rev + 3);

        // The other document's viewer heard nothing; a tab that left hears nothing more.
        elsewhere.StructureCount.Should().Be(0);
        await tab2.InvokeAsync("LeaveTypstDocument", id.ToString());
        for (var i = 0; i < 250 && worker.IsViewing(id, tab2.ConnectionId); i++) await Task.Delay(20);
        worker.IsViewing(id, tab2.ConnectionId).Should().BeFalse();
        (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{blocks[1]}/move", new { afterBlockId = (Guid?)null }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await tab1.NextStructureAsync()).StructureRev.Should().Be(rev + 4);
        await Task.Delay(300);
        tab2.StructureCount.Should().Be(0);
    }

    /// <summary>
    /// A bare SignalR client (JSON protocol over the test server's WebSocket): enough to join a document and hear
    /// <c>TypstStructureChanged</c>, without adding the SignalR client package to the tests.
    /// </summary>
    private sealed class HubClient : IAsyncDisposable
    {
        private const char End = '\u001e';
        private readonly WebSocket _ws;
        private readonly Channel<TypstStructureChanged> _structure = Channel.CreateUnbounded<TypstStructureChanged>();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _reader;
        private int _invocation;

        public string ConnectionId { get; }

        private HubClient(WebSocket ws, string connectionId)
        {
            _ws = ws;
            ConnectionId = connectionId;
            _reader = Task.Run(ReadAsync);
        }

        public static async Task<HubClient> ConnectAsync(WebApplicationFactory<Program> factory, string userId)
        {
            using var http = As(factory, userId);
            var negotiate = await http.PostAsync("/hubs/typst/negotiate?negotiateVersion=1", null);
            negotiate.StatusCode.Should().Be(HttpStatusCode.OK);
            var n = JsonDocument.Parse(await negotiate.Content.ReadAsStringAsync()).RootElement;
            var token = n.GetProperty("connectionToken").GetString()!;
            var wsClient = factory.Server.CreateWebSocketClient();
            wsClient.ConfigureRequest = r => r.Headers["X-Test-UserId"] = userId;
            var ws = await wsClient.ConnectAsync(new Uri($"ws://localhost/hubs/typst?id={Uri.EscapeDataString(token)}"), CancellationToken.None);
            await SendRawAsync(ws, "{\"protocol\":\"json\",\"version\":1}");
            var client = new HubClient(ws, n.GetProperty("connectionId").GetString()!);
            await client._handshake.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return client;
        }

        private readonly TaskCompletionSource _handshake = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Joins the document and waits until the worker counts this connection as a viewer (not for the first compile).</summary>
        public async Task JoinAsync(TypstLiveWorker worker, Guid docId)
        {
            await InvokeAsync("JoinTypstDocument", docId.ToString());
            var until = DateTime.UtcNow.AddSeconds(15);
            while (!worker.IsViewing(docId, ConnectionId))
            {
                DateTime.UtcNow.Should().BeBefore(until, "the join reaches the worker");
                await Task.Delay(20);
            }
        }

        public Task InvokeAsync(string target, params object[] args) =>
            SendRawAsync(_ws, JsonSerializer.Serialize(new { type = 1, target, arguments = args, invocationId = $"{++_invocation}" }));

        public async Task<TypstStructureChanged> NextStructureAsync() =>
            await _structure.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

        public int StructureCount => _structure.Reader.Count;

        private static Task SendRawAsync(WebSocket ws, string message) =>
            ws.SendAsync(Encoding.UTF8.GetBytes(message + End), WebSocketMessageType.Text, true, CancellationToken.None);

        private async Task ReadAsync()
        {
            var buffer = new byte[64 * 1024];
            var text = new StringBuilder();
            try
            {
                while (!_stop.IsCancellationRequested && _ws.State == WebSocketState.Open)
                {
                    var r = await _ws.ReceiveAsync(buffer, _stop.Token);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    text.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                    int at;
                    while ((at = text.ToString().IndexOf(End)) >= 0)
                    {
                        var message = text.ToString(0, at);
                        text.Remove(0, at + 1);
                        Handle(message);
                    }
                }
            }
            catch (Exception) when (_stop.IsCancellationRequested) { }
            catch (WebSocketException) { }
        }

        private void Handle(string message)
        {
            var m = JsonDocument.Parse(message).RootElement;
            if (!m.TryGetProperty("type", out var type))
            {
                _handshake.TrySetResult(); // "{}": the handshake's answer
                return;
            }
            if (type.GetInt32() == 1 && m.GetProperty("target").GetString() == TypstHubEvents.StructureChanged)
                _structure.Writer.TryWrite(m.GetProperty("arguments")[0].Deserialize<TypstStructureChanged>(Json)!);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch { }
            try { await _reader.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            _ws.Dispose();
        }
    }
}
