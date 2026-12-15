using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Streaik.Tools;

public sealed record McpDiscoveredTool(string ServerLabel, string Name, string? Description, JsonElement InputSchema,
    bool ReadOnlyHint, bool RequiresReview);

public sealed record McpResourceSearchResult(IReadOnlyList<Resource> Resources, IReadOnlyList<ResourceTemplate> ResourceTemplates);

internal sealed record McpResourceCatalog(string ServerLabel, IReadOnlyList<Resource> Resources, IReadOnlyList<ResourceTemplate> ResourceTemplates);

/// <summary>One host turn. It owns the MCP connections and remembers only the catalogs exposed in this turn.</summary>
public sealed class McpToolSession : IAsyncDisposable
{
    private const int MaxToolPages = 32;
    private const int MaxTools = 1024;
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, Server> servers = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private readonly McpEndpointAuthorizer authorize;
    private readonly Func<Uri, HttpMessageHandler>? handlerFactory;
    private readonly HashSet<string> executions = new(StringComparer.Ordinal);
    private bool disposed;

    /// <param name="definitions">Direct MCP server descriptors for this turn, with distinct labels.</param>
    /// <param name="caller">Trusted dispatch origin, set by the host, never by model input.</param>
    /// <param name="authorize">The host must check this specific endpoint, caller and requested access, not blindly approve URLs.</param>
    /// <param name="handlerFactory">Optional trusted per-connection handler. Must not redirect, retry sends, or install ambient credentials. The session owns it.</param>
    public McpToolSession(IEnumerable<McpToolDefinition> definitions, ToolCaller caller, McpEndpointAuthorizer authorize,
        Func<Uri, HttpMessageHandler>? handlerFactory = null)
        : this(definitions, caller, authorize, handlerFactory, null) { }

