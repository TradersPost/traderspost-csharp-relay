using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace TradersPost.Relay.Internal;

/// <summary>Who is there. Two sign-ins share only when they are for the same account and with the same permissions.</summary>
internal sealed class People
{
    // Under this lock: the members, and of a sign-in who it is, whether it is over and the look for who it is. The lock of a person comes after it.
    private readonly object gate = new();
    private readonly Dictionary<string, Member> members = [];
    private readonly ConcurrentDictionary<Task, bool> working = []; // what must end before the process does
    private readonly CancellationTokenSource stop = new();

    public People(RelayOptions options, Upstream api, Vault vault, ILogger<People> log)
    {
        Options = options;
        Api = api;
        Vault = vault;
        Log = log;
        Sessions = new Sessions(api, vault, Times, log, Left);
    }

    public RelayOptions Options { get; }

    public Upstream Api { get; }

    public Vault Vault { get; }

    public ILogger Log { get; }

    public Sessions Sessions { get; }

    public Times Times => Options.Times;

    /// <summary>The room for connections to TradersPost in this process.</summary>
    public SemaphoreSlim Room { get; set; } = new(Internal.Room.Here.Lines);

    public bool Stopped => stop.IsCancellationRequested;

    public void Start()
    {
        if (Options.AlwaysOn)
        {
            Work(WatchAsync);
        }
    }

    /// <summary>Ends all live data, and tells your own code to stop.</summary>
    public void Close()
    {
        List<Member> all;
        lock (gate)
        {
            stop.Cancel();
            all = [.. members.Values];
        }

        all.ForEach(member => member.End(Internal.Close.Restart));
    }

    /// <summary>Waits until your own code has stopped.</summary>
    public async Task StopAsync()
    {
        Close();
        while (!working.IsEmpty)
        {
            await Task.WhenAll(working.Keys);
        }
    }

    /// <summary>Does something next to the rest. The server waits for it at the end.</summary>
    public void Work(Func<Task> work)
    {
        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = GuardedAsync(begin.Task, work);
        working[task] = true;
        _ = task.ContinueWith(done => working.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        begin.SetResult();
    }

    private async Task GuardedAsync(Task begin, Func<Task> work)
    {
        await begin;
        try
        {
            await work();
        }
        catch (Exception fault)
        {
            Log.LogCritical(fault, "This server has a fault, and something does not run for somebody");
        }
    }

    // --- The person of a sign-in ---------------------------------------------------------------------------------------------------------

    public Task<Member> JoinedAsync(Session who)
    {
        lock (gate)
        {
            Check(who);

            return who.Member is { } member ? Task.FromResult(member) : (who.Joining ??= new Together<Member>(() => JoinAsync(who))).RunAsync();
        }
    }

    /// <summary>For a server that is always on, which has nobody that waits for it.</summary>
    public void JoinSoon(Session who)
    {
        if (!Stopped)
        {
            Work(() => JoinAloneAsync(who));
        }
    }

    private async Task JoinAloneAsync(Session who)
    {
        try
        {
            await JoinedAsync(who);
        }
        catch (TradersPostAuthenticationException)
        {
            await Sessions.ForgetAsync(who);
        }
        catch (Exception why)
        {
            if (!Stopped)
            {
                Log.LogWarning("Your own code does not run yet for somebody, and is tried again: {Why}", (why.InnerException ?? why).Message);
            }
        }
    }

    private async Task<Member> JoinAsync(Session who)
    {
        // Asked once for a sign-in, and then in the store.
        if (await Vault.LoadAsync<Account>(who.PersonAt) is not { } account)
        {
            using var client = Api.Client(who.AccessTokenAsync);
            var asked = await client.Account.GetAsync();
            account = new Account($"{asked.Id}", asked.Name ?? "");
            await Vault.SaveAsync(who.PersonAt, account, who.Ends);
        }

        Member? member;
        lock (gate)
        {
            Check(who); // once more, as it took a while
            var key = $"{account.Id} {string.Join(' ', who.Scopes.Order(StringComparer.Ordinal))}";
            if (!members.TryGetValue(key, out member))
            {
                members[key] = member = new Member(this, key, account);
            }

            member.Add(who);
            who.Member = member;
        }

        if (Options.AlwaysOn)
        {
            member.Own.Need();
        }

        return member;
    }

    private void Check(Session who)
    {
        if (who.Over)
        {
            throw RefusedException.SignInEnded();
        }

        if (Stopped)
        {
            throw RefusedException.NotReady();
        }
    }

    /// <summary>Ends the live data of a sign-in. The other devices of the person go on, and nothing is left when there are none.</summary>
    private void Left(Session who)
    {
        Member member;
        lock (gate)
        {
            who.Over = true;
            if (who.Member is null)
            {
                return;
            }

            (member, who.Member) = (who.Member, null);
            if (member.Remove(who))
            {
                return;
            }

            members.Remove(member.Key);
        }

        member.End(Internal.Close.Removed);
    }

    // --- Always on -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Finds everybody who is signed in, when the server starts and then once a minute, as they may have signed in or out in another process.</summary>
    private async Task WatchAsync()
    {
        while (!Stopped)
        {
            try
            {
                await LookAsync();
            }
            catch (StoreFailedException failed)
            {
                Log.LogWarning("The store did not say who is signed in: {Why}", failed.InnerException!.Message);
            }

            await Task.Delay(Times.CheckEvery, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task LookAsync()
    {
        // Those that are known before the store is asked: one that comes meanwhile is not gone.
        var gone = Sessions.Known();
        foreach (var key in await Vault.KeysAsync("session/"))
        {
            gone.Remove(key);
            if (!Stopped && await Sessions.FindAsync(key["session/".Length..]) is { } who)
            {
                JoinSoon(who);
            }
        }

        foreach (var who in gone.Values)
        {
            Sessions.Drop(who);
        }
    }
}
