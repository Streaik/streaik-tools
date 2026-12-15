using System.Text.Json;

namespace Streaik.Tools;

/// <summary>The completed result for user review, not model context. Never put this envelope on the model channel.</summary>
public sealed record McpResultReview(string ApprovalId, string CallId, string ServerLabel, string EndpointBinding,
    string ToolName, ToolCaller Caller, JsonElement Input, JsonElement Output);

/// <summary>A pending call that has not been dispatched. The host must bind and verify it before resuming.</summary>
public sealed record McpExecutionApproval(string ApprovalId, string CallId, string ServerLabel, string EndpointBinding,
    string ToolName, ToolCaller Caller, JsonElement Input)
{
    /// <summary>The original provider declaration for replay; never used to authorize or dispatch.</summary>
    public string? AdvertisedName { get; init; }
}

public abstract record McpCallOutcome
{
    private McpCallOutcome() { }
    public sealed record Completed(JsonElement Output) : McpCallOutcome;
    public sealed record ReviewRequired(McpResultReview Review) : McpCallOutcome;
    public sealed record ApprovalRequired(McpExecutionApproval Approval) : McpCallOutcome;
    public sealed record InputRequired(McpFormContinuation Continuation, IReadOnlyDictionary<string, JsonElement> Forms) : McpCallOutcome;
}

public enum McpReviewDecision { Approve, Deny }

/// <summary>Authenticate the submitted decision and verify the exact review envelope against host-issued proof and current identity.</summary>
public delegate ValueTask<bool> McpReviewVerifier(McpResultReview review, McpReviewDecision decision, string proof, CancellationToken cancellationToken);

public static class McpResultDisclosure
{
    /// <summary>Releases a verified result or withholds it. Does not invoke or reconnect to an MCP server.</summary>
    public static async ValueTask<JsonElement?> ResolveAsync(McpResultReview review, McpReviewDecision decision, string proof,
        McpReviewVerifier verifier, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(verifier);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(decision) || string.IsNullOrWhiteSpace(proof)
            || !await verifier(review, decision, proof, cancellationToken))
            throw new UnauthorizedAccessException("The MCP result review could not be verified.");
        cancellationToken.ThrowIfCancellationRequested();
        return decision == McpReviewDecision.Approve ? review.Output : null;
    }
}
