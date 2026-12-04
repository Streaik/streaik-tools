using System.Security.Claims;
using System.Text.Json;

namespace Streaik.Tools;

/// <summary>Instance-local dispatch and decision guards. Completed outputs live in the client transcript, not this ledger.</summary>
public sealed class McpResultReviews(int capacity = 128)
{
    public const string ToolName = "streaik_mcp_result_review";
    public sealed record HostedCall(string FunctionName, string CallId);
    public sealed record Result(string Id, string Server, string Name, JsonElement Input, JsonElement? Output, HostedCall? Hosted = null);

    private sealed record Entry(string Scope, string Binding, string Server, string Name, JsonElement Input, HostedCall? Hosted)
    {
        public bool Completed { get; set; }
        public bool? Decision { get; set; }
    }

    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly HashSet<(string Scope, string UpstreamId)> dispatched = [];

    public async Task<Result> ExecuteAsync(string scope, string upstreamId, McpToolDefinition server, string name,
        JsonElement input, HostedToolAccess access, CancellationToken ct, string? dispatchScope = null)
    {
        if (upstreamId.Length is 0 or > 256 || name.Length is 0 or > 256 || input.ValueKind != JsonValueKind.Object
            || input.GetRawText().Length > 65536 || access.AuthorizeMcp is not { } authorize)
            throw new UnauthorizedAccessException("The upstream MCP call cannot be reviewed by this host.");
        await using var session = new McpToolSession([server], ToolCaller.Direct, authorize, access.CreateMcpHandler);
        if (!(await session.DiscoverAsync(ct)).Any(tool => tool.Name == name))
            throw new UnauthorizedAccessException("The upstream MCP tool is not authorized and exposed on this host.");
        return await ExecuteOnceAsync(new(scope, server.ServerUrl.AbsoluteUri, server.ServerLabel, name, input.Clone(), null),
            (dispatchScope ?? scope, upstreamId), id => session.InvokeAsync(server.ServerLabel, name, id, input, ct));
    }

    /// <summary>Execute an authorized hosted call once for result review, without caching its output.</summary>
    public Task<Result> ExecuteHostedAsync(string scope, string binding, McpExecutionApproval approval, string function,
        Func<Task<McpCallOutcome>> execute)
    {
        if (approval.CallId.Length is 0 or > 256 || approval.Input.GetRawText().Length > 65536)
            throw new InvalidOperationException("Invalid hosted MCP call for result review.");
        return ExecuteOnceAsync(new(scope, binding, approval.ServerLabel, approval.ToolName, approval.Input.Clone(), new(function, approval.CallId)),
            (scope, approval.CallId), _ => execute());
    }

    private async Task<Result> ExecuteOnceAsync(Entry entry, (string Scope, string CallId) key, Func<string, Task<McpCallOutcome>> execute)
    {
        var id = $"mrv_{Guid.NewGuid():N}";
        lock (entries)
        {
            // Do not evict reservations: a timeout or an uncertain dispatch is not safe to retry.
            if (dispatched.Contains(key)) throw new InvalidOperationException("This MCP approval was already handled.");
            if (entries.Count >= capacity) throw new InvalidOperationException("The MCP review store is full.");
            dispatched.Add(key);
            entries.Add(id, entry);
        }

        var output = await execute(id) switch
        {
            McpCallOutcome.Completed done => done.Output,
            McpCallOutcome.ReviewRequired review => review.Review.Output,
            _ => throw new InvalidOperationException("The MCP tool did not complete.")
        };
        if (output.ValueKind != JsonValueKind.Object || output.GetRawText().Length > 512 * 1024)
            throw new InvalidOperationException("The MCP tool did not return a reviewable result.");
        lock (entries) entry.Completed = true;
        return new(id, entry.Server, entry.Name, entry.Input, output, entry.Hosted);
    }

