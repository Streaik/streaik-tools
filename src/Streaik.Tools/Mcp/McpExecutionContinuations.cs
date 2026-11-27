using System.Text.Json;

namespace Streaik.Tools;

/// <summary>Short-lived, single-dispatch approval state owned by the host, never by the chat transcript.</summary>
public sealed class McpExecutionContinuations<T, TResult> where T : class where TResult : class
{
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private sealed class Entry(string scope, JsonElement input, T call)
    {
        public readonly string Scope = scope;
        public readonly JsonElement Input = input.Clone();
        public readonly T Call = call;
        public readonly DateTimeOffset Expires = DateTimeOffset.UtcNow.AddHours(1);
        public bool? Decision;
        public TResult? Result;
    }

    public string Issue(string scope, JsonElement input, T call)
    {
        if (input.ValueKind != JsonValueKind.Object || input.GetRawText().Length > 65536)
            throw new InvalidDataException("Invalid MCP approval arguments.");
        lock (entries)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var key in entries.Where(pair => pair.Value.Expires <= now).Select(pair => pair.Key).ToArray())
                entries.Remove(key);
            if (entries.Count >= 512) throw new InvalidDataException("Too many MCP approvals are retained by the host.");
            var id = Guid.NewGuid().ToString("N");
            entries.Add(id, new(scope, input, call));
            return id;
        }
    }

    /// <summary>Returns a trusted prior result or reserves the one allowed dispatch before invoking the caller's callback.</summary>
    public async Task<TResult?> ResolveAsync(string scope, string id, JsonElement input, bool approved, bool active,
        Func<T, bool, Task<TResult>> execute)
    {
        Entry entry;
        lock (entries)
        {
            if (!entries.TryGetValue(id, out entry!) || entry.Expires <= DateTimeOffset.UtcNow)
            {
                if (!active) return null;
                throw Invalid();
            }
            if (entry.Scope != scope || !JsonElement.DeepEquals(entry.Input, input))
            {
                if (!active) return null;
                throw Invalid();
            }
            if (entry.Decision is { } decision)
            {
                if (approved != decision || (entry.Result is null && active)) throw Invalid();
                return entry.Result;
            }
            if (!active) return null;
            entry.Decision = approved;
        }
        // Keep the decision consumed even on cancellation or failure: the remote outcome may be unknown.
        var result = await execute(entry.Call, approved);
        lock (entries) entry.Result = result;
        return result;
    }

    private static UnauthorizedAccessException Invalid() => new("Unknown, changed, or already submitted MCP approval.");
}
