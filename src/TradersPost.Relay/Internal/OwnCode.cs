using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using TradersPost.Streaming;

namespace TradersPost.Relay.Internal;

/// <summary>Your own code runs for a person while it is wanted, and in one process at a time.</summary>
internal sealed class OwnCode(Member member)
{
    /// <summary>What it may be behind.</summary>
    private const int Behind = 8192;

    private readonly string claim = $"own/{Secrets.Hash(member.Key)}";
    private readonly string holder = Secrets.Make();
    private readonly SemaphoreSlim changed = new(0);
    private bool working; // whether somebody here sees to it that it runs, in this process or another. Under the lock of the person
    private volatile Run? running; // while it runs here

    public bool Runs => running is not null;

    private People People => member.People;

    private Times Times => member.People.Times;

    private ILogger Log => member.People.Log;

    /// <summary>Sees to it that it runs somewhere.</summary>
    public void Need()
    {
        lock (member.Gate)
        {
            if (People.Options is { Start: null } or { Happened: null } || working || !member.Wanted)
            {
                return;
            }

            working = true;
        }

        People.Work(WorkAsync);
    }

    /// <summary>Looks at once whether it is still wanted.</summary>
    public void Look() => changed.Release();

    /// <summary>It has a queue of its own, so slow code holds up no device.</summary>
    public void Hear(StreamMessage message)
    {
        if (running is { Stopping: false } now && !now.Heard.Writer.TryWrite(message) && !now.Stopping)
        {
            Log.LogError("Your own code is too slow: a message of type {Type} was dropped", message.Type);
        }
    }

    /// <summary>
    /// Goes on for as long as it is wanted. This process needs the claim. The others ask for the claim too, and get it when this one gives it back or dies.
    /// </summary>
    private async Task WorkAsync()
    {
        var clock = Times.Clock;
        var claimed = clock.GetTimestamp();
        while (true)
        {
            while (changed.Wait(0))
            {
                // What changed until now is seen below.
            }

            bool wanted;
            lock (member.Gate)
            {
                wanted = member.Wanted;
                working = wanted || running is not null;
                if (!working)
                {
                    return;
                }
            }

            if (!wanted)
            {
                await EndAsync(finish: true);
                continue;
            }

            var asked = clock.GetTimestamp();
            bool mine;
            try
            {
                mine = await People.Vault.ClaimAsync(claim, holder, Times.ClaimLasts);
                claimed = mine ? asked : claimed;
            }
            catch (StoreFailedException failed)
            {
                Log.LogWarning("The store did not say who runs your own code: {Why}", failed.InnerException!.Message);

                // Nobody else gets the claim before it is over. It stops while there is time to ask once more.
                mine = running is not null && clock.GetElapsedTime(claimed) < Times.ClaimLasts - Times.ClaimEvery - Times.Store;
            }

            if (mine && running is null)
            {
                running = new Run();
                running.Begin(RunAsync);
            }
            else if (!mine && running is not null)
            {
                await EndAsync(finish: false);
            }

            await changed.WaitAsync(Times.ClaimEvery);
        }
    }

    private async Task RunAsync(Run now)
    {
        var (who, options, stop) = (member.Person, People.Options, now.Stop.Token);
        await GuardAsync(() => options.Start!(who, stop), now);
        await foreach (var message in now.Heard.Reader.ReadAllAsync(CancellationToken.None))
        {
            if (now.Stopping)
            {
                return;
            }

            await GuardAsync(() => options.Happened!(who, message, stop), now);
        }
    }

    /// <summary>The claim stays until your own code has stopped. Otherwise two processes could do the same.</summary>
    private async Task EndAsync(bool finish)
    {
        var now = running!;
        now.Stopping = true;
        now.Heard.Writer.TryComplete();

        // What it does now may be an order, so it can finish that. Not when another process may have the claim.
        if (finish)
        {
            await Task.WhenAny(now.Running, Task.Delay(Times.Finish));
        }

        await now.Stop.CancelAsync();
        while (await Task.WhenAny(now.Running, Task.Delay(Times.ClaimEvery)) != now.Running)
        {
            await KeepClaimAsync();
        }

        running = null;
        now.Stop.Dispose();
        member.OwnCodeEnded();
        await People.Vault.GiveBackAsync(claim, holder, Log);
    }

    private async Task KeepClaimAsync()
    {
        var why = "another process has the claim";
        try
        {
            if (await People.Vault.ClaimAsync(claim, holder, Times.ClaimLasts))
            {
                why = "this process keeps the claim";
            }
        }
        catch (StoreFailedException failed)
        {
            why = failed.Message;
        }

        Log.LogError("Your own code does not stop when its token ends: {Why}", why);
    }

    /// <summary>Keeps the server up when your own code fails.</summary>
    private async Task GuardAsync(Func<Task> code, Run now)
    {
        try
        {
            await code();
        }
        catch (OperationCanceledException) when (now.Stop.IsCancellationRequested)
        {
        }
        catch (Exception fault)
        {
            Log.LogError(fault, "Your own code failed");
        }
    }

    private sealed class Run
    {
        private volatile bool stopping;

        public Channel<StreamMessage> Heard { get; } = Channel.CreateBounded<StreamMessage>(new BoundedChannelOptions(Behind) { SingleReader = true });

        public CancellationTokenSource Stop { get; } = new();

        public Task Running { get; private set; } = Task.CompletedTask;

        public bool Stopping
        {
            get => stopping;
            set => stopping = value;
        }

        public void Begin(Func<Run, Task> code) => Running = Task.Run(() => code(this));
    }
}
