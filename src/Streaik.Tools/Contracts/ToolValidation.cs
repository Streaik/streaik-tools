using System.Text.Json;

namespace Streaik.Tools;

internal static class ToolValidation
{
    internal const int MaxInlineBytes = 50 * 1024 * 1024;
    private const int MaxInlineCharacters = 70_254_592;

    internal static void Validate(HostedToolDefinition tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (tool.AllowedCallers is { } callers && (callers.Count == 0 || callers.Any(caller => !Enum.IsDefined(caller))))
            throw new JsonException("allowed_callers must contain direct or programmatic callers.");
        if (tool is ApprovableHostedToolDefinition { RequireApproval: McpApprovalPolicy.Filter })
            throw new JsonException("require_approval must be 'always' or 'never' for this hosted tool.");
        switch (tool)
        {
            case McpToolDefinition mcp:
                if (mcp is { Execution: "server", Async: true })
                    throw new JsonException("Provider-executed MCP connectors cannot be asynchronous.");
                if (mcp.Execution is not (null or "client" or "server"))
                    throw new JsonException("MCP execution must be client or server.");
                if (mcp.Execution == "server" && mcp.Capabilities is not null)
                    throw new JsonException("Client capabilities apply only to hosted MCP connections.");
                if (mcp.Capabilities?.Elicitation is { } elicitation &&
                    (!EmptyMarker(elicitation.Form) || !EmptyMarker(elicitation.Url)))
                    throw new JsonException("MCP elicitation capability markers must be empty objects.");
                if (mcp.SupportsFormElicitation && mcp.Async)
                    throw new JsonException("MCP form elicitation requires interactive execution.");
                if (string.IsNullOrWhiteSpace(mcp.ServerLabel) || mcp.ServerLabel.Any(char.IsControl))
                    throw new JsonException("server_label is required.");
                if (mcp.ServerUrl is not { IsAbsoluteUri: true } url || url.Scheme is not ("https" or "http")
                    || string.IsNullOrEmpty(url.Host) || url.UserInfo.Length != 0 || url.Fragment.Length != 0)
                    throw new JsonException("server_url must be a direct HTTP(S) URL without user information or a fragment.");
                if (mcp.Authorization is { } token && (token.Length == 0 || token.Any(c => c <= ' ' || c >= '\u007f')))
                    throw new JsonException("Invalid MCP OAuth authorization value.");
                Headers(mcp.Headers);
                if (mcp.AllowedTools is McpAllowedTools.Names names) Names(names.Value);
                if (mcp.AllowedTools is McpAllowedTools.Filter filter) Filter(filter.Value);
                if (mcp.RequireApproval is McpApprovalPolicy.Filter { Value: { } approval })
                {
                    if (approval.Always is { } always) Filter(always);
                    if (approval.Never is { } never) Filter(never);
                }
                else if (mcp.RequireApproval is McpApprovalPolicy.Filter) throw new JsonException("Invalid MCP approval filter.");
                break;
            case SkillsToolDefinition skills: SkillList(skills.Skills); break;
            case PluginsToolDefinition plugins: ValidatePlugins([plugins]); break;
            case DateTimeToolDefinition: break;
            case WaitToolDefinition wait:
                if (wait.MaxWaitSeconds is < 1 or > 86400 || wait.AllowedCallers is not null)
                    throw new JsonException("Invalid hosted wait settings.");
                break;
            case ToolSearchDefinition search: SearchModel(search.Model); break;
            case FileReadDefinition read:
                if (read.AllowedCallers is not null || read.Execution is not (null or "client" or "server"))
                    throw new JsonException("Invalid hosted file_read settings.");
                break;
            case ExtractionDefinition extraction:
                if (extraction.AllowedCallers is not null || extraction.Execution is not (null or "client" or "server"))
                    throw new JsonException("Invalid hosted extraction settings.");
                SearchModel(extraction.Model);
                extraction.Request("current", []);
                break;
            case ResourceSearchDefinition search: SearchModel(search.Model); break;
            case ResourceReadDefinition resource:
                if (resource.Execution is not (null or "client" or "server") || resource.AllowedCallers is not null)
                    throw new JsonException("Resource execution must be client or server and applies to all callers.");
                break;
            case SkillDiscoveryDefinition discovery: SearchModel(discovery.Model); break;
            default: throw new JsonException("Unsupported hosted tool type.");
        }
    }

