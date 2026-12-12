using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Tools;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(McpToolDefinition), "mcp")]
[JsonDerivedType(typeof(SkillsToolDefinition), "skills")]
[JsonDerivedType(typeof(PluginsToolDefinition), "plugins")]
[JsonDerivedType(typeof(DateTimeToolDefinition), "date_time")]
[JsonDerivedType(typeof(ToolSearchDefinition), "tool_search")]
[JsonDerivedType(typeof(ResourceSearchDefinition), "resource_search")]
[JsonDerivedType(typeof(ResourceReadDefinition), ResourceReadDefinition.Kind)]
[JsonDerivedType(typeof(SkillDiscoveryDefinition), "skill_discovery")]
[JsonDerivedType(typeof(WaitToolDefinition), "wait")]
public abstract class HostedToolDefinition
{
    [JsonPropertyName("allowed_callers")]
    public IReadOnlyList<ToolCaller>? AllowedCallers { get; init; }

    public bool Allows(ToolCaller caller) => Enum.IsDefined(caller) && (AllowedCallers?.Contains(caller) ?? true);
}

public enum ToolCaller { Direct, Programmatic }

public abstract class DeferredHostedToolDefinition : HostedToolDefinition
{
    [JsonPropertyName("defer_loading")]
    public bool? DeferLoading { get; init; }

