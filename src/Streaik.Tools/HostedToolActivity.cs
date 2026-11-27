using System.Text.Json;

namespace Streaik.Tools;

/// <summary>Display-only progress for a dispatched hosted call; never use this as model input or approval proof.</summary>
public sealed record HostedToolActivity(string Name, string CallId, JsonElement Input, JsonElement? Output = null, string? Error = null)
{
    public const string ResponsesHeader = "X-Streaik-Hosted-Tool-Activity";
    public const string ResponsesEvent = "streaik.hosted_tool_activity";
    public const string UiMetadataKey = "streaikHosted";
}
