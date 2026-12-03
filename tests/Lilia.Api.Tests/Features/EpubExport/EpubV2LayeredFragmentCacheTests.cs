using System.Collections.Concurrent;
using FluentAssertions;
using Lilia.Api.Features.EpubExport;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB v2 fragment cache over Redis (piece 6, 3 Dec 2026): memory in front of the per-user store, the memory
/// cache's keys under the person's scope, 3 days, and a Redis that fails or hangs never fails or slows an export.
/// A fake store stands in for Redis; no database, no network.
/// </summary>
public class EpubV2LayeredFragmentCacheTests
{
    private sealed class FakeStore : IUserCacheStore
    {
        public readonly ConcurrentDictionary<string, (byte[] Value, TimeSpan Ttl)> Entries = new();
        public int Gets, Sets;
        public Exception? Fail;
        public bool Hang;

        private static string K(string scope, string kind, string key) => $"{scope}|{kind}|{key}";

        public Task<byte[]?> GetAsync(string scope, string kind, string key)
        {
            Interlocked.Increment(ref Gets);
            if (Hang) return new TaskCompletionSource<byte[]?>().Task;
            if (Fail is not null) return Task.FromException<byte[]?>(Fail);
            return Task.FromResult(Entries.TryGetValue(K(scope, kind, key), out var e) ? e.Value : null);
        }

        public Task SetAsync(string scope, string kind, string key, byte[] value, TimeSpan ttl)
        {
            Interlocked.Increment(ref Sets);
            if (Hang) return new TaskCompletionSource().Task;
            if (Fail is not null) return Task.FromException(Fail);
            Entries[K(scope, kind, key)] = (value, ttl);
            return Task.CompletedTask;
        }

        public Task<long> PurgeAsync(string scope) => Task.FromResult(0L);
    }

    private static EpubV2Fragment Fragment(string text = "<p>Hello</p>") => new(
        text, "<aside>note</aside>", ["mathml"], ["kept as LaTeX"], 2, "<section>", "</section>", true, 1, 0,
        [("element", "figure"), ("epub:type", "footnote")]);

    private const string Key = "epubv2:CONTEXT:paragraph:HASH";

    private static EpubV2LayeredFragmentCache Cache(FakeStore? store, string? owner = "user-1", Func<long>? clock = null) =>
        new(new EpubV2MemoryFragmentCache(), store, () => owner, NullLogger.Instance, clock);

    [Fact]
    public async Task A_fragment_outlives_the_process_under_the_owners_scope_for_three_days()
    {
        var store = new FakeStore();
        await Cache(store).SetAsync(Key, Fragment());

        var entry = store.Entries.Should().ContainSingle().Subject;
        entry.Key.Should().Be($"{CacheOwner.Scope("user-1")}|epub|{Key}", "the memory cache's key, under the person's scope");
        entry.Value.Ttl.Should().Be(TimeSpan.FromDays(3)).And.Be(UserCache.Ttl, "as long as the compile cache");

        // A new process (fresh memory): read back from Redis, every field kept, then from memory.
        var restarted = Cache(store);
        var back = await restarted.GetAsync(Key);
        back.Should().NotBeNull();
        back!.Xhtml.Should().Be("<p>Hello</p>");
        back.Notes.Should().Be("<aside>note</aside>");
        back.Properties.Should().Equal("mathml");
        back.Warnings.Should().Equal("kept as LaTeX");
        back.SectionLevel.Should().Be(2);
        back.SectionOpen.Should().Be("<section>");
        back.SectionClose.Should().Be("</section>");
        back.HasMath.Should().BeTrue();
        back.Images.Should().Be(1);
        back.Constructs.Should().Equal(("element", "figure"), ("epub:type", "footnote"));
        restarted.RedisHits.Should().Be(1);

        var gets = store.Gets;
        (await restarted.GetAsync(Key)).Should().NotBeNull();
        store.Gets.Should().Be(gets, "the second read is from memory");
    }

