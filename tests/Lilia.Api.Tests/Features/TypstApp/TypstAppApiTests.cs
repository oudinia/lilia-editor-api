using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// Lilia for Typst PoC 1 (12 Dec 2026) through its routes: the switch (off: 404 everywhere, the hub too), creating a
/// document (its rows, its two starter blocks), the LaTeX app not seeing it, blocks added and removed with fractional
/// keys, the .typ download, rights, and the guarded edit with its conflict.
/// </summary>
public class TypstAppApiTests : IntegrationTestBase
{
    public TypstAppApiTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private WebApplicationFactory<Program> On() =>
        Fixture.Factory.WithWebHostBuilder(b => b.UseSetting(TypstAppSetting.Name, "true"));

    private static HttpClient As(WebApplicationFactory<Program> factory, string userId)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        return client;
    }

    [Fact]
    public async Task Switch_off_every_route_and_the_hub_answer_404()
    {
        await SeedUserAsync("typst_off");
        using var client = CreateClientAs("typst_off");
        var id = Guid.NewGuid();
        (await client.PostAsJsonAsync("/api/typst/documents", new { title = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/api/typst/documents")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { kind = "paragraph" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"/api/typst/documents/{id}/blocks/{Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{Guid.NewGuid()}/move", new { afterBlockId = (Guid?)null })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/typst/documents/{id}/pdf")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/typst/documents/{id}/typ")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PatchAsJsonAsync($"/api/typst/documents/{id}", new { title = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.DeleteAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.PostAsync("/hubs/typst/negotiate?negotiateVersion=1", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var features = JsonDocument.Parse(await client.GetStringAsync("/api/features")).RootElement;
        features.GetProperty("typstApp").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Switch_on_the_feature_is_announced_and_the_hub_is_there()
    {
        await using var on = On();
        using var client = As(on, "typst_on");
        await SeedUserAsync("typst_on");
        var features = JsonDocument.Parse(await client.GetStringAsync("/api/features")).RootElement;
        features.GetProperty("typstApp").GetBoolean().Should().BeTrue();
        features.GetProperty("epubExportV2").GetBoolean().Should().BeFalse("the other switches are untouched");
        (await client.PostAsync("/hubs/typst/negotiate?negotiateVersion=1", null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Creating_a_document_makes_its_rows_and_two_starter_blocks_and_the_latex_app_does_not_see_it()
    {
        await SeedUserAsync("typst_owner");
        var latex = await SeedDocumentAsync("typst_owner", "A LaTeX one");
        await using var on = On();
        using var client = As(on, "typst_owner");

        var created = await client.PostAsJsonAsync("/api/typst/documents", new { title = "My paper" });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;

        var doc = (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!;
        doc.Title.Should().Be("My paper");
        doc.Blocks.Select(b => b.Kind).Should().Equal("heading", "paragraph");
        doc.Blocks[0].Source.Should().Be("= My paper");
        doc.Blocks.Should().OnlyContain(b => b.Rev == 1);
        doc.Blocks.Select(b => b.SortKey).Should().BeInAscendingOrder(StringComparer.Ordinal);

        await using (var db = CreateDbContext())
        {
            (await db.Documents.SingleAsync(d => d.Id == id)).App.Should().Be(DocumentApps.Typst);
            (await db.Documents.SingleAsync(d => d.Id == latex.Id)).App.Should().Be(DocumentApps.Latex, "every other document is LaTeX's");
            (await db.TypstDocuments.SingleAsync(t => t.DocumentId == id)).StructureRev.Should().Be(0);
            (await db.TypstBlocks.CountAsync(b => b.DocumentId == id)).Should().Be(2);
        }

        var list = await client.GetFromJsonAsync<List<TypstDocumentListItem>>("/api/typst/documents", Json);
        list!.Select(d => d.Id).Should().Equal(id);

        // The LaTeX app: not in its list, not openable, not in its export routes.
        var latexList = await client.GetStringAsync("/api/documents");
        latexList.Should().Contain(latex.Id.ToString()).And.NotContain(id.ToString());
        (await client.GetAsync($"/api/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/documents/{latex.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        // And the Typst app doesn't take a LaTeX document.
        (await client.GetAsync($"/api/typst/documents/{latex.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Blocks_go_where_asked_and_the_typ_is_the_join()
    {
        await SeedUserAsync("typst_blocks");
        await using var on = On();
        using var client = As(on, "typst_blocks");
        var id = (await (await client.PostAsJsonAsync("/api/typst/documents", new { title = "T" }))
            .Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;
        var start = (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!.Blocks;

        var between = await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks",
            new { afterBlockId = start[0].Id, kind = "equation", source = "$ x^2 $" });
        between.StatusCode.Should().Be(HttpStatusCode.OK);
        var eq = (await between.Content.ReadFromJsonAsync<TypstBlockDto>(Json))!;
        // No afterBlockId: the block goes first.
        var atTop = (await (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { source = "The top." }))
            .Content.ReadFromJsonAsync<TypstBlockDto>(Json))!;
        atTop.Kind.Should().Be("paragraph");
        atTop.Rev.Should().Be(1);

        var blocks = (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!.Blocks;
        blocks.Select(b => b.Id).Should().Equal(atTop.Id, start[0].Id, eq.Id, start[1].Id);

        var typ = await client.GetStringAsync($"/api/typst/documents/{id}/typ");
        typ.Should().Be($"{Lilia.Api.Features.TypstApp.Services.TypstDocumentStore.DefaultSetup}\n\nThe top.\n\n= T\n\n$ x^2 $\n\n{start[1].Source}\n");

        (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { kind = "nonsense" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { afterBlockId = Guid.NewGuid() }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await client.DeleteAsync($"/api/typst/documents/{id}/blocks/{eq.Id}")).StatusCode.Should().Be(HttpStatusCode.OK, "200 with the structure since 14 Dec 2026");
        (await client.DeleteAsync($"/api/typst/documents/{id}/blocks/{eq.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!.Blocks.Should().HaveCount(3);
        await using var db = CreateDbContext();
        (await db.TypstDocuments.SingleAsync(t => t.DocumentId == id)).StructureRev.Should().Be(3, "two inserts and a delete");
    }

    // 13 Dec 2026 (Zayd: reorder in flow and blocks modes): a move changes the order and nothing else.
    [Fact]
    public async Task A_move_changes_only_the_order_and_the_typst_is_moved_as_written()
    {
        await SeedUserAsync("typst_mover");
        await using var on = On();
        using var client = As(on, "typst_mover");
        var id = (await (await client.PostAsJsonAsync("/api/typst/documents", new { title = "T" }))
            .Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;
        var start = (await client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!.Blocks;
        var odd = (await (await client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks",
            new { afterBlockId = start[1].Id, kind = "code", source = "#let f(x) = { x + 1 }\n#f(2)  // as written" }))
            .Content.ReadFromJsonAsync<TypstBlockDto>(Json))!;
        Task<List<Guid>> Order() => client.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json)
            .ContinueWith(t => t.Result!.Blocks.Select(b => b.Id).ToList());
        Task<HttpResponseMessage> Move(Guid block, Guid? after) =>
            client.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{block}/move", new { afterBlockId = after });

        // To the top, then down between the two others, then last.
        var top = await Move(odd.Id, null);
        top.StatusCode.Should().Be(HttpStatusCode.OK);
        var moved = (await top.Content.ReadFromJsonAsync<TypstBlockDto>(Json))!;
        moved.Source.Should().Be(odd.Source);
        moved.Rev.Should().Be(odd.Rev, "a move is not an edit");
        (await Order()).Should().Equal(odd.Id, start[0].Id, start[1].Id);
        (await Move(odd.Id, start[0].Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Order()).Should().Equal(start[0].Id, odd.Id, start[1].Id);
        (await Move(odd.Id, start[1].Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Order()).Should().Equal(start[0].Id, start[1].Id, odd.Id);

        // Already there: nothing changes, not even the structure's revision.
        int Structure() { using var db = CreateDbContext(); return db.TypstDocuments.Single(t => t.DocumentId == id).StructureRev; }
        var before = Structure();
        (await Move(odd.Id, start[1].Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        Structure().Should().Be(before);

        // The .typ is the same blocks, byte for byte, in the new order.
        (await Move(start[0].Id, start[1].Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        var typ = await client.GetStringAsync($"/api/typst/documents/{id}/typ");
        typ.Should().Be($"{TypstDocumentStore.DefaultSetup}\n\n{start[1].Source}\n\n= T\n\n{odd.Source}\n");

        // Its revision is untouched, so an edit sent on it still lands.
        await using (var db = CreateDbContext())
            (await db.TypstBlocks.SingleAsync(b => b.Id == odd.Id)).Rev.Should().Be(odd.Rev);

        (await Move(odd.Id, odd.Id)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Move(odd.Id, Guid.NewGuid())).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Move(Guid.NewGuid(), null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Someone_without_rights_is_refused_and_nobody_sees_anothers_list()
    {
        await SeedUserAsync("typst_alice");
        await SeedUserAsync("typst_mallory");
        await using var on = On();
        using var alice = As(on, "typst_alice");
        using var mallory = As(on, "typst_mallory");
        var id = (await (await alice.PostAsJsonAsync("/api/typst/documents", new { title = "Private" }))
            .Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;

        (await mallory.GetAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await mallory.GetAsync($"/api/typst/documents/{id}/typ")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await mallory.PostAsJsonAsync($"/api/typst/documents/{id}/blocks", new { source = "x" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var first = (await alice.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!.Blocks[0].Id;
        (await mallory.PostAsJsonAsync($"/api/typst/documents/{id}/blocks/{first}/move", new { afterBlockId = (Guid?)null })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await mallory.GetFromJsonAsync<List<TypstDocumentListItem>>("/api/typst/documents", Json)).Should().BeEmpty();
    }

    private async Task ShareAsync(Guid docId, string userId, string roleName, params string[] permissions)
    {
        await using var db = CreateDbContext();
        var role = await db.Roles.FirstOrDefaultAsync(r => r.Name == roleName)
            ?? db.Roles.Add(new Role { Id = Guid.NewGuid(), Name = roleName, Permissions = permissions.ToList() }).Entity;
        db.DocumentCollaborators.Add(new DocumentCollaborator
        {
            Id = Guid.NewGuid(), DocumentId = docId, UserId = userId, RoleId = role.Id, InvitedBy = "typst_p2_owner", CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>13 Dec 2026, Typst beta P2: PATCH renames (edit rights), trimmed, 1 to 255 characters; the heading block stays.</summary>
    [Fact]
    public async Task Renaming_needs_edit_rights_and_a_title()
    {
        foreach (var u in new[] { "typst_p2_owner", "typst_p2_editor", "typst_p2_viewer", "typst_p2_stranger" }) await SeedUserAsync(u);
        var latex = await SeedDocumentAsync("typst_p2_owner", "LaTeX");
        await using var on = On();
        using var owner = As(on, "typst_p2_owner");
        var id = (await (await owner.PostAsJsonAsync("/api/typst/documents", new { title = "Draft" }))
            .Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;
        await ShareAsync(id, "typst_p2_editor", RoleNames.Editor, Permissions.Read, Permissions.Write);
        await ShareAsync(id, "typst_p2_viewer", RoleNames.Viewer, Permissions.Read);

        var renamed = await owner.PatchAsJsonAsync($"/api/typst/documents/{id}", new { title = "  The final paper \n" });
        renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        var item = (await renamed.Content.ReadFromJsonAsync<TypstDocumentListItem>(Json))!;
        item.Id.Should().Be(id);
        item.Title.Should().Be("The final paper");
        var doc = (await owner.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!;
        doc.Title.Should().Be("The final paper");
        doc.Blocks[0].Source.Should().Be("= Draft", "the heading is the author's text");
        (await owner.GetFromJsonAsync<List<TypstDocumentListItem>>("/api/typst/documents", Json))!.Single().Title.Should().Be("The final paper");

        (await As(on, "typst_p2_editor").PatchAsJsonAsync($"/api/typst/documents/{id}", new { title = "Edited" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await As(on, "typst_p2_viewer").PatchAsJsonAsync($"/api/typst/documents/{id}", new { title = "Viewer" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await As(on, "typst_p2_stranger").PatchAsJsonAsync($"/api/typst/documents/{id}", new { title = "Mallory" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await owner.PatchAsJsonAsync($"/api/typst/documents/{id}", new { title = "   " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await owner.PatchAsJsonAsync($"/api/typst/documents/{id}", new { })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await owner.PatchAsJsonAsync($"/api/typst/documents/{id}", new { title = new string('x', 256) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await owner.PatchAsJsonAsync($"/api/typst/documents/{latex.Id}", new { title = "Not mine to rename" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.PatchAsJsonAsync($"/api/typst/documents/{Guid.NewGuid()}", new { title = "Nothing" })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await using var db = CreateDbContext();
        (await db.Documents.SingleAsync(d => d.Id == id)).Title.Should().Be("Edited");
        (await db.Documents.SingleAsync(d => d.Id == latex.Id)).Title.Should().Be("LaTeX");
    }

    /// <summary>13 Dec 2026, Typst beta P2: DELETE puts the document in the Trash (the owner only), restorable as a LaTeX one is.</summary>
    [Fact]
    public async Task Deleting_is_the_owner_s_and_sends_the_document_to_the_trash()
    {
        foreach (var u in new[] { "typst_p2_owner", "typst_p2_editor", "typst_p2_stranger" }) await SeedUserAsync(u);
        var latex = await SeedDocumentAsync("typst_p2_owner", "LaTeX");
        await using var on = On();
        using var owner = As(on, "typst_p2_owner");
        var id = (await (await owner.PostAsJsonAsync("/api/typst/documents", new { title = "To the bin" }))
            .Content.ReadFromJsonAsync<TypstDocumentCreated>(Json))!.Id;
        await ShareAsync(id, "typst_p2_editor", RoleNames.Editor, Permissions.Read, Permissions.Write);

        (await As(on, "typst_p2_editor").DeleteAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden, "an editor is not the owner");
        (await As(on, "typst_p2_stranger").DeleteAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await owner.DeleteAsync($"/api/typst/documents/{latex.Id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a LaTeX document is not the Typst app's");

        (await owner.DeleteAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await owner.GetAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.GetAsync($"/api/typst/documents/{id}/typ")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.GetFromJsonAsync<List<TypstDocumentListItem>>("/api/typst/documents", Json)).Should().BeEmpty();
        (await As(on, "typst_p2_editor").GetAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await owner.DeleteAsync($"/api/typst/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "already in the Trash");

        await using (var db = CreateDbContext())
        {
            var row = await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == id);
            row.DeletedAt.Should().NotBeNull("a soft delete, as a LaTeX document's");
            (await db.TypstBlocks.IgnoreQueryFilters().CountAsync(b => b.DocumentId == id)).Should().Be(2, "nothing is removed until the Trash is emptied");
            (await db.Documents.SingleAsync(d => d.Id == latex.Id)).DeletedAt.Should().BeNull();
        }

        // The Trash is the LaTeX app's: listed there, restored from there.
        (await owner.GetStringAsync("/api/documents/trash")).Should().Contain(id.ToString());
        (await owner.PostAsync($"/api/documents/{id}/restore", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var back = (await owner.GetFromJsonAsync<TypstDocumentDto>($"/api/typst/documents/{id}", Json))!;
        back.Blocks.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_edit_is_a_guarded_update_and_a_stale_rev_is_a_conflict()
    {
        await SeedUserAsync("typst_editor");
        using var scope = Fixture.Factory.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TypstDocumentStore>();
        var id = await store.CreateAsync("typst_editor", "Race", "0.15.1");
        var block = (await store.GetAsync(id))!.Blocks[1];

        var first = await store.CommitEditAsync(id, block.Id, baseRev: 1, "First writer.", "typst_editor");
        first.Outcome.Should().Be(TypstCommitOutcome.Committed);
        first.Rev.Should().Be(2);
        first.CommitMs.Should().BeGreaterThan(0);

        // A second edit made from rev 1 lost the race: nothing written, the stored block comes back.
        var second = await store.CommitEditAsync(id, block.Id, baseRev: 1, "Second writer.", "someone_else");
        second.Outcome.Should().Be(TypstCommitOutcome.Conflict);
        second.Rev.Should().Be(2);
        second.Source.Should().Be("First writer.");

        var third = await store.CommitEditAsync(id, block.Id, baseRev: 2, "Third, from the new rev.", "typst_editor");
        third.Outcome.Should().Be(TypstCommitOutcome.Committed);
        third.Rev.Should().Be(3);

        (await store.CommitEditAsync(id, Guid.NewGuid(), 1, "x", "typst_editor")).Outcome.Should().Be(TypstCommitOutcome.NotFound);
        // A block of another document is not this one's.
        var other = await store.CreateAsync("typst_editor", "Other", "0.15.1");
        (await store.CommitEditAsync(other, block.Id, 3, "x", "typst_editor")).Outcome.Should().Be(TypstCommitOutcome.NotFound);

        await using var db = CreateDbContext();
        var stored = await db.TypstBlocks.AsNoTracking().SingleAsync(b => b.Id == block.Id);
        stored.Rev.Should().Be(3);
        stored.Source.Should().Be("Third, from the new rev.");
        stored.SourceHash.Should().Be(TypstDocumentStore.Hash("Third, from the new rev."));
        stored.UpdatedBy.Should().Be("typst_editor");
    }
}
