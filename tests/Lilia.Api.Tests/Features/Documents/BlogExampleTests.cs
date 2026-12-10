using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Import.Interfaces;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Lilia.Api.Tests.Features.Documents;

/// <summary>
/// "Open in Lilia" on the blog (29 Nov 2026): <c>POST /api/documents/from-example</c> gives the signed-in reader their
/// own copy of a fixed example. The copy is outside the plan's documents (Free holds 3) and the month's imports, one
/// per reader and example: a second open returns the first copy, and a copy in the Trash is replaced by a fresh one.
/// </summary>
public class BlogExampleTests : IntegrationTestBase
{
    private const string Table = "booktabs-table";
    private const string Equations = "amsmath-equations-align-eqref-cref";
    private readonly WebApplicationFactory<Program> _enforced;

    public BlogExampleTests(TestDatabaseFixture fixture) : base(fixture)
    {
        _enforced = fixture.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            s.PostConfigure<EntitlementOptions>(o => o.Enforce = true)));
    }

    // As PlanLimitsTests: a factory per test holds its own connection pool until it is disposed.
    public override async Task DisposeAsync()
    {
        await _enforced.DisposeAsync();
        await base.DisposeAsync();
    }

    private HttpClient As(string userId)
    {
        var c = _enforced.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private async Task<string> FreeAuthorWith(int documents)
    {
        var id = $"example-{Guid.NewGuid():N}"[..24];
        await SeedUserAsync(id);
        for (var i = 0; i < documents; i++) await SeedDocumentAsync(id, $"Paper {i + 1}");
        return id;
    }

    private static Task<HttpResponseMessage> Open(HttpClient client, string? slug) =>
        client.PostAsJsonAsync("/api/documents/from-example", new { slug });

    private static async Task<JsonElement> Json(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<Guid> OpenedId(HttpClient client, string slug)
    {
        var r = await Open(client, slug);
        r.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await Json(r)).GetProperty("id").GetGuid();
    }

    [Fact]
    public async Task An_unknown_slug_is_404_with_its_code_and_no_slug_is_400()
    {
        var client = As(await FreeAuthorWith(0));

        var unknown = await Open(client, "no-such-example");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Json(unknown)).GetProperty("code").GetString().Should().Be("EXAMPLE_NOT_FOUND");

        // Never a file name: a path is just another unknown slug.
        (await Open(client, "../index")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Open(client, " ")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Signed_out_is_401()
    {
        (await Open(CreateAnonymousClient(), Table)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_Free_author_with_three_documents_opens_an_example_and_the_plan_still_counts_three()
    {
        var author = await FreeAuthorWith(3);
        var client = As(author);

        var opened = await Open(client, Table);
        opened.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(opened);
        body.GetProperty("created").GetBoolean().Should().BeTrue();
        body.GetProperty("slug").GetString().Should().Be(Table);
        body.GetProperty("title").GetString().Should().Be("A plain booktabs table", "the title is the example's, from the list");

        var plan = await client.GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("enforced").GetBoolean().Should().BeTrue();
        plan.GetProperty("documents").GetProperty("used").GetInt32().Should().Be(3, "an example's copy is outside the count");
        plan.GetProperty("imports").GetProperty("used").GetInt32().Should().Be(0, "it is not one of the month's imports");

        // The limit itself is where it was: an ordinary fourth document is still refused, and so is a copy of the example.
        (await client.PostAsJsonAsync("/api/documents", new { title = "Fourth" })).StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var id = body.GetProperty("id").GetGuid();
        (await client.PostAsync($"/api/documents/{id}/duplicate", null)).StatusCode
            .Should().Be(HttpStatusCode.PaymentRequired, "a duplicate of the example is an ordinary document");

        // And it is theirs: in the list, and it opens.
        (await client.GetAsync($"/api/documents/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var db = CreateDbContext();
        (await db.Documents.CountAsync(d => d.OwnerId == author)).Should().Be(4);
    }

    [Fact]
    public async Task Opening_the_same_example_again_returns_the_same_document()
    {
        var author = await FreeAuthorWith(0);
        var client = As(author);

        var first = await OpenedId(client, Table);
        var again = await Open(client, " Booktabs-Table ");
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await Json(again);
        body.GetProperty("id").GetGuid().Should().Be(first);
        body.GetProperty("created").GetBoolean().Should().BeFalse();

        // Another example is another document; another reader gets their own copy.
        (await OpenedId(client, Equations)).Should().NotBe(first);
        (await OpenedId(As(await FreeAuthorWith(0)), Table)).Should().NotBe(first);

        await using var db = CreateDbContext();
        (await db.Documents.CountAsync(d => d.OwnerId == author && d.ExampleSlug == Table)).Should().Be(1);
    }

    [Fact]
    public async Task Two_opens_at_once_end_on_one_document()
    {
        var author = await FreeAuthorWith(0);
        var client = As(author);

        var ids = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => OpenedId(client, Table)));

        ids.Distinct().Should().HaveCount(1);
        await using var db = CreateDbContext();
        (await db.Documents.IgnoreQueryFilters().CountAsync(d => d.OwnerId == author)).Should().Be(1);
    }

    [Fact]
    public async Task A_copy_in_the_trash_is_replaced_by_a_fresh_one_and_restored_it_is_an_ordinary_document()
    {
        var author = await FreeAuthorWith(3);
        var client = As(author);
        var first = await OpenedId(client, Table);
        (await client.DeleteAsync($"/api/documents/{first}")).IsSuccessStatusCode.Should().BeTrue();

        var second = await OpenedId(client, Table);
        second.Should().NotBe(first);

        // The trashed copy can't come back as a second copy outside the count: it needs room like any document.
        (await client.PostAsync($"/api/documents/{first}/restore", null)).StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        await using (var db = CreateDbContext())
            (await db.Documents.IgnoreQueryFilters().SingleAsync(d => d.Id == first)).DeletedAt.Should().NotBeNull("it stays in the Trash");

        // With room, it comes back, counted.
        var other = await CreateDbContextDocumentAsync(author);
        (await client.DeleteAsync($"/api/documents/{other}")).IsSuccessStatusCode.Should().BeTrue();
        (await client.PostAsync($"/api/documents/{first}/restore", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await using (var db = CreateDbContext())
        {
            (await db.Documents.SingleAsync(d => d.Id == first)).ExampleSlug.Should().BeNull();
            (await db.Documents.SingleAsync(d => d.Id == second)).ExampleSlug.Should().Be(Table);
        }
        var plan = await client.GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("documents").GetProperty("used").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task The_only_copy_restored_from_the_trash_stays_outside_the_count()
    {
        var author = await FreeAuthorWith(3);
        var client = As(author);
        var id = await OpenedId(client, Table);
        (await client.DeleteAsync($"/api/documents/{id}")).IsSuccessStatusCode.Should().BeTrue();

        (await client.PostAsync($"/api/documents/{id}/restore", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await OpenedId(client, Table)).Should().Be(id);
        var plan = await client.GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("documents").GetProperty("used").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task The_copy_holds_the_example_s_blocks_and_preamble()
    {
        var author = await FreeAuthorWith(0);
        var client = As(author);

        var table = await OpenedId(client, Table);
        var equations = await OpenedId(client, Equations);

        await using var db = CreateDbContext();
        var tableBlocks = await db.Blocks.Where(b => b.DocumentId == table).Select(b => b.Type).ToListAsync();
        tableBlocks.Should().Contain("table");
        var equationBlocks = await db.Blocks.Where(b => b.DocumentId == equations).OrderBy(b => b.SortOrder).ToListAsync();
        equationBlocks.Select(b => b.Type).Should().Contain("equation").And.Contain("paragraph");
        string.Join("\n", equationBlocks.Select(b => b.Content.RootElement.GetRawText())).Should().Contain("omega_0");

        // The preamble's packages came with it, as an import keeps them (siunitx is what \unit needs to compile).
        var doc = await db.Documents.SingleAsync(d => d.Id == table);
        doc.LatexPackages.Should().Contain("siunitx");
        doc.Title.Should().Be("A plain booktabs table");
    }

    [Fact]
    public async Task Every_example_in_the_build_is_listed_and_reads_as_LaTeX_without_errors()
    {
        BlogExamples.All.Should().NotBeEmpty();
        BlogExamples.All.Select(e => e.Slug).Should().OnlyHaveUniqueItems().And.Contain([Table, Equations]);
        // Every line of the index is offered: none dropped for a missing file or an empty title.
        var asm = typeof(BlogExamples).Assembly;
        using (var index = new StreamReader(asm.GetManifestResourceStream("BlogExamples.index.json")!))
            JsonDocument.Parse(await index.ReadToEndAsync()).RootElement.GetArrayLength().Should().Be(BlogExamples.All.Count);
        asm.GetManifestResourceNames().Count(n => n.StartsWith("BlogExamples.") && n.EndsWith(".tex"))
            .Should().Be(BlogExamples.All.Count, "every .tex in the folder is in the index");

        var latex = Fixture.Factory.Services.GetRequiredService<ILatexParser>();
        var lml = Fixture.Factory.Services.GetRequiredService<ILmlTextParser>();
        foreach (var example in BlogExamples.All)
        {
            var source = BlogExamples.Latex(example);
            PastedText.IsWholeDocument(source).Should().BeTrue($"{example.Slug} is a complete document");
            Lilia.Engines.TexSafety.TexSourceGuard.Violation(source).Should().BeNull($"{example.Slug} must compile under the guard");
            var problems = new List<string>();
            var read = await PastedText.ParseAsync(source, "LATEX", latex, lml, true, (ex, why) => problems.Add($"{why}: {ex.Message}"));
            problems.Should().BeEmpty($"{example.Slug} reads without errors");
            read.Fallback.Should().BeNull($"{example.Slug} is read as LaTeX, not kept as one raw block");
            read.Blocks.Should().NotBeEmpty($"{example.Slug} has content");
            // 10 Dec 2026: the siunitx and xRightarrow posts' examples are sentences with inline commands (\qty, \num,
            // $\xRightarrow…$), so a paragraph that keeps a LaTeX command counts too; plain prose alone still doesn't.
            read.Blocks.Should().Contain(b => b.Type == "table" || b.Type == "equation" || b.Type == "figure"
                    || (b.Type == "paragraph" && PastedText.ContentJson(b).RootElement.GetRawText().Contains("\\\\")),
                $"{example.Slug} shows a table, an equation, a figure or a paragraph with LaTeX commands");
        }
    }

    private async Task<Guid> CreateDbContextDocumentAsync(string ownerId)
    {
        await using var db = CreateDbContext();
        return await db.Documents.Where(d => d.OwnerId == ownerId && d.ExampleSlug == null).Select(d => d.Id).FirstAsync();
    }
}