    [Fact]
    public async Task Another_person_does_not_read_the_fragment_from_Redis()
    {
        var store = new FakeStore();
        await Cache(store, "user-1").SetAsync(Key, Fragment());
        (await Cache(store, "user-2").GetAsync(Key)).Should().BeNull();
    }

    [Fact]
    public async Task Without_an_owner_or_without_Redis_it_is_memory_only()
    {
        var store = new FakeStore();
        var anonymous = Cache(store, owner: null);
        await anonymous.SetAsync(Key, Fragment());
        (await anonymous.GetAsync(Key)).Should().NotBeNull("memory still works");
        store.Sets.Should().Be(0);
        store.Gets.Should().Be(0);

        var noRedis = Cache(null);
        await noRedis.SetAsync(Key, Fragment());
        (await noRedis.GetAsync(Key)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_Redis_that_fails_is_a_miss_and_is_left_alone_for_a_while()
    {
        var now = 0L;
        var store = new FakeStore { Fail = new InvalidOperationException("No connection is active") };
        var cache = Cache(store, clock: () => now);

        (await cache.GetAsync(Key)).Should().BeNull("a failed read is a miss, never an error");
        await cache.SetAsync(Key, Fragment());   // no throw
        (await cache.GetAsync(Key)).Should().NotBeNull("the write still went to memory");
        store.Gets.Should().Be(1);
        store.Sets.Should().Be(0, "paused after the failed read");

        (await cache.GetAsync("other-key")).Should().BeNull();
        store.Gets.Should().Be(1, "within the pause, Redis isn't asked");

        now += (long)EpubV2LayeredFragmentCache.PauseAfterFailure.TotalMilliseconds + 1;
        store.Fail = null;
        (await cache.GetAsync("other-key")).Should().BeNull();
        store.Gets.Should().Be(2, "after the pause, Redis is asked again");
    }

    [Fact]
    public async Task A_Redis_that_hangs_costs_one_timeout_not_one_per_block()
    {
        var store = new FakeStore { Hang = true };
        var cache = Cache(store);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        (await cache.GetAsync(Key)).Should().BeNull();
        for (var i = 0; i < 50; i++) (await cache.GetAsync($"k{i}")).Should().BeNull();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        store.Gets.Should().Be(1);
    }

    [Fact]
    public async Task What_cannot_be_read_back_is_a_miss()
    {
        var store = new FakeStore();
        var scope = CacheOwner.Scope("user-1");
        await store.SetAsync(scope, "epub", Key, "not json"u8.ToArray(), TimeSpan.FromDays(3));
        await store.SetAsync(scope, "epub", "later-format", System.Text.Encoding.UTF8.GetBytes("""{"Format":99,"Xhtml":"x","Notes":""}"""), TimeSpan.FromDays(3));
        var cache = Cache(store);
        (await cache.GetAsync(Key)).Should().BeNull();
        (await cache.GetAsync("later-format")).Should().BeNull();
    }

    [Fact]
    public async Task A_very_large_fragment_stays_in_memory_only()
    {
        var store = new FakeStore();
        var cache = Cache(store);
        await cache.SetAsync(Key, Fragment(new string('x', EpubV2LayeredFragmentCache.MaxRedisCharacters + 1)));
        store.Sets.Should().Be(0);
        (await cache.GetAsync(Key)).Should().NotBeNull();
    }

    [Fact]
    public void It_is_registered_as_a_factory_so_nothing_is_made_at_start_up()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        EpubExportV2Registration.AddEpubExportV2(services);
        var descriptor = services.Single(d => d.ServiceType == typeof(IEpubV2FragmentCache));
        descriptor.Lifetime.Should().Be(ServiceLifetime.Singleton);
        descriptor.ImplementationFactory.Should().NotBeNull("made on the first export");
        using var sp = services.BuildServiceProvider();
        sp.GetRequiredService<IEpubV2FragmentCache>().Should().BeOfType<EpubV2LayeredFragmentCache>();
    }
}
