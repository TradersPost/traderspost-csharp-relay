using TradersPost.Relay.Internal;
using TradersPost.Streaming;

namespace TradersPost.Relay.Tests;

public sealed class OwnCodeTest : World
{
    [Fact]
    public async Task YourOwnCodeHearsOrdersAndPricesWithNoDevice()
    {
        var app = await OwnCodeAsync();
        await app.SignInAsync();
        var trading = await Fake.SocketAsync("trading", 1);
        await trading.SayAsync(Order(await trading.SubscribedAsync()));
        await HearsAsync("order");
        var market = await Fake.SocketAsync("market", 1);
        await market.SayAsync(new { type = "quote", subscriptions = new[] { await market.SubscribedAsync() }, symbol = "AAPL" });
        await HearsAsync("order", "quote");
        Assert.Single(Fake.To("/v1/account"));
    }

    [Fact]
    public async Task AnErrorInYourOwnCodeDoesNotStopTheServer()
    {
        var app = await OwnCodeAsync(happened: (_, message, _) =>
        {
            Heard.Enqueue(message.Type);

            throw new OperationCanceledException("your code is wrong");
        });
        var token = await app.SignInAsync();
        var trading = await Fake.SocketAsync("trading", 1);
        var id = await trading.SubscribedAsync();
        await trading.SayAsync(Order(id));
        await trading.SayAsync(Order(id));
        await HearsAsync("order", "order");
        Assert.Equal(200, (await app.CallAsync("GET", "/hello", token)).Status);
    }

    [Fact]
    public async Task WithoutRoomForAnotherConnectionItWaits()
    {
        var app = await OwnCodeAsync();
        var room = app.People.Room = new SemaphoreSlim(0);
        await app.SignInAsync();
        await Task.Delay(100);
        Assert.Equal(0, Fake.Connections("trading") + Fake.Connections("market"));
        room.Release(2);
        await Fake.SocketAsync("trading", 1);
        await Fake.SocketAsync("market", 1);

        // It gives the room back.
        await Gone(app).StopAsync();
        Assert.Equal(2, room.CurrentCount);
    }

    [Fact]
    public async Task ItSleepsWhenNoClientIsConnected()
    {
        var app = await OwnCodeAsync(alwaysOn: false, times: new Times { Linger = TimeSpan.FromSeconds(0.2) });
        var token = await app.SignInAsync();
        Assert.Equal(200, (await app.CallAsync("GET", "/hello", token)).Status);
        await Task.Delay(100);
        Assert.Equal(0, Fake.Connections("trading"));
        for (var time = 1; time <= 2; time++)
        {
            var phone = await app.PhoneAsync(token, "trading");
            var (trading, market) = (await Fake.SocketAsync("trading", time), await Fake.SocketAsync("market", time));
            await trading.SayAsync(Order(await trading.SubscribedAsync()));
            await HearsAsync(Enumerable.Repeat("order", time).ToArray());
            await phone.CloseAsync();
            await trading.OverAsync();
            await market.OverAsync();
        }
    }

    [Fact]
    public async Task SubscribingOutsideYourOwnCodeDoesNothing()
    {
        var app = await AppAsync(more: [new Allow("POST", "/v1/orders")], before: (change, _) =>
        {
            change.Person.Subscribe(StreamSubscription.Trading());

            return Task.CompletedTask;
        });
        Assert.Equal(201, (await app.CallAsync("POST", "/v1/orders", await app.SignInAsync(), "{}")).Status);
        await Task.Delay(50);
        Assert.Equal(0, Fake.Connections("trading"));
    }

    [Fact]
    public async Task ASubscriptionIsForOnePersonOnly()
    {
        var shared = StreamSubscription.Trading();
        var app = await OwnCodeAsync(start: (who, _) =>
        {
            who.Subscribe(shared);
            Heard.Enqueue(Record.Exception(() => who.Subscribe(shared))?.GetType().Name ?? "nothing");

            return Task.CompletedTask;
        });
        await app.SignInAsync();
        await HearsAsync(nameof(InvalidOperationException));
    }

    [Fact]
    public async Task WhatYourOwnCodeDoesIsFinishedWhenItMustStop()
    {
        var app = await OwnCodeAsync(happened: async (_, _, stop) =>
        {
            Heard.Enqueue("begins");
            await Task.Delay(200, stop);
            Heard.Enqueue("ends");
        });
        await app.SignInAsync();
        var trading = await Fake.SocketAsync("trading", 1);
        var id = await trading.SubscribedAsync();
        await trading.SayAsync(Order(id));
        await trading.SayAsync(Order(id));
        await HearsAsync("begins");
        await Gone(app).StopAsync();
        Assert.Equal(["begins", "ends"], Heard);
    }

    [Fact]
    public async Task AServerThatIsAlwaysOnGoesOnAfterARestart()
    {
        var store = new OpenStore();
        var quick = new Times { ClaimLasts = TimeSpan.FromSeconds(15), ClaimEvery = TimeSpan.FromSeconds(0.02), CheckEvery = TimeSpan.FromSeconds(0.05) };
        var one = await OwnCodeAsync(store, quick);
        await one.SignInAsync();
        await Fake.SocketAsync("trading", 1);

        // The second process waits while the first one runs the code, and takes over when that one ends.
        await OwnCodeAsync(store, quick);
        await Task.Delay(100);
        Assert.Equal(1, Fake.Connections("trading"));
        await Gone(one).StopAsync();
        await OwnCodeAsync(store, quick);
        var trading = await Fake.SocketAsync("trading", 2);
        await trading.SayAsync(Order(await trading.SubscribedAsync()));
        await HearsAsync("order");
        await Task.Delay(100);
        Assert.Equal(2, Fake.Connections("trading"));
        Assert.Single(Fake.To("/v1/account"));
    }

    [Fact]
    public async Task AnotherProcessWaitsForCodeThatIsSlowToStop()
    {
        var store = new OpenStore();
        var goOn = new TaskCompletionSource();
        var times = new Times { ClaimLasts = TimeSpan.FromSeconds(0.5), ClaimEvery = TimeSpan.FromSeconds(0.02), CheckEvery = TimeSpan.FromSeconds(0.05), Finish = TimeSpan.FromSeconds(0.05) };
        Task<App> ProcessAsync(string name) => OwnCodeAsync(store, times, start: async (_, stop) =>
        {
            Heard.Enqueue(name);
            if (name == "one")
            {
                using var told = stop.Register(() => Heard.Enqueue("told to stop"));
                await goOn.Task;
            }
        });

        var one = await ProcessAsync("one");
        await one.SignInAsync();
        await HearsAsync("one");
        await ProcessAsync("two");
        var stopping = Gone(one).StopAsync();
        await Task.Delay(1000);
        Assert.Equal(["one", "told to stop"], Heard);
        goOn.SetResult();
        await stopping;
        await HearsAsync("one", "told to stop", "two");
    }

    /// <summary>Another process may have the claim by then.</summary>
    [Fact]
    public async Task ItStopsWhenTheStoreIsGoneForTooLong()
    {
        var store = new OpenStore();
        var app = await OwnCodeAsync(store, new Times { ClaimLasts = TimeSpan.FromSeconds(10.3), ClaimEvery = TimeSpan.FromSeconds(0.05) });
        await app.SignInAsync();
        var trading = await Fake.SocketAsync("trading", 1);
        store.Broken = true;
        await trading.OverAsync();
    }
}