    public Result Resolve(string scope, string id, JsonElement input, bool approved, JsonElement? clientOutput,
        Func<string, string, bool, string> configuredBinding)
    {
        if (approved && (clientOutput is not { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } output
            || output.GetRawText().Length > 512 * 1024))
            throw new UnauthorizedAccessException("An approved MCP review requires a result within the size limit.");
        lock (entries)
        {
            if (!entries.TryGetValue(id, out var entry) || entry.Scope != scope
                || !entry.Completed || !JsonElement.DeepEquals(input, entry.Input)
                || entry.Decision is { } decision && approved != decision
                || configuredBinding(entry.Server, entry.Name, entry.Hosted is not null) != entry.Binding)
                throw new UnauthorizedAccessException("Unknown or invalid MCP result review.");
            entry.Decision = approved;
            return new(id, entry.Server, entry.Name, entry.Input, approved ? clientOutput : null, entry.Hosted);
        }
    }

    public static string OutputText(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    public static string? Subject(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true) return null;
        var claim = user.FindFirst(ClaimTypes.NameIdentifier) ?? user.FindFirst("sub");
        return claim is null || string.IsNullOrWhiteSpace(claim.Value) ? null
            : JsonSerializer.Serialize(new[] { claim.Issuer, user.FindFirst("tid")?.Value, claim.Value });
    }

    /// <summary>Resolve the call only against a declared Responses MCP tool, never against a model-provided URL.</summary>
    public static McpToolDefinition FromNative(IEnumerable<Dictionary<string, JsonElement>> tools, string server, string name) =>
        FromNative(tools, server, name, providerApproval: false);

    /// <summary>Resolve an approval that is relayed to the provider, which enforces the tool's annotations.</summary>
    public static McpToolDefinition FromNativeProviderApproval(IEnumerable<Dictionary<string, JsonElement>> tools, string server, string name) =>
        FromNative(tools, server, name, providerApproval: true);

    private static McpToolDefinition FromNative(IEnumerable<Dictionary<string, JsonElement>> tools, string server, string name, bool providerApproval)
    {
        var candidates = tools.Where(fields => fields.GetValueOrDefault("server_label") is
            { ValueKind: JsonValueKind.String } label && label.ValueEquals(server)).ToArray();
        if (candidates is not [var fields] || fields.GetValueOrDefault("server_url") is not { ValueKind: JsonValueKind.String } url
            || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps && !(endpoint.Scheme == Uri.UriSchemeHttp && PublicMcpAccess.IsLoopbackEndpoint(endpoint))
            || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 || fields.ContainsKey("connector_id"))
            throw new UnauthorizedAccessException("The upstream MCP approval must reference one configured HTTPS or local loopback server.");
        McpAllowedTools allowed = new McpAllowedTools.Names([name]);
        if (fields.GetValueOrDefault("allowed_tools") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } filter)
        {
            if (providerApproval && filter.ValueKind == JsonValueKind.Object)
            {
                var options = filter.Deserialize<McpToolFilter>(HostedToolsJson.Options)!;
                if (options.ToolNames?.Contains(name, StringComparer.Ordinal) == false) throw NotAllowed();
                allowed = new McpAllowedTools.Filter(new() { ToolNames = [name], ReadOnly = options.ReadOnly });
            }
            else
            {
                if (filter.ValueKind == JsonValueKind.Object && !filter.TryGetProperty("read_only", out _)
                    && filter.TryGetProperty("tool_names", out var names)) filter = names;
                if (filter.ValueKind != JsonValueKind.Array || !filter.EnumerateArray().Any(tool => tool.ValueKind == JsonValueKind.String && tool.ValueEquals(name)))
                    throw NotAllowed();
            }
        }
        // The host grant supplies outbound credentials. Do not copy inference or native provider credentials into local execution.
        return new() { ServerLabel = server, ServerUrl = endpoint, AllowedTools = allowed };
    }

    private static UnauthorizedAccessException NotAllowed() => new("The upstream MCP tool is not allowed by the configured filter.");
}
