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

    [Theory]
    [InlineData("date_time")]
    [InlineData("resource_search")]
    [InlineData("skill_discovery")]
    public void Built_in_descriptor_round_trips_optional_tool_options(string name)
    {
        var options = DescriptorTests.Element("""{"allowed_callers":["programmatic"],"defer_loading":false}""");
        var descriptor = Assert.IsAssignableFrom<DeferredHostedToolDefinition>(HostedToolsJson.ParseNamedOptions(name, options));
        Assert.False(descriptor.DeferLoading);
        Assert.False(descriptor.Allows(ToolCaller.Direct));
        Assert.True(descriptor.Allows(ToolCaller.Programmatic));
        var wire = JsonSerializer.SerializeToElement<HostedToolDefinition>(descriptor, HostedToolsJson.Options);
        Assert.Equal(JsonValueKind.False, wire.GetProperty("defer_loading").ValueKind);
        Assert.Equal("programmatic", wire.GetProperty("allowed_callers")[0].GetString());
        Assert.Throws<JsonException>(() => HostedToolsJson.ParseNamedOptions(name, DescriptorTests.Element("""{"allowed_callers":[]}""")));
    }

    [Fact]
    public async Task Search_returns_only_deferred_built_ins_for_this_caller_and_they_remain_dispatchable()
    {
        HostedToolDefinition[] descriptors = [new DateTimeToolDefinition { DeferLoading = true, AllowedCallers = [ToolCaller.Programmatic] },
            new ToolSearchDefinition()];
        var input = DescriptorTests.Element("""{"goal":"date and time"}""");
        await using var direct = await HostedToolTurn.CreateAsync(descriptors, ToolCaller.Direct, new());
        Assert.False(direct.Owns(HostedToolTurn.CurrentDateTime));
        var absent = Assert.IsType<McpCallOutcome.Completed>(await direct.InvokeAsync(HostedToolTurn.ToolSearch, "search-1", input));
        Assert.Equal(0, absent.Output.GetProperty("selectedTools").GetArrayLength());

        await using var program = await HostedToolTurn.CreateAsync(descriptors, ToolCaller.Programmatic, new());
        Assert.True(Assert.Single(program.Functions(), tool => tool.Name == HostedToolTurn.CurrentDateTime).DeferLoading);
        var present = Assert.IsType<McpCallOutcome.Completed>(await program.InvokeAsync(HostedToolTurn.ToolSearch, "search-2", input));
        Assert.Equal(HostedToolTurn.CurrentDateTime, present.Output.GetProperty("selectedTools")[0].GetProperty("name").GetString());
        Assert.IsType<McpCallOutcome.Completed>(await program.InvokeAsync(HostedToolTurn.CurrentDateTime, "clock", DescriptorTests.Element("{}")));
    }
}
