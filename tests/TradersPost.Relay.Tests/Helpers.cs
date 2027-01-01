using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;

namespace TradersPost.Relay.Tests;

internal static class Until
{
    public static async Task Async(Func<bool> happened, string what)
    {
        for (var left = 1000; left > 0; left--)
        {
            if (happened())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail($"It did not happen: {what}");
    }
}

internal static class Sockets
{
    /// <summary>The next message, or null at the end.</summary>
    public static async Task<string?> ReadAsync(WebSocket socket)
    {
        var (buffer, text) = (new byte[4096], new MemoryStream());
        try
        {
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    if (socket.State == WebSocketState.CloseReceived)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                    }

                    return null;
                }

                text.Write(buffer, 0, part.Count);
                if (part.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(text.ToArray());
                }
            }
        }
        catch (Exception gone) when (gone is WebSocketException or OperationCanceledException or IOException)
        {
            return null;
        }
    }
}

/// <summary>A clock that can be put ahead.</summary>
internal sealed class Clock : TimeProvider
{
    public TimeSpan Ahead { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;
}

/// <summary>A store in memory that can be looked into, that takes a moment as a database does, and that can fail.</summary>
internal sealed class OpenStore : IRelayStore
{
    private readonly MemoryRelayStore inner = new();

    public ConcurrentDictionary<string, byte[]> Values { get; } = [];

    public bool Broken { get; set; }

    private async Task WaitAsync()
    {
        await Task.Delay(1);
        if (Broken)
        {
            throw new IOException("gone");
        }
    }

    public async Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        await WaitAsync();

        return await inner.GetAsync(key, cancellationToken);
    }

    public async Task PutAsync(string key, byte[] value, DateTimeOffset ends, CancellationToken cancellationToken)
    {
        await WaitAsync();
        Values[key] = value;
        await inner.PutAsync(key, value, ends, cancellationToken);
    }

    public async Task<bool> DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await WaitAsync();

        return await inner.DeleteAsync(key, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken)
    {
        await WaitAsync();

        return await inner.KeysAsync(prefix, cancellationToken);
    }

    public async Task<bool> ClaimAsync(string key, string holder, TimeSpan lasts, CancellationToken cancellationToken)
    {
        await WaitAsync();

        return await inner.ClaimAsync(key, holder, lasts, cancellationToken);
    }
}
