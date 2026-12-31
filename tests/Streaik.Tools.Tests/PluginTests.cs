using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace Streaik.Tools.Tests;

public sealed class PluginTests
{
    private const string Manifest = """{"$schema":"https://agent-plugins.org/schemas/1.0.0/plugin.schema.json","name":"helpers"}""";
    private const string Skill = "---\nname: summarize\ndescription: Summarize a document.\n---\nUse the notes.";

    [Fact]
    public async Task Activates_only_valid_plugin_skills_from_the_fixed_location()
    {
        var invalid = Zip(("plugin.json", Manifest), ("../escape.txt", "outside"), ("skills/summarize/SKILL.md", Skill));
        var valid = Zip(("helpers/plugin.json", Manifest), ("helpers/mcp.json", "{broken"),
            ("helpers/skills/summarize/SKILL.md", Skill), ("helpers/skills/summarize/notes.txt", "bundled notes"),
            ("helpers/skills/invalid/SKILL.md", "not a skill"), ("helpers/skills/nested/path/SKILL.md", Skill));
        var parsed = Assert.IsType<PluginsToolDefinition>(HostedToolsJson.Parse(JsonSerializer.SerializeToElement(new
        {
            type = "plugins", allowed_callers = new[] { "direct" },
            plugins = new[] { new { type = "base64", media_type = "application/zip", data = invalid },
                new { type = "base64", media_type = "application/zip", data = valid } }
        })));

        await using var programmatic = await HostedToolTurn.CreateAsync([parsed], ToolCaller.Programmatic, new());
        Assert.Empty(programmatic.Functions());
        await using var turn = await HostedToolTurn.CreateAsync([parsed], ToolCaller.Direct, new());
        Assert.Equal(new[] { "activate_skill", "read_skill_resource" }, turn.Functions().Select(tool => tool.Name));
        var activation = await turn.InvokeAsync("activate_skill", "a", DescriptorTests.Element("""{"skill_id":"helpers/summarize"}"""));
        Assert.Contains("Use the notes.", Assert.IsType<McpCallOutcome.Completed>(activation).Output.GetRawText());
        var resource = await turn.InvokeAsync("read_skill_resource", "r", DescriptorTests.Element("""{"skill_id":"helpers/summarize","path":"notes.txt"}"""));
        Assert.Contains("bundled notes", Assert.IsType<McpCallOutcome.Completed>(resource).Output.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plugin_resource_discovery_requires_opt_in_and_keeps_skills_if_connection_fails(bool optIn)
    {
        var data = Zip(("plugin.json", Manifest), ("skills/summarize/SKILL.md", Skill), ("mcp.json", """
            {"$schema":"https://agent-plugins.org/schemas/1.0.0/mcp.schema.json","mcpServers":{
              "remote":{"type":"streamable-http","url":"https://example.test/mcp","headers":{"X-Tenant":"public"}},
              "local":{"type":"stdio","command":"never-run"},
              "bad":{"type":"streamable-http","url":"https://example.test/other","headers":{"Authorization":"not-allowed"}}
            }}
            """));
        var definition = new PluginsToolDefinition { Plugins = [new() { Type = "base64", MediaType = "application/zip", Data = data }] };
        var calls = 0;
        var access = new HostedToolAccess((label, endpoint, _, _) =>
        {
            Assert.Equal("helpers/remote", label);
            Assert.Equal(new Uri("https://example.test/mcp"), endpoint);
            return ValueTask.FromResult<McpEndpointAccess?>(new() { AllowAllRequestHeaders = true, AllowResources = true });
        }, CreateMcpHandler: _ => new RejectConnection(request =>
        {
            calls++;
            Assert.Equal("public", Assert.Single(request.Headers.GetValues("X-Tenant")));
            Assert.Null(request.Headers.Authorization);
        }));
        HostedToolDefinition[] tools = optIn ? [definition, new ResourceReadDefinition()] : [definition];
        await using var turn = await HostedToolTurn.CreateAsync(tools, ToolCaller.Direct, access);
        Assert.Equal(optIn, calls > 0);
        Assert.Contains(turn.Functions(), tool => tool.Name == "activate_skill");
        Assert.Null(await HostedToolTurn.FindMcpAsync([definition], "helpers/local", ToolCaller.Direct));
        Assert.Null(await HostedToolTurn.FindMcpAsync([definition], "helpers/bad", ToolCaller.Direct));
    }

    [Fact]
    public async Task Hosted_11_keeps_portable_ids_and_isolates_mismatches_and_invalid_extensions()
    {
        const string manifest = """
            {"$schema":"https://agent-plugins.org/schemas/1.1.0/plugin.schema.json","name":"helpers","displayName":"My Tools",
             "privacyPolicyUrl":"offline","termsOfServiceUrl":"terms","extensions":{"org.example":{"opaque":[null]}}}
            """;
        const string mcp = """
            {"$schema":"https://agent-plugins.org/schemas/1.1.0/mcp.schema.json","mcpServers":{
              "good":{"type":"streamable-http","url":"https://example.test/mcp","extensions":{"org.example":{"custom":true}}},
              "bad":{"type":"streamable-http","url":"https://example.test/mcp","extensions":{"org.example":false}}
            }}
            """;
        static PluginsToolDefinition Package(string metadata, string servers) => new()
        {
            Plugins = [new() { Type = "base64", MediaType = "application/zip", Data = Zip(("plugin.json", metadata),
                ("mcp.json", servers), ("skills/summarize/SKILL.md", Skill), ("hooks.json", "ignored")) }]
        };
        var plugin = Package(manifest, mcp);
        Assert.NotNull(await HostedToolTurn.FindMcpAsync([plugin], "helpers/good", ToolCaller.Direct));
        Assert.Null(await HostedToolTurn.FindMcpAsync([plugin], "helpers/bad", ToolCaller.Direct));
        Assert.Null(await HostedToolTurn.FindMcpAsync([Package(manifest.Replace("\"My Tools\"", "42"), mcp)], "helpers/good", ToolCaller.Direct));
        Assert.Null(await HostedToolTurn.FindMcpAsync([Package(manifest.Replace("{\"opaque\":[null]}", "null"), mcp)], "helpers/good", ToolCaller.Direct));
        var mixed = Package(manifest, mcp.Replace("1.1.0", "1.0.0"));
        Assert.Null(await HostedToolTurn.FindMcpAsync([mixed], "helpers/good", ToolCaller.Direct));
        await using var turn = await HostedToolTurn.CreateAsync([mixed], ToolCaller.Direct, new());
        Assert.Contains(turn.Functions(), tool => tool.Name == "activate_skill");
    }

    private static string Zip(params (string Path, string Text)[] files)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open());
                writer.Write(text);
            }
        return Convert.ToBase64String(memory.ToArray());
    }

    private sealed class RejectConnection(Action<HttpRequestMessage> observe) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            observe(request);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }
}
