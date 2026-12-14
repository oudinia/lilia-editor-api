using System.Collections;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Hubs;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Api.Hubs;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// Who may join and edit through the hubs (13 Dec 2026, the Typst beta audit B4 and B8). <c>/hubs/typst</c>'s methods are
/// called as SignalR calls them (the hub with its caller's context): a stranger, a read-only collaborator, a LaTeX
/// document's id and a trashed document are refused; the owner and an editor edit. The connection itself (the
/// negotiation and the transport's requests, through the middleware) is refused to a session that has not passed
/// two-step, and to a closed or suspended account, on <c>/hubs/typst</c> and <c>/hubs/document</c>; a session that passed
/// on <c>/api</c> through a trusted device (whose cookie never reaches /hubs) is let in until the device is forgotten.
/// No join here succeeds: a successful join starts the real Typst (TypstLiveWorkerTests).
/// </summary>
public class TypstHubRightsTests : IntegrationTestBase
{
    public TypstHubRightsTests(TestDatabaseFixture fixture) : base(fixture) { }

    private const string Owner = "typst_hub_owner";
    private const string Editor = "typst_hub_editor";
    private const string Viewer = "typst_hub_viewer";
    private const string Stranger = "typst_hub_stranger";

    private static readonly IConfiguration On =
        new ConfigurationBuilder().AddInMemoryCollection([new(TypstAppSetting.Name, "true")]).Build();

    // ---- the hub's own checks ------------------------------------------------------------------------------------

