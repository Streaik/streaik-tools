using System.Text.Json;
using Streaik.Tools;
using Xunit;

namespace Streaik.Tools.Tests;

public sealed class SelectModelDefinitionTests
{
    [Fact]
    public void Preserves_candidate_order_and_nested_native_ids_without_enabling_agent_execution()
    {
        using var options = JsonDocument.Parse("""{"models":["fireworks/accounts/team/models/my-model","openai/gpt-6-luna","anthropic/claude-sonnet-4-6"]}""");
        var definition = SelectModelDefinition.ParseOptions(options.RootElement);
        Assert.Equal(new[] { "fireworks/accounts/team/models/my-model", "openai/gpt-6-luna", "anthropic/claude-sonnet-4-6" }, definition.Models);
        Assert.False(HostedToolsJson.IsHostedKind(SelectModelDefinition.Name));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"models":[null,"openai/gpt-6-luna"]}""")]
    [InlineData("""{"models":["openai/ ","openai/gpt-6-luna"]}""")]
    [InlineData("""{"models":["openai/gpt-4.1-mini","openai/gpt-6-luna"],"models":[]}""")]
    [InlineData("""{"models":["openai/gpt-4.1-mini","openai/gpt-6-luna"],"execution":"server"}""")]
    public void Rejects_invalid_or_extra_options(string options)
    {
        using var document = JsonDocument.Parse(options);
        Assert.Throws<JsonException>(() => SelectModelDefinition.ParseOptions(document.RootElement));
    }
}
