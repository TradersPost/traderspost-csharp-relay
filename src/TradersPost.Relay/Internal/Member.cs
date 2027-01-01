using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TradersPost.Streaming;

namespace TradersPost.Relay.Internal;

/// <summary>A person, as this process knows them: their sign-ins, their live data and your own code for them.</summary>
internal sealed class Member
{
    /// <summary>The SDK keeps the state of a subscription in its object, so one that two people share would mix them up.</summary>
    private static readonly ConditionalWeakTable<StreamSubscription, object> Used = [];

    // What follows is under Gate.
    private readonly List<Session> sessions = [];
    private readonly Dictionary<StreamEndpoint, Line> lines = [];
    private readonly Dictionary<StreamEndpoint, List<StreamSubscription>> owned = []; // what your own code asked for
    private int devices; // how many are connected here, and since when there are none
    private long lastLeft;
    private bool over;

    public Member(People people, string key, Account account)
    {
        People = people;
        Key = key;
        Person = new Person(account.Id, account.Name, people.Api.Client(async () => (await TokenAsync()).Token), Subscribe);
        Own = new OwnCode(this);
        lastLeft = Clock.GetTimestamp();
    }

    /// <summary>The one lock for all live data of the person. Nothing waits for the network while it is held.</summary>
    public object Gate { get; } = new();

    public People People { get; }

    public string Key { get; }

    public Person Person { get; }

    public OwnCode Own { get; }

    /// <summary>Whether your own code should run for the person. Under the lock.</summary>
    public bool Wanted => !over && (People.Options.AlwaysOn || devices > 0 || Clock.GetElapsedTime(lastLeft) < People.Times.Linger);

    public bool Over => over;

    private TimeProvider Clock => People.Times.Clock;

    public void Add(Session who)
    {
        lock (Gate)
        {
            sessions.Add(who);
        }
    }

    /// <summary>Takes a sign-in away, and says whether there are others.</summary>
    public bool Remove(Session who)
    {
        lock (Gate)
        {
            sessions.Remove(who);
            Disconnect(Close.Removed, who);

            return sessions.Count > 0;
        }
    }

    /// <summary>Ends everything for the person in this process.</summary>
    public void End(Close why)
    {
        lock (Gate)
        {
            over = true;
            Disconnect(why);
            foreach (var line in lines.Values)
            {
                line.Stop();
            }
        }

        Own.Look();
    }

    /// <summary>A token of any sign-in of the person that is not over.</summary>
    public async Task<(string Token, Session Who)> TokenAsync()
    {
        List<Session> all;
        lock (Gate)
        {
            all = [.. sessions];
        }

        var last = RefusedException.SignInEnded();
        foreach (var who in all)
        {
            if (who.Ends <= People.Times.Now)
            {
                People.Sessions.Drop(who);
                continue;
            }

            try
            {
                return (await who.AccessTokenAsync(), who);
            }
            catch (RefusedException no)
            {
                last = no;
                if (no.Status == 401)
                {
                    People.Sessions.Drop(who);
                }
            }
        }

        throw last;
    }

    /// <summary>Puts a sign-in behind the others, so that another one is used first.</summary>
    public void Last(Session who)
    {
        lock (Gate)
        {
            if (sessions.Remove(who))
            {
                sessions.Add(who);
            }
        }
    }

    // --- Its live data -------------------------------------------------------------------------------------------------------------------

    /// <summary>A device connects. It gives null when its sign-in ended since it asked.</summary>
    public (Line Line, Task<JsonElement> Hello)? Arrived(Device device, StreamEndpoint endpoint)
    {
        (Line, Task<JsonElement>) joined;
        lock (Gate)
        {
            if (over || !sessions.Contains(device.Who))
            {
                return null;
            }

            devices++;
            var line = LineOf(endpoint);
            joined = (line, line.Join(device));
        }

        Own.Need();

        return joined;
    }

    /// <summary>A device left. What nobody needs any more ends a little later.</summary>
    public void Left()
    {
        lock (Gate)
        {
            devices--;
            lastLeft = Clock.GetTimestamp();
        }

        _ = LookLaterAsync();
    }

    private async Task LookLaterAsync()
    {
        await Task.Delay(People.Times.Linger + TimeSpan.FromMilliseconds(20));
        Settle();
        Own.Look();
    }

    private void Disconnect(Close why, Session? of = null)
    {
        foreach (var line in lines.Values)
        {
            line.Disconnect(why, of);
        }
    }

    private Line LineOf(StreamEndpoint endpoint) => lines.TryGetValue(endpoint, out var line) ? line : lines[endpoint] = new Line(this, endpoint);

    /// <summary>Ends the connections to TradersPost that nobody needs.</summary>
    private void Settle()
    {
        lock (Gate)
        {
            foreach (var (endpoint, line) in lines.Where(one => one.Value.Unused && Owned(one.Key).Count == 0).ToList())
            {
                lines.Remove(endpoint);
                line.Stop();
            }
        }
    }

    // --- What your own code asked for ----------------------------------------------------------------------------------------------------

    /// <summary>Under the lock.</summary>
    public IReadOnlyList<StreamSubscription> Owned(StreamEndpoint endpoint) => owned.TryGetValue(endpoint, out var all) ? all : [];

    private void Subscribe(StreamSubscription subscription)
    {
        lock (Gate)
        {
            if (!Own.Runs || over)
            {
                People.Log.LogWarning("Nothing was subscribed: your own code does not run for this person here. Subscribe in Start.");

                return;
            }

            if (!Used.TryAdd(subscription, Gate))
            {
                throw new InvalidOperationException("This subscription is in use. Make a new one each time.");
            }

            if (!owned.TryGetValue(subscription.Endpoint, out var all))
            {
                owned[subscription.Endpoint] = all = [];
            }

            all.Add(subscription);

            // A line without a connection asks for all that is owned when it has one.
            LineOf(subscription.Endpoint).Subscribe(subscription);
        }
    }

    public void OwnCodeEnded()
    {
        lock (Gate)
        {
            foreach (var (endpoint, line) in lines)
            {
                line.Unsubscribe(Owned(endpoint));
            }

            owned.Clear();
        }

        Settle();
    }
}
