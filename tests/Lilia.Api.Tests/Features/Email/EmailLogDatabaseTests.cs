using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Services.Email;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.Email;

/// <summary>
/// The email log on a real database (3 Dec 2026): the API's gateway and background writer put a row in email_log for an
/// email, matched to the account by its address; the writer's batch; the retention purge; erasure.
/// </summary>
public class EmailLogDatabaseTests : IntegrationTestBase
{
    public EmailLogDatabaseTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static string NewUser(string tag) => $"mail-{tag}-{Guid.NewGuid():N}"[..30];

    private static EmailLogEntry Row(string to, DateTime at, string status = "sent") => new()
    {
        CreatedAt = at, ToAddress = to, Kind = "account", TemplateKey = "welcome", Subject = "Welcome to Lilia", Provider = "resend",
        Status = status, TriggeredBy = "system", Route = "resend", Attempts = 1,
    };

    [Fact]
    public async Task An_email_sent_through_the_api_s_gateway_is_written_and_matched_to_its_account()
    {
        var user = NewUser("gw");
        var address = $"{user}@lilia.test";
        await SeedUserAsync(user, address);

        var gateway = Fixture.Factory.Services.GetRequiredService<EmailGateway>();
        try
        {
            await gateway.SendAsync(new OutgoingEmail(address.ToUpperInvariant(), "Your Lilia export is ready", "<p>x</p>", "x", null, EmailKind.Account, TemplateKey: "export"));
        }
        catch (InvalidOperationException)
        {
            // The test host may have no provider configured: the email fails, and that is recorded too.
        }

        var until = DateTime.UtcNow.AddSeconds(15);
        List<EmailLogEntry> rows;
        do
        {
            await Task.Delay(250);
            await using var db = CreateDbContext();
            rows = await db.EmailLog.AsNoTracking().Where(e => e.UserId == user).ToListAsync();
        } while (rows.Count == 0 && DateTime.UtcNow < until);

        var row = rows.Should().ContainSingle().Subject;
        row.TemplateKey.Should().Be("export");
        row.Subject.Should().Be("Your Lilia export is ready");
        row.Status.Should().BeOneOf("sent", "failed");
    }

    [Fact]
    public async Task The_writer_matches_addresses_to_accounts_case_aside_and_leaves_unknown_ones_without()
    {
        var user = NewUser("match");
        await SeedUserAsync(user, $"{user}@Lilia.test");
        var stranger = $"nobody-{Guid.NewGuid():N}@example.org";

        await using (var db = CreateDbContext())
            (await EmailLogWriter.WriteAsync(db, [Row($"  {user.ToUpperInvariant()}@lilia.TEST ", DateTime.UtcNow), Row(stranger, DateTime.UtcNow)], default)).Should().Be(2);

        await using var check = CreateDbContext();
        (await check.EmailLog.CountAsync(e => e.UserId == user)).Should().Be(1);
        (await check.EmailLog.SingleAsync(e => e.ToAddress == stranger)).UserId.Should().BeNull();
    }

    [Fact]
    public async Task Retention_deletes_rows_older_than_the_setting_and_keeps_the_rest()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var now = DateTime.UtcNow;
        await using (var db = CreateDbContext())
        {
            db.EmailLog.AddRange(
                Row($"old-{tag}@example.org", now.AddDays(-181)),
                Row($"edge-{tag}@example.org", now.AddDays(-179)),
                Row($"new-{tag}@example.org", now.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        await using (var db = CreateDbContext())
            (await EmailLogRetention.RunAsync(db, now, EmailLogRetention.Days(new EmailLogSettings()))).Should().BeGreaterThanOrEqualTo(1);

        await using var check = CreateDbContext();
        var left = await check.EmailLog.Where(e => e.ToAddress.Contains(tag)).Select(e => e.ToAddress).ToListAsync();
        left.Should().BeEquivalentTo([$"edge-{tag}@example.org", $"new-{tag}@example.org"]);
        new EmailLogSettings().RetentionDays.Should().Be(180);
        EmailLogRetention.Days(new EmailLogSettings { RetentionDays = 0 }).Should().Be(EmailLogRetention.MinimumDays);
    }

    [Fact]
    public async Task Erasing_an_account_deletes_its_email_rows_and_its_address_s()
    {
        var user = NewUser("erase");
        var address = $"{user}@lilia.test";
        await SeedUserAsync(user, address);
        await using (var db = CreateDbContext())
        {
            var mine = Row(address, DateTime.UtcNow);
            mine.UserId = user;
            db.EmailLog.AddRange(mine, Row(address.ToUpperInvariant(), DateTime.UtcNow.AddDays(-2)));
            var u = await db.Users.FirstAsync(x => x.Id == user);
            u.DeletionRequestedAt = DateTime.UtcNow.AddDays(-31);
            await db.SaveChangesAsync();
        }
        using (var scope = Fixture.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AccountDeletionService>().EraseDueAsync(DateTime.UtcNow);

        // The two rows from before are gone. The erasure's own notice ("erased") is recorded after, with the address and
        // no account (the account's address is replaced first): the record that the person was told.
        await using var check = CreateDbContext();
        (await check.EmailLog.CountAsync(e => e.UserId == user)).Should().Be(0);
        (await check.EmailLog.CountAsync(e => e.ToAddress.ToLower() == address && e.TemplateKey == "welcome")).Should().Be(0);
    }
}
