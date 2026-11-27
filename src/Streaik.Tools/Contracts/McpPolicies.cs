using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Tools;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class McpToolFilter
{
    [JsonPropertyName("tool_names")]
    public IReadOnlyList<string>? ToolNames { get; init; }

    [JsonPropertyName("read_only")]
    public bool? ReadOnly { get; init; }

    internal bool Matches(string name, bool readOnly) => (ToolNames?.Contains(name, StringComparer.Ordinal) ?? true)
        && (ReadOnly is null || ReadOnly == readOnly);
}

[JsonConverter(typeof(McpAllowedToolsConverter))]
public abstract record McpAllowedTools
{
    private McpAllowedTools() { }

    public sealed record Names(IReadOnlyList<string> Value) : McpAllowedTools;
    public sealed record Filter(McpToolFilter Value) : McpAllowedTools;

    internal bool Matches(string name, bool readOnly) => this switch
    {
        Names names => names.Value.Contains(name, StringComparer.Ordinal),
        Filter filter => filter.Value.Matches(name, readOnly),
        _ => false
    };
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class McpApprovalFilter
{
    [JsonPropertyName("always")]
    public McpToolFilter? Always { get; init; }

    [JsonPropertyName("never")]
    public McpToolFilter? Never { get; init; }
}

[JsonConverter(typeof(McpApprovalPolicyConverter))]
public abstract record McpApprovalPolicy
{
    private McpApprovalPolicy() { }

    public sealed record Always : McpApprovalPolicy;
    public sealed record Never : McpApprovalPolicy;
    public sealed record Filter(McpApprovalFilter Value) : McpApprovalPolicy;

    /// <summary>Whether the configured policy requires approval for the tool. Omission requires approval.</summary>
    public static bool RequiresReview(McpApprovalPolicy? policy, string toolName, bool readOnly) => policy switch
    {
        Never => false,
        Filter filter => filter.Value.Always?.Matches(toolName, readOnly) == true
            || filter.Value.Never?.Matches(toolName, readOnly) != true,
        _ => true
    };
}

internal sealed class McpAllowedToolsConverter : JsonConverter<McpAllowedTools>
{
    public override McpAllowedTools Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.StartArray => new McpAllowedTools.Names(JsonSerializer.Deserialize<string[]>(ref reader, options)!),
        JsonTokenType.StartObject => new McpAllowedTools.Filter(JsonSerializer.Deserialize<McpToolFilter>(ref reader, options)!),
        _ => throw new JsonException("allowed_tools must be an array or a filter object.")
    };

    public override void Write(Utf8JsonWriter writer, McpAllowedTools value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case McpAllowedTools.Names names: JsonSerializer.Serialize(writer, names.Value, options); break;
            case McpAllowedTools.Filter filter: JsonSerializer.Serialize(writer, filter.Value, options); break;
            default: throw new JsonException("Unsupported allowed_tools value.");
        }
    }
}

internal sealed class McpApprovalPolicyConverter : JsonConverter<McpApprovalPolicy>
{
    public override McpApprovalPolicy Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String when reader.ValueTextEquals("always") => new McpApprovalPolicy.Always(),
        JsonTokenType.String when reader.ValueTextEquals("never") => new McpApprovalPolicy.Never(),
        JsonTokenType.StartObject => new McpApprovalPolicy.Filter(JsonSerializer.Deserialize<McpApprovalFilter>(ref reader, options)!),
        _ => throw new JsonException("require_approval must be 'always', 'never', or a filter object.")
    };

    public override void Write(Utf8JsonWriter writer, McpApprovalPolicy value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case McpApprovalPolicy.Always: writer.WriteStringValue("always"); break;
            case McpApprovalPolicy.Never: writer.WriteStringValue("never"); break;
            case McpApprovalPolicy.Filter filter: JsonSerializer.Serialize(writer, filter.Value, options); break;
            default: throw new JsonException("Unsupported require_approval value.");
        }
    }
}
