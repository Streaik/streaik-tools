using System.Security;
using System.Text;
using System.Text.Json;

namespace Streaik.Tools;

/// <summary>Resolve an authorized skill reference. The tool set owns and disposes the returned stream.</summary>
public delegate ValueTask<Stream> SkillArchiveResolver(SkillReference reference, CancellationToken cancellationToken);

public sealed record SkillSummary(string Id, string Name, string Description);
public sealed record SkillFunction(string Name, string Description, JsonElement InputSchema);

public sealed class SkillToolSet
{
    public const string ActivateSkill = "activate_skill";
    public const string ReadSkillResource = "read_skill_resource";
    internal const int ExpandedBudget = 64 * 1024 * 1024;
    private const int MaxResourceOutput = 128 * 1024;
    private static readonly IReadOnlyList<SkillFunction> Functions = Array.AsReadOnly(new[]
    {
        new SkillFunction(ActivateSkill, "Load the body and file listing of an enabled skill.", JsonSerializer.Deserialize<JsonElement>(
            """{"type":"object","properties":{"skill_id":{"type":"string"}},"required":["skill_id"],"additionalProperties":false}""")),
        new SkillFunction(ReadSkillResource, "Read a bundled file from an enabled skill by relative path. Files are not executed.", JsonSerializer.Deserialize<JsonElement>(
            """{"type":"object","properties":{"skill_id":{"type":"string"},"path":{"type":"string"}},"required":["skill_id","path"],"additionalProperties":false}"""))
    });

    private readonly IReadOnlyDictionary<string, SkillBundle> bundles;
    private readonly HashSet<ToolCaller>? allowedCallers;

    private SkillToolSet(Dictionary<string, SkillBundle> bundles, IReadOnlyList<ToolCaller>? callers)
    {
        this.bundles = bundles;
        allowedCallers = callers?.ToHashSet();
    }

    public static async Task<SkillToolSet> LoadAsync(SkillsToolDefinition definition, SkillArchiveResolver? resolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return await LoadWithPluginsAsync(definition, [], resolver, cancellationToken);
    }

    internal static async Task<SkillToolSet> LoadWithPluginsAsync(SkillsToolDefinition? definition, IReadOnlyList<SkillBundle> pluginSkills,
        SkillArchiveResolver? resolver, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (definition is not null) ToolValidation.Validate(definition);
        var callers = pluginSkills.Count == 0 ? definition?.AllowedCallers?.ToArray() : null;
        var bundles = new Dictionary<string, SkillBundle>(StringComparer.Ordinal);
        long expandedRemaining = ExpandedBudget - pluginSkills.Sum(skill => skill.ExpandedBytes);
        long referencedRemaining = ToolValidation.MaxInlineBytes;
        foreach (var entry in definition?.Skills.ToArray() ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            SkillBundle bundle;
            if (entry is InlineSkill inline)
            {
                using var zip = new MemoryStream(Convert.FromBase64String(inline.Source.Data), writable: false);
                bundle = await SkillBundle.ReadAsync(zip, null, inline.Name, expandedRemaining, cancellationToken);
            }
            else if (entry is SkillReference reference && resolver is not null)
            {
                (bundle, referencedRemaining) = await LoadReferenceAsync(reference, resolver, expandedRemaining, referencedRemaining, cancellationToken);
            }
            else throw new InvalidOperationException("Referenced skills require a host archive resolver.");

            expandedRemaining -= bundle.ExpandedBytes;
            if (!bundles.TryAdd(bundle.Id, bundle)) throw new InvalidDataException("Skill IDs must be distinct.");
        }
        foreach (var skill in pluginSkills) bundles.TryAdd(skill.Id, skill);
        return new(bundles, callers);
    }

    internal static async Task<(SkillBundle Bundle, long Remaining)> LoadReferenceAsync(SkillReference reference, SkillArchiveResolver resolver,
        long expandedRemaining, long downloadRemaining, CancellationToken ct)
    {
        await using var source = await resolver(reference, ct);
        using var zip = new MemoryStream();
        var buffer = new byte[81920];
        for (int read; (read = await source.ReadAsync(buffer.AsMemory(), ct)) != 0;)
        {
            if (read > downloadRemaining) throw new InvalidDataException("Referenced skill ZIPs exceed the download budget.");
            downloadRemaining -= read;
            zip.Write(buffer, 0, read);
        }
        zip.Position = 0;
        return (await SkillBundle.ReadAsync(zip, reference.SkillId, null, expandedRemaining, ct), downloadRemaining);
    }

    internal static SkillToolSet FromBundle(SkillBundle bundle) => new(new(StringComparer.Ordinal) { [bundle.Id] = bundle }, null);

