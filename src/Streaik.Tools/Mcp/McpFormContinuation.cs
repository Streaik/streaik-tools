using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Streaik.Tools;

/// <summary>Trusted host state for continuing a stateless MCP tool call, not a client-editable wire descriptor.</summary>
public sealed record McpFormContinuation(string CallId, string ServerLabel, string EndpointBinding, string ToolName,
    ToolCaller Caller, JsonElement Arguments, string CredentialBinding, bool ExecutionApproved, string? RequestState,
    IReadOnlyList<string> Keys)
{
    public const string InputToolName = "ai_input_required";

    public bool Accepts(IReadOnlyDictionary<string, JsonElement> answers) => answers.Count == Keys.Count &&
        Keys.All(key => answers.TryGetValue(key, out var answer) && TryReadAnswer(answer, out _));

    public static bool IsAnswer(JsonElement answer) => TryReadAnswer(answer, out _);

    internal static bool TryReadAnswer(JsonElement answer, out ElicitResult result)
    {
        result = null!;
        if (answer.ValueKind != JsonValueKind.Object || answer.GetRawText().Length > 64 * 1024) return false;
        string? action = null;
        Dictionary<string, JsonElement>? content = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in answer.EnumerateObject())
        {
            if (!seen.Add(field.Name)) return false;
            if (field.Name == "action" && field.Value.ValueKind == JsonValueKind.String) action = field.Value.GetString();
            else if (field.Name == "content" && field.Value.ValueKind == JsonValueKind.Object)
            {
                content = new(StringComparer.Ordinal);
                foreach (var value in field.Value.EnumerateObject())
                    if (!content.TryAdd(value.Name, value.Value.Clone())) return false;
            }
            else if (field.Name != "content" || field.Value.ValueKind != JsonValueKind.Null) return false;
        }
        if (action is not ("accept" or "decline" or "cancel") || (action == "accept") != (content is not null)) return false;
        result = new() { Action = action, Content = content };
        return true;
    }
}

internal static class McpFormCalls
{
    internal const string StatelessProtocol = "2026-07-28";
    internal static Implementation ClientInfo() => new() { Name = "Streaik.Tools", Version = "0.1.0" };
    internal static ClientCapabilities ClientCapabilities() => new() { Elicitation = new() { Form = new() } };

    // The high-level SDK call resolves MRTR inline. Read the response on the same authorized
    // Streamable HTTP transport, but leave input resolution to the host's next request.
    internal static async Task<JsonElement> CallAsync(HttpClientTransport transport, CallToolRequestParams request, CancellationToken ct)
    {
        await using var channel = await transport.ConnectAsync(ct);
        var json = McpJsonUtilities.DefaultOptions;
        var parameters = JsonSerializer.SerializeToNode(request, json)!.AsObject();
        parameters["_meta"] = new JsonObject
        {
            ["io.modelcontextprotocol/protocolVersion"] = StatelessProtocol,
            ["io.modelcontextprotocol/clientInfo"] = JsonSerializer.SerializeToNode(ClientInfo(), json),
            ["io.modelcontextprotocol/clientCapabilities"] = JsonSerializer.SerializeToNode(ClientCapabilities(), json)
        };
        var id = new RequestId(Guid.NewGuid().ToString("N"));
        await channel.SendMessageAsync(new JsonRpcRequest
        {
            Id = id, Method = RequestMethods.ToolsCall, Params = parameters,
            Context = new JsonRpcMessageContext { ProtocolVersion = StatelessProtocol }
        }, ct);
        while (true)
        {
            var message = await channel.MessageReader.ReadAsync(ct);
            if (message is JsonRpcError error && error.Id == id) throw new McpException("The MCP server rejected the tool call.");
            if (message is JsonRpcResponse response && response.Id == id && response.Result is { } result)
                return JsonSerializer.SerializeToElement(result, json);
            if (message is JsonRpcRequest || message is JsonRpcResponse unmatched && unmatched.Id == id)
                throw new McpException("Unexpected response from a stateless MCP server.");
        }
    }

    internal static McpCallOutcome Read(JsonElement result, McpFormContinuation identity)
    {
        if (result.ValueKind != JsonValueKind.Object) throw Invalid();
        if (!result.TryGetProperty("resultType", out var kind) || kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("input_required"))
        {
            // Keep the complete MCP output intact, including extension fields.
            _ = result.Deserialize<CallToolResult>(McpJsonUtilities.DefaultOptions) ?? throw Invalid();
            return new McpCallOutcome.Completed(result);
        }
        if (!result.TryGetProperty("inputRequests", out var requests) || requests.ValueKind != JsonValueKind.Object ||
            result.GetRawText().Length > 256 * 1024) throw Invalid();
        string? state = null;
        if (result.TryGetProperty("requestState", out var opaque))
        {
            if (opaque.ValueKind == JsonValueKind.String) state = opaque.GetString();
            else if (opaque.ValueKind != JsonValueKind.Null) throw Invalid();
        }
        var forms = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var request in requests.EnumerateObject())
        {
            if (forms.Count == 16 || request.Name.Length is 0 or > 1024 || request.Value.ValueKind != JsonValueKind.Object ||
                !request.Value.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String || !method.ValueEquals("elicitation/create") ||
                !request.Value.TryGetProperty("params", out var form) || form.ValueKind != JsonValueKind.Object ||
                (form.TryGetProperty("mode", out var mode) && (mode.ValueKind != JsonValueKind.String || !mode.ValueEquals("form"))) || form.TryGetProperty("url", out _) ||
                !form.TryGetProperty("message", out var text) || text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString()) ||
                !form.TryGetProperty("requestedSchema", out var schema) || schema.ValueKind != JsonValueKind.Object ||
                !schema.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("object") ||
                !schema.TryGetProperty("properties", out var properties) || properties.ValueKind != JsonValueKind.Object ||
                !forms.TryAdd(request.Name, form.Clone())) throw Invalid();
        }
        if (forms.Count == 0) throw Invalid();
        return new McpCallOutcome.InputRequired(identity with { RequestState = state, Keys = [.. forms.Keys] }, forms);
    }

    private static McpException Invalid() => new("The MCP server returned an unsupported or invalid form request.");
}
