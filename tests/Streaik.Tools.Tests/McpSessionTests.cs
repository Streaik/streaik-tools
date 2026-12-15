using System.Net;
using System.Text;
using System.Text.Json;

namespace Streaik.Tools.Tests;

public sealed class McpSessionTests
{
    private static readonly Uri Endpoint = new("https://example.test/Mcp?Scope=A");
    private static readonly JsonElement Input = DescriptorTests.Element("""{"query":"notes"}""");

    [Fact]
    public async Task DeferredToolsAreExposedOnlyBySearchAndRespectBothPolicies()
    {
        var mock = new FakeMcpServer();
        var definition = new McpToolDefinition
        {
            ServerLabel = "docs", ServerUrl = Endpoint, DeferLoading = true,
            AllowedCallers = [ToolCaller.Programmatic], AllowedTools = new McpAllowedTools.Filter(new() { ReadOnly = true })
        };
        await using var excluded = new McpToolSession([definition], ToolCaller.Direct,
            (_, _, _, _) => throw new Exception("The wrong caller must not authorize or connect."));
        Assert.Empty(await excluded.SearchAsync("find"));
        await using var session = new McpToolSession([definition], ToolCaller.Programmatic,
            (_, _, _, _) => Grant(new() { ToolNames = Names("find", "write") }), _ => mock);
        Assert.Empty(await session.DiscoverAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.InvokeAsync("docs", "find", "call1", Input));
        Assert.Empty(mock.Methods);
        Assert.Empty(await session.SearchAsync("no-match"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.InvokeAsync("docs", "find", "call1", Input));
        Assert.Equal("find", Assert.Single(await session.SearchAsync("find")).Name);
        Assert.Equal(2, mock.Methods.Count(method => method == "tools/list"));
        Assert.Empty(await session.SearchAsync("write"));
        Assert.Empty(await session.SearchAsync("hidden"));
    }

    [Fact]
    public async Task ReadOnlyAllowlistIsAppliedWhenResumingADeferredCall()
    {
        var mock = new FakeMcpServer();
        var definition = new McpToolDefinition
        {
            ServerLabel = "docs", ServerUrl = Endpoint, DeferLoading = true,
            AllowedTools = new McpAllowedTools.Filter(new() { ReadOnly = true, ToolNames = ["find", "write"] })
        };
        await using var session = new McpToolSession([definition], ToolCaller.Direct,
            (_, _, _, _) => Grant(new() { ToolNames = Names("find", "write", "hidden") }), _ => mock);
        McpExecutionApproval Decision(string tool) => new("approval", $"call_{tool}", "docs", McpToolSession.EndpointBinding(Endpoint), tool, ToolCaller.Direct, Input);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResumeApprovedAsync(Decision("write")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.ResumeApprovedAsync(Decision("hidden")));
        Assert.Equal(0, mock.Calls);
        Assert.IsType<McpCallOutcome.Completed>(await session.ResumeApprovedAsync(Decision("find")));
        Assert.Equal(1, mock.Calls);
    }

    [Fact]
    public async Task ReviewContainsInputAndOutputAndDoesNotRerunOnApproveOrDeny()
    {
        var mock = new FakeMcpServer();
        McpResultReview review;
        await using (var session = new McpToolSession([Definition()], ToolCaller.Direct,
            (_, _, _, _) => Grant(new() { ToolNames = Names("write"), AllowUnreviewedResults = true }), _ => mock))
        {
            Assert.True(Assert.Single(await session.DiscoverAsync()).RequiresReview);
            var pending = Assert.IsType<McpCallOutcome.ReviewRequired>(await session.InvokeAsync("docs", "write", "call1", Input));
            review = pending.Review;
            Assert.Equal(Input.GetRawText(), review.Input.GetRawText());
            Assert.Equal("result for review", review.Output.GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal("call1", review.CallId);
            Assert.Equal("docs", review.ServerLabel);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.InvokeAsync("docs", "write", "call1", Input));
            Assert.Equal(1, mock.Calls);
        }

        var envelope = JsonSerializer.Serialize(review);
        var replay = JsonSerializer.Deserialize<McpResultReview>(envelope)!;
        ValueTask<bool> Verify(McpResultReview candidate, McpReviewDecision _, string proof, CancellationToken ct) =>
            ValueTask.FromResult(proof == "host-proof" && JsonSerializer.Serialize(candidate) == envelope);
        Assert.Null(await McpResultDisclosure.ResolveAsync(replay, McpReviewDecision.Deny, "host-proof", Verify));
        Assert.Equal(review.Output.GetRawText(), (await McpResultDisclosure.ResolveAsync(replay, McpReviewDecision.Approve, "host-proof", Verify))?.GetRawText());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await McpResultDisclosure.ResolveAsync(
            review with { Output = DescriptorTests.Element("""{"fake":true}""") }, McpReviewDecision.Approve, "host-proof", Verify));
        Assert.Equal(1, mock.Calls);
    }

