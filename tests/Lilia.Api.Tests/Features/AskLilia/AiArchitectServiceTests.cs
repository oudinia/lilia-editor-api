using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Moq;

namespace Lilia.Api.Tests.Features.AskLilia;

/// <summary>
/// Unit tests for the AiArchitectService response-parsing helpers. These are
/// pure (no AI / DB), covering the robustness of extracting the model's
/// {reply, operations} JSON from prose / fenced output.
/// </summary>
public class AiArchitectServiceTests
{
    [Fact]
    public void ParseResponse_ParsesCleanJson()
    {
        var raw = """
            {"reply":"Here is a skeleton.","operations":[
              {"op":"add","afterId":null,"block":{"type":"abstract","content":{"title":"Abstract","text":"[summary]"}}},
              {"op":"add","afterId":null,"block":{"type":"heading","content":{"text":"Introduction","level":1}}}
            ]}
            """;

        var (reply, ops) = AiArchitectService.ParseResponse(raw);

        reply.Should().Be("Here is a skeleton.");
        ops.Should().HaveCount(2);
        ops[0].Op.Should().Be("add");
        ops[0].Block!.Type.Should().Be("abstract");
        ops[1].Block!.Type.Should().Be("heading");
    }

    [Fact]
    public void ParseResponse_StripsFencesAndSurroundingProse()
    {
        var raw = """
            Sure! Here's my proposal:

            ```json
            {"reply":"Added a methods section.","operations":[{"op":"add","afterId":"abc","block":{"type":"paragraph","content":{"text":"[describe the method]"}}}]}
            ```

            Let me know if you'd like to iterate.
            """;

        var (reply, ops) = AiArchitectService.ParseResponse(raw);

        reply.Should().Be("Added a methods section.");
        ops.Should().HaveCount(1);
        ops[0].AfterId.Should().Be("abc");
    }

    [Fact]
    public void ParseResponse_DropsInvalidOpsAndOutOfVocabTypes()
    {
        var raw = """
            {"reply":"ok","operations":[
              {"op":"frobnicate","id":"x"},
              {"op":"add","block":{"type":"wormhole","content":{}}},
              {"op":"remove","id":"keep-me"},
              {"op":"add","afterId":null,"block":{"type":"equation","content":{"latex":"x=1","displayMode":true}}}
            ]}
            """;

        var (_, ops) = AiArchitectService.ParseResponse(raw);

        ops.Should().HaveCount(2);
        ops.Should().Contain(o => o.Op == "remove" && o.Id == "keep-me");
        ops.Should().Contain(o => o.Op == "add" && o.Block!.Type == "equation");
    }

    [Fact]
    public void ParseResponse_NonJsonBecomesReplyWithNoOps()
    {
        var raw = "What kind of document are you writing — a paper, thesis, or talk?";

        var (reply, ops) = AiArchitectService.ParseResponse(raw);

        reply.Should().Be(raw);
        ops.Should().BeEmpty();
    }

    [Fact]
    public void ExtractJsonObject_HandlesNestedBracesAndStrings()
    {
        var raw = "noise {\"a\":{\"b\":\"}{ not a brace }{\"}} trailing";

        var json = AiArchitectService.ExtractJsonObject(raw);

        json.Should().NotBeNull();
        var doc = JsonDocument.Parse(json!);
        doc.RootElement.GetProperty("a").GetProperty("b").GetString().Should().Be("}{ not a brace }{");
    }

    [Fact]
    public void ExtractJsonObject_ReturnsNullWhenNoObject()
    {
        AiArchitectService.ExtractJsonObject("just prose, no json here").Should().BeNull();
    }

    // 1 Dec 2026: a Free account's outline ran on Sonnet 5.5 (8 credits of 75); Free now gets the Free model.
    private static IAiCatalogService Catalog()
    {
        var c = new Mock<IAiCatalogService>();
        c.Setup(x => x.DefaultModelId()).Returns("claude-sonnet-5-5");
        c.Setup(x => x.Get("claude-haiku-5-5")).Returns(new AiModel { Id = "claude-haiku-5-5" });
        c.Setup(x => x.IsAllowedFor(It.IsAny<string>(), It.IsAny<string>())).Returns(true);
        return c.Object;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("free")]
    [InlineData("FREE")]
    public void ChooseModel_free_accounts_get_the_free_model_even_when_another_is_requested(string? slug)
    {
        AiArchitectService.ChooseModel(slug, "claude-haiku-5-5", null, Catalog()).Should().Be("claude-haiku-5-5");
        AiArchitectService.ChooseModel(slug, "claude-haiku-5-5", "claude-opus-5-5", Catalog()).Should().Be("claude-haiku-5-5");
    }

    [Fact]
    public void ChooseModel_paid_plans_keep_the_default_or_an_allowed_request()
    {
        AiArchitectService.ChooseModel("pro", "claude-haiku-5-5", null, Catalog()).Should().Be("claude-sonnet-5-5");
        AiArchitectService.ChooseModel("pro", "claude-haiku-5-5", "claude-opus-5-5", Catalog()).Should().Be("claude-opus-5-5");
    }

    [Fact]
    public void ChooseModel_without_a_free_model_configured_free_gets_the_default()
    {
        AiArchitectService.ChooseModel("free", null, null, Catalog()).Should().Be("claude-sonnet-5-5");
    }

    [Fact]
    public void ParseResponse_unwraps_a_reply_that_holds_the_whole_json_object()
    {
        // 1 Dec 2026: the second outline answer showed raw JSON in the chat because the model nested it in "reply".
        var inner = "{\"reply\": \"Here is a four-section outline.\", \"operations\": [{\"op\": \"add\", \"type\": \"heading\", \"content\": {\"text\": \"Introduction\", \"level\": 1}}]}";
        var raw = JsonSerializer.Serialize(new { reply = inner, operations = Array.Empty<object>() });

        var (reply, _) = AiArchitectService.ParseResponse(raw);

        reply.Should().Be("Here is a four-section outline.");
    }
}