    internal McpToolSession(IEnumerable<McpToolDefinition> definitions, ToolCaller caller, McpEndpointAuthorizer authorize,
        Func<Uri, HttpMessageHandler>? handlerFactory, IReadOnlySet<string>? optionalServers)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(authorize);
        if (!Enum.IsDefined(caller)) throw new ArgumentOutOfRangeException(nameof(caller));
        this.authorize = authorize;
        this.handlerFactory = handlerFactory;
        Caller = caller;
        foreach (var definition in definitions)
        {
            ToolValidation.Validate(definition);
            // Clone caller-owned collections so policy cannot change mid-turn.
            var copy = JsonSerializer.Deserialize<HostedToolDefinition>(
                JsonSerializer.SerializeToElement<HostedToolDefinition>(definition, HostedToolsJson.Options), HostedToolsJson.Options)!;
            if (!servers.TryAdd(definition.ServerLabel, new Server((McpToolDefinition)copy, optionalServers?.Contains(definition.ServerLabel) == true)))
                throw new ArgumentException("MCP server labels must be distinct.", nameof(definitions));
        }
    }

    public ToolCaller Caller { get; }

    // Read from the sessions already opened by authorized discovery. Do not connect for a preview.
    internal IEnumerable<McpContextBlock> ConnectedContext()
    {
        foreach (var server in servers.Values)
        {
            if (server.DiscoveryFailed || server.Client is not { } client) continue;
            var info = client.ServerInfo;
            var definition = server.Definition;
            yield return new(new(McpContextBlock.Text(info?.Name, 160), McpContextBlock.Text(info?.Title, 160),
                McpContextBlock.Text(info?.Version, 128), McpContextBlock.Text(info?.Description ?? definition.ServerDescription, 512),
                McpContextBlock.Url(definition.ServerUrl.AbsoluteUri), McpContextBlock.Url(info?.WebsiteUrl?.ToString()),
                ServerLabel: definition.ServerLabel), McpContextBlock.Text(client.ServerInstructions, 4096));
        }
    }

    /// <summary>Exposes allowed tools from non-deferred servers. Does not connect to deferred servers.</summary>
    public Task<IReadOnlyList<McpDiscoveredTool>> DiscoverAsync(CancellationToken cancellationToken = default) =>
        DiscoverAsync(includeDeferred: false, cancellationToken: cancellationToken);

    /// <summary>Exposes allowed tools, including deferred declarations when requested by the inference host.</summary>
    internal Task<IReadOnlyList<McpDiscoveredTool>> DiscoverAsync(bool includeDeferred, CancellationToken cancellationToken) =>
        RunAsync<IReadOnlyList<McpDiscoveredTool>>(async ct =>
        {
            var matches = new List<McpDiscoveredTool>();
            foreach (var server in servers.Values.Where(s => (includeDeferred || s.Definition.DeferLoading != true) && s.Definition.Allows(Caller)))
            {
                try
                {
                    var catalog = await CatalogAsync(server, ct);
                    matches.AddRange(catalog.Values);
                    server.Exposed.UnionWith(catalog.Keys);
                }
                catch (Exception error) when (OptionalFailure(server, error, cancellationToken)) { server.DiscoveryFailed = true; }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return matches;
        }, cancellationToken);

    /// <summary>Loads matching tools from deferred servers. Unreturned tools cannot be invoked.</summary>
    public Task<IReadOnlyList<McpDiscoveredTool>> SearchAsync(string query, int limit = 20, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        return RunAsync<IReadOnlyList<McpDiscoveredTool>>(async ct =>
        {
            var matches = new List<McpDiscoveredTool>();
            foreach (var server in servers.Values.Where(s => s.Definition.DeferLoading == true && s.Definition.Allows(Caller)))
            {
                var catalog = await CatalogAsync(server, ct);
                foreach (var tool in catalog.Values)
                {
                    if (!tool.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && tool.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) != true
                        && !tool.ServerLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && server.Definition.ServerDescription?.Contains(query, StringComparison.OrdinalIgnoreCase) != true) continue;
                    server.Exposed.Add(tool.Name);
                    matches.Add(tool);
                    if (matches.Count == limit) return matches;
                }
            }
            return matches;
        }, cancellationToken);
    }

    internal Task<IReadOnlyList<McpDiscoveredTool>> SelectToolsAsync(int limit,
        Func<IReadOnlyList<SearchEvidence>, CancellationToken, Task<IReadOnlyList<int>>> select, CancellationToken ct) =>
        RunAsync<IReadOnlyList<McpDiscoveredTool>>(async token =>
        {
            List<McpDiscoveredTool> candidates = [];
            foreach (var server in servers.Values.Where(server => server.Definition.DeferLoading == true && server.Definition.Allows(Caller)))
            {
                var catalog = await CatalogAsync(server, token);
                var grant = await AccessAsync(server, token);
                candidates.AddRange(catalog.Values.Where(tool => grant.ToolNames?.Contains(tool.Name, StringComparer.Ordinal) != false)
                    .Take(1024 - candidates.Count));
                if (candidates.Count == 1024) break;
            }
            var ranked = await select(candidates.Select(tool => new SearchEvidence(tool.Name, tool.Name, tool.Description, tool.ServerLabel)).ToArray(), token);
            token.ThrowIfCancellationRequested();
            List<McpDiscoveredTool> selected = [];
            foreach (var tool in ranked.Select(index => candidates[index]).Take(limit))
            {
                var server = Find(tool.ServerLabel);
                var grant = await AccessAsync(server, token);
                if (grant.ToolNames?.Contains(tool.Name, StringComparer.Ordinal) == false) continue;
                server.Exposed.Add(tool.Name);
                selected.Add(tool);
            }
            return selected;
        }, ct);

    /// <summary>Executes an exposed remote tool. A review-required outcome contains input and output for the user only.</summary>
    public Task<McpCallOutcome> InvokeAsync(string serverLabel, string name, string callId, JsonElement input,
        CancellationToken cancellationToken = default) => InvokeCoreAsync(serverLabel, name, callId, input, false, null, cancellationToken);

    /// <summary>Stops before dispatch when approval is required.</summary>
    public Task<McpCallOutcome> InvokeBeforeApprovalAsync(string serverLabel, string name, string callId, JsonElement input,
        CancellationToken cancellationToken = default) => InvokeCoreAsync(serverLabel, name, callId, input, true, null, cancellationToken);

    internal Task<McpCallOutcome> InvokeBeforeApprovalAsync(string serverLabel, string name, string callId, JsonElement input,
        Func<Task>? dispatch, CancellationToken ct) => InvokeCoreAsync(serverLabel, name, callId, input, true, null, ct, dispatch);

    /// <summary>Dispatches the exact call previously approved and consumed by the trusted host. Rechecks current access.</summary>
    public Task<McpCallOutcome> ResumeApprovedAsync(McpExecutionApproval approval, CancellationToken cancellationToken = default) =>
        InvokeCoreAsync(approval.ServerLabel, approval.ToolName, approval.CallId, approval.Input, true, approval, cancellationToken);

    internal Task<McpCallOutcome> ResumeApprovedAsync(McpExecutionApproval approval, Func<Task>? dispatch, CancellationToken ct) =>
        InvokeCoreAsync(approval.ServerLabel, approval.ToolName, approval.CallId, approval.Input, true, approval, ct, dispatch);

    /// <summary>Resumes a form issued by this host after the host has consumed its protected continuation.</summary>
    public Task<McpCallOutcome> ResumeFormAsync(McpFormContinuation continuation, IReadOnlyDictionary<string, JsonElement> answers,
        CancellationToken cancellationToken = default)
    {
        if (!continuation.Accepts(answers)) throw new JsonException("Invalid MCP form answers.");
        var responses = new Dictionary<string, InputResponse>(StringComparer.Ordinal);
        foreach (var key in continuation.Keys)
        {
            if (!McpFormContinuation.TryReadAnswer(answers[key], out var answer)) throw new JsonException("Invalid MCP form answer.");
            responses.Add(key, InputResponse.FromElicitResult(answer));
        }
        return InvokeCoreAsync(continuation.ServerLabel, continuation.ToolName, continuation.CallId, continuation.Arguments,
            true, null, cancellationToken, form: continuation, responses: responses);
    }

    public static string EndpointBinding(Uri endpoint) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri)));

    private Task<McpCallOutcome> InvokeCoreAsync(string serverLabel, string name, string callId, JsonElement input,
        bool approveBeforeExecution, McpExecutionApproval? approved, CancellationToken cancellationToken, Func<Task>? dispatch = null,
        McpFormContinuation? form = null, Dictionary<string, InputResponse>? responses = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        if (input.ValueKind != JsonValueKind.Object) throw new JsonException("MCP arguments must be an object.");
        var arguments = input.Clone();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in arguments.EnumerateObject())
            if (!fields.TryAdd(property.Name, property.Value)) throw new JsonException("Duplicate MCP argument.");

        return RunAsync<McpCallOutcome>(async ct =>
        {
            var server = Find(serverLabel);
            var binding = EndpointBinding(server.Definition.ServerUrl);
            if (approved is not null && (approved.Caller != Caller || approved.EndpointBinding != binding))
                throw new UnauthorizedAccessException("The approved MCP call does not match this host binding.");
            var useForms = server.Definition.SupportsFormElicitation;
            if (useForms && Caller != ToolCaller.Direct) throw new NotSupportedException("Hosted MCP forms require a direct tool call.");
            if (form is not null && (!useForms || form.Caller != Caller || form.EndpointBinding != binding))
                throw new UnauthorizedAccessException("The MCP form no longer matches this host binding.");
            var catalog = approved is not null || form is not null ? await CatalogAsync(server, ct) : server.Catalog;
            if ((approved is null && form is null && !server.Exposed.Contains(name)) || catalog?.GetValueOrDefault(name) is not { } tool)
                throw new UnauthorizedAccessException("The MCP tool was not exposed to this caller.");
            var grant = await AccessAsync(server, ct);
            if (grant.ToolNames is { } names && !names.Contains(name, StringComparer.Ordinal))
                throw new UnauthorizedAccessException("The MCP tool is no longer authorized by this host.");
            var requiresReview = !grant.AllowUnreviewedResults || tool.RequiresReview;
            var executionApproved = approved is not null || form?.ExecutionApproved == true;
            if (form is not null && requiresReview && (!executionApproved || server.Definition.RequireApproval is McpApprovalPolicy.Never))
                throw new UnauthorizedAccessException("The MCP form cannot be resumed under the current approval policy.");
            if (form is null && !executionApproved && approveBeforeExecution && requiresReview)
            {
                if (server.Definition.RequireApproval is McpApprovalPolicy.Never)
                    throw new UnauthorizedAccessException("Host policy does not allow this MCP tool to run without approval.");
                return new McpCallOutcome.ApprovalRequired(new(Guid.NewGuid().ToString("N"), callId, serverLabel, binding, name, Caller, arguments));
            }
            var client = await ClientAsync(server, grant, ct);
            if (useForms && (client.NegotiatedProtocolVersion != McpFormCalls.StatelessProtocol || client.SessionId is not null))
                throw new NotSupportedException("Hosted MCP forms require a stateless MCP server.");
            if (!executions.Add(callId)) throw new InvalidOperationException("This MCP call ID was already dispatched in this turn.");
            var credentialBinding = useForms ? CredentialBinding(server.BoundHeaders!) : null;
            if (form is not null && form.CredentialBinding != credentialBinding)
                throw new UnauthorizedAccessException("MCP credentials changed since the form was issued.");
            // A form pause has its own UI. Do not open an activity that cannot finish in this request.
            if (!useForms && dispatch is not null) await dispatch();
            var request = new CallToolRequestParams { Name = name, Arguments = fields, RequestState = form?.RequestState, InputResponses = responses };
            JsonElement output;
            if (useForms)
            {
                await using var transport = new HttpClientTransport(TransportOptions(server.Definition.ServerUrl, server.BoundHeaders!),
                    server.Http!, ownsHttpClient: false);
                var raw = await McpFormCalls.CallAsync(transport, request, ct);
                var outcome = McpFormCalls.Read(raw, new(callId, serverLabel, binding, name, Caller, arguments, credentialBinding!, executionApproved, null, []));
                if (outcome is not McpCallOutcome.Completed done) return outcome;
                if (dispatch is not null) await dispatch();
                output = done.Output;
            }
            else output = JsonSerializer.SerializeToElement(await client.CallToolAsync(request, ct), McpJsonUtilities.DefaultOptions);
            if (executionApproved || !requiresReview) return new McpCallOutcome.Completed(output);

            return new McpCallOutcome.ReviewRequired(new(Guid.NewGuid().ToString("N"), callId, serverLabel, binding, name, Caller, arguments, output));
        }, cancellationToken);
    }

    private static string CredentialBinding(Dictionary<string, string> headers) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(headers.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new[] { pair.Key.ToLowerInvariant(), pair.Value }))));

    public Task<ListResourcesResult> ListResourcesAsync(string serverLabel, string? cursor = null, CancellationToken cancellationToken = default) =>
        RunAsync(async ct => await (await ResourcesClientAsync(serverLabel, ct)).ListResourcesAsync(new ListResourcesRequestParams { Cursor = cursor }, ct), cancellationToken);

    public Task<ListResourceTemplatesResult> ListResourceTemplatesAsync(string serverLabel, string? cursor = null, CancellationToken cancellationToken = default) =>
        RunAsync(async ct => await (await ResourcesClientAsync(serverLabel, ct)).ListResourceTemplatesAsync(new ListResourceTemplatesRequestParams { Cursor = cursor }, ct), cancellationToken);

    /// <summary>Lists bounded metadata only. Tool deferral does not defer the resource catalog.</summary>
    internal Task<IReadOnlyList<McpResourceCatalog>> DiscoverResourcesAsync(CancellationToken cancellationToken) =>
        RunAsync<IReadOnlyList<McpResourceCatalog>>(async ct =>
        {
            List<McpResourceCatalog> catalogs = [];
            foreach (var server in servers.Values.Where(server => !server.DiscoveryFailed && server.Definition.Allows(Caller)))
            {
                try
                {
                    var grant = await AccessAsync(server, ct);
                    if (!grant.AllowResources) continue;
                    var client = await ClientAsync(server, grant, ct);
                    if (client.ServerCapabilities.Resources is null) continue;
                    var resources = await CollectInlineAsync(async cursor =>
                    {
                        var page = await client.ListResourcesAsync(new ListResourcesRequestParams { Cursor = cursor }, ct);
                        return (page.Resources, page.NextCursor);
                    }, (Resource item) => item.Uri, item => item.Uri.Length <= 8192 && Uri.TryCreate(item.Uri, UriKind.Absolute, out _) && ForAssistant(item.Annotations));
                    var templates = await CollectInlineAsync(async cursor =>
                    {
                        var page = await client.ListResourceTemplatesAsync(new ListResourceTemplatesRequestParams { Cursor = cursor }, ct);
                        return (page.ResourceTemplates, page.NextCursor);
                    }, (ResourceTemplate item) => item.UriTemplate, item => item.UriTemplate.Length is > 0 and <= 8192 && ForAssistant(item.Annotations));
                    catalogs.Add(new(server.Definition.ServerLabel, resources, templates));
                }
                catch (Exception error) when (OptionalFailure(server, error, cancellationToken)) { /* Keep other MCP catalogs. */ }
            }
            cancellationToken.ThrowIfCancellationRequested();
            return catalogs;
        }, cancellationToken);

    private static async Task<IReadOnlyList<T>> CollectInlineAsync<T>(Func<string?, Task<(IList<T> Entries, string? Next)>> read,
        Func<T, string> key, Func<T, bool> match)
    {
        try { return await CollectAsync(read, key, match, 64, maxPages: 4, stopOnInvalidCursor: true); }
        // Some resource servers implement only one of the two independent listing methods.
        catch (McpProtocolException error) when (error.ErrorCode == McpErrorCode.MethodNotFound) { return []; }
    }

    /// <summary>Searches only the resource metadata of one authorized server. Does not read content.</summary>
    public Task<McpResourceSearchResult> SearchResourcesAsync(string serverLabel, string query, int limit = 20,
        CancellationToken cancellationToken = default) => SearchResourcesAsync(serverLabel, query, limit, null, cancellationToken);

    internal Task<McpResourceSearchResult> SearchResourcesAsync(string serverLabel, string query, int limit,
        Func<Task>? dispatch, CancellationToken cancellationToken,
        Func<IReadOnlyList<SearchEvidence>, CancellationToken, Task<IReadOnlyList<int>>>? select = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Length, 512);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 100);
        return RunAsync(async ct =>
        {
            var client = await ResourcesClientAsync(serverLabel, ct);
            if (dispatch is not null) await dispatch();
            var resources = await CollectAsync(async cursor =>
            {
                var page = await client.ListResourcesAsync(new ListResourcesRequestParams { Cursor = cursor }, ct);
                return (page.Resources, page.NextCursor);
            }, (Resource item) => item.Uri, item => ForAssistant(item.Annotations) && (select is not null || Match(item.Uri, item.Name, item.Description)), select is null ? limit : 512);
            var templates = await CollectAsync(async cursor =>
            {
                var page = await client.ListResourceTemplatesAsync(new ListResourceTemplatesRequestParams { Cursor = cursor }, ct);
                return (page.ResourceTemplates, page.NextCursor);
            }, (ResourceTemplate item) => item.UriTemplate, item => ForAssistant(item.Annotations) && (select is not null || Match(item.UriTemplate, item.Name, item.Description)), select is null ? limit : 512);
            if (select is null || resources.Count + templates.Count == 0) return new McpResourceSearchResult(resources, templates);
            var candidates = resources.Select(item => new SearchEvidence(item.Uri, item.Name, item.Description, "resource"))
                .Concat(templates.Select(item => new SearchEvidence(item.UriTemplate, item.Name, item.Description, "template"))).ToArray();
            var ranked = await select(candidates, ct);
            ct.ThrowIfCancellationRequested();
            return new McpResourceSearchResult(ranked.Where(index => index < resources.Count).Take(limit).Select(index => resources[index]).ToArray(),
                ranked.Where(index => index >= resources.Count).Take(limit).Select(index => templates[index - resources.Count]).ToArray());

            bool Match(params string?[] fields) => fields.Any(field => field?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) == true);
        }, cancellationToken);
    }

    private static bool ForAssistant(Annotations? annotations) => annotations?.Audience is not { Count: > 0 } roles || roles.Contains(Role.Assistant);

    private static async Task<IReadOnlyList<T>> CollectAsync<T>(Func<string?, Task<(IList<T> Entries, string? Next)>> read,
        Func<T, string> key, Func<T, bool> match, int limit, int maxPages = 16, bool stopOnInvalidCursor = false)
    {
        const int maxEntries = 1024;
        List<T> results = [];
        HashSet<string> keys = new(StringComparer.Ordinal), cursors = new(StringComparer.Ordinal);
        string? cursor = null;
        var count = 0;
        for (var i = 0; i < maxPages; i++)
        {
            var (entries, next) = await read(cursor);
            foreach (var entry in entries)
            {
                if (++count > maxEntries) return results;
                if (match(entry) && keys.Add(key(entry))) results.Add(entry);
                if (results.Count == limit) return results;
            }
            if (next is null) break;
            if (stopOnInvalidCursor && (next.Length is 0 or > 2048 || cursors.Contains(next))) break;
            if (!cursors.Add(next)) throw new InvalidDataException("The MCP resource catalog repeated a page cursor.");
            cursor = next;
        }
        return results;
    }

    /// <summary>The URI is sent as an MCP resource identifier, never fetched by Streaik.</summary>
    public Task<ReadResourceResult> ReadResourceAsync(string serverLabel, string resourceUri, CancellationToken cancellationToken = default) =>
        ReadResourceAsync(serverLabel, resourceUri, null, null, cancellationToken);

    internal Task<ReadResourceResult> ReadResourceAsync(string serverLabel, string resourceUri, System.Text.Json.Nodes.JsonObject? page, Func<Task>? dispatch, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(resourceUri, UriKind.Absolute, out _)) throw new ArgumentException("An absolute MCP resource URI is required.", nameof(resourceUri));
        return RunAsync(async ct =>
        {
            var client = await ResourcesClientAsync(serverLabel, ct);
            if (dispatch is not null) await dispatch();
            return await client.ReadResourceAsync(new ReadResourceRequestParams { Uri = resourceUri, Meta = page }, ct);
        }, cancellationToken);
    }

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(OperationTimeout);
        await gate.WaitAsync(timer.Token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return await operation(timer.Token);
        }
        finally { gate.Release(); }
    }

    private Server Find(string label) => servers.TryGetValue(label, out var server) && server.Definition.Allows(Caller)
        ? server : throw new UnauthorizedAccessException("The MCP server was not configured for this caller.");

    private async Task<McpClient> ResourcesClientAsync(string label, CancellationToken ct)
    {
        var server = Find(label);
        var grant = await AccessAsync(server, ct);
        if (!grant.AllowResources) throw new UnauthorizedAccessException("MCP resource access is not permitted.");
        var client = await ClientAsync(server, grant, ct);
        if (client.ServerCapabilities.Resources is null) throw new NotSupportedException("The MCP server does not expose resources.");
        return client;
    }

    private async Task<Dictionary<string, McpDiscoveredTool>> CatalogAsync(Server server, CancellationToken ct)
    {
        if (server.Catalog is not null) return server.Catalog;
        var grant = await AccessAsync(server, ct);
        var catalog = new Dictionary<string, McpDiscoveredTool>(StringComparer.Ordinal);
        if (grant.ToolNames is { Count: 0 }) return server.Catalog = catalog;
        var allowed = grant.ToolNames?.ToHashSet(StringComparer.Ordinal);
        var client = await ClientAsync(server, grant, ct);
        if (client.ServerCapabilities.Tools is null) return server.Catalog = catalog;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var pageIndex = 0; pageIndex < MaxToolPages; pageIndex++)
        {
            var page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, ct);
            foreach (var tool in page.Tools)
            {
                if (!seen.Add(tool.Name)) throw new InvalidDataException("The MCP server returned duplicate tool names.");
                if (seen.Count > MaxTools) throw new InvalidDataException("The MCP tool catalog exceeds its size limit.");
                var readOnly = tool.Annotations?.ReadOnlyHint == true;
                if (allowed?.Contains(tool.Name) == false || server.Definition.AllowedTools?.Matches(tool.Name, readOnly) == false) continue;
                catalog.Add(tool.Name, new(server.Definition.ServerLabel, tool.Name, tool.Description, tool.InputSchema.Clone(), readOnly,
                    !grant.AllowUnreviewedResults || McpApprovalPolicy.RequiresReview(server.Definition.RequireApproval, tool.Name, readOnly)));
            }
            cursor = page.NextCursor;
            if (cursor is null) return server.Catalog = catalog;
            if (!cursors.Add(cursor)) throw new InvalidDataException("The MCP tool catalog repeated a page cursor.");
        }
        throw new InvalidDataException("The MCP tool catalog exceeds its page limit.");
    }

    private async Task<McpEndpointAccess> AccessAsync(Server server, CancellationToken ct)
    {
        var definition = server.Definition;
        var grant = await authorize(definition.ServerLabel, definition.ServerUrl, Caller, ct)
            ?? throw new UnauthorizedAccessException("The MCP destination was not authorized by this host.");
        if (definition.ServerUrl.Scheme != "https" && !grant.AllowHttp)
            throw new UnauthorizedAccessException("MCP requires HTTPS unless the host explicitly permits HTTP.");
        return grant;
    }

    private async Task<McpClient> ClientAsync(Server server, McpEndpointAccess grant, CancellationToken ct)
    {
        var endpoint = server.Definition.ServerUrl;
        var headers = grant.OutboundHeaders(server.Definition);
        if (server.Client is not null)
        {
            if (server.BoundHeaders!.Count != headers.Count
                || headers.Any(pair => !server.BoundHeaders.TryGetValue(pair.Key, out var value) || value != pair.Value))
                throw new UnauthorizedAccessException("MCP credentials changed during this turn. Start a new turn.");
            return server.Client;
        }
        var handler = handlerFactory?.Invoke(endpoint) ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        var http = new HttpClient(new EndpointHandler(endpoint, handler)) { Timeout = OperationTimeout };
        var transport = new HttpClientTransport(TransportOptions(endpoint, headers), http, ownsHttpClient: true);
        try
        {
            var options = server.Definition.SupportsFormElicitation && Caller == ToolCaller.Direct
                ? new McpClientOptions { ClientInfo = McpFormCalls.ClientInfo(), Capabilities = McpFormCalls.ClientCapabilities() } : null;
            var client = await McpClient.CreateAsync(transport, options, cancellationToken: ct);
            server.BoundHeaders = headers;
            server.Http = http;
            return server.Client = client;
        }
        catch
        {
            await transport.DisposeAsync();
            throw;
        }
    }

    private static HttpClientTransportOptions TransportOptions(Uri endpoint, Dictionary<string, string> headers) => new()
    {
        Endpoint = endpoint, Name = "Streaik.Tools", TransportMode = HttpTransportMode.StreamableHttp,
        AdditionalHeaders = headers, EnableStandaloneGetStream = false
    };

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            List<Exception>? errors = null;
            foreach (var server in servers.Values)
                if (server.Client is { } client)
                    try { await client.DisposeAsync(); }
                    catch (Exception error) { (errors ??= []).Add(error); }
            servers.Clear();
            executions.Clear();
            if (errors is not null) throw new AggregateException("One or more MCP connections did not shut down cleanly.", errors);
        }
        finally { gate.Release(); }
    }

    private static bool OptionalFailure(Server server, Exception error, CancellationToken ct) => server.Optional && !ct.IsCancellationRequested
        && error is HttpRequestException or McpException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException or OperationCanceledException;

    private sealed class Server(McpToolDefinition definition, bool optional)
    {
        public bool Optional { get; } = optional;
        public bool DiscoveryFailed { get; set; }
        public McpToolDefinition Definition { get; } = definition;
        public McpClient? Client { get; set; }
        public HttpClient? Http { get; set; }
        public Dictionary<string, string>? BoundHeaders { get; set; }
        public Dictionary<string, McpDiscoveredTool>? Catalog { get; set; }
        public HashSet<string> Exposed { get; } = new(StringComparer.Ordinal);
    }

    private sealed class EndpointHandler(Uri endpoint, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { IsAbsoluteUri: true } target || !StringComparer.Ordinal.Equals(target.AbsoluteUri, endpoint.AbsoluteUri))
                throw new HttpRequestException("MCP transport cannot change the authorized endpoint.");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
