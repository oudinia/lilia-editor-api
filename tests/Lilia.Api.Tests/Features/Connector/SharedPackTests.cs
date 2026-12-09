using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Mcp;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// One pack for both (the owner, 9 Dec 2026): the connector also spends the Ask Lilia credit packs, a credit for a
/// credit, after the older operation packs. The balance is the operation-credit rows plus what is left of the Ask packs
/// not expired; a spend takes the operation credits first, then the Ask pack that expires first, and notes
/// <c>ask-packs:N</c> on its row; its refund gives those N back to the Ask packs, once.
/// </summary>
public class SharedPackTests : IntegrationTestBase, IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    public SharedPackTests(TestDatabaseFixture fixture) : base(fixture) { }
    public void Dispose() { foreach (var f in _factories) f.Dispose(); }

    private static string NewId(string what) => $"shared_{what}_{Guid.NewGuid():N}"[..36];
    private static OperationPacks Packs(Lilia.Infrastructure.Data.LiliaDbContext db) => new(db, NullLogger<OperationPacks>.Instance);

    private async Task GiveOperationsAsync(string userId, int credits)
    {
        await using var db = CreateDbContext();
        db.OperationCredits.Add(new OperationCredit { Id = Guid.NewGuid(), UserId = userId, Delta = credits, Reason = "adjustment", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> GiveAskPackAsync(string userId, int credits, DateTime expiresAt, int used = 0)
    {
        await using var db = CreateDbContext();
        var pack = new AskCreditPack
        {
            Id = Guid.NewGuid(), UserId = userId, Pack = AskCreditPack.Small, Credits = credits, Used = used,
            StripeSessionId = "cs_test_" + Guid.NewGuid().ToString("N"), CreatedAt = DateTime.UtcNow, ExpiresAt = expiresAt,
        };
        db.AskCreditPacks.Add(pack);
        await db.SaveChangesAsync();
        return pack.Id;
    }

    private async Task<int> UsedAsync(Guid packId)
    {
        await using var db = CreateDbContext();
        return await db.AskCreditPacks.AsNoTracking().Where(p => p.Id == packId).Select(p => p.Used).SingleAsync();
    }

    private async Task<int> BalanceAsync(string userId)
    {
        await using var db = CreateDbContext();
        return await Packs(db).BalanceAsync(userId);
    }

    [Fact]
    public async Task The_balance_counts_what_is_left_of_an_unexpired_ask_pack_and_ignores_an_expired_one()
    {
        var id = NewId("balance");
        await SeedUserAsync(id);
        await GiveOperationsAsync(id, 30);
        await GiveAskPackAsync(id, 250, DateTime.UtcNow.AddMonths(6), used: 40);
        await GiveAskPackAsync(id, 600, DateTime.UtcNow.AddDays(-1));

        (await BalanceAsync(id)).Should().Be(30 + 210, "the operation credits and the 210 left of the live Ask pack; the expired one counts for nothing");
        await using var db = CreateDbContext();
        (await Packs(db).OperationBalanceAsync(id)).Should().Be(30, "the operation rows alone");
    }

    [Fact]
    public async Task A_spend_takes_operation_credits_first_then_the_ask_pack_that_expires_first()
    {
        var id = NewId("spend");
        await SeedUserAsync(id);
        await GiveOperationsAsync(id, 30);
        var later = await GiveAskPackAsync(id, 250, DateTime.UtcNow.AddMonths(12));
        var first = await GiveAskPackAsync(id, 40, DateTime.UtcNow.AddMonths(1));

        Guid? spend;
        await using (var db = CreateDbContext())
            spend = await Packs(db).TrySpendAsync(id, "check_document", 80);

        spend.Should().NotBeNull();
        await using (var db = CreateDbContext())
        {
            var row = await db.OperationCredits.AsNoTracking().SingleAsync(c => c.Id == spend!.Value);
            row.Delta.Should().Be(-30, "the operation credits go first");
            row.Note.Should().Be("ask-packs:50", "the other 50 came from the Ask packs");
        }
        (await UsedAsync(first)).Should().Be(40, "the pack that expires first is used up first");
        (await UsedAsync(later)).Should().Be(10, "then the next one");
        (await BalanceAsync(id)).Should().Be(240);

        // More than everything left: nothing is spent.
        await using (var db = CreateDbContext())
            (await Packs(db).TrySpendAsync(id, "check_document", 241)).Should().BeNull();
        (await BalanceAsync(id)).Should().Be(240);
        (await UsedAsync(later)).Should().Be(10);
    }

    [Fact]
    public async Task A_refund_gives_the_ask_part_back_to_the_ask_packs_and_the_rest_as_a_refund_row_once()
    {
        var id = NewId("refund");
        await SeedUserAsync(id);
        await GiveOperationsAsync(id, 30);
        var later = await GiveAskPackAsync(id, 250, DateTime.UtcNow.AddMonths(12));
        var first = await GiveAskPackAsync(id, 40, DateTime.UtcNow.AddMonths(1));
        Guid spend;
        await using (var db = CreateDbContext())
            spend = (await Packs(db).TrySpendAsync(id, "export_document", 80))!.Value;
        (await BalanceAsync(id)).Should().Be(240);

        await using (var db = CreateDbContext())
            await Packs(db).RefundAsync(spend);

        await using (var db = CreateDbContext())
        {
            var refund = await db.OperationCredits.AsNoTracking().SingleAsync(c => c.RefundOf == spend);
            refund.Reason.Should().Be("refund");
            refund.Delta.Should().Be(30, "the operation part comes back as a refund row");
        }
        ((await UsedAsync(first)) + (await UsedAsync(later))).Should().Be(0, "the 50 from the Ask packs go back to them");
        (await BalanceAsync(id)).Should().Be(320);

        // A second refund of the same spend does nothing.
        await using (var db = CreateDbContext())
            await Packs(db).RefundAsync(spend);
        (await BalanceAsync(id)).Should().Be(320);
        await using (var db = CreateDbContext())
            (await db.OperationCredits.CountAsync(c => c.RefundOf == spend)).Should().Be(1);
        ((await UsedAsync(first)) + (await UsedAsync(later))).Should().Be(0, "nothing is given back twice");
    }

    [Fact]
    public async Task On_free_past_the_months_credits_a_connector_call_is_paid_from_an_ask_pack()
    {
        var id = NewId("connector");
        await SeedUserAsync(id);
        var pack = await GiveAskPackAsync(id, 250, DateTime.UtcNow.AddMonths(12));
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
        });
        _factories.Add(factory);
        using var scope = factory.Services.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "400"); // the month's 100 credits are used
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();

        var d = await allowance.DecideMonthlyAsync(id, "check_document", new Dictionary<string, JsonElement>(), default);

        d.Refusal.Should().BeNull("an Ask pack pays for it");
        d.PackUnits.Should().Be(40, "a check is 10 credits, 40 units, all from the pack");
        d.Spend.Should().NotBeNull();
        d.UsageNote.Should().StartWith("This action cost 10 credits, paid from the author's packs");
        (await UsedAsync(pack)).Should().Be(10);
        await using var db = CreateDbContext();
        var row = await db.OperationCredits.AsNoTracking().SingleAsync(c => c.Id == d.Spend!.Value);
        (row.Delta, row.Note).Should().Be((0, "ask-packs:10"));
        (await BalanceAsync(id)).Should().Be(240);
    }

    [Fact]
    public async Task The_settings_packs_row_shows_the_operation_credits_only_and_offers_none()
    {
        var id = NewId("row");
        await SeedUserAsync(id);
        await GiveOperationsAsync(id, 30);
        await GiveAskPackAsync(id, 250, DateTime.UtcNow.AddMonths(12));
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Stripe:SecretKey", "sk_test_placeholder");
            b.UseSetting("Stripe:OperationsPackPriceId", "price_test_pack");
        });
        _factories.Add(factory);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", id);
        client.DefaultRequestHeaders.Add("X-Test-Email", $"{id}@lilia.test");
        client.DefaultRequestHeaders.Add("X-Test-Name", id);

        var body = await client.GetFromJsonAsync<JsonElement>("/api/billing/packs");

        body.GetProperty("balance").GetInt32().Should().Be(30, "the Ask packs show in their own row");
        body.GetProperty("onSale").GetBoolean().Should().BeFalse("operation packs are no longer sold, even with a price configured");
        body.GetProperty("perPack").GetInt32().Should().Be(OperationPacks.PerPack);
    }
}
