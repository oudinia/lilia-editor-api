using FluentAssertions;
using Lilia.Api.Features.Steps.Services;
using Xunit;

namespace Lilia.Api.Tests.Features.Steps;

/// <summary>The entry point's fields, made safe to keep (30 Nov 2026): page paths only, ids hidden, plain words.</summary>
public class StepEntryPointTests
{
    [Theory]
    [InlineData("/connect", "/connect")]
    [InlineData("/new?example=ieee-paper&utm_source=x", "/new?example=ieee-paper")]
    [InlineData("/oauth/authorize?client_id=abc&redirect_uri=https://x", "/oauth/authorize")]
    [InlineData("/shared/k9QzX2mPq7rT4vWb8nYc", "/shared/{id}")]
    [InlineData("/documents/0b0c1d2e-0000-4000-8000-123456789abc", "/documents/{id}")]
    [InlineData("/auth/callback?token=secret-token#x", "/auth/callback")]
    [InlineData("/blog/examples/Thesis-Template", "/blog/examples/thesis-template")]
    [InlineData("/a b/<script>", "/{id}/{id}")]
    public void A_path_keeps_its_words_and_hides_ids_and_the_query(string raw, string expected) =>
        StepEntryPoint.Path(raw).Should().Be(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://evil.example/connect")]
    [InlineData("//evil.example")]
    [InlineData("connect")]
    public void Anything_but_a_path_is_refused(string? raw) => StepEntryPoint.Path(raw).Should().BeNull();

    [Fact]
    public void The_detail_keeps_plain_words_and_a_host_name_only()
    {
        StepEntryPoint.Detail("Newsletter", "chatgpt", "www.ChatGPT.com").Should().Be("utm=newsletter; ref=chatgpt; from=chatgpt.com");
        StepEntryPoint.Detail("a b", "x@y.com", "not a host").Should().BeNull("an address, spaces or a non-host are dropped");
        StepEntryPoint.Detail(new string('a', 80), null, "http://x.com/path").Should().BeNull();
    }
}
