using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Tools.Tests;

public sealed class DescriptorTests
{
    [Fact]
    public void McpRoundTripsTheDirectUrlWireShape()
    {
        const string json = """
            {"server_label":"docs","type":"mcp","server_url":"https://example.test/Mcp?Scope=A",
             "allowed_callers":["direct","programmatic"],"allowed_tools":{"read_only":true,"tool_names":["find"]},
             "authorization":"access-token","defer_loading":true,"headers":{"X-Region":"eu"},
             "require_approval":{"always":{"tool_names":["find"]},"never":{"read_only":true}},"server_description":"Docs"}
            """;
        var descriptor = Assert.IsType<McpToolDefinition>(Parse(json));
        Assert.Equal("https://example.test/Mcp?Scope=A", descriptor.ServerUrl.AbsoluteUri);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonSerializer.SerializeToNode<HostedToolDefinition>(descriptor, HostedToolsJson.Options)));
        Assert.True(McpApprovalPolicy.RequiresReview(descriptor.RequireApproval, "find", true));
        Assert.False(McpApprovalPolicy.RequiresReview(descriptor.RequireApproval, "other", true));
        Assert.True(McpApprovalPolicy.RequiresReview(descriptor.RequireApproval, "other", false));
    }

    [Theory]
    [InlineData("[\"find\"]", "\"always\"", true)]
    [InlineData("null", "null", true)]
    [InlineData("{}", "\"never\"", false)]
    public void McpAcceptsUnionAlternatives(string allowed, string approval, bool review)
    {
        var descriptor = Assert.IsType<McpToolDefinition>(Parse($$"""
            {"type":"mcp","server_label":"docs","server_url":"https://example.test","allowed_tools":{{allowed}},"require_approval":{{approval}}}
            """));
        Assert.Equal(review, McpApprovalPolicy.RequiresReview(descriptor.RequireApproval, "find", false));
    }

    [Theory]
    [InlineData(",\"connector_id\":\"connector_gmail\"")]
    [InlineData(",\"tunnel_id\":null")]
    [InlineData(",\"allowed_callers\":[]")]
    [InlineData(",\"allowed_callers\":[2]")]
    [InlineData(",\"allowed_callers\":[\"DIRECT\"]")]
    [InlineData(",\"allowed_tools\":{\"tool_names\":[null]}")]
    [InlineData(",\"require_approval\":\"sometimes\"")]
    [InlineData(",\"server_label\":\"second\"")]
    public void McpRejectsUnsupportedOrInvalidFields(string extra) => Assert.Throws<JsonException>(() => Parse($$"""
        {"type":"mcp","server_label":"docs","server_url":"https://example.test"{{extra}}}
        """));

    [Fact]
    public void SkillsAreFlatWithOpenAiEntries()
    {
        const string json = """
            {"type":"skills","allowed_callers":["direct"],"skills":[
              {"type":"inline","description":"Describe","name":"demo","source":{"type":"base64","media_type":"application/zip","data":"AQID"}},
              {"skill_id":"openai/skill_1","version":"latest","type":"skill_reference"}]}
            """;
        var descriptor = Assert.IsType<SkillsToolDefinition>(Parse(json));
        Assert.Collection(descriptor.Skills, skill => Assert.IsType<InlineSkill>(skill), skill => Assert.IsType<SkillReference>(skill));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), JsonSerializer.SerializeToNode<HostedToolDefinition>(descriptor, HostedToolsJson.Options)));
        Assert.Throws<JsonException>(() => Parse("""{"type":"skills","environment":null,"skills":[]}"""));
        Assert.Throws<JsonException>(() => Parse("""{"type":"skills","skills":[{"type":"skill_reference","skill_id":"intro","version":"0"}]}"""));
    }

    [Fact]
    public void SkillVariantDefaultsAndEntryLimitAreSupported()
    {
        const string reference = """{"skill_id":"a"}""";
        var allowed = Assert.IsType<SkillsToolDefinition>(Parse("{\"type\":\"skills\",\"skills\":[" + string.Join(',', Enumerable.Repeat(reference, 200)) + "]}"));
        Assert.All(allowed.Skills, skill => Assert.IsType<SkillReference>(skill));
        Assert.Throws<JsonException>(() => Parse("{\"type\":\"skills\",\"skills\":[" + string.Join(',', Enumerable.Repeat(reference, 201)) + "]}"));
    }

    internal static HostedToolDefinition Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return HostedToolsJson.Parse(document.RootElement);
    }

    internal static JsonElement Element(string json) => JsonSerializer.Deserialize<JsonElement>(json);
}