    [JsonPropertyName("async"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Async { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class WaitToolDefinition : HostedToolDefinition
{
    public const string AnthropicType = "wait_20261101";
    public const string OpenAIName = "wait_for_tasks";

    [JsonPropertyName("max_wait_seconds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxWaitSeconds { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class McpToolDefinition : DeferredHostedToolDefinition
{
    /// <summary>Execution relative to the inference provider. Omitted means client.</summary>
    [JsonPropertyName("execution")]
    public string? Execution { get; init; }

    [JsonPropertyName("server_label")]
    public required string ServerLabel { get; init; }

    [JsonPropertyName("server_url")]
    public required Uri ServerUrl { get; init; }

    [JsonPropertyName("server_description")]
    public string? ServerDescription { get; init; }

    [JsonPropertyName("authorization")]
    public string? Authorization { get; init; }

    [JsonPropertyName("headers")]
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    [JsonPropertyName("allowed_tools")]
    public McpAllowedTools? AllowedTools { get; init; }

    [JsonPropertyName("require_approval")]
    public McpApprovalPolicy? RequireApproval { get; init; }

    [JsonPropertyName("capabilities"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostedMcpCapabilities? Capabilities { get; init; }

    [JsonIgnore]
    public bool SupportsFormElicitation => Capabilities?.Elicitation?.Form is not null;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class HostedMcpCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HostedMcpElicitationCapabilities? Elicitation { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class HostedMcpElicitationCapabilities
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Form { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Url { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SkillsToolDefinition : HostedToolDefinition
{
    [JsonPropertyName("skills")]
    public required IReadOnlyList<SkillDefinition> Skills { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PluginsToolDefinition : HostedToolDefinition
{
    [JsonPropertyName("plugins")]
    public required IReadOnlyList<InlineSkillSource> Plugins { get; init; }
}

public abstract class ApprovableHostedToolDefinition : DeferredHostedToolDefinition
{
    /// <summary>Omission requires approval on transports that support hosted approvals.</summary>
    [JsonPropertyName("require_approval")]
    public McpApprovalPolicy? RequireApproval { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DateTimeToolDefinition : ApprovableHostedToolDefinition;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ToolSearchDefinition : HostedToolDefinition
{
    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ResourceSearchDefinition : ApprovableHostedToolDefinition
{
    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }
}

/// <summary>Turn-wide policy for Streaik-managed MCP resources, not a model function.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ResourceReadDefinition : HostedToolDefinition
{
    public const string Kind = "resource_read";

    [JsonPropertyName("enabled"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool? Enabled { get; init; }

    [JsonPropertyName("execution")]
    public string? Execution { get; init; }

    public bool AllowsResources(string execution) => Enabled != false && (Execution is null || Execution == execution);

    public static bool AllowsResources(IEnumerable<HostedToolDefinition> tools, string execution = "server") =>
        tools.OfType<ResourceReadDefinition>().All(policy => policy.AllowsResources(execution));

    public static IEnumerable<HostedToolDefinition> ExecutableTools(IEnumerable<HostedToolDefinition> tools, string execution = "server")
    {
        var allowResources = AllowsResources(tools, execution);
        return tools.Where(tool => tool is not ResourceReadDefinition && (allowResources || tool is not ResourceSearchDefinition));
    }

    public static bool IsResourceFunction(string name) => name is HostedToolTurn.ResourceRead or HostedToolTurn.ResourceSearch;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SkillDiscoveryDefinition : ApprovableHostedToolDefinition
{
    [JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    [JsonPropertyName("allowed_tools")]
    public SkillDiscoveryToolFilter? AllowedTools { get; init; }

    [JsonIgnore]
    public bool ReadOnly => AllowedTools?.ReadOnly == true;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SkillDiscoveryToolFilter
{
    [JsonPropertyName("read_only")]
    public bool? ReadOnly { get; init; }
}

[JsonConverter(typeof(SkillDefinitionConverter))]
public abstract class SkillDefinition;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class InlineSkill : SkillDefinition
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "inline";

    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("description")]
    public required string Description { get; init; }

    [JsonPropertyName("source")]
    public required InlineSkillSource Source { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class InlineSkillSource
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("media_type")]
    public required string MediaType { get; init; }

    [JsonPropertyName("data")]
    public required string Data { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SkillReference : SkillDefinition
{
    [JsonPropertyName("type")]
    public string Type { get; init; } = "skill_reference";

    [JsonPropertyName("skill_id")]
    public required string SkillId { get; init; }

    [JsonPropertyName("version")]
    public string? Version { get; init; }
}

/// <summary>JSON boundary for Streaik-hosted tool descriptors, not provider-native tool execution.</summary>
public static class HostedToolsJson
{
    public static JsonSerializerOptions Options { get; } = CreateOptions();
    public static bool IsHostedKind(string? kind) => kind is "mcp" or "skills" or "plugins" or "date_time" or "tool_search" or "resource_search" or ResourceReadDefinition.Kind or "skill_discovery" or "wait";

    /// <summary>Reads hosted settings from the named entry inside an API Chat tool schema.</summary>
    public static HostedToolDefinition ParseNamedOptions(string name, JsonElement options)
    {
        if (!IsHostedKind(name) || options.ValueKind != JsonValueKind.Object)
            throw new JsonException("Hosted options must be an object named for the hosted tool.");
        Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal) { ["name"] = JsonSerializer.SerializeToElement(name) };
        foreach (var field in options.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value)) throw new JsonException("Duplicate hosted option.");
        return ParseNamed(JsonSerializer.SerializeToElement(fields), name);
    }

    /// <summary>Adapts a named gateway tools entry to the shared type-discriminated contract.</summary>
    public static HostedToolDefinition ParseNamed(JsonElement value, string name)
    {
        if (!IsHostedKind(name) || value.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid hosted tool name.");
        Dictionary<string, JsonElement> fields = new(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value)) throw new JsonException("Duplicate hosted tool property.");
        if (!fields.Remove("name", out var named) || named.ValueKind != JsonValueKind.String || !named.ValueEquals(name)
            || fields.TryGetValue("type", out var type) && (type.ValueKind != JsonValueKind.String || !type.ValueEquals(name)))
            throw new JsonException("The hosted tool name and type must match.");
        fields["type"] = JsonSerializer.SerializeToElement(name);
        return Parse(JsonSerializer.SerializeToElement(fields));
    }

    public static HostedToolDefinition Parse(JsonElement value)
    {
        var tool = value.Deserialize<HostedToolDefinition>(Options) ?? throw new JsonException("A hosted tool object is required.");
        ToolValidation.Validate(tool);
        return tool;
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            AllowOutOfOrderMetadataProperties = true,
            AllowDuplicateProperties = false,
            PropertyNameCaseInsensitive = false,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new ToolCallerConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

internal sealed class ToolCallerConverter : JsonConverter<ToolCaller>
{
    public override ToolCaller Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String when reader.ValueTextEquals("direct") => ToolCaller.Direct,
        JsonTokenType.String when reader.ValueTextEquals("programmatic") => ToolCaller.Programmatic,
        _ => throw new JsonException("Invalid tool caller.")
    };

    public override void Write(Utf8JsonWriter writer, ToolCaller value, JsonSerializerOptions options) => writer.WriteStringValue(value switch
    {
        ToolCaller.Direct => "direct",
        ToolCaller.Programmatic => "programmatic",
        _ => throw new JsonException("Invalid tool caller.")
    });
}

internal sealed class SkillDefinitionConverter : JsonConverter<SkillDefinition>
{
    public override SkillDefinition Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("A skill must be an object.");
        // Accept the variant's default type when omitted, without copying or decoding the ZIP payload here.
        var probe = reader;
        string? discriminator = null;
        var hasId = false;
        while (probe.Read() && probe.TokenType == JsonTokenType.PropertyName)
        {
            var isType = probe.ValueTextEquals("type");
            hasId |= probe.ValueTextEquals("skill_id");
            if (!probe.Read()) throw new JsonException("Incomplete skill object.");
            if (isType) discriminator = probe.TokenType == JsonTokenType.String ? probe.GetString() : throw new JsonException("Invalid skill type.");
            probe.Skip();
        }
        return (discriminator ?? (hasId ? "skill_reference" : "inline")) switch
        {
            "inline" => JsonSerializer.Deserialize<InlineSkill>(ref reader, options)!,
            "skill_reference" => JsonSerializer.Deserialize<SkillReference>(ref reader, options)!,
            _ => throw new JsonException("Invalid skill type.")
        };
    }

    public override void Write(Utf8JsonWriter writer, SkillDefinition value, JsonSerializerOptions options)
    {
        switch (value)
        {
            case InlineSkill inline: JsonSerializer.Serialize(writer, inline, options); break;
            case SkillReference reference: JsonSerializer.Serialize(writer, reference, options); break;
            default: throw new JsonException("Unsupported skill type.");
        }
    }
}
