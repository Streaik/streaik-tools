using System.Text.Json;

namespace Streaik.Tools;

/// <summary>Trusted host-to-host message for executing a converted upstream call for private result review.</summary>
public sealed record McpConvertedCall(string CallId, string ServerLabel, Uri ServerUrl, string ToolName, JsonElement Input);
