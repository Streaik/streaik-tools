using System.Text.Json;
using System.Text.Json.Nodes;

namespace Streaik.Tools;

/// <summary>Wire representation of hosted MCP form continuations on conversational routes.</summary>
public static partial class McpFormWire
{
    public const string Prefix = "call_streaik_form_";
    public const string TicketKey = "form_continuation";
    public enum Protocol { Responses, Chat, Messages, Vercel }
    private static JsonException Invalid() => new JsonException();
    public sealed record Call(string Id, JsonElement Input, Dictionary<string, Dictionary<string, object>?>? Metadata);
    public sealed record Request(Protocol Protocol, bool Stream, JsonElement History, string? ConversationId, string[] Calls,
        Dictionary<string, JsonElement> Answers, string? Ticket, bool HasFrontier);
    public static bool IsId(string? id) => id?.StartsWith(Prefix, StringComparison.Ordinal) == true;
    public static bool IsReserved(string? name) => name == McpFormContinuation.InputToolName;
    public static string CallId(string id, int index) => $"{Prefix}{id}_{index}";

    public static JsonElement ReadRequest(JsonElement body, Protocol protocol, out Request? request)
    {
        request = null;
        if (body.ValueKind != JsonValueKind.Object) return body;
        var field = protocol == Protocol.Responses ? "input" : "messages";
        var conversationId = protocol == Protocol.Vercel && body.TryGetProperty("id", out var conversation) && conversation.ValueKind == JsonValueKind.String
            ? conversation.GetString() : null;
        var stream = protocol == Protocol.Vercel || body.TryGetProperty("stream", out var option) && option.ValueKind == JsonValueKind.True;
        body.TryGetProperty(field, out var history);
        if (history.ValueKind != JsonValueKind.Array || !history.GetRawText().Contains(Prefix, StringComparison.Ordinal))
        {
            request = new Request(protocol, stream, history, conversationId, [], new(StringComparer.Ordinal), null, false);
            return body;
        }

        var document = JsonNode.Parse(body.GetRawText())!.AsObject();
        var entries = document[field]!.AsArray();
        var calls = new List<string>();
        var answers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        string? ticket = null;
        var frontier = false;
        void Ordinary() { frontier = false; calls.Clear(); answers.Clear(); ticket = null; }
        void CallPart(string id, JsonObject part, string nameKey, string metadataKey)
        {
            // Clients can replay complete prior form rounds. A new batch is the frontier.
            if (calls.Count != 0 && calls.All(answers.ContainsKey) && RoundId(calls[0]) != RoundId(id)) Ordinary();
            if (!IsReserved(Text(part[nameKey])) || calls.Contains(id, StringComparer.Ordinal)) throw Invalid();
            frontier = true;
            calls.Add(id);
            if (part[metadataKey] is JsonObject metadata && metadata["streaik"] is JsonObject streaik && Text(streaik[TicketKey]) is { } token)
            {
                if (ticket is not null && ticket != token) throw Invalid();
                ticket = token;
            }
        }
        void Answer(string id, JsonNode? value, bool parseText)
        {
            frontier = true;
            if (parseText && Text(value) is { } json)
            {
                if (json.Length > 64 * 1024) throw Invalid();
                value = JsonNode.Parse(json);
            }
            if (value is null || !answers.TryAdd(id, JsonSerializer.SerializeToElement(value))) throw Invalid();
        }

        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not JsonObject item) { Ordinary(); continue; }
            var role = Text(item["role"]);
            if (protocol == Protocol.Responses)
            {
                var id = Text(item["call_id"]);
                if (IsId(id) && Text(item["type"]) is "function_call" or "function_call_output")
                {
                    if (Text(item["type"]) == "function_call") CallPart(id!, item, "name", "provider_metadata");
                    else Answer(id!, item["output"], parseText: true);
                    entries.RemoveAt(i--);
                }
                else Ordinary();
                continue;
            }
            if (protocol == Protocol.Chat)
            {
                var id = Text(item["tool_call_id"]);
                if (role == "tool" && IsId(id))
                {
                    Answer(id!, item["content"], parseText: true);
                    entries.RemoveAt(i--);
                    continue;
                }
                if (role != "assistant" || item["tool_calls"] is not JsonArray chatCalls) { Ordinary(); continue; }
                if (item["content"] is JsonArray { Count: > 0 } || !string.IsNullOrEmpty(Text(item["content"]))) Ordinary();
                var removed = false;
                for (var j = 0; j < chatCalls.Count; j++)
                {
                    if (chatCalls[j] is not JsonObject tool || Text(tool["id"]) is not { } toolId || !IsId(toolId)) { Ordinary(); continue; }
                    if (tool["function"] is not JsonObject function) throw Invalid();
                    var synthetic = new JsonObject { ["name"] = function["name"]?.DeepClone(), ["provider_metadata"] = tool["provider_metadata"]?.DeepClone() };
                    CallPart(toolId, synthetic, "name", "provider_metadata");
                    chatCalls.RemoveAt(j--);
                    removed = true;
                }
                if (removed && chatCalls.Count == 0 && (item["content"] is null or JsonArray { Count: 0 } || Text(item["content"]) == "")) entries.RemoveAt(i--);
                continue;
            }

            var blocksKey = protocol == Protocol.Vercel ? "parts" : "content";
            if (item[blocksKey] is not JsonArray blocks || blocks.Count == 0) { Ordinary(); continue; }
            var stripped = false;
            for (var j = 0; j < blocks.Count; j++)
            {
                if (blocks[j] is not JsonObject block) { Ordinary(); continue; }
                var kind = Text(block["type"]);
                if (protocol == Protocol.Vercel)
                {
                    var id = Text(block["toolCallId"]);
                    if (role == "assistant" && IsId(id))
                    {
                        if (kind == "dynamic-tool") CallPart(id!, block, "toolName", "callProviderMetadata");
                        else if (kind == $"tool-{McpFormContinuation.InputToolName}")
                            CallPart(id!, new JsonObject { ["toolName"] = McpFormContinuation.InputToolName, ["callProviderMetadata"] = block["callProviderMetadata"]?.DeepClone() }, "toolName", "callProviderMetadata");
                        else throw Invalid();
                        if (Text(block["state"]) == "output-available") Answer(id!, block["output"], parseText: false);
                    }
                    else { if (kind != "step-start") Ordinary(); continue; }
                }
                else if (kind == "tool_use" && role == "assistant" && Text(block["id"]) is { } use && IsId(use))
                    CallPart(use, block, "name", "provider_metadata");
                else if (kind == "tool_result" && role == "user" && Text(block["tool_use_id"]) is { } result && IsId(result))
                {
                    if (block["content"] is JsonArray { Count: 1 } content && content[0] is JsonObject text && Text(text["type"]) == "text")
                        Answer(result, text["text"], parseText: true);
                    else Answer(result, block["content"], parseText: true);
                }
                else { Ordinary(); continue; }
                blocks.RemoveAt(j--);
                stripped = true;
            }
            if (stripped && (blocks.Count == 0 || protocol == Protocol.Vercel && blocks.All(block => block is JsonObject part && Text(part["type"]) == "step-start")))
                entries.RemoveAt(i--);
        }
        request = new Request(protocol, stream, JsonSerializer.SerializeToElement(entries), conversationId, [.. calls], answers, ticket, frontier);
        return JsonSerializer.SerializeToElement(document);
    }

    private static string? Text(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    private static string RoundId(string id) => id[..id.LastIndexOf('_')];

}
