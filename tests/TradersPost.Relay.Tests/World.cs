using System.Collections.Concurrent;
using TradersPost.Relay.Internal;
using TradersPost.Streaming;

namespace TradersPost.Relay.Tests;

/// <summary>A pretend TradersPost and the processes of an app, for one test.</summary>
public abstract class World : IAsyncLifetime
{
    private readonly List<App> apps = [];

    internal FakeTradersPost Fake { get; } = new();

    /// <summary>What your own code heard.</summary>
    internal ConcurrentQueue<string> Heard { get; } = [];

    public async ValueTask InitializeAsync() => await Fake.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await Task.WhenAll(apps.Select(app => app.StopAsync()));
        await Fake.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    internal async Task<App> AppAsync(
        IRelayStore? store = null,
        string? secret = App.Secret,
        Times? times = null,
        Allow[]? more = null,
        Func<Change, CancellationToken, Task>? before = null,
        Func<Change, CancellationToken, Task>? after = null) => Keep(await App.StartAsync(Fake, store, secret, times, false, more, null, null, before, after));

    /// <summary>An app with code of its own, which hears orders and prices.</summary>
    internal async Task<App> OwnCodeAsync(
        IRelayStore? store = null,
        Times? times = null,
        bool alwaysOn = true,
        Func<Person, CancellationToken, Task>? start = null,
        Func<Person, StreamMessage, CancellationToken, Task>? happened = null)
    {
        start ??= (who, _) =>
        {
            who.Subscribe(StreamSubscription.Trading());
            who.Subscribe(StreamSubscription.Quotes(["AAPL"]));

            return Task.CompletedTask;
        };
        happened ??= (_, message, _) =>
        {
            Heard.Enqueue(message.Type);

            return Task.CompletedTask;
        };

        return Keep(await App.StartAsync(Fake, store, App.Secret, times, alwaysOn, null, start, happened));
    }

    /// <summary>A message that TradersPost sends about an order.</summary>
    internal static object Order(params string[] subscriptions) => new { type = "order", subscriptions, context = Context, channel = "orders", @event = "filled", seq = 70, data = new { } };

    internal static object Snapshot(string subscription, int part = 1, int parts = 1, string reason = "subscribe", string channel = "orders") =>
        new { type = "snapshot", subscriptions = new[] { subscription }, context = Context, channel, seq = 70, part, parts, reason, data = new { } };

    internal Task HearsAsync(params string[] what) => Until.Async(() => Heard.SequenceEqual(what), $"{string.Join(", ", what)}, but it was {string.Join(", ", Heard)}");

    internal App Gone(App app)
    {
        apps.Remove(app);

        return app;
    }

    private static object Context => new { connection_account_id = "a", mode = "paper" };

    private App Keep(App app)
    {
        apps.Add(app);

        return app;
    }
}
