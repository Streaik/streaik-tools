using System.Net;
using System.Text.Json;
using ModelContextProtocol;

namespace Streaik.Tools;

/// <summary>A hosted-service failure with a diagnostic safe to expose on the wire.</summary>
public sealed class HostedToolFailure : Exception
{
    public int Status { get; }
    public string Code { get; }

    private HostedToolFailure(int status, string code, string message, Exception error) : base(message, error)
    {
        Status = status;
        Code = code;
    }

    public static async Task<T> RunAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        try { return await operation(); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is HttpRequestException or McpException or IOException or OperationCanceledException or TimeoutException)
        {
            throw Describe(error);
        }
    }

    private static HostedToolFailure Describe(Exception error)
    {
        // The MCP SDK may wrap transport exceptions. Never forward exception messages or response bodies.
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }:
                    return new(403, "hosted_tool_authentication", "A hosted tool service rejected the request. For MCP, check the server's credentials in Model Context.", error);
                case HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }:
                    return new(429, "hosted_tool_rate_limit", "The hosted tool service rate limit was reached.", error);
                case HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout }:
                case OperationCanceledException or TimeoutException:
                    return new(504, "hosted_tool_timeout", "The hosted tool service did not respond in time.", error);
                case HttpRequestException { StatusCode: { } status }:
                    return new(502, "hosted_tool_http_error", $"The hosted tool service returned HTTP {(int)status}.", error);
                case McpProtocolException protocol:
                    var detail = protocol.ErrorCode switch
                    {
                        McpErrorCode.MethodNotFound => "The MCP server does not support the requested operation.",
                        McpErrorCode.InvalidParams => "The MCP server rejected the tool arguments.",
                        _ => $"The MCP server returned a protocol error ({(int)protocol.ErrorCode}).",
                    };
                    return new(502, "hosted_tool_protocol_error", detail, error);
            }
        }
        return new(502, "hosted_tool_connection", "Could not communicate with the hosted tool service. Check that it is reachable and try again.", error);
    }

    internal static string? ResultError(JsonElement result)
    {
        if (HostedToolOutput.Field(result, "isError").ValueKind != JsonValueKind.True &&
            HostedToolOutput.Field(result, "is_error").ValueKind != JsonValueKind.True) return null;

        if (Diagnostic(HostedToolOutput.String(result, "error")) is { } error) return error;
        if (HostedToolOutput.Field(result, "content") is { ValueKind: JsonValueKind.Array } content)
        {
            foreach (var block in content.EnumerateArray())
                if (HostedToolOutput.String(block, "type") == "text" && Diagnostic(HostedToolOutput.String(block, "text")) is { } text)
                    return text;
        }
        return "The hosted tool reported an error without a text diagnostic.";

        static string? Diagnostic(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var display = HostedToolOutput.OmitDataUrls(text).Trim();
            return display.Length <= 1024 ? display : display[..1024] + "…";
        }
    }
}
