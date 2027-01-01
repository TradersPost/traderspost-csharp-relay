using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TradersPost.Streaming;

namespace TradersPost.Relay.Internal;

/// <summary>
/// One connection to TradersPost, for one kind of data of one person. All devices of the person on this process and your own code share it. What a device
/// subscribes to stays its own, so TradersPost sends each its own snapshot. Your own code gets the messages of the SDK. The devices get them as they came,
/// see <see cref="Tap"/>.
/// </summary>
internal sealed class Line
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(30);

    /// <summary>What the SDK is told to subscribe to for a device. What the device asked for goes out in its place.</summary>
    private const string StandIn = "traderspost-relay-";

    private readonly Member member;
    private readonly StreamEndpoint endpoint;
    private readonly TradersPostClient client;
    private readonly ILogger log;
    private readonly CancellationTokenSource stop = new();

    // What follows is under the lock of the person.
    private readonly HashSet<Device> devices = [];

    // The subscriptions of devices: by the name of their stand-in, by the id of the command that the SDK sent, and by the id that TradersPost gave them.
    private readonly Dictionary<string, DeviceSubscription> asked = [];
    private readonly Dictionary<string, DeviceSubscription> sent = [];
    private readonly Dictionary<string, DeviceSubscription> known = [];

    // And those of your own code, by the last two.
    private readonly HashSet<string> own = [];
    private readonly HashSet<string> ownKnown = [];
    private TradersPostStream? stream;
    private Session? used; // the sign-in whose token this connection was opened with
    private JsonElement? hello;
    private TaskCompletionSource<JsonElement> greeted = Greeting();
    private long? lastLeft;
    private long count;

    public Line(Member member, StreamEndpoint endpoint)
    {
        this.member = member;
        this.endpoint = endpoint;
        log = member.People.Log;
        client = member.People.Api.Client(TokenAsync);
        member.People.Work(RunAsync);
    }

    /// <summary>Whether no device uses it, and none did for a while. Under the lock of the person.</summary>
    public bool Unused => devices.Count == 0 && (lastLeft is not { } left || Clock.GetElapsedTime(left) >= member.People.Times.Linger);

    private TimeProvider Clock => member.People.Times.Clock;

    /// <summary>Under the lock of the person, so what it ends goes on elsewhere.</summary>
    public void Stop() => _ = stop.CancelAsync();

    // --- The connection ------------------------------------------------------------------------------------------------------------------

    private async Task<string> TokenAsync()
    {
        var (token, who) = await member.TokenAsync();
        used = who;

        return token;
    }

    /// <summary>Waits for room in this process. The devices that wait with it are told to try again.</summary>
    private async Task RunAsync()
    {
        var room = member.People.Room;
        try
        {
            if (!await room.WaitAsync(0))
            {
                log.LogWarning("This process has no room for another connection to TradersPost, and somebody waits for it");
                await room.WaitAsync(stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
            client.Dispose();

            return;
        }

        try
        {
            await KeepAsync();
        }
        finally
        {
            room.Release();
            client.Dispose();
        }
    }

    /// <summary>Keeps the connection. The SDK connects again by itself, and this does when the SDK gives up, such as when the sign-in it used is over.</summary>
    private async Task KeepAsync()
    {
        for (var failures = 0; !stop.IsCancellationRequested; failures++)
        {
            var started = Clock.GetTimestamp();
            try
            {
                await ConnectedAsync();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (TradersPostException ended)
            {
                log.LogWarning("The {Endpoint} connection to TradersPost ended: {Why}", endpoint, (ended.InnerException as RefusedException ?? ended as Exception).Message);
                await AnotherAsync(ended);
            }
            catch (Exception fault)
            {
                log.LogError(fault, "The {Endpoint} connection to TradersPost ended", endpoint);
            }

            Disconnect(Close.Restart);
            if (Clock.GetElapsedTime(started) > LongestWait)
            {
                failures = 0;
            }

            var wait = TimeSpan.FromSeconds(1 << Math.Min(failures, 5));
            await Task.Delay(wait < LongestWait ? wait : LongestWait, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ConnectedAsync()
    {
        var options = new StreamOptions { SocketFactory = () => new Tap(this) };

        // The SDK ends a stream when its last subscription was refused. Nobody is never sent, so it never is, and a device that subscribes to something that
        // it may not have does not end the live data of the others.
        options.Subscriptions.Add(Make($"{StandIn}nobody"));
        await using var opened = new TradersPostStream(client, options);
        lock (member.Gate)
        {
            foreach (var one in member.Owned(endpoint))
            {
                Soon(opened.SubscribeAsync(one));
            }

            stream = opened;
        }

        try
        {
            await foreach (var message in opened.ReadAllAsync(stop.Token))
            {
                Take(message);
            }
        }
        finally
        {
            lock (member.Gate)
            {
                stream = null;
            }
        }
    }

    /// <summary>
    /// Moves on to another device of the person when TradersPost does not take the sign-in of this one. Only when it refuses the token itself is that sign-in
    /// over. At the connection it refuses a ticket, which says less: then the others are tried, and nobody is signed out.
    /// </summary>
    private async Task AnotherAsync(TradersPostException why)
    {
        if (used is not { } who || why is not TradersPostStreamException ended)
        {
            return;
        }

        if (ended is { Reason: StreamEndReason.SessionRefused, Status: 401 })
        {
            await member.People.Sessions.ForgetAsync(who);
        }
        else
        {
            member.Last(who);
        }
    }

    /// <summary>Disconnects the devices, or those of one sign-in.</summary>
    public void Disconnect(Close why, Session? of = null)
    {
        lock (member.Gate)
        {
            foreach (var device in devices.Where(one => of is null || one.Who == of).ToList())
            {
                device.End(why);

                // They are not subscribed again when there is another connection: the device asks itself.
                foreach (var one in device.Subscriptions.Values.ToList())
                {
                    Unsubscribe(one);
                }
            }

            if (of is null)
            {
                // What TradersPost called things ends with the connection.
                sent.Clear();
                known.Clear();
                own.Clear();
                ownKnown.Clear();
                hello = null;
                if (greeted.Task.IsCompleted)
                {
                    greeted = Greeting();
                }
            }
        }
    }

    // --- For your own code. Under the lock of the person ---------------------------------------------------------------------------------

    /// <summary>Without a stream it is asked for when there is one.</summary>
    public void Subscribe(StreamSubscription one)
    {
        if (stream is not null)
        {
            Soon(stream.SubscribeAsync(one));
        }
    }

    public void Unsubscribe(IEnumerable<StreamSubscription> owned)
    {
        foreach (var one in owned)
        {
            if (stream is not null)
            {
                Soon(stream.UnsubscribeAsync(one));
            }
        }

        own.Clear();
        ownKnown.Clear();
    }

    private void Take(StreamMessage message)
    {
        switch (message)
        {
            case ClosedMessage closed:
                log.LogWarning("The {Endpoint} connection to TradersPost was lost, and is made again: {Why}", endpoint, closed.Error?.Message ?? $"{closed.Code}");
                break;
            case HelloMessage or SubscribedMessage or UnsubscribedMessage or ModifiedMessage or ReauthorizedMessage or PongMessage or StreamErrorMessage or GoodbyeMessage:
            case UnknownMessage { Subscriptions: null }:
                break;
            default:
                // What gets here is for your own code: the rest stayed in Heard. Only a change of access comes without being asked for.
                if (message is not AccessChangedMessage || HasOwn())
                {
                    member.Own.Hear(message);
                }

                break;
        }
    }

    private bool HasOwn()
    {
        lock (member.Gate)
        {
            return ownKnown.Count > 0;
        }
    }

    // --- For the devices -----------------------------------------------------------------------------------------------------------------

    /// <summary>Gives what TradersPost says when it greets this server, as soon as it does. Under the lock of the person.</summary>
    public Task<JsonElement> Join(Device device)
    {
        devices.Add(device);

        return greeted.Task;
    }

    public void Leave(Device device)
    {
        lock (member.Gate)
        {
            devices.Remove(device);
            foreach (var one in device.Subscriptions.Values.ToList())
            {
                Unsubscribe(one);
            }

            lastLeft = Clock.GetTimestamp();
        }
    }

    /// <summary>Subscribes for a device, or once more for a resync. It says false when the connection was lost. Under the lock of the person.</summary>
    public bool Ask(DeviceSubscription one)
    {
        if (stream is null || hello is null || one.Device.Ended)
        {
            return false;
        }

        one.Name = $"{StandIn}{++count}";
        one.StandIn = Make(one.Name);
        one.Device.Subscriptions[one.Id] = one;
        asked[one.Name] = one;
        Soon(stream.SubscribeAsync(one.StandIn));

        return true;
    }

    /// <summary>Under the lock of the person.</summary>
    public void Unsubscribe(DeviceSubscription one)
    {
        if (stream is not null)
        {
            Soon(stream.UnsubscribeAsync(one.StandIn!));
        }

        asked.Remove(one.Name);
        sent.Remove(one.Sent);
        known.Remove(one.Known);
        one.Device.Subscriptions.Remove(one.Id);
    }

    /// <summary>What is sent to TradersPost in place of a command of the SDK, or null for nothing.</summary>
    public string? Command(string text)
    {
        var command = Json.Read(Encoding.UTF8.GetBytes(text))!.Value;
        if (Json.Text(command, "op") != "subscribe")
        {
            return text;
        }

        var id = Json.Text(command, "id");
        lock (member.Gate)
        {
            if (NameOf(command) is not { } name)
            {
                own.Add(id);

                return text;
            }

            if (!asked.TryGetValue(name, out var one))
            {
                return null;
            }

            one.Sent = id;
            sent[id] = one;

            return Encoding.UTF8.GetString(Json.With(one.Command, ("id", id)));
        }
    }

    /// <summary>Gives a message of TradersPost to the devices it is for, and says what the SDK gets of it: null for nothing.</summary>
    public string? Heard(string text)
    {
        if (Json.Read(Encoding.UTF8.GetBytes(text)) is not { } frame)
        {
            return text;
        }

        lock (member.Gate)
        {
            switch (Json.Text(frame, "type"))
            {
                case "hello":
                    hello = frame;
                    greeted.TrySetResult(frame);

                    return text;
                case "subscribed":
                    Subscribed(frame);

                    // The SDK needs the ids, and would drop them if it could not read something else in there.
                    return Encoding.UTF8.GetString(Json.With(default, ("type", "subscribed"), ("id", Json.Text(frame, "id")), ("subscription_id", Json.Text(frame, "subscription_id"))));
                case "error":
                    Refused(frame);

                    return text;
                case "unsubscribed":
                    // Only one that ended by itself is news: the others were asked for, and are answered already.
                    if (known.TryGetValue(Json.Text(frame, "subscription_id"), out var gone))
                    {
                        Unsubscribe(gone);
                        gone.Device.Write(Json.With(frame, ("id", null), ("subscription_id", gone.Id)));
                    }

                    return text;
                case "pong" or "reauthorized" or "modified" or "goodbye":
                    return text;
                case "access.changed":
                    foreach (var device in devices)
                    {
                        device.Write(Json.With(frame));
                    }

                    return text;
                default:
                    return Event(frame) ? text : null;
            }
        }
    }

    private void Subscribed(JsonElement frame)
    {
        var (id, given) = (Json.Text(frame, "id"), Json.Text(frame, "subscription_id"));
        if (own.Contains(id))
        {
            ownKnown.Add(given);
        }
        else if (sent.TryGetValue(id, out var one))
        {
            one.Known = given;
            known[given] = one;

            // After a resync the device has its answer from the first time.
            if (one.Resynced is null)
            {
                one.Device.Write(Json.With(frame, ("id", one.Asked), ("subscription_id", one.Id)));
            }
        }
    }

    private void Refused(JsonElement frame)
    {
        if (sent.TryGetValue(Json.Text(frame, "id"), out var one))
        {
            Unsubscribe(one);
            one.Device.Write(Json.With(frame, ("id", one.Asked)));
        }
        else
        {
            log.LogWarning("TradersPost refused something: {Code} {Why}", Json.Text(frame, "code"), Json.Text(frame, "message"));
        }
    }

    /// <summary>Gives an event to each device once, with what that device calls its subscriptions. It says whether your own code wants it too.</summary>
    private bool Event(JsonElement frame)
    {
        if (!frame.TryGetProperty("subscriptions", out var named) || named.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var ids = named.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).ToList();
        foreach (var theirs in ids.Select(id => known.GetValueOrDefault(id)).OfType<DeviceSubscription>().GroupBy(one => one.Device))
        {
            var changed = new List<(string, object?)> { ("subscriptions", theirs.Select(one => one.Id).ToList()) };
            if (theirs.Key.Number(frame) is { } number)
            {
                changed.Add(("seq", number));
            }

            // All of them are looked at, as each notes what it got.
            if (theirs.ToList().FindAll(one => AskedFor(one, frame)).Count > 0)
            {
                changed.Add(("reason", "client_requested"));
            }

            theirs.Key.Write(Json.With(frame, [.. changed]));
        }

        return ownKnown.Overlaps(ids);
    }

    /// <summary>
    /// Whether this is the snapshot that a resync asked for. To TradersPost it is a new subscription, so the reason in it is another one. Only the first of
    /// each account and channel is: those that come later have a reason of their own.
    /// </summary>
    private static bool AskedFor(DeviceSubscription one, JsonElement frame)
    {
        if (one.Resynced is null || Json.Text(frame, "type") != "snapshot")
        {
            return false;
        }

        var of = Device.KeyOf(frame);
        if (one.Answered.Contains(of))
        {
            return false;
        }

        if (!frame.TryGetProperty("parts", out var parts) || !frame.TryGetProperty("part", out var part) || part.GetRawText() == parts.GetRawText())
        {
            one.Answered.Add(of);
        }

        return Json.Text(frame, "reason") == "subscribe";
    }

    private StreamSubscription Make(string name) => endpoint switch
    {
        StreamEndpoint.Market => StreamSubscription.Quotes([name]),
        StreamEndpoint.Trading => StreamSubscription.Trading(events: [name]),
        _ => StreamSubscription.AppEvents([name]),
    };

    /// <summary>The name of a stand-in, or null for what your own code asked for.</summary>
    private string? NameOf(JsonElement command)
    {
        var at = endpoint switch { StreamEndpoint.Market => "symbols", StreamEndpoint.Trading => "events", _ => "channels" };

        return command.TryGetProperty(at, out var names) && names.ValueKind == JsonValueKind.Array && names.GetArrayLength() > 0
            && names[0].GetString() is { } name && name.StartsWith(StandIn, StringComparison.Ordinal) ? name : null;
    }

    /// <summary>Lets the SDK do something without waiting for it: it writes in turn, and a slow connection must not hold up the lock.</summary>
    private void Soon(Task asked) => _ = asked.ContinueWith(
        failed =>
        {
            // The stream has just ended, and the next one begins anew.
            if (failed.Exception?.InnerException is not (TradersPostException or ArgumentException or ObjectDisposedException or null))
            {
                log.LogError(failed.Exception, "The {Endpoint} connection to TradersPost did not take a command", endpoint);
            }
        },
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted,
        TaskScheduler.Default);

    private static TaskCompletionSource<JsonElement> Greeting() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