    public IReadOnlyList<SkillSummary> Catalog(ToolCaller caller) => Allows(caller)
        ? bundles.Values.Select(skill => new SkillSummary(skill.Id, skill.Name, skill.Description)).ToArray() : [];

    public IReadOnlyList<SkillFunction> Describe(ToolCaller caller) => bundles.Count > 0 && Allows(caller) ? Functions : [];

    public JsonElement Invoke(string name, ToolCaller caller, JsonElement input, CancellationToken cancellationToken = default)
        => Invoke(name, caller, input, ReadSkillResource, cancellationToken);

    internal JsonElement Invoke(string name, ToolCaller caller, JsonElement input, string readFunction, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Allows(caller)) return Error("This caller cannot use skills.");
        if (name is not (ActivateSkill or ReadSkillResource)) return Error("Unknown skill tool.");
        if (GetString(input, "skill_id") is not { } id || !bundles.TryGetValue(id, out var skill))
            return Error("Pass an exact enabled skill_id from the skill catalog.");
        if (name == ActivateSkill)
        {
            var resourcePaths = skill.Resources.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            var list = resourcePaths.Length == 0 ? "<skill_resources />" : string.Join('\n',
                ["<skill_resources>", .. resourcePaths.Select(path => $"  <file>{Escape(path)}</file>"), "</skill_resources>"]);
            var text = $"<skill_content skill_id=\"{Escape(id)}\" name=\"{Escape(skill.Name)}\">\n{skill.Instructions}\n\n"
                + $"Use {readFunction} with this skill_id and a relative path from the resource list when you need bundled files referenced by the instructions.\n"
                + $"{list}\n</skill_content>";
            return Success(new { skill = new { skill_id = id, name = skill.Name, description = skill.Description, resourcePaths, instructions = skill.Instructions } }, text);
        }
        if (GetString(input, "path") is not { } path || !SkillBundle.IsRelativePath(path))
            return Error("Pass a safe path relative to the skill folder.");
        if (!skill.Resources.TryGetValue(path, out var bytes)) return Error("The requested resource is not in this skill bundle.");
        if (bytes.Length > MaxResourceOutput) return Error("The skill resource exceeds the 128 KiB tool output limit.");
        var (mimeType, isText) = MimeType(path);
        if (isText)
        {
            var text = Encoding.UTF8.GetString(bytes);
            return Success(new { skillResource = new { skill_id = id, skillName = skill.Name, path, mimeType, text } },
                $"<skill_resource skill_id=\"{Escape(id)}\" name=\"{Escape(skill.Name)}\" path=\"{Escape(path)}\" mimeType=\"{mimeType}\">\n{text}\n</skill_resource>");
        }
        return Success(new { skillResource = new { skill_id = id, skillName = skill.Name, path, mimeType, encoding = "base64", data = Convert.ToBase64String(bytes) } },
            $"Binary skill resource {path} from skill {skill.Name}. mimeType={mimeType}.");
    }

    private bool Allows(ToolCaller caller) => Enum.IsDefined(caller) && (allowedCallers?.Contains(caller) ?? true);
    private static string? GetString(JsonElement element, string name) => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Escape(string text) => SecurityElement.Escape(text)!;
    private static object[] Content(string text) => [new { type = "text", text }];
    private static JsonElement Success(object structuredContent, string text) => JsonSerializer.SerializeToElement(new { isError = false, structuredContent, content = Content(text) });
    private static JsonElement Error(string text) => JsonSerializer.SerializeToElement(new { isError = true, content = Content(text) });

    private static (string MimeType, bool Text) MimeType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".md" => ("text/markdown", true),
        ".json" => ("application/json", true),
        ".yaml" or ".yml" => ("application/yaml", true),
        ".xml" => ("application/xml", true),
        ".html" or ".htm" => ("text/html", true),
        ".csv" => ("text/csv", true),
        ".tsv" => ("text/tab-separated-values", true),
        ".js" => ("text/javascript", true),
        ".ts" => ("text/typescript", true),
        ".jsx" => ("text/jsx", true),
        ".tsx" => ("text/tsx", true),
        ".css" => ("text/css", true),
        ".scss" => ("text/x-scss", true),
        ".py" => ("text/x-python", true),
        ".sh" => ("text/x-shellscript", true),
        ".sql" => ("application/sql", true),
        ".txt" or ".cs" or ".ps1" or ".toml" or ".ini" or ".cfg" or ".env" => ("text/plain", true),
        ".png" => ("image/png", false),
        ".jpg" or ".jpeg" => ("image/jpeg", false),
        ".gif" => ("image/gif", false),
        ".webp" => ("image/webp", false),
        ".svg" => ("image/svg+xml", false),
        ".pdf" => ("application/pdf", false),
        _ => ("application/octet-stream", false)
    };
}
