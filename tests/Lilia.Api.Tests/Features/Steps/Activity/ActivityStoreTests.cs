using FluentAssertions;
using Lilia.Api.Features.Steps.Activity;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Features.Steps.Activity;

/// <summary>
/// activity_events (14 Dec 2026): each action queued is written in one batch by the background writer, a database that
/// fails loses that batch with a warning and never throws, the next batch is written, a full queue drops and counts,
/// and the retention deletes only the rows older than its days. Against the test database.
/// </summary>
public class ActivityStoreTests : IntegrationTestBase
{
    public ActivityStoreTests(TestDatabaseFixture fixture) : base(fixture) { }

    private sealed class Warnings : ILogger<ActivityWriter>, ILogger<ActivityQueue>
    {
        public int Count;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Interlocked.Increment(ref Count);
        }
    }

    private static ActivityEvent Event(string userId, string action, Guid? doc = null, string? result = "ok") =>
        new(ActivityLog.Mcp, action, userId, "Claude", doc, result, 12);

    [Fact]
    public async Task The_writer_stores_the_queued_actions_in_one_batch_with_their_fields()
    {
        var user = $"actstore_{Guid.NewGuid():N}"[..30];
        var doc = Guid.NewGuid();
        var queue = new ActivityQueue(TimeProvider.System, NullLogger<ActivityQueue>.Instance);
        queue.Observe(Event(user, "initialize", result: null) with { ElapsedMs = null });
        queue.Observe(Event(user, "add_block", doc));
        queue.Observe(new ActivityEvent(ActivityLog.Web, "PUT /api/documents/{id}", user, null, doc, "200", 41));
        var writer = new ActivityWriter(queue, Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ActivityWriter>.Instance);

        (await writer.DrainAsync(TimeSpan.FromMilliseconds(200), default)).Should().Be(3, "one batch holds what was waiting");

        await using var db = CreateDbContext();
        var rows = await db.ActivityEvents.AsNoTracking().Where(e => e.UserId == user).OrderBy(e => e.Id).ToListAsync();
        rows.Select(r => (r.Source, r.Action, r.DocumentId, r.App, r.Result, r.ElapsedMs)).Should().Equal(
            ("mcp", "initialize", null, "Claude", null, null),
            ("mcp", "add_block", doc, "Claude", "ok", 12),
            ("web", "PUT /api/documents/{id}", doc, null, "200", 41));
        rows.Should().OnlyContain(r => r.At > DateTime.UtcNow.AddMinutes(-5) && r.At.Kind == DateTimeKind.Utc);
    }

    [Fact]
    public async Task A_database_that_fails_loses_that_batch_with_a_warning_and_the_next_batch_is_written()
    {
        var user = $"actfail_{Guid.NewGuid():N}"[..30];
        var warnings = new Warnings();
        var queue = new ActivityQueue(TimeProvider.System, NullLogger<ActivityQueue>.Instance);
        var broken = new ServiceCollection()
            .AddDbContext<LiliaDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2"))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        queue.Observe(Event(user, "get_outline"));
        var failing = new ActivityWriter(queue, broken, warnings);
        var written = () => failing.DrainAsync(TimeSpan.FromMilliseconds(100), default);
        (await written.Should().NotThrowAsync()).Subject.Should().Be(0);
        warnings.Count.Should().Be(1);

        queue.Observe(Event(user, "check_document"));
        var working = new ActivityWriter(queue, Fixture.Factory.Services.GetRequiredService<IServiceScopeFactory>(), warnings);
        (await working.DrainAsync(TimeSpan.FromMilliseconds(100), default)).Should().Be(1);
        await using var db = CreateDbContext();
        (await db.ActivityEvents.Where(e => e.UserId == user).Select(e => e.Action).ToListAsync()).Should().Equal("check_document");
    }

    [Fact]
    public void A_full_queue_drops_and_counts_and_warns_once_a_minute_at_most()
    {
        var warnings = new Warnings();
        var queue = new ActivityQueue(TimeProvider.System, warnings);
        for (var i = 0; i < ActivityQueue.Capacity + 25; i++) queue.Observe(Event("someone", "list_documents"));
        queue.Dropped.Should().Be(25);
        warnings.Count.Should().Be(1);
    }

    [Fact]
    public async Task Retention_deletes_only_the_rows_older_than_its_days()
    {
        var user = $"actkeep_{Guid.NewGuid():N}"[..30];
        var now = DateTime.UtcNow;
        await using (var db = CreateDbContext())
        {
            db.ActivityEvents.AddRange(
                new ActivityEntry { At = now.AddDays(-91), UserId = user, Source = "mcp", Action = "old" },
                new ActivityEntry { At = now.AddDays(-89), UserId = user, Source = "mcp", Action = "recent" },
                new ActivityEntry { At = now.AddMinutes(-1), UserId = user, Source = "web", Action = "today", Result = "200" });
            await db.SaveChangesAsync();
        }
        await using (var db = CreateDbContext())
        {
            (await ActivityRetention.RunAsync(db, now, ActivityRetention.DefaultDays)).Should().BeGreaterThanOrEqualTo(1);
            (await db.ActivityEvents.Where(e => e.UserId == user).OrderBy(e => e.At).Select(e => e.Action).ToListAsync())
                .Should().Equal("recent", "today");
        }
    }

    [Fact]
    public void The_retention_is_90_days_unless_set()
    {
        static Microsoft.Extensions.Configuration.IConfiguration Config(string? days) => new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(days is null ? [] : new Dictionary<string, string?> { [ActivityRetention.Setting] = days }).Build();
        ActivityRetention.DaysFrom(Config(null)).Should().Be(90);
        ActivityRetention.DaysFrom(Config("30")).Should().Be(30);
        ActivityRetention.DaysFrom(Config("0")).Should().Be(1, "never everything at once");
    }
}
