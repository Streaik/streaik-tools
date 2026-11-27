namespace Streaik.Tools;

/// <summary>Tracks genuine upstream pre-execution approvals without changing their protocol IDs.</summary>
public sealed class McpApprovalDecisions(int capacity = 4096)
{
    private readonly Dictionary<(string Scope, string Id), bool> pending = [];

    public void Observe(string scope, IEnumerable<string> ids)
    {
        var batch = ids.Select(id => (scope, id)).Distinct().ToArray();
        lock (pending)
        {
            if (pending.Count + batch.Count(key => !pending.ContainsKey(key)) > capacity)
                throw new InvalidOperationException("The MCP approval store is full.");
            foreach (var key in batch) pending.TryAdd(key, false);
        }
    }

    public bool Consume(string scope, IReadOnlyList<string> ids)
    {
        if (ids.Count != ids.Distinct(StringComparer.Ordinal).Count()) return false;
        lock (pending)
        {
            if (ids.Any(id => !pending.TryGetValue((scope, id), out var consumed) || consumed)) return false;
            foreach (var id in ids) pending[(scope, id)] = true;
            return true;
        }
    }
}
