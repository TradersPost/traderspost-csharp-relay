using TradersPost.Streaming;

namespace TradersPost.Relay.Internal;

/// <summary>
/// Sits between the SDK and the connection to TradersPost. The SDK keeps the connection: sessions, tickets, pings, renewals, and how fast commands may come.
/// Here the devices get the messages as they came, and their subscriptions go out as they asked for them.
/// </summary>
internal sealed class Tap(Line line) : IStreamSocket
{
    private readonly ClientWebSocketAdapter inner = new();

    public Task ConnectAsync(Uri url, string subprotocol, string ticket, CancellationToken cancellationToken) => inner.ConnectAsync(url, subprotocol, ticket, cancellationToken);

    public ValueTask SendAsync(string text, CancellationToken cancellationToken) => line.Command(text) is { } command ? inner.SendAsync(command, cancellationToken) : default;

    public async ValueTask<StreamFrame> ReceiveAsync()
    {
        while (true)
        {
            var frame = await inner.ReceiveAsync();
            if (frame.Text is null)
            {
                // The devices would think that they are connected, with prices that are old. They connect again, and get a snapshot.
                line.Disconnect(frame.CloseCode == Close.Idle.Code ? Close.Idle : Close.Restart);

                return frame;
            }

            if (line.Heard(frame.Text) is { } text)
            {
                return frame with { Text = text };
            }
        }
    }

    public Task CloseAsync(int code, string reason, CancellationToken cancellationToken) => inner.CloseAsync(code, reason, cancellationToken);

    public void Abort() => inner.Abort();

    public ValueTask DisposeAsync() => inner.DisposeAsync();
}