    private sealed class Caller(string userId) : HubCallerContext
    {
        public override string ConnectionId { get; } = Guid.NewGuid().ToString("N");
        public override string? UserIdentifier => userId;
        public override ClaimsPrincipal? User { get; } =
            new(new ClaimsIdentity([new Claim("sub", userId), new Claim(ClaimTypes.NameIdentifier, userId)], "Test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    /// <summary>The hub as SignalR builds it for one call by <paramref name="userId"/>; <paramref name="sent"/> collects what it sends back.</summary>
    private TypstHub HubFor(IServiceScope scope, string userId, List<(string Method, object?[] Args)> sent)
    {
        var caller = new Mock<ISingleClientProxy>();
        caller.Setup(c => c.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((m, a, _) => sent.Add((m, a)))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubCallerClients>();
        clients.Setup(c => c.Caller).Returns(caller.Object);
        return new TypstHub(scope.ServiceProvider.GetRequiredService<TypstDocumentStore>(),
            Fixture.Factory.Services.GetRequiredService<TypstLiveWorker>(), On, NullLogger<TypstHub>.Instance)
        {
            Context = new Caller(userId),
            Clients = clients.Object,
        };
    }

    private async Task ShareAsync(Guid docId, string userId, string roleName, params string[] permissions)
    {
        await using var db = CreateDbContext();
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == roleName)
            ?? db.Roles.Add(new Role { Id = Guid.NewGuid(), Name = roleName, Permissions = permissions.ToList() }).Entity;
        db.DocumentCollaborators.Add(new DocumentCollaborator
        {
            Id = Guid.NewGuid(), DocumentId = docId, UserId = userId, RoleId = role.Id, InvitedBy = Owner, CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private async Task<(Guid Doc, TypstBlockDto Block)> SharedTypstDocumentAsync(IServiceScope scope)
    {
        foreach (var u in new[] { Owner, Editor, Viewer, Stranger }) await SeedUserAsync(u);
        var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
        var id = await store.CreateAsync(Owner, "Hub rights", "0.15.1");
        await ShareAsync(id, Editor, RoleNames.Editor, Permissions.Read, Permissions.Write);
        await ShareAsync(id, Viewer, RoleNames.Viewer, Permissions.Read);
        return (id, (await store.GetAsync(id))!.Blocks[1]);
    }

    private async Task<(int Rev, string Source)> StoredAsync(Guid blockId)
    {
        await using var db = CreateDbContext();
        var b = await db.TypstBlocks.AsNoTracking().IgnoreQueryFilters().SingleAsync(x => x.Id == blockId);
        return (b.Rev, b.Source);
    }

    [Fact]
    public async Task A_stranger_can_neither_join_nor_edit()
    {
        using var scope = Fixture.Factory.Services.CreateScope();
        var (doc, block) = await SharedTypstDocumentAsync(scope);
        var sent = new List<(string, object?[])>();
        var hub = HubFor(scope, Stranger, sent);

        await hub.Invoking(h => h.JoinTypstDocument(doc.ToString())).Should().ThrowAsync<HubException>().WithMessage("You cannot open this document.");
        await hub.Invoking(h => h.EditTypstBlock(doc.ToString(), block.Id.ToString(), 1, "Mallory was here.", "e1"))
            .Should().ThrowAsync<HubException>().WithMessage("You cannot edit this document.");
        sent.Should().BeEmpty();
        (await StoredAsync(block.Id)).Should().Be((1, block.Source));
    }

    [Fact]
    public async Task A_read_only_collaborator_cannot_edit_and_an_editor_and_the_owner_can()
    {
        using var scope = Fixture.Factory.Services.CreateScope();
        var (doc, block) = await SharedTypstDocumentAsync(scope);

        var viewerSent = new List<(string Method, object?[] Args)>();
        await HubFor(scope, Viewer, viewerSent).Invoking(h => h.EditTypstBlock(doc.ToString(), block.Id.ToString(), 1, "A viewer's edit.", "v1"))
            .Should().ThrowAsync<HubException>().WithMessage("You cannot edit this document.");
        viewerSent.Should().BeEmpty();
        (await StoredAsync(block.Id)).Should().Be((1, block.Source), "nothing was written");

        var editorSent = new List<(string Method, object?[] Args)>();
        await HubFor(scope, Editor, editorSent).EditTypstBlock(doc.ToString(), block.Id.ToString(), 1, "An editor's edit.", "ed1");
        editorSent.Should().ContainSingle().Which.Method.Should().Be(TypstHubEvents.EditAck);
        ((TypstEditAck)editorSent[0].Args[0]!).Rev.Should().Be(2);

        var ownerSent = new List<(string Method, object?[] Args)>();
        await HubFor(scope, Owner, ownerSent).EditTypstBlock(doc.ToString(), block.Id.ToString(), 2, "The owner's edit.", "o1");
        ownerSent.Should().ContainSingle().Which.Method.Should().Be(TypstHubEvents.EditAck);
        (await StoredAsync(block.Id)).Should().Be((3, "The owner's edit."));
    }

    [Fact]
    public async Task A_latex_document_is_not_joined_or_edited_through_the_typst_hub()
    {
        await SeedUserAsync(Owner);
        var latex = await SeedDocumentAsync(Owner, "A LaTeX paper");
        var latexBlock = await SeedBlockAsync(latex.Id, "paragraph", "{\"text\":\"LaTeX text\"}", 0);
        using var scope = Fixture.Factory.Services.CreateScope();
        var sent = new List<(string, object?[])>();
        var hub = HubFor(scope, Owner, sent);

        await hub.Invoking(h => h.JoinTypstDocument(latex.Id.ToString())).Should().ThrowAsync<HubException>().WithMessage("You cannot open this document.");
        await hub.Invoking(h => h.EditTypstBlock(latex.Id.ToString(), latexBlock.Id.ToString(), 1, "x", "l1"))
            .Should().ThrowAsync<HubException>().WithMessage("You cannot edit this document.");
        sent.Should().BeEmpty();
        await using var db = CreateDbContext();
        (await db.Blocks.AsNoTracking().SingleAsync(b => b.Id == latexBlock.Id)).Content.RootElement.GetRawText().Should().Contain("LaTeX text");
    }

    [Fact]
    public async Task A_trashed_document_is_not_joined_or_edited_even_by_its_owner()
    {
        using var scope = Fixture.Factory.Services.CreateScope();
        var (doc, block) = await SharedTypstDocumentAsync(scope);
        (await scope.ServiceProvider.GetRequiredService<TypstDocumentStore>().TrashAsync(doc, Owner)).Should().BeTrue();

        foreach (var who in new[] { Owner, Editor })
        {
            var sent = new List<(string, object?[])>();
            var hub = HubFor(scope, who, sent);
            await hub.Invoking(h => h.JoinTypstDocument(doc.ToString())).Should().ThrowAsync<HubException>().WithMessage("You cannot open this document.");
            await hub.Invoking(h => h.EditTypstBlock(doc.ToString(), block.Id.ToString(), 1, "Into the bin.", "t1"))
                .Should().ThrowAsync<HubException>().WithMessage("You cannot edit this document.");
            sent.Should().BeEmpty();
        }
        (await StoredAsync(block.Id)).Should().Be((1, block.Source));
    }

    // ---- the connection: two-step, closed and suspended accounts -------------------------------------------------

    private static string Session(string id, params (string Type, DateTime At)[] factors) => JsonSerializer.Serialize(new
    {
        id,
        authentication_factors = factors.Select(f => new { type = f.Type, last_authenticated_at = f.At.ToString("O") }),
    });

    private static HttpClient As(WebApplicationFactory<Program> factory, string userId, string? session = null, string? deviceCookie = null)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        if (session is not null) c.DefaultRequestHeaders.Add("X-Test-StytchSession", session);
        if (deviceCookie is not null) c.DefaultRequestHeaders.Add("Cookie", $"{TwoStepService.DeviceCookie}={deviceCookie}");
        return c;
    }

    private static Task<HttpResponseMessage> Negotiate(HttpClient c, string hub) => c.PostAsync($"/hubs/{hub}/negotiate?negotiateVersion=1", null);

    private async Task<string> TwoStepAuthorAsync()
    {
        var id = $"hub2s-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(id);
        await using var db = CreateDbContext();
        (await db.Users.FirstAsync(u => u.Id == id)).TwoStepEnabled = true;
        await db.SaveChangesAsync();
        return id;
    }

    [Fact]
    public async Task Before_the_second_step_neither_hub_is_reached()
    {
        var id = await TwoStepAuthorAsync();
        var now = DateTime.UtcNow;
        await using var on = Fixture.Factory.WithWebHostBuilder(b => b.UseSetting(TypstAppSetting.Name, "true"));
        using var passwordOnly = As(on, id, Session("hub-session-pw", ("password", now)));
        using var withCode = As(on, id, Session("hub-session-code", ("password", now.AddMinutes(-1)), ("totp", now)));

        foreach (var hub in new[] { "typst", "document" })
        {
            var refused = await Negotiate(passwordOnly, hub);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, $"/hubs/{hub} before the second step");
            (await refused.Content.ReadAsStringAsync()).Should().Contain("TWO_STEP_REQUIRED");
            // The transport's own request (a connection id from an earlier negotiation, or skipNegotiation) too.
            (await passwordOnly.GetAsync($"/hubs/{hub}?id=someconnection")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            (await Negotiate(withCode, hub)).StatusCode.Should().Be(HttpStatusCode.OK, $"/hubs/{hub} after the code");
        }
        (await Negotiate(As(on, id), "typst")).StatusCode.Should().Be(HttpStatusCode.OK, "a development identity (no Stytch session) is let through, as on /api");
    }

    [Fact]
    public async Task A_session_that_passed_through_a_trusted_device_reaches_the_hubs_until_the_device_is_forgotten()
    {
        var id = await TwoStepAuthorAsync();
        var now = DateTime.UtcNow;
        string token;
        using (var scope = Fixture.Factory.Services.CreateScope())
            token = await scope.ServiceProvider.GetRequiredService<TwoStepService>().TrustAsync(id, "Firefox on Linux", now);
        var session = Session($"hub-device-{Guid.NewGuid():N}", ("password", now));
        using var hubs = As(Fixture.Factory, id, session);            // the browser on /hubs: no cookie (its path is /api)
        using var api = As(Fixture.Factory, id, session, token);      // the same session on /api, with the cookie

        (await Negotiate(hubs, "document")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "the session has not been seen passing yet");
        (await api.GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.OK, "the trusted device passes on /api");
        (await Negotiate(hubs, "document")).StatusCode.Should().Be(HttpStatusCode.OK, "the same session, now known to have passed");
        (await Negotiate(As(Fixture.Factory, id, Session("another-session", ("password", now))), "document"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden, "another session with only a password");

        using (var scope = Fixture.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<TwoStepService>().ForgetAsync(id, null, null, DateTime.UtcNow);
        (await Negotiate(hubs, "document")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "the device was forgotten");
    }

    private TwoStepService TwoStep(IServiceScope scope, Microsoft.Extensions.Caching.Memory.IMemoryCache memory,
        Microsoft.Extensions.Caching.Distributed.IDistributedCache? redis) =>
        new(scope.ServiceProvider.GetRequiredService<Lilia.Infrastructure.Data.LiliaDbContext>(), memory,
            new Mock<IEmailService>().Object, NullLogger<TwoStepService>.Instance, redis);

    private static Microsoft.Extensions.Caching.Memory.MemoryCache Memory() =>
        new(Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));

    [Fact]
    public async Task The_trusted_device_pass_survives_a_restart_through_redis_and_redis_being_down_through_memory()
    {
        var id = await TwoStepAuthorAsync();
        var now = DateTime.UtcNow;
        using var scope = Fixture.Factory.Services.CreateScope();
        var token = await TwoStep(scope, Memory(), null).TrustAsync(id, "Firefox on Linux", now);

        // Redis kept it: a new process (empty memory) still lets the session in.
        var redis = new Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache(
            Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryDistributedCacheOptions()));
        await TwoStep(scope, Memory(), redis).RememberDeviceSessionAsync(id, "restart-session", token);
        (await TwoStep(scope, Memory(), redis).DeviceSessionPassedAsync(id, "restart-session", now)).Should().BeTrue();
        (await TwoStep(scope, Memory(), redis).DeviceSessionPassedAsync("someone-else", "restart-session", now)).Should().BeFalse();

        // Redis down: memory answers, and /api writes to Redis at most every 30 s meanwhile.
        var down = new Mock<Microsoft.Extensions.Caching.Distributed.IDistributedCache>();
        down.Setup(r => r.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Redis is down"));
        down.Setup(r => r.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("Redis is down"));
        var memory = Memory();
        var service = TwoStep(scope, memory, down.Object);
        await service.RememberDeviceSessionAsync(id, "redis-down-session", token);
        await service.RememberDeviceSessionAsync(id, "redis-down-session", token);
        down.Verify(r => r.SetAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<Microsoft.Extensions.Caching.Distributed.DistributedCacheEntryOptions>(), It.IsAny<CancellationToken>()),
            Times.Once, "the second /api request within 30 s does not try again");
        (await service.DeviceSessionPassedAsync(id, "redis-down-session", now)).Should().BeTrue("memory keeps it");
        (await TwoStep(scope, Memory(), down.Object).DeviceSessionPassedAsync(id, "redis-down-session", now))
            .Should().BeFalse("a process that never saw it, with Redis down, cannot know");
    }

    [Fact]
    public async Task A_closed_or_suspended_account_does_not_connect()
    {
        var closed = $"hubclosed-{Guid.NewGuid():N}"[..20];
        var suspended = $"hubbanned-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(closed);
        await SeedUserAsync(suspended);
        await using (var db = CreateDbContext())
        {
            (await db.Users.FirstAsync(u => u.Id == closed)).DeletionRequestedAt = DateTime.UtcNow;
            (await db.Users.FirstAsync(u => u.Id == suspended)).Banned = true;
            await db.SaveChangesAsync();
        }
        await using var on = Fixture.Factory.WithWebHostBuilder(b => b.UseSetting(TypstAppSetting.Name, "true"));
        foreach (var hub in new[] { "typst", "document" })
        {
            var c = await Negotiate(As(on, closed), hub);
            c.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await c.Content.ReadAsStringAsync()).Should().Contain("ACCOUNT_CLOSED");
            var s = await Negotiate(As(on, suspended), hub);
            s.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await s.Content.ReadAsStringAsync()).Should().Contain("ACCOUNT_SUSPENDED");
        }
    }

    [Fact]
    public void The_rate_filter_is_on_every_hub()
    {
        var services = Fixture.Factory.Services;
        services.GetRequiredService<HubRateFilter>().Should().BeSameAs(services.GetRequiredService<HubRateFilter>());
        var global = services.GetRequiredService<IOptions<HubOptions>>().Value;
        // SignalR's HubConnectionHandler takes a hub's filters from HubOptions<THub> when that hub's options were set
        // (AddHubOptions<THub>, whose setup copies the global filters in), else from the global HubOptions. Both
        // members are SignalR's internals (HubFilters, UserHasSetValues), read here to check the filter really applies.
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var filtersOf = typeof(HubOptions).GetProperty("HubFilters", any);
        filtersOf.Should().NotBeNull();
        foreach (var hub in new HubOptions[]
        {
            services.GetRequiredService<IOptions<HubOptions<TypstHub>>>().Value,
            services.GetRequiredService<IOptions<HubOptions<DocumentHub>>>().Value,
        })
        {
            var userSet = hub.GetType().GetProperty("UserHasSetValues", any);
            userSet.Should().NotBeNull($"{hub.GetType().Name} says whether its options were set");
            var effective = (bool)userSet!.GetValue(hub)! ? hub : global;
            var filters = filtersOf!.GetValue(effective) as IEnumerable;
            filters.Should().NotBeNull($"{hub.GetType().Name} has hub filters");
            // A filter added with AddFilter<T> is a factory holding its type.
            filters!.Cast<object>().Should().Contain(f => f.GetType().GetFields(any).Any(field => Equals(field.GetValue(f), typeof(HubRateFilter))));
        }
    }
}