    private static bool EmptyMarker(JsonElement? value) => value is null ||
        value is { ValueKind: JsonValueKind.Object } marker && !marker.EnumerateObject().Any();

    private static void SearchModel(string? model)
    {
        if (model is null) return;
        var slash = model.IndexOf('/');
        if (model.Length > 512 || slash <= 0 || slash == model.Length - 1 || model.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            || model[..slash].Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
            throw new JsonException("Use a qualified search model ID: provider/model.");
    }

    internal static void Headers(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is null) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers)
        {
            if (string.IsNullOrEmpty(name) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && !"!#$%&'*+-.^_`|~".Contains(c))
                || value is null || value.Any(c => char.IsControl(c) && c != '\t') || !names.Add(name))
                throw new JsonException("Invalid or duplicate MCP header.");
        }
    }

    private static void Filter(McpToolFilter filter)
    {
        if (filter is null) throw new JsonException("Invalid MCP tool filter.");
        if (filter.ToolNames is { } names) Names(names);
    }

    private static void Names(IReadOnlyList<string>? names)
    {
        if (names is null || names.Any(string.IsNullOrWhiteSpace)) throw new JsonException("Invalid MCP tool name list.");
    }

    private static void SkillList(IReadOnlyList<SkillDefinition>? skills)
    {
        if (skills is null || skills.Count > 200) throw new JsonException("skills must be an array of at most 200 entries.");
        long characters = 0, bytes = 0;
        foreach (var skill in skills)
        {
            switch (skill)
            {
                case InlineSkill { Type: "inline" } inline when inline.Name is not null && inline.Description is not null
                    && inline.Source is { Type: "base64", MediaType: "application/zip", Data: { } data }:
                    if ((characters += data.Length) > MaxInlineCharacters) throw new JsonException("Inline skill text exceeds the base64 limit.");
                    if ((bytes += Base64Size(data)) > MaxInlineBytes) throw new JsonException("Inline skill ZIP data exceeds 50 MiB.");
                    break;
                case SkillReference { Type: "skill_reference" } reference when reference.SkillId is { Length: >= 1 and <= 64 } id
                    && !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl)
                    && (reference.Version is null or "latest" || (reference.Version.All(char.IsAsciiDigit)
                        && reference.Version.Any(c => c is >= '1' and <= '9'))):
                    break;
                default: throw new JsonException("Invalid inline skill source or skill reference.");
            }
        }
    }

    internal static void ValidatePlugins(IEnumerable<PluginsToolDefinition> descriptors)
    {
        long characters = 0, bytes = 0;
        var count = 0;
        foreach (var descriptor in descriptors)
        {
            if (descriptor.Plugins is null || (count += descriptor.Plugins.Count) > 32)
                throw new JsonException("A turn supports at most 32 plugin archives.");
            foreach (var plugin in descriptor.Plugins)
            {
                if (plugin is not { Type: "base64", MediaType: "application/zip", Data: { } data }
                    || (characters += data.Length) > MaxInlineCharacters)
                    throw new JsonException("Plugins must be base64 ZIP archives within the upload limit.");
                var size = Base64Size(data);
                if (size > 32 * 1024 * 1024 || (bytes += size) > MaxInlineBytes)
                    throw new JsonException("Plugin ZIPs exceed the per-package or total upload limit.");
            }
        }
    }

    private static int Base64Size(string data)
    {
        int count = 0, padding = 0;
        foreach (var c in data)
        {
            if (c is ' ' or '\t' or '\r' or '\n') continue;
            count++;
            if (c == '=') { padding++; continue; }
            if (padding != 0 || !(char.IsAsciiLetterOrDigit(c) || c is '+' or '/')) throw new JsonException("Invalid inline archive base64.");
        }
        if (count == 0 || count % 4 != 0 || padding > 2) throw new JsonException("Invalid inline archive base64.");
        return count / 4 * 3 - padding;
    }
}
