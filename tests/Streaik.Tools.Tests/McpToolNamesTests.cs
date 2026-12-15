using System.Text.Json;

namespace Streaik.Tools.Tests;

public sealed class McpToolNamesTests
{
    [Fact]
    public void AllocatesSharedNamingFixtureIndependentlyOfDiscoveryOrderAndRegistration()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "mcp-tool-names.json")));
        var reserved = fixture.RootElement.GetProperty("reserved").Deserialize<string[]>()!;
        var cases = fixture.RootElement.GetProperty("cases").Deserialize<string[][]>()!;
        var candidates = cases.Select(row => (Tool: new McpToolNames.Candidate(new(row[0], row[2]), row[1], row.ElementAtOrDefault(4)), Expected: row[3])).ToArray();
        var moved = candidates.Select(item => item.Tool.Identity.Server == "same-a"
            ? (Tool: item.Tool with { Identity = item.Tool.Identity with { Server = "plugin:new-registration/a" } }, item.Expected) : item).ToArray();
        foreach (var order in new[] { candidates, candidates.Reverse().ToArray(), moved })
        {
            var names = McpToolNames.Allocate(order.Select(item => item.Tool), reserved);
            foreach (var item in order) Assert.Equal(item.Expected, names[item.Tool.Identity]);
            Assert.Equal(candidates.Length, names.Values.Distinct(StringComparer.Ordinal).Count());
        }
    }
}
