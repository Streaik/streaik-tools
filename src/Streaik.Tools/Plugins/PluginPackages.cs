using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Streaik.Tools;

// The archive is a virtual package root. Nothing is extracted or launched by the host.
internal sealed class PluginPackages
{
    private const string LegacyManifestSchema = "https://agent-plugins.org/schemas/1.0.0/plugin.schema.json";
    private const string ManifestSchema = "https://agent-plugins.org/schemas/1.1.0/plugin.schema.json";
    private const int JsonLimit = 256 * 1024;
    private const int MaxEntries = 2048;
    private const int MaxServers = 32;
    private static readonly JsonDocumentOptions StrictJson = new() { MaxDepth = 32, AllowDuplicateProperties = false };
    internal List<SkillBundle> Skills { get; } = [];
    internal List<McpToolDefinition> Servers { get; } = [];

    internal static async Task<PluginPackages> ReadAsync(PluginsToolDefinition[] descriptors, CancellationToken ct, bool loadSkills = true)
    {
        ToolValidation.ValidatePlugins(descriptors);
        var result = new PluginPackages();
        var names = new HashSet<string>(StringComparer.Ordinal);
        long remaining = 64 * 1024 * 1024;
        foreach (var source in descriptors.SelectMany(descriptor => descriptor.Plugins))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var data = new MemoryStream(Convert.FromBase64String(source.Data), writable: false);
                using var zip = new ZipArchive(data, ZipArchiveMode.Read);
                var files = Unwrap(Index(zip, ref remaining, ct));
                if (!files.TryGetValue("plugin.json", out var manifest)) continue;
                using var json = await ReadJsonAsync(manifest, ct);
                if (json.RootElement.ValueKind != JsonValueKind.Object) continue;
                var schema = Text(json.RootElement, "$schema");
                if (schema is not (LegacyManifestSchema or ManifestSchema)) continue;
                var current = schema == ManifestSchema;
                var name = ReadName(json.RootElement, current);
                if (name is null || !names.Add(name)) continue;

                if (loadSkills)
                    foreach (var path in files.Keys)
                        if (path.Split('/') is ["skills", var folder, "SKILL.md"])
                            try { result.Skills.Add(await SkillBundle.ReadPluginSkillAsync(name, folder, files, ct)); }
                            catch (Exception error) when (error is IOException or InvalidDataException)
                            { /* One invalid skill does not disable its siblings. */ }

                if (!files.TryGetValue("mcp.json", out var config) || result.Servers.Count == MaxServers) continue;
                using var mcp = await ReadJsonAsync(config, ct);
                var root = mcp.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !Only(root, "$schema", "mcpServers")
                    || Text(root, "$schema") != schema.Replace("/plugin.schema.json", "/mcp.schema.json")
                    || !Is(root, "mcpServers", JsonValueKind.Object, out var servers)) continue;
                foreach (var entry in servers.EnumerateObject())
                {
                    if (result.Servers.Count == MaxServers) break;
                    if (ReadServer(name, entry, current) is { } server) result.Servers.Add(server);
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException)
            { /* A bad package or MCP config does not disable other packages or already loaded skills. */ }
        }
        return result;
    }

    private static Dictionary<string, ZipArchiveEntry> Index(ZipArchive zip, ref long remaining, CancellationToken ct)
    {
        if (zip.Entries.Count > MaxEntries) throw new InvalidDataException("Too many plugin ZIP entries.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var nonDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var directory = entry.FullName.EndsWith('/');
            var path = directory ? entry.FullName[..^1] : entry.FullName;
            if (!SkillBundle.IsRelativePath(path) || !paths.Add(path)) throw new InvalidDataException("Invalid or duplicate plugin ZIP path.");
            if ((entry.ExternalAttributes >> 16 & 0xf000) is not (0 or 0x4000 or 0x8000)
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            {
                nonDirectories.Add(path);
                continue; // Linked or special files are never read or treated as directories.
            }
            if (directory) continue;
            if (entry.Length > remaining) throw new InvalidDataException("Expanded plugin ZIP data exceeds the turn limit.");
            remaining -= entry.Length;
            files.Add(path, entry);
            nonDirectories.Add(path);
        }
        foreach (var path in files.Keys.ToArray())
            for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (nonDirectories.Contains(path[..slash])) { files.Remove(path); break; }
        return files;
    }

    private static async Task<JsonDocument> ReadJsonAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        if (entry.Length > JsonLimit) throw new InvalidDataException("Plugin configuration exceeds the size limit.");
        var bytes = await SkillBundle.ReadEntryAsync(entry, ct);
        return JsonDocument.Parse(bytes.AsMemory(bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0), StrictJson);
    }

    private static Dictionary<string, ZipArchiveEntry> Unwrap(Dictionary<string, ZipArchiveEntry> files)
    {
        if (files.ContainsKey("plugin.json")) return files;
        var wrapped = files.Keys.Where(path => path.Split('/') is [_, "plugin.json"]).ToArray();
        if (wrapped is not [var manifest]) return files;
        var prefix = manifest[..(manifest.IndexOf('/') + 1)];
        return files.Keys.All(path => path.StartsWith(prefix, StringComparison.Ordinal))
            ? files.ToDictionary(pair => pair.Key[prefix.Length..], pair => pair.Value, StringComparer.Ordinal)
            : files;
    }

    private static bool ValidExtensions(JsonElement extensions) => extensions.ValueKind == JsonValueKind.Object &&
        extensions.EnumerateObject().All(entry => entry.Value.ValueKind == JsonValueKind.Object && entry.Name.Contains('.') &&
            entry.Name.Split('.').All(label => label.Length > 0 && label[0] != '-' && label[^1] != '-' &&
                label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')));

    private static string? ReadName(JsonElement manifest, bool current)
    {
        if (Text(manifest, "name") is not { Length: >= 1 and <= 64 } name
            || !Regex.IsMatch(name, @"\A(?!.*(?:--|\.\.))[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?\z")) return null;
        foreach (var field in manifest.EnumerateObject())
            switch (field.Name)
            {
                case "extensions" when current && !ValidExtensions(field.Value):
                case "displayName" or "privacyPolicyUrl" or "termsOfServiceUrl" when current && field.Value.ValueKind != JsonValueKind.String:
                case "version" or "description" or "homepage" or "repository" or "license" when field.Value.ValueKind != JsonValueKind.String:
                    return null;
                case "keywords" when field.Value.ValueKind != JsonValueKind.Array || field.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String):
                    return null;
                case "author" when field.Value.ValueKind != JsonValueKind.Object || field.Value.EnumerateObject().Any(item =>
                    item.Name is not ("name" or "email" or "url") || item.Value.ValueKind != JsonValueKind.String):
                    return null;
            }
        return name;
    }

    private static McpToolDefinition? ReadServer(string plugin, JsonProperty entry, bool current)
    {
        var config = entry.Value;
        if (entry.Name.Length is 0 or > 128 || entry.Name.Any(c => char.IsControl(c) || c == '/')
            || config.ValueKind != JsonValueKind.Object || Text(config, "type") != "streamable-http" || !Only(config, "type", "url", "headers", "extensions")
            || config.TryGetProperty("extensions", out var extensions) && (!current || !ValidExtensions(extensions))
            || Text(config, "url") is not { Length: <= 8192 } url || url.Contains('#') || url.Contains('\\')
            || !Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Length != 0
            || endpoint.Scheme != "https" && !(endpoint.Scheme == "http" && PublicMcpAccess.IsLoopbackEndpoint(endpoint))) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (config.TryGetProperty("headers", out var values))
        {
            if (values.ValueKind != JsonValueKind.Object) return null;
            foreach (var header in values.EnumerateObject())
            {
                if (header.Value.ValueKind != JsonValueKind.String || header.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                    || header.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) || !headers.TryAdd(header.Name, header.Value.GetString()!)) return null;
            }
        }
        var descriptor = new McpToolDefinition { ServerLabel = $"{plugin}/{entry.Name}", ServerUrl = endpoint, Headers = headers };
        try { ToolValidation.Validate(descriptor); return descriptor; }
        catch (JsonException) { return null; }
    }

    private static bool Only(JsonElement value, params string[] fields) => value.EnumerateObject().All(field => fields.Contains(field.Name));
    private static string? Text(JsonElement value, string property) => Is(value, property, JsonValueKind.String, out var field) ? field.GetString() : null;
    private static bool Is(JsonElement value, string property, JsonValueKind kind, out JsonElement field) =>
        value.TryGetProperty(property, out field) && field.ValueKind == kind;
}
