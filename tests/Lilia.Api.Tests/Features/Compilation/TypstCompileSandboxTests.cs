using FluentAssertions;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Export.Typst;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.Compilation;

/// <summary>
/// The LaTeX app's Typst engine in the sandbox (13 Dec 2026, the Typst beta audit B6): the API's
/// <see cref="ITypstCompileService"/> runs <c>typst</c> through <see cref="TypstSandbox"/> (bubblewrap: no network, only
/// the compile's folder writable), as the Typst app does; without a sandbox (the tests' own <c>new TypstCompileService()</c>)
/// it runs the binary as before. The real compiles need Typst and bubblewrap: RequiresTeX.
/// </summary>
public class TypstCompileSandboxTests : IntegrationTestBase
{
    public TypstCompileSandboxTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static TypstSandbox Sandbox(string? mode = null) => new(
        new ConfigurationBuilder().AddInMemoryCollection(mode is null ? [] : [new("TypstApp:Sandbox", mode)]).Build(),
        NullLogger<TypstSandbox>.Instance);

    [Fact]
    public void The_api_s_compile_service_is_sandboxed()
    {
        var service = Fixture.Factory.Services.GetRequiredService<ITypstCompileService>();
        service.Should().BeOfType<TypstCompileService>().Which.Sandboxed.Should().BeTrue();
    }

    [Fact]
    public void A_sandboxed_compile_runs_bubblewrap_cut_off_from_the_network_and_writing_only_its_folder()
    {
        File.Exists("/usr/bin/bwrap").Should().BeTrue("production runs Typst in bubblewrap (/usr/bin/bwrap)");
        var dir = Path.Combine(Path.GetTempPath(), "typst-compile-test");
        var psi = new TypstCompileService(sandbox: Sandbox()).Prepare("/home/someone/.local/bin/typst", dir,
            ["compile", "--root", dir, $"{dir}/main.typ", $"{dir}/main.pdf"]);

        psi.FileName.Should().Be("/usr/bin/bwrap");
        var args = psi.ArgumentList.ToList();
        args.Should().Contain(["--unshare-all", "--die-with-parent", "--cap-drop", "ALL"]);
        var separator = args.IndexOf("--");
        args.Skip(separator + 1).Should().Equal(TypstSandbox.BinaryInSandbox, "compile", "--root", dir, $"{dir}/main.typ", $"{dir}/main.pdf");
        // The one writable bind is the compile's folder.
        args.Select((a, i) => (a, i)).Where(x => x.a == "--bind").Select(x => args[x.i + 1]).Should().Equal(dir);
        psi.Environment.Keys.Should().BeEquivalentTo(["PATH", "HOME", "LANG"], "the API's environment (its secrets) stays out");
    }

    [Fact]
    public void Without_a_sandbox_or_set_to_none_typst_runs_bare()
    {
        var bare = new TypstCompileService().Prepare("/x/typst", "/tmp/w", ["compile", "a.typ"]);
        bare.FileName.Should().Be("/x/typst");
        bare.ArgumentList.Should().Equal("compile", "a.typ");
        new TypstCompileService().Sandboxed.Should().BeFalse();
        new TypstCompileService(sandbox: Sandbox("none")).Sandboxed.Should().BeFalse();
    }

    [Fact]
    public async Task Without_bubblewrap_a_compile_fails_instead_of_running_bare()
    {
        TypstEnvironment.Require();
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("TypstApp:Bwrap", "/nonexistent/bwrap")]).Build();
        var service = new TypstCompileService(sandbox: new TypstSandbox(config, NullLogger<TypstSandbox>.Instance));
        var result = await service.CompileAsync("= Hello", TypstOutputFormat.Svg);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("sandbox").And.Contain("bubblewrap");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_api_s_service_compiles_svg_and_pdf_and_evaluates_in_the_sandbox()
    {
        TypstEnvironment.Require();
        var service = Fixture.Factory.Services.GetRequiredService<ITypstCompileService>();

        var svg = await service.CompileAsync("= Hello\n\nA *bold* paragraph, $a^2 + b^2 = c^2$.", TypstOutputFormat.Svg);
        svg.Success.Should().BeTrue($"compile failed: {svg.Error}");
        System.Text.Encoding.UTF8.GetString(svg.Output!).Should().Contain("<svg");

        var pdf = await service.CompileAsync("= Two pages\n\nOne.\n#pagebreak()\nTwo.", TypstOutputFormat.Pdf,
            new Dictionary<string, string> { ["refs/note.txt"] = "a sibling file" }, null, "1 + 2", default);
        pdf.Success.Should().BeTrue($"compile failed: {pdf.Error}");
        pdf.Output![..5].Should().Equal("%PDF-"u8.ToArray());
        pdf.Evaluated.Should().Be("3", "typst eval runs in the same sandbox and folder");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task In_the_sandbox_typst_has_no_network()
    {
        TypstEnvironment.Require();
        // A package in this machine's own Typst cache (~/.cache/typst/packages) compiles bare; the sandbox sees neither
        // that cache nor the network, so the import fails.
        const string source = "#import \"@preview/oxifmt:0.2.1\": strfmt\n#strfmt(\"{} + {}\", 1, 2)";
        var cached = Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache", "typst", "packages", "preview", "oxifmt", "0.2.1"));
        if (cached) (await new TypstCompileService().CompileAsync(source, TypstOutputFormat.Svg)).Success.Should().BeTrue("bare Typst reads its cache");

        var service = Fixture.Factory.Services.GetRequiredService<ITypstCompileService>();
        var result = await service.CompileAsync(source, TypstOutputFormat.Svg);
        result.Success.Should().BeFalse();
        result.Error.Should().Contain("package");
    }
}
