using System.Text.Json;
using System.Text.Json.Serialization;

namespace Streaik.Tools;

/// <summary>A gateway routing directive, not an executable tool in a hosted tool turn.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SelectModelDefinition
{
    public const string Name = "select_model";

    [JsonPropertyName("models")]
    public required IReadOnlyList<string> Models { get; init; }

    public static SelectModelDefinition ParseOptions(JsonElement options)
    {
        var definition = options.Deserialize<SelectModelDefinition>(HostedToolsJson.Options);
        if (definition?.Models is not { Count: >= 2 } models)
            throw new JsonException("select_model requires at least two models.");

        // The gateway matches provider IDs case-insensitively, but preserves the native model ID.
        var seen = new HashSet<(string Provider, string Model)>();
        foreach (var id in models)
        {
            var slash = id?.IndexOf('/') ?? -1;
            if (slash < 1 || slash == id!.Length - 1 || id.Any(char.IsControl) || id[..slash].Any(char.IsWhiteSpace))
                throw new JsonException("select_model requires qualified model IDs: provider/model.");
            var native = id[(slash + 1)..];
            if (native.Trim().Length != native.Length)
                throw new JsonException("select_model requires qualified model IDs: provider/model.");
            if (!seen.Add((id[..slash].ToLowerInvariant(), native)))
                throw new JsonException("select_model model IDs must be distinct.");
        }
        return definition;
    }
}
