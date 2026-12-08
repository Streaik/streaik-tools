using System.IO.Compression;
using System.Text.Json;
using Streaik.Tools;

namespace Streaik.Tools.Tests;

public sealed class SkillDiscoveryTests
{
    [Fact]
    public async Task Decision_discovery_is_lazy_and_configured_skills_remain_independent()
    {
        var bytes = Archive("packing-guide");
        var configured = new SkillsToolDefinition
        {
            Skills = [new InlineSkill { Name = "packing-guide", Description = "Packing guide.", Source = new()
                { Type = "base64", MediaType = "application/zip", Data = Convert.ToBase64String(bytes) } }]
        };
        var lists = 0;
        var downloads = 0;
        var decisions = 0;
        var access = new HostedToolAccess(ResolveSkill: (reference, _) =>
        {
            downloads++;
            Assert.Equal("openai/packing", reference.SkillId);
            Assert.Equal("3", reference.Version);
            return ValueTask.FromResult<Stream>(new MemoryStream(bytes));
        }, ListSkills: _ =>
        {
            lists++;
            return Task.FromResult(new SkillDiscoveryCatalog([new("openai/packing", "packing-guide", "Packing directions", "3")]));
        });
        var definition = HostedToolsJson.Parse(JsonSerializer.SerializeToElement(new { type = "skill_discovery", model = "fixture/decision" }));
        await using var turn = await HostedToolTurn.CreateAsync([configured, definition], ToolCaller.Direct, access,
            resolveSearchModel: (model, _) =>
            {
                Assert.Equal("fixture/decision", model);
                return Task.FromResult<HostedSearchRoute?>(new(Decide: (body, _) =>
                {
                    decisions++;
                    Assert.Contains("Packing directions", body.GetRawText());
                    Assert.DoesNotContain("Use the blue crate.", body.GetRawText());
                    return Task.FromResult(JsonSerializer.Deserialize<JsonElement>("""{"answers":{"item_0":{"type":"boolean","probability":0.96}}}"""));
                }, Complete: (_, _, _) => throw new InvalidOperationException("The Decisions route should win.")));
            });
        Assert.Equal(0, lists);
        Assert.Contains("packing-guide", turn.Instructions);
        Assert.DoesNotContain("openai/packing", turn.Instructions);
        Assert.Equal(5, turn.Functions().Select(f => f.Name).Distinct().Count());

        var found = await Invoke("discover_skills", new { query = "box storage" });
        Assert.Equal("openai/packing", found.GetProperty("skills")[0].GetProperty("skill_id").GetString());
        Assert.Equal((1, 1, 0), (lists, decisions, downloads));
        Assert.True((await Invoke("read_discovered_skill_resource", new { skill_id = "openai/packing", path = "notes.txt" })).GetProperty("isError").GetBoolean());
        Assert.True((await Invoke("activate_discovered_skill", new { skill_id = "openai/not-offered" })).GetProperty("isError").GetBoolean());
        Assert.Equal(0, downloads);

        var activated = await Invoke("activate_discovered_skill", new { skill_id = "openai/packing" });
        Assert.Contains("Use the blue crate.", activated.GetRawText());
        Assert.Contains("read_discovered_skill_resource", activated.GetRawText());
        var contents = await Invoke("read_discovered_skill_resource", new { skill_id = "openai/packing", path = "notes.txt" });
        Assert.Contains("Label the box.", contents.GetRawText());
        Assert.Equal(1, downloads);

        async Task<JsonElement> Invoke(string name, object arguments) => Assert.IsType<McpCallOutcome.Completed>(
            await turn.InvokeAsync(name, Guid.NewGuid().ToString("N"), JsonSerializer.SerializeToElement(arguments))).Output;
    }

    private static byte[] Archive(string name)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var manifest = new StreamWriter(zip.CreateEntry($"{name}/SKILL.md").Open()))
                manifest.Write($"---\nname: {name}\ndescription: Packing guide.\n---\n\nUse the blue crate.");
            using var notes = new StreamWriter(zip.CreateEntry($"{name}/notes.txt").Open());
            notes.Write("Label the box.");
        }
        return output.ToArray();
    }
}
