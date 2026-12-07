using System.Net;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Import.Models;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.Export;

/// <summary>
/// TeX SE 770380 (launch-bot #313, 5 Dec 2026): a document LaTeX stops on (an unclosed \textit, "File ended while scanning
/// use of \textit", no PDF) made the PDF export answer 500. It is the document's error, not the server's: 422 with LaTeX's
/// lines, which the preview shows.
/// </summary>
public class ExportPdfCompileErrorTests(TestDatabaseFixture fixture) : IntegrationTestBase(fixture)
{
    private const string Failure = "LaTeX compilation failed:\n! File ended while scanning use of \\textit.\n! Emergency stop.";

    /// <summary>The export as the compile answers a document LaTeX stops on.</summary>
    private sealed class FailingExport : IDocumentExportService
    {
        public Task<ExportDocument> BuildExportDocumentAsync(Guid documentId) => throw new NotSupportedException();
        public Task<byte[]> ExportToDocxAsync(Guid documentId) => throw new NotSupportedException();
        public Task<byte[]> ExportToPdfAsync(Guid documentId) => throw new LatexCompileException(Failure);
        public Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint = null) =>
            throw new LatexCompileException(Failure);
        public Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint, string? lookTheme, bool printSafe) =>
            throw new LatexCompileException(Failure);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?download=true")]
    public async Task A_document_LaTeX_stops_on_is_a_422_with_its_lines_not_a_500(string query)
    {
        var owner = $"pdf422-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "Runaway");
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"Texte."}""");
        await using var factory = Fixture.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            foreach (var d in s.Where(d => d.ServiceType == typeof(IDocumentExportService)).ToList()) s.Remove(d);
            s.AddScoped<IDocumentExportService, FailingExport>();
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", owner);

        var res = await client.GetAsync($"/api/documents/{doc.Id}/export/pdf{query}");

        res.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, await res.Content.ReadAsStringAsync());
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetString().Should().Be("latex_compile_failed");
        body.GetProperty("message").GetString().Should().Contain(@"File ended while scanning use of \textit");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task An_unclosed_textit_is_a_compile_error_of_the_document()
    {
        const string tex = "\\documentclass[12pt]{article}\n\\begin{document}\nTexte.\n\\textit{Le Degré zéro de l'écriture et en 1959 un article\n\\end{document}\n";

        var act = () => new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance).RenderToPdfTolerantWithProblemsAsync(tex, timeout: 60);

        (await act.Should().ThrowAsync<LatexCompileException>()).Which.Message.Should().Contain(@"\textit");
    }
}