    [Fact]
    public async Task NeverOnlySkipsReviewIfHostAllowsIt()
    {
        foreach (var allow in new[] { true, false })
        {
            var mock = new FakeMcpServer();
            await using var session = new McpToolSession([Definition(new McpApprovalPolicy.Never())], ToolCaller.Direct,
                (_, _, _, _) => Grant(new() { ToolNames = Names("find"), AllowUnreviewedResults = allow }), _ => mock);
            Assert.Equal(!allow, Assert.Single(await session.DiscoverAsync()).RequiresReview);
            var outcome = await session.InvokeAsync("docs", "find", "call1", Input);
            Assert.Equal(allow, outcome is McpCallOutcome.Completed);
        }
    }

    [Fact]
    public async Task ResourcesAreMcpIdentifiersAndUseTheAuthorizedEndpointAndHeaders()
    {
        var a = new FakeMcpServer();
        var b = new FakeMcpServer();
        var other = new Uri("https://other.test/mcp");
        var definition = new McpToolDefinition
        {
            ServerLabel = "docs", ServerUrl = Endpoint, Authorization = "docs-token", Headers = new Dictionary<string, string> { ["X-Region"] = "eu" }
        };
        await using var session = new McpToolSession([definition, new() { ServerLabel = "other", ServerUrl = other }], ToolCaller.Direct,
            (label, uri, _, _) => label == "docs" && uri == Endpoint
                ? Grant(new() { AllowResources = true, AllowRequestAuthorization = true, AllowedRequestHeaders = Names("X-Region") })
                : label == "other" && uri == other ? Grant(new() { AllowResources = true }) : Grant(null),
            uri => uri == Endpoint ? a : b);

        Assert.Equal("r2", (await session.ListResourcesAsync("docs")).NextCursor);
        Assert.Equal(2, (await session.ListResourceTemplatesAsync("docs")).ResourceTemplates.Count);
        Assert.Single((await session.ReadResourceAsync("docs", "https://not-a-network-target.test/content")).Contents);
        await session.ListResourcesAsync("other", "r2");
        Assert.Equal("r2", b.Cursor);
        Assert.Equal("https://not-a-network-target.test/content", a.ResourceUri);
        Assert.All(a.Requests, request =>
        {
            Assert.Equal(Endpoint.AbsoluteUri, request.Url);
            Assert.Equal("Bearer docs-token", request.Authorization);
            Assert.Equal("eu", request.Region);
        });
        Assert.All(b.Requests, request =>
        {
            Assert.Equal(other.AbsoluteUri, request.Url);
            Assert.Null(request.Authorization);
            Assert.Null(request.Region);
        });
    }

