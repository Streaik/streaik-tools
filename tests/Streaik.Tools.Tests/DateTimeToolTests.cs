using System.Text.Json;

namespace Streaik.Tools.Tests;

public sealed class DateTimeToolTests
{
    [Fact]
    public async Task Clock_works_without_mcp_or_a_search_model_and_returns_utc_only()
    {
        var descriptor = Assert.IsType<DateTimeToolDefinition>(HostedToolsJson.ParseNamedOptions("date_time", DescriptorTests.Element("{}")));
        Assert.Throws<JsonException>(() => HostedToolsJson.ParseNamedOptions("date_time", DescriptorTests.Element("""{"model":"openai/test"}""")));
        await using var turn = await HostedToolTurn.CreateAsync([descriptor], ToolCaller.Direct, new(), functionPrefix: "host_");
        var function = Assert.Single(turn.Functions());
        Assert.Equal("host_get_current_date_time", function.Name);
        Assert.Empty(function.InputSchema.GetProperty("properties").EnumerateObject());
        Assert.Null(turn.Instructions);
        var before = DateTime.UtcNow;
        var outcome = Assert.IsType<McpCallOutcome.Completed>(await turn.InvokeAsync(function.Name, "clock", DescriptorTests.Element("{}")));
        var time = Assert.Single(outcome.Output.EnumerateObject());
        Assert.Equal("utcNow", time.Name);
        Assert.Equal(DateTimeKind.Utc, time.Value.GetDateTime().Kind);
        Assert.InRange(time.Value.GetDateTime(), before, DateTime.UtcNow);
    }
}
