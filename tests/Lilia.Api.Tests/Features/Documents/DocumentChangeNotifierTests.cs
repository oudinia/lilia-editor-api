using FluentAssertions;
using Lilia.Api.Hubs;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Lilia.Api.Tests.Features.Documents;

/// <summary>
/// A save that changes a document's blocks or title tells the editors that have it open
/// (1 Dec 2026: Ask Lilia's writes, another tab, a restore elsewhere left the open editor on the old
/// document until a reload). One message per document per save, after it lands; the tab that made the
/// change is named, so it can ignore its own; none from the MCP endpoint, whose tools send their own.
/// </summary>
public class DocumentChangeNotifierTests(TestDatabaseFixture fixture) : IntegrationTestBase(fixture)
{
    private Harness New(string path = "/api/documents/x/blocks/batch", string? tab = "tab-a") =>
        new(Fixture.ConnectionString, path, tab);

    private sealed class Harness
    {
        public List<(string Group, string Method, object?[] Args)> Sent { get; } = new();
        public DefaultHttpContext Http { get; } = new();
        public LiliaDbContext Db { get; }

        public Harness(string connectionString, string path, string? tab)
        {
            Http.Request.Path = path;
            if (tab is not null) Http.Request.Headers[DocumentChangeNotifier.OriginHeader] = tab;
            var accessor = new Mock<IHttpContextAccessor>();
            accessor.SetupGet(a => a.HttpContext).Returns(() => Http);
            var hub = new Mock<IHubContext<DocumentHub>>();
            var clients = new Mock<IHubClients>();
            clients.Setup(c => c.Group(It.IsAny<string>())).Returns((string group) =>
            {
                var proxy = new Mock<IClientProxy>();
                proxy.Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                    .Callback((string method, object?[] args, CancellationToken _) => Sent.Add((group, method, args)))
                    .Returns(Task.CompletedTask);
                return proxy.Object;
            });
            hub.SetupGet(h => h.Clients).Returns(clients.Object);
            var notifier = new DocumentChangeNotifier(accessor.Object, hub.Object, NullLogger<DocumentChangeNotifier>.Instance);
            Db = new LiliaDbContext(new DbContextOptionsBuilder<LiliaDbContext>()
                .UseNpgsql(connectionString)
                .AddInterceptors(notifier)
                .Options);
        }

        public async Task<Document> SeedAsync()
        {
            if (!await Db.Users.AnyAsync(u => u.Id == "notifier_owner"))
                Db.Users.Add(new User { Id = "notifier_owner", Email = "notifier_owner@lilia.test", Name = "Owner" });
            var doc = new Document { Id = Guid.NewGuid(), OwnerId = "notifier_owner", Title = "Paper" };
            Db.Documents.Add(doc);
            await Db.SaveChangesAsync();
            Sent.Clear();
            return doc;
        }
    }

    private static string? Field(object? payload, string name) =>
        payload?.GetType().GetProperty(name)?.GetValue(payload)?.ToString();

    [Fact]
    public async Task A_block_added_tells_the_documents_room_once_with_the_tab_it_came_from()
    {
        var h = New();
        var doc = await h.SeedAsync();

        h.Db.Blocks.Add(new Block { Id = Guid.NewGuid(), DocumentId = doc.Id, Type = "paragraph", SortOrder = 0 });
        h.Db.Blocks.Add(new Block { Id = Guid.NewGuid(), DocumentId = doc.Id, Type = "equation", SortOrder = 1 });
        doc.Version += 1;
        await h.Db.SaveChangesAsync();

        h.Sent.Should().ContainSingle();
        var (group, method, args) = h.Sent[0];
        group.Should().Be($"doc-{doc.Id}");
        method.Should().Be(DocumentChangeNotifier.Message);
        Field(args[0], "origin").Should().Be("tab-a");
        Field(args[0], "source").Should().Be("editor");
    }

    [Fact]
    public async Task A_title_change_or_a_removed_block_counts_and_a_save_that_changes_neither_does_not()
    {
        var h = New();
        var doc = await h.SeedAsync();
        var block = new Block { Id = Guid.NewGuid(), DocumentId = doc.Id, Type = "paragraph" };
        h.Db.Blocks.Add(block);
        await h.Db.SaveChangesAsync();
        h.Sent.Clear();

        doc.Title = "Renamed";
        await h.Db.SaveChangesAsync();
        h.Sent.Should().ContainSingle();

        h.Db.Blocks.Remove(block);
        await h.Db.SaveChangesAsync();
        h.Sent.Should().HaveCount(2);

        doc.UpdatedAt = DateTime.UtcNow.AddMinutes(1);
        await h.Db.SaveChangesAsync();
        h.Sent.Should().HaveCount(2, "a timestamp alone is not a change the editor shows");
    }

    [Fact]
    public async Task Ask_Lilias_writes_are_named_as_hers()
    {
        var h = New(path: "/api/ai/ask");
        var doc = await h.SeedAsync();
        h.Db.Blocks.Add(new Block { Id = Guid.NewGuid(), DocumentId = doc.Id, Type = "paragraph" });
        await h.Db.SaveChangesAsync();

        Field(h.Sent.Single().Args[0], "source").Should().Be("ask");
        Field(h.Sent.Single().Args[0], "app").Should().Be("Ask Lilia");
    }

    [Fact]
    public async Task The_MCP_endpoint_and_work_outside_a_request_send_nothing_here()
    {
        var mcp = New(path: "/api/mcp");
        var doc = await mcp.SeedAsync();
        mcp.Db.Blocks.Add(new Block { Id = Guid.NewGuid(), DocumentId = doc.Id, Type = "paragraph" });
        await mcp.Db.SaveChangesAsync();
        mcp.Sent.Should().BeEmpty("the MCP tools send their own message, with the app's name and Undo");

        DocumentChangeNotifier.Applies(null).Should().BeFalse("the bulk import sends its own; a job has no tab");
    }
}
