namespace Streaik.Tools;

/// <summary>Tracks genuine upstream pre-execution approvals without changing their protocol IDs.</summary>
public sealed class McpApprovalDecisions(int capacity = 4096)
{
    private readonly Dictionary<(string Scope, string Id), Entry> pending = [];
    private sealed record Entry(System.Text.Json.JsonElement? Evidence, bool Consumed = false);

    public void Observe(string scope, IEnumerable<string> ids)
    {
        var batch = ids.Select(id => (scope, id)).Distinct().ToArray();
        lock (pending)
        {
            if (pending.Count + batch.Count(key => !pending.ContainsKey(key)) > capacity)
                throw new InvalidOperationException("The MCP approval store is full.");
            foreach (var key in batch) pending.TryAdd(key, new(null));
        }
    }

    public void Observe(string scope, string id, System.Text.Json.JsonElement evidence)
    {
        lock (pending)
        {
            if (pending.Count >= capacity && !pending.ContainsKey((scope, id)))
                throw new InvalidOperationException("The MCP approval store is full.");
            pending.TryAdd((scope, id), new(evidence.Clone()));
        }
    }

    public bool Consume(string scope, IReadOnlyList<string> ids) => Consume(scope, ids, out _);

    public bool Consume(string scope, IReadOnlyList<string> ids, out IReadOnlyDictionary<string, System.Text.Json.JsonElement> evidence)
    {
        var result = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
        evidence = result;
        if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count()) return false;
        lock (pending)
        {
            if (ids.Any(id => !pending.TryGetValue((scope, id), out var entry) || entry.Consumed)) return false;
            foreach (var id in ids)
            {
                if (pending[(scope, id)].Evidence is { } proof) result.Add(id, proof);
                pending[(scope, id)] = new(null, Consumed: true);
            }
            return true;
        }
    }
}
