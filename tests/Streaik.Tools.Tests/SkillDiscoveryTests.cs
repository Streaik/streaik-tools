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
                    var state = Assert.Single(body.GetProperty("state").EnumerateArray());
                    Assert.Equal("json", state.GetProperty("type").GetString());
                    Assert.Equal(JsonValueKind.String, state.GetProperty("value").GetProperty("goal").ValueKind);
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

    [Fact]
    public async Task Read_only_discovery_can_list_without_a_resolver_and_cannot_activate()
    {
        var definition = HostedToolsJson.Parse(JsonSerializer.Deserialize<JsonElement>(
            """{"type":"skill_discovery","allowed_tools":{"read_only":true},"require_approval":"never"}"""));
        await using var turn = await HostedToolTurn.CreateAsync([definition], ToolCaller.Direct,
            new(ListSkills: _ => Task.FromResult(new SkillDiscoveryCatalog([new("openai/packing", "packing-guide", "Packing directions")]))),
            enforceBuiltInApprovals: true);
        Assert.Equal("discover_skills", Assert.Single(turn.Functions()).Name);
        Assert.DoesNotContain("activate_discovered_skill", turn.Instructions);
        var output = Assert.IsType<McpCallOutcome.Completed>(await turn.InvokeAsync("discover_skills", "find", JsonSerializer.SerializeToElement(new { })));
        Assert.Equal("openai/packing", output.Output.GetProperty("skills")[0].GetProperty("skill_id").GetString());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => turn.InvokeAsync("activate_discovered_skill", "activate",
            JsonSerializer.SerializeToElement(new { skill_id = "openai/packing" })));
    }

    [Fact]
    public async Task Approved_activation_allows_reads_of_that_skill_in_the_same_turn_without_a_second_prompt()
    {
        var downloads = 0;
        var access = new HostedToolAccess(ListSkills: _ => Task.FromResult(new SkillDiscoveryCatalog([
            new("openai/packing", "packing-guide", "Packing directions", "3")
        ])), ResolveDiscoveredSkill: (_, _) => { downloads++; return ValueTask.FromResult<Stream>(new MemoryStream(Archive("packing-guide"))); });
        await using var turn = await HostedToolTurn.CreateAsync([new SkillDiscoveryDefinition()], ToolCaller.Direct, access, enforceBuiltInApprovals: true);
        var browse = Assert.IsType<McpCallOutcome.ApprovalRequired>(await turn.InvokeAsync("discover_skills", "browse", JsonSerializer.SerializeToElement(new { })));
        Assert.IsType<McpCallOutcome.Completed>(await turn.ResumeApprovedAsync(browse.Approval));
        var activation = Assert.IsType<McpCallOutcome.ApprovalRequired>(await turn.InvokeAsync("activate_discovered_skill", "activate",
            JsonSerializer.SerializeToElement(new { skill_id = "openai/packing" })));
        Assert.Equal(0, downloads);
        Assert.IsType<McpCallOutcome.Completed>(await turn.ResumeApprovedAsync(activation.Approval));
        var args = JsonSerializer.SerializeToElement(new { skill_id = "openai/packing", path = "notes.txt" });
        var contents = Assert.IsType<McpCallOutcome.Completed>(await turn.InvokeAsync("read_discovered_skill_resource", "read", args));
        Assert.Contains("Label the box.", contents.Output.GetRawText());
        await using var next = await HostedToolTurn.CreateAsync([new SkillDiscoveryDefinition()], ToolCaller.Direct, access, enforceBuiltInApprovals: true);
        var blocked = Assert.IsType<McpCallOutcome.Completed>(await next.InvokeAsync("read_discovered_skill_resource", "next", args));
        Assert.True(blocked.Output.GetProperty("isError").GetBoolean());
        Assert.Equal(1, downloads);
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
