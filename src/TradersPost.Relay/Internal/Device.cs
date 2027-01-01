using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TradersPost.Streaming;

namespace TradersPost.Relay.Internal;

/// <summary>The connection of a device. To it this server looks like the stream of TradersPost.</summary>
internal sealed class Device(Session who, Member member, StreamEndpoint endpoint, WebSocket socket, Devices devices)
{
    /// <summary>A device shows this often that it may still see the account: TradersPost is asked with the token of that device.</summary>
    private static readonly TimeSpan Lasts = TimeSpan.FromMinutes(15);

    /// <summary>A device pings every 20 seconds or so.</summary>
    private static readonly TimeSpan Silent = TimeSpan.FromSeconds(75);

    /// <summary>How long a device waits for the connection to TradersPost.</summary>
    private static readonly TimeSpan Greeting = TimeSpan.FromSeconds(10);

    /// <summary>TradersPost answers a repeated resync within this time with a refusal, and so does this server.</summary>
    private static readonly TimeSpan ResyncEvery = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan Goodbye = TimeSpan.FromSeconds(1);

    /// <summary>What a device may be behind before it is cut off. It then connects again and gets a snapshot.</summary>
    private const int MostUnsent = 1024;

    private const int LargestCommand = 1 << 15;

    private readonly Channel<byte[]> unsent = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MostUnsent) { SingleReader = true });
    private readonly TaskCompletionSource<Close> ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Each device gets numbers of its own, without the gaps that the messages of others would leave. Under the lock of the person.
    private readonly Dictionary<string, long> numbers = [];
    private long count;
    private Line? line;
    private Timer? silence;
    private Timer? expiry;

    public Session Who => who;

    /// <summary>By what the device calls them. Under the lock of the person.</summary>
    public Dictionary<string, DeviceSubscription> Subscriptions { get; } = [];

    public bool Ended => ended.Task.IsCompleted;

    private Times Times => member.People.Times;

    private ILogger Log => member.People.Log;

    public async Task ServeAsync()
    {
        var reading = Task.CompletedTask;
        var writing = Task.CompletedTask;
        if (member.Arrived(this, endpoint) is not { } joined)
        {
            End(Close.Removed);
        }
        else
        {
            line = joined.Line;
            using var quiet = silence = new Timer(_ => End(Close.Done), null, Silent, Timeout.InfiniteTimeSpan);
            using var over = expiry = new Timer(_ => End(Close.SessionEnded));
            writing = WriteAllAsync();
            var greeting = GreetAsync(joined.Hello);
            reading = ReadAllAsync(greeting);
            _ = CheckAsync();
            await ended.Task;
            line.Leave(this);
            member.Left();
        }

        await PartAsync(await ended.Task, reading, writing);
    }

    public void End(Close why) => ended.TrySetResult(why);

    /// <summary>Says why before it closes, as TradersPost does.</summary>
    private async Task PartAsync(Close why, Task reading, Task writing)
    {
        unsent.Writer.TryComplete();
        using var late = new CancellationTokenSource(Goodbye);
        try
        {
            await writing.WaitAsync(late.Token);
            if (why != Close.Done && socket.State == WebSocketState.Open)
            {
                var goodbye = why == Close.Restart ? Frame("goodbye", null, ("reason", why.Reason), ("reconnect_after_ms", 1000L)) : Frame("goodbye", null, ("reason", why.Reason));
                await socket.SendAsync(goodbye, WebSocketMessageType.Text, true, late.Token);
            }

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync((WebSocketCloseStatus)why.Code, why.Reason, late.Token);
            }

            await reading.WaitAsync(late.Token);
        }
        catch (Exception gone) when (gone is OperationCanceledException or WebSocketException or IOException or InvalidOperationException)
        {
            // It does not listen any more.
        }

        // After a proper close it is left alone, as an abort could overtake the last that the device is told.
        if (socket.State != WebSocketState.Closed)
        {
            socket.Abort();
        }

        await Task.WhenAll(reading, writing);
    }

    /// <summary>Ends the device when its person signed out in another process.</summary>
    private async Task CheckAsync()
    {
        while (await Task.WhenAny(ended.Task, Task.Delay(Times.CheckEvery)) != ended.Task)
        {
            try
            {
                await member.People.Sessions.FindAsync(who.Key);
            }
            catch (Exception fault)
            {
                Log.LogError(fault, "It is not known whether a device is still signed in, and it is asked again");
            }
        }
    }

    /// <summary>It may go on for a while, as it showed that it is still signed in.</summary>
    private string Renew()
    {
        try
        {
            expiry!.Change(Lasts, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // It has just ended.
        }

        return Times.Written(Times.Now + Lasts);
    }

    // --- What the device asks ------------------------------------------------------------------------------------------------------------

    private async Task GreetAsync(Task<JsonElement> hello)
    {
        if (await Task.WhenAny(hello, ended.Task, Task.Delay(Greeting)) != hello)
        {
            End(Close.Restart);

            return;
        }

        Write(Json.With(await hello, ("session_id", Secrets.Make()), ("expires_at", Renew())));
    }

    /// <summary>It reads to the end, also when the device has ended, as the last that it sends is that it closes too. Its commands wait for the greeting.</summary>
    private async Task ReadAllAsync(Task greeting)
    {
        try
        {
            var buffer = new byte[1024];
            var text = new MemoryStream();
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (Ended)
                {
                    continue;
                }

                silence!.Change(Silent, Timeout.InfiniteTimeSpan);
                text.Write(buffer, 0, part.Count);
                if (text.Length > LargestCommand)
                {
                    End(Close.Protocol);
                }
                else if (part.EndOfMessage)
                {
                    await greeting;
                    if (Json.Read(text.GetBuffer().AsMemory(0, (int)text.Length)) is { } asked)
                    {
                        await DoAsync(asked);
                    }
                    else
                    {
                        End(Close.Protocol);
                    }

                    text.SetLength(0);
                }
            }
        }
        catch (Exception gone) when (gone is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // It is gone without a word.
        }
        catch (Exception fault)
        {
            Log.LogError(fault, "A device was disconnected");
        }

        End(Close.Done);
    }

    private async Task DoAsync(JsonElement asked)
    {
        JsonElement? id = asked.TryGetProperty("id", out var sent) && sent.ValueKind != JsonValueKind.Null ? sent : null;
        switch (Json.Text(asked, "op"))
        {
            case "visibility":
                break;
            case "ping":
                Write(Frame("pong", id));
                break;
            case "reauthorize":
                await ReauthorizeAsync(id, Json.Text(asked, "ticket"));
                break;
            case "subscribe":
                lock (member.Gate)
                {
                    Ask(new DeviceSubscription(this, $"sub-{++count}", id, asked));
                }

                break;
            case "unsubscribe":
                lock (member.Gate)
                {
                    if (Called(asked, id) is { } one)
                    {
                        line!.Unsubscribe(one);
                        Write(Frame("unsubscribed", id, ("subscription_id", one.Id)));
                    }
                }

                break;
            case "resync":
                lock (member.Gate)
                {
                    if (Called(asked, id) is { } one)
                    {
                        Resync(one, id);
                    }
                }

                break;
            default:
                Refuse(id, "invalid_command", "This server does not know this command.");
                break;
        }
    }

    private DeviceSubscription? Called(JsonElement asked, JsonElement? id)
    {
        if (Subscriptions.TryGetValue(Json.Text(asked, "subscription_id"), out var one))
        {
            return one;
        }

        Refuse(id, "not_found", "There is no such subscription.");

        return null;
    }

    private void Resync(DeviceSubscription one, JsonElement? id)
    {
        if (one.Resynced is { } last && Times.Clock.GetElapsedTime(last) < ResyncEvery)
        {
            Refuse(id, "rate_limited", "Wait 5 seconds between two of these.");

            return;
        }

        // Subscribed once more, which brings a snapshot for this device alone.
        line!.Unsubscribe(one);
        one.Resynced = Times.Clock.GetTimestamp();
        one.Answered.Clear();
        Ask(one);
    }

    private void Ask(DeviceSubscription one)
    {
        if (!line!.Ask(one))
        {
            End(Close.Restart);
        }
    }

    private async Task ReauthorizeAsync(JsonElement? id, string ticket)
    {
        Session? shown = null;
        try
        {
            shown = await devices.TakeAsync(ticket, endpoint);
        }
        catch (StoreFailedException failed)
        {
            Log.LogWarning("A device could not show that it is still signed in: {Why}", failed.InnerException!.Message);
        }

        if (shown == who)
        {
            Write(Frame("reauthorized", id, ("expires_at", Renew())));
        }
        else
        {
            Refuse(id, "invalid_ticket", "Open a new streaming session.");
        }
    }

    // --- What the device gets ------------------------------------------------------------------------------------------------------------

    private byte[] Frame(string type, JsonElement? id, params (string, object?)[] more) => Json.With(default, [("type", type), ("ts", Times.Written(Times.Now)), ("id", id), .. more]);

    private void Refuse(JsonElement? id, string code, string message) => Write(Frame("error", id, ("code", code), ("message", message)));

    /// <summary>What has numbers of its own: a channel of an account.</summary>
    public static string KeyOf(JsonElement frame)
    {
        var context = Json.Object(frame, "context");

        return context.ValueKind == JsonValueKind.Object
            ? $"{Json.Text(context, "connection_account_id")} {Json.Text(context, "mode")} {Json.Text(frame, "channel")}"
            : Json.Text(frame, "channel");
    }

    /// <summary>The next number of the account for orders and positions, and null for what has none. The parts of a snapshot share one.</summary>
    public long? Number(JsonElement frame)
    {
        if (!frame.TryGetProperty("seq", out var theirs) || theirs.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        var key = KeyOf(frame);
        var now = numbers.GetValueOrDefault(key);
        var later = frame.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Number && part.TryGetInt32(out var nth) && nth > 1;

        return later ? now : numbers[key] = now + 1;
    }

    /// <summary>It never waits: one slow device must not hold up the others.</summary>
    public void Write(byte[] frame)
    {
        if (!unsent.Writer.TryWrite(frame))
        {
            End(Close.Behind);
        }
    }

    private async Task WriteAllAsync()
    {
        using var late = new Timer(_ => End(Close.Behind));
        try
        {
            await foreach (var frame in unsent.Reader.ReadAllAsync(CancellationToken.None))
            {
                if (Ended)
                {
                    return;
                }

                late.Change(Times.SlowestWrite, Timeout.InfiniteTimeSpan);
                await socket.SendAsync(frame, WebSocketMessageType.Text, true, CancellationToken.None);
                late.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
        catch (Exception gone) when (gone is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            End(Close.Done);
        }
    }
}
