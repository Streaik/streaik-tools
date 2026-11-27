using System.Net.Http.Headers;
using System.Text.Json;

namespace Streaik.Tools;

/// <summary>Host authorization for this exact MCP destination and invocation context; null denies it.</summary>
public delegate ValueTask<McpEndpointAccess?> McpEndpointAuthorizer(string serverLabel, Uri endpoint, ToolCaller caller,
    CancellationToken cancellationToken);

/// <summary>A host-issued grant. A request descriptor cannot grant itself network or tool access.</summary>
public sealed class McpEndpointAccess
{
    /// <summary>Exact remote names. An empty set grants none; null explicitly grants all.</summary>
    public IReadOnlySet<string>? ToolNames { get; init; } = new HashSet<string>();
    public bool AllowResources { get; init; }
    public bool AllowHttp { get; init; }
    public bool AllowRequestAuthorization { get; init; }
    /// <summary>Trust explicitly supplied MCP header values, subject to transport header restrictions.</summary>
    public bool AllowAllRequestHeaders { get; init; }
    public IReadOnlySet<string> AllowedRequestHeaders { get; init; } = new HashSet<string>();
    public string? Authorization { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    /// <summary>Allows the request policy to exempt tools from approval. The host must explicitly grant this permission.</summary>
    public bool AllowUnreviewedResults { get; init; }

    internal Dictionary<string, string> OutboundHeaders(McpToolDefinition definition)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var requestHeaderNames = AllowedRequestHeaders.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in definition.Headers ?? Enumerable.Empty<KeyValuePair<string, string>>())
        {
            if (!AllowAllRequestHeaders && !requestHeaderNames.Contains(name)) throw new UnauthorizedAccessException("An MCP request header is not permitted.");
            Add(name, value);
        }
        foreach (var (name, value) in Headers ?? Enumerable.Empty<KeyValuePair<string, string>>()) Add(name, value);
        if (definition.Authorization is not null && !AllowRequestAuthorization)
            throw new UnauthorizedAccessException("MCP request authorization is not permitted.");
        if (definition.Authorization is not null && Authorization is not null)
            throw new JsonException("MCP authorization must come from one source.");
        if ((Authorization ?? definition.Authorization) is { } token)
        {
            if (token.Length == 0 || token.Any(c => c <= ' ' || c >= '\u007f')) throw new JsonException("Invalid MCP authorization value.");
            Add("Authorization", new AuthenticationHeaderValue("Bearer", token).ToString());
        }
        ToolValidation.Headers(headers);
        return headers;

        void Add(string name, string value)
        {
            if (BlockedHeaders.Contains(name) || name.StartsWith("Mcp-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase) || !headers.TryAdd(name, value))
                throw new JsonException("A reserved or duplicate MCP header was supplied.");
        }
    }

    private static readonly HashSet<string> BlockedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Transfer-Encoding", "Upgrade", "Forwarded", "Keep-Alive", "TE", "Trailer", "Accept", "Last-Event-ID"
    };
}