    [Fact]
    public async Task HostedTurnExposesResourceMetadataAndReadsExpandedTemplatesWithoutEagerlyLoadingDeferredTools()
    {
        var fixture = new FakeMcpServer("{\"resources\":{}}");
        var allowResources = true;
        var definition = new McpToolDefinition { ServerLabel = "docs", ServerUrl = Endpoint, DeferLoading = true };
        await using var turn = await HostedToolTurn.CreateAsync([definition, new ResourceReadDefinition()], ToolCaller.Direct,
            new((_, _, _, _) => Grant(new() { AllowResources = allowResources }), CreateMcpHandler: _ => fixture), functionPrefix: "host_");

        Assert.Equal("host_read_resource", Assert.Single(turn.Functions()).Name);
        var block = Assert.Single(turn.McpContext);
        Assert.Contains(block.ToText(), turn.Instructions);
        var server = DescriptorTests.Element(block.ToText());
        Assert.Equal("host_read_resource", server.GetProperty("readTool").GetString());
        Assert.Equal("docs", server.GetProperty("modelContextProtocolServer").GetProperty("server_label").GetString());
        Assert.Equal(["docs://topic/1", "docs://topic/2", "docs://topic/3"],
            server.GetProperty("resources").EnumerateArray().Select(item => item.GetProperty("uri").GetString()));
        Assert.Equal("docs://topic/{id}", Assert.Single(server.GetProperty("resourceTemplates").EnumerateArray()).GetProperty("uriTemplate").GetString());
        Assert.Equal(2, fixture.Methods.Count(method => method == "resources/list"));
        Assert.DoesNotContain("resources/read", fixture.Methods);
        Assert.DoesNotContain("tools/list", fixture.Methods);

        var input = DescriptorTests.Element("""{"server_label":"docs","uri":"docs://topic/expanded","cursor":"line:5","limit":5}""");
        var result = Assert.IsType<McpCallOutcome.Completed>(await turn.InvokeAsync("host_read_resource", "read", input));
        Assert.Equal("test", result.Output.GetProperty("contents")[0].GetProperty("text").GetString());
        Assert.Equal("line:10", result.Output.GetProperty("contents")[0].GetProperty("_meta").GetProperty("nextCursor").GetString());
        Assert.Equal("docs://topic/expanded", fixture.ResourceUri);
        Assert.Equal("line:5", fixture.ResourcePage.GetProperty("cursor").GetString());
        Assert.Equal(5, fixture.ResourcePage.GetProperty("limit").GetInt32());
        Assert.Single(fixture.Methods, method => method == "initialize");
        allowResources = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => turn.InvokeAsync("host_read_resource", "denied", input));
        Assert.Single(fixture.Methods, method => method == "resources/read");
    }

    [Theory]
    [InlineData(true)] // Server does not advertise resources.
    [InlineData(false)] // Host does not grant resources.
    public async Task HostedTurnDoesNotExposeAResourceToolWithoutCapabilityAndGrant(bool allowResources)
    {
        var fixture = allowResources ? new FakeMcpServer("{\"tools\":{}}") : new FakeMcpServer();
        await using var turn = await HostedToolTurn.CreateAsync([Definition(), new ResourceReadDefinition()], ToolCaller.Direct,
            new((_, _, _, _) => Grant(new() { AllowResources = allowResources, ToolNames = Names("find") }), CreateMcpHandler: _ => fixture));
        Assert.StartsWith("mcp_find", Assert.Single(turn.Functions()).Name);
        Assert.Equal("Use the fixture guide.", Assert.Single(turn.McpContext).Instructions);
        Assert.DoesNotContain("docs://topic", turn.Instructions);
        Assert.DoesNotContain(fixture.Methods, method => method.StartsWith("resources/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HostedResourceSearchKeepsResourceMetadataOutOfInitialInstructions()
    {
        var fixture = new FakeMcpServer();
        await using var turn = await HostedToolTurn.CreateAsync([Definition(), new ResourceReadDefinition(), new ResourceSearchDefinition()], ToolCaller.Direct,
            new((_, _, _, _) => Grant(new() { AllowResources = true }), CreateMcpHandler: _ => fixture));
        Assert.Equal(["search_resources", "read_resource"], turn.Functions().Select(tool => tool.Name));
        Assert.DoesNotContain("docs://topic", turn.Instructions);
        Assert.Empty(fixture.Methods);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("server")]
    public async Task WithoutLocalResourceOptInOrdinaryMcpStillWorksAndPendingResourceApprovalsAreBlocked(string? execution)
    {
        var fixture = new FakeMcpServer();
        var access = new HostedToolAccess((_, _, _, _) => Grant(new() { AllowResources = true, ToolNames = Names("find") }), CreateMcpHandler: _ => fixture);
        var search = new ResourceSearchDefinition();
        HostedToolDefinition[] definitions = execution is null ? [Definition(), search] :
            [Definition(), search, new ResourceReadDefinition { Execution = execution }];
        await using var turn = await HostedToolTurn.CreateAsync(definitions, ToolCaller.Direct, access, enforceBuiltInApprovals: true);
        Assert.StartsWith("mcp_find", Assert.Single(turn.Functions()).Name);
        Assert.Equal("Use the fixture guide.", Assert.Single(turn.McpContext).Instructions);
        Assert.DoesNotContain("docs://topic", turn.Instructions);
        foreach (var name in new[] { HostedToolTurn.ResourceSearch, HostedToolTurn.ResourceRead })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => turn.InvokeAsync(name, "new", Input));
            var binding = HostedToolTurn.BuiltInApprovalBinding([search], name, ToolCaller.Direct)!;
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => turn.ResumeApprovedAsync(
                new("approval", "pending", HostedToolTurn.BuiltInServerLabel, binding, name, ToolCaller.Direct, Input)));
        }
        Assert.DoesNotContain(fixture.Methods, method => method.StartsWith("resources/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RevokedToolGrantsAreRejectedBeforeDispatch()
    {
        var mock = new FakeMcpServer();
        var allowed = Names("find");
        await using var session = new McpToolSession([Definition()], ToolCaller.Direct,
            (_, _, _, _) => Grant(new() { ToolNames = allowed }), _ => mock);
        Assert.Single(await session.DiscoverAsync());
        allowed.Clear();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.InvokeAsync("docs", "find", "call1", Input));
        Assert.Equal(0, mock.Calls);
    }

    [Fact]
    public async Task EndpointDenialsAndCancellationNeverOpenAConnection()
    {
        await using var denied = new McpToolSession([Definition()], ToolCaller.Direct, (_, _, _, _) => Grant(null),
            _ => throw new Exception("Unexpected transport."));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => denied.DiscoverAsync());
        var cancelled = new CancellationToken(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => denied.DiscoverAsync(cancelled));

        var headers = new McpToolDefinition { ServerLabel = "docs", ServerUrl = Endpoint, Authorization = "not-granted" };
        await using var deniedHeaders = new McpToolSession([headers], ToolCaller.Direct, (_, _, _, _) => Grant(new() { ToolNames = Names("find") }),
            _ => throw new Exception("Unexpected transport."));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => deniedHeaders.DiscoverAsync());
    }

    private static McpToolDefinition Definition(McpApprovalPolicy? policy = null) => new()
        { ServerLabel = "docs", ServerUrl = Endpoint, RequireApproval = policy };
    private static ValueTask<McpEndpointAccess?> Grant(McpEndpointAccess? grant) => ValueTask.FromResult(grant);
    private static HashSet<string> Names(params string[] names) => new(names, StringComparer.Ordinal);

    private sealed class FakeMcpServer(string capabilities = "{\"tools\":{},\"resources\":{}}") : HttpMessageHandler
    {
        public List<string> Methods { get; } = [];
        public List<(string Url, string? Authorization, string? Region)> Requests { get; } = [];
        public int Calls { get; private set; }
        public string? Cursor { get; private set; }
        public string? ResourceUri { get; private set; }
        public JsonElement ResourcePage { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri,
                request.Headers.TryGetValues("Authorization", out var authorization) ? authorization.Single() : null,
                request.Headers.TryGetValues("X-Region", out var region) ? region.Single() : null));
            if (request.Method == HttpMethod.Delete) return new HttpResponseMessage(HttpStatusCode.NoContent);
            if (request.Method != HttpMethod.Post) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
            using var message = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var json = message.RootElement;
            var method = json.GetProperty("method").GetString()!;
            Methods.Add(method);
            if (!json.TryGetProperty("id", out var id)) return new HttpResponseMessage(HttpStatusCode.Accepted);
            // Model a server that supports the initialize handshake but not the newer discovery probe.
            if (method == "server/discover")
                return Json($$$"""{"jsonrpc":"2.0","id":{{{id.GetRawText()}}},"error":{"code":-32601,"message":"Method not found"}}""");
            json.TryGetProperty("params", out var parameters);
            var result = method switch
            {
                "initialize" => $$$"""{"protocolVersion":"2025-06-18","capabilities":{{{capabilities}}},"serverInfo":{"name":"test","version":"1"},"instructions":"Use the fixture guide."}""",
                "tools/list" => parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("cursor", out _)
                    ? """{"tools":[{"name":"hidden","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}}]}"""
                    : """{"nextCursor":"t2","tools":[{"name":"find","description":"Find notes","inputSchema":{"type":"object"},"annotations":{"readOnlyHint":true}},{"name":"write","inputSchema":{"type":"object"}}]}""",
                "tools/call" => Call(parameters),
                "resources/list" => Resources(parameters),
                "resources/templates/list" => """{"resourceTemplates":[{"uriTemplate":"docs://topic/{id}","name":"topic","annotations":{"audience":["user","assistant"]}},{"uriTemplate":"docs://private/{id}","name":"private","annotations":{"audience":["user"]}}]}""",
                "resources/read" => Read(parameters),
                _ => throw new InvalidDataException($"Unexpected MCP method: {method}.")
            };
            return Json($$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""");
        }

        private static HttpResponseMessage Json(string payload) => new(HttpStatusCode.OK)
        { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

        private string Call(JsonElement parameters)
        {
            Calls++;
            Assert.Equal("notes", parameters.GetProperty("arguments").GetProperty("query").GetString());
            return """{"content":[{"type":"text","text":"result for review"}],"isError":false}""";
        }

        private string Resources(JsonElement parameters)
        {
            if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("cursor", out var cursor))
            {
                Cursor = cursor.GetString();
                return """{"resources":[{"uri":"docs://topic/1","name":"duplicate"},{"uri":"docs://topic/2","name":"assistant","annotations":{"audience":["assistant"]}},{"uri":"docs://topic/3","name":"everyone","annotations":{"audience":[]}},{"uri":"docs://private/1","name":"private","annotations":{"audience":["user"]}}],"nextCursor":"r2"}""";
            }
            return """{"resources":[{"uri":"docs://topic/1","name":"topic"}],"nextCursor":"r2"}""";
        }

        private string Read(JsonElement parameters)
        {
            ResourceUri = parameters.GetProperty("uri").GetString();
            if (parameters.TryGetProperty("_meta", out var meta)) ResourcePage = meta.Clone();
            return """{"contents":[{"uri":"docs://topic/1","text":"test","_meta":{"nextCursor":"line:10"}}]}""";
        }
    }
}
