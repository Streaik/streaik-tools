namespace Streaik.Tools;

/// <summary>Atomically claims a validated form round until it expires. Use a shared, atomic implementation for replicas.</summary>
public interface IMcpFormReplayStore
{
    ValueTask<bool> TryConsumeAsync(string roundId, DateTimeOffset expires, CancellationToken cancellationToken);
}

/// <summary>Single-instance implementation. Bind its receipts to <see cref="InstanceScope"/>, even with shared protection keys.</summary>
public sealed class LocalMcpFormReplayStore : IMcpFormReplayStore
{
    private readonly Dictionary<string, DateTimeOffset> consumed = new(StringComparer.Ordinal);
    private DateTimeOffset sweepAt;
    public string InstanceScope { get; } = Guid.NewGuid().ToString("N");

    public ValueTask<bool> TryConsumeAsync(string roundId, DateTimeOffset expires, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (consumed)
        {
            var now = DateTimeOffset.UtcNow;
            if (expires <= now) return ValueTask.FromResult(false);
            if (now >= sweepAt || consumed.Count >= 65_536)
            {
                foreach (var expired in consumed.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray()) consumed.Remove(expired);
                sweepAt = now.AddMinutes(1);
            }
            return ValueTask.FromResult(consumed.Count < 65_536 && consumed.TryAdd(roundId, expires));
        }
    }
}
