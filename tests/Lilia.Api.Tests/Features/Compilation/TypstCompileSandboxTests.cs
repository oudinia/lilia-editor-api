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
        var fonts = TypstSandbox.FindFontBinds(null).Count > 0;
        psi.Environment.Keys.Should().BeEquivalentTo(fonts ? ["PATH", "HOME", "LANG", "TYPST_FONT_PATHS"] : new[] { "PATH", "HOME", "LANG" },
            "the API's environment (its secrets) stays out");
        if (fonts) psi.Environment["TYPST_FONT_PATHS"].Should().Be(TypstSandbox.FontsInSandbox);
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public void TeX_Live_s_Amiri_and_STIX_Two_are_bound_in_read_only_at_their_real_paths()
    {
        var binds = TypstSandbox.FindFontBinds(null);
        binds.Select(b => b.Target).Should().Equal($"{TypstSandbox.FontsInSandbox}/amiri", $"{TypstSandbox.FontsInSandbox}/stix2");
        binds.Should().OnlyContain(b => Directory.Exists(b.Source) && TypstSandbox.RealPath(b.Source) == b.Source, "a bind of a link would show the link");
        File.Exists(Path.Combine(binds[0].Source, "Amiri-Regular.ttf")).Should().BeTrue();

        var args = TypstSandbox.SandboxArguments("/tmp/w", "/x/typst", binds).ToList();
        foreach (var (source, target) in binds)
            args.Should().ContainInConsecutiveOrder("--ro-bind-try", source, target);
        args.IndexOf("--bind").Should().BeGreaterThan(args.IndexOf(binds[^1].Target), "the folder binds come before the work folder's");
    }

    [Fact]
    public void A_link_is_resolved_to_its_target()
    {
        var root = Path.Combine(Path.GetTempPath(), $"realpath-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "real", "fonts"));
        Directory.CreateSymbolicLink(Path.Combine(root, "link"), Path.Combine(root, "real"));
        try
        {
            TypstSandbox.RealPath(Path.Combine(root, "link", "fonts")).Should().Be(Path.Combine(TypstSandbox.RealPath(root), "real", "fonts"));
        }
        finally { Directory.Delete(root, recursive: true); }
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
    public async Task Arabic_and_Persian_are_set_in_Amiri_in_the_sandbox()
    {
        TypstEnvironment.Require();
        var service = Fixture.Factory.Services.GetRequiredService<ITypstCompileService>();
        var pdf = await service.CompileAsync("#set text(lang: \"ar\", dir: rtl)\n= مقدمة\n\nهذا نص عربي. این یک متن فارسی است.", TypstOutputFormat.Pdf);
        pdf.Success.Should().BeTrue($"compile failed: {pdf.Error}");
        // The PDF names its embedded fonts (/BaseFont /XXXXXX+Amiri-Regular).
        System.Text.Encoding.Latin1.GetString(pdf.Output!).Should().Contain("Amiri").And.NotContain("DejaVuSans");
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
