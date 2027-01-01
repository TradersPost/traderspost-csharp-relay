namespace TradersPost.Relay;

/// <summary>Keeps everything in this process, and forgets it when the process ends. It is what a server uses that is given no store.</summary>
public sealed class MemoryRelayStore : IRelayStore
{
    private readonly object gate = new();
    private readonly Dictionary<string, (byte[] Value, DateTimeOffset Ends)> values = [];
    private readonly Dictionary<string, (string Holder, DateTimeOffset Ends)> claims = [];

    /// <inheritdoc/>
    public Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(values.TryGetValue(key, out var one) && Lasts(one.Ends) ? one.Value : null);
        }
    }

    /// <inheritdoc/>
    public Task PutAsync(string key, byte[] value, DateTimeOffset ends, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            foreach (var old in values.Where(one => !Lasts(one.Value.Ends)).ToList())
            {
                values.Remove(old.Key);
            }

            values[key] = (value, ends);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult(values.Remove(key, out var one) && Lasts(one.Ends));
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<string>>(
                values.Where(one => one.Key.StartsWith(prefix, StringComparison.Ordinal) && Lasts(one.Value.Ends)).Select(one => one.Key).ToList());
        }
    }

    /// <inheritdoc/>
    public Task<bool> ClaimAsync(string key, string holder, TimeSpan lasts, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (claims.TryGetValue(key, out var one) && one.Holder != holder && Lasts(one.Ends))
            {
                return Task.FromResult(false);
            }

            if (lasts <= TimeSpan.Zero)
            {
                claims.Remove(key);
            }
            else
            {
                claims[key] = (holder, DateTimeOffset.UtcNow + lasts);
            }

            return Task.FromResult(true);
        }
    }

    private static bool Lasts(DateTimeOffset ends) => DateTimeOffset.UtcNow < ends;
}
