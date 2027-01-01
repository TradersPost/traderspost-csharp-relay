using System.Text.Json.Nodes;
using TradersPost.Relay.Internal;

namespace TradersPost.Relay.Tests;

public sealed class LiveTest : World
{
    private static string Text(JsonNode from, string name) => $"{from[name]}";

    [Fact]
    public async Task DevicesShareOneConnectionAndEachGetsOnlyItsOwn()
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        var (one, two) = (await app.PhoneAsync(token, "market"), await app.PhoneAsync(token, "market"));
        var theirs = await Fake.SocketAsync("market", 1);
        var mine = await one.SubscribeAsync("quotes", new { symbols = new[] { "AAPL" }, unheard = new { of = 1 } });
        var asked = await theirs.NextAsync("subscribe");
        Assert.Equal("""["AAPL"] {"of":1}""", $"{asked["symbols"]!.ToJsonString()} {asked["unheard"]!.ToJsonString()}");
        var other = await two.SubscribeAsync("quotes", new { symbols = new[] { "MSFT" } });
        var (first, second) = (Text(asked, "given"), await theirs.SubscribedAsync());

        await theirs.SayAsync($$"""{"type":"quote","subscriptions":["{{second}}"],"symbol":"MSFT"}""");
        await theirs.SayAsync($$"""{"type":"quote","subscriptions":["{{first}}","{{second}}"],"symbol":"AAPL"}""");
        Assert.Equal($$"""{"type":"quote","symbol":"AAPL","subscriptions":["{{mine}}"]}""", await one.TextAsync());
        Assert.Equal($$"""{"type":"quote","symbol":"MSFT","subscriptions":["{{other}}"]}""", await two.TextAsync());
        Assert.Equal($$"""{"type":"quote","symbol":"AAPL","subscriptions":["{{other}}"]}""", await two.TextAsync());
        Assert.Equal(1, Fake.Connections("market"));

        // What nobody asks for any more ends at TradersPost too.
        await two.AskAsync(new { op = "unsubscribe", id = "u", subscription_id = other });
        var got = await two.NextAsync();
        Assert.Equal(("unsubscribed", "u", other), (Text(got, "type"), Text(got, "id"), Text(got, "subscription_id")));
        Assert.Equal(second, Text(await theirs.NextAsync("unsubscribe"), "subscription_id"));
        await one.CloseAsync();
        Assert.Equal(first, Text(await theirs.NextAsync("unsubscribe"), "subscription_id"));
    }

    [Fact]
    public async Task WhatThisServerDoesNotKnowGoesOnAsItCame()
    {
        var app = await AppAsync();
        var phone = await app.PhoneAsync(await app.SignInAsync(), "market");
        var mine = await phone.SubscribeAsync("quotes", new { symbols = new[] { "AAPL" } });
        var theirs = await Fake.SocketAsync("market", 1);
        const string rest = "\"type\":\"new.thing\",\"price\":101.0,\"more\":{},\"none\":[],\"text\":\"é/x<\"";
        await theirs.SayAsync($$"""{{{rest}},"subscriptions":["{{await theirs.SubscribedAsync()}}"]}""");
        Assert.Equal($$"""{{{rest}},"subscriptions":["{{mine}}"]}""", await phone.TextAsync());
    }

    [Fact]
    public async Task ADeviceGetsNumbersWithoutTheGapsOfOthers()
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        var one = await app.PhoneAsync(token, "trading");
        var theirs = await Fake.SocketAsync("trading", 1);
        await one.SubscribeAsync("orders");
        var first = await theirs.SubscribedAsync();
        var two = await app.PhoneAsync(token, "trading");
        await two.SubscribeAsync("orders");
        var second = await theirs.SubscribedAsync();
        await theirs.SayAsync(Snapshot(first, 1, 2));
        await theirs.SayAsync(Snapshot(first, 2, 2));
        await theirs.SayAsync(Snapshot(second));
        await theirs.SayAsync(Order(first, second));
        Assert.Equal(["1", "1", "2"], [Text(await one.NextAsync(), "seq"), Text(await one.NextAsync(), "seq"), Text(await one.NextAsync(), "seq")]);
        Assert.Equal(["1", "2"], [Text(await two.NextAsync(), "seq"), Text(await two.NextAsync(), "seq")]);
    }

    [Fact]
    public async Task AResyncBringsASnapshotToThatDeviceAlone()
    {
        var app = await AppAsync();
        var phone = await app.PhoneAsync(await app.SignInAsync(), "trading");
        var theirs = await Fake.SocketAsync("trading", 1);
        var mine = await phone.SubscribeAsync("orders");
        var first = await theirs.SubscribedAsync();
        await phone.AskAsync(new { op = "resync", id = "r", subscription_id = mine });
        Assert.Equal(first, Text(await theirs.NextAsync("unsubscribe"), "subscription_id"));
        var again = await theirs.SubscribedAsync();
        Assert.NotEqual(first, again);
        await theirs.SayAsync(Snapshot(again));
        var got = await phone.NextAsync();
        Assert.Equal(("snapshot", "client_requested", mine), (Text(got, "type"), Text(got, "reason"), $"{got["subscriptions"]![0]}"));
        await phone.AskAsync(new { op = "resync", id = "r2", subscription_id = mine });
        got = await phone.NextAsync();
        Assert.Equal(("r2", "rate_limited"), (Text(got, "id"), Text(got, "code")));
        await phone.AskAsync(new { op = "resync", id = "r3", subscription_id = "invented" });
        Assert.Equal("not_found", Text(await phone.NextAsync(), "code"));
    }

    [Fact]
    public async Task OnlyTheSnapshotThatAResyncAskedForSaysSo()
    {
        var app = await AppAsync();
        var phone = await app.PhoneAsync(await app.SignInAsync(), "trading");
        var theirs = await Fake.SocketAsync("trading", 1);
        var mine = await phone.SubscribeAsync("orders");
        await theirs.SayAsync(Snapshot(await theirs.SubscribedAsync()));
        Assert.Equal("subscribe", Text(await phone.NextAsync(), "reason"));
        await phone.AskAsync(new { op = "resync", id = "r", subscription_id = mine });
        var again = await theirs.SubscribedAsync();
        foreach (var message in new[]
        {
            Snapshot(again, 1, 2), Snapshot(again, 2, 2), Snapshot(again, channel: "positions"),
            Snapshot(again, reason: "upstream_reconnected"), Snapshot(again, reason: "access_changed"), Snapshot(again),
        })
        {
            await theirs.SayAsync(message);
        }

        var reasons = new List<string>();
        while (reasons.Count < 6)
        {
            reasons.Add(Text(await phone.NextAsync(), "reason"));
        }

        Assert.Equal(["client_requested", "client_requested", "client_requested", "upstream_reconnected", "access_changed", "subscribe"], reasons);
    }

    [Fact]
    public async Task ARefusedSubscriptionIsToldAndTheConnectionStays()
    {
        var app = await AppAsync();
        var phone = await app.PhoneAsync(await app.SignInAsync(), "market");
        (await Fake.SocketAsync("market", 1)).Refuses = "nonsense";

        // It is the only one, twice, and nobody is disconnected.
        for (var i = 0; i < 2; i++)
        {
            await phone.AskAsync(new { op = "subscribe", id = "bad", channels = new[] { "nonsense" } });
            var no = await phone.NextAsync();
            Assert.Equal(("error", "bad", "not_found"), (Text(no, "type"), Text(no, "id"), Text(no, "code")));
        }

        await phone.SubscribeAsync("quotes", new { symbols = new[] { "AAPL" } });
        await phone.AskAsync(new { op = "dance", id = "d" });
        var got = await phone.NextAsync();
        Assert.Equal(("d", "invalid_command"), (Text(got, "id"), Text(got, "code")));
        await phone.AskAsync(new { op = "ping", id = "p" });
        got = await phone.NextAsync();
        Assert.Equal(("pong", "p"), (Text(got, "type"), Text(got, "id")));
        Assert.Equal(1, Fake.Connections("market"));
    }

    [Fact]
    public async Task ASubscriptionThatTradersPostEndsIsTold()
    {
        var app = await AppAsync();
        var phone = await app.PhoneAsync(await app.SignInAsync(), "market");
        var mine = await phone.SubscribeAsync("quotes", new { symbols = new[] { "AAPL" } });
        var theirs = await Fake.SocketAsync("market", 1);
        await theirs.SayAsync(new { type = "unsubscribed", id = "theirs", subscription_id = await theirs.SubscribedAsync() });
        Assert.Equal($$"""{"type":"unsubscribed","subscription_id":"{{mine}}"}""", await phone.TextAsync());
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("[]")]
    public async Task NonsenseEndsADevice(string text)
    {
        var app = await AppAsync();
        var phone = await app.PhoneAsync(await app.SignInAsync(), "market");
        await phone.SendAsync(text);
        Assert.Equal("protocol_error", Text(await phone.NextAsync(), "reason"));
        Assert.Equal(4400, await phone.ClosedAsync());
    }

    [Fact]
    public async Task ACommandCanBeTooLarge()
    {
        var app = await AppAsync();
        var phone = await app.PhoneAsync(await app.SignInAsync(), "market");
        await phone.AskAsync(new { op = "ping", id = new string('x', 40_000) });
        Assert.Equal(4400, await phone.ClosedAsync());
    }

    [Fact]
    public async Task ALostConnectionDisconnectsTheDevicesAndComesBack()
    {
        var app = await OwnCodeAsync();
        var token = await app.SignInAsync();
        var phone = await app.PhoneAsync(token, "trading");
        await phone.SubscribeAsync("orders");
        await (await Fake.SocketAsync("trading", 1)).CloseAsync();
        var goodbye = await phone.NextAsync();
        Assert.Equal(("goodbye", "going_away", "1000"), (Text(goodbye, "type"), Text(goodbye, "reason"), Text(goodbye, "reconnect_after_ms")));
        Assert.Equal(4503, await phone.ClosedAsync());
        var again = await Fake.SocketAsync("trading", 2);
        await again.SayAsync(Order(await again.SubscribedAsync()));
        await HearsAsync("order");
        await (await app.PhoneAsync(token, "trading")).SubscribeAsync("orders");
        Assert.Equal(2, Fake.Connections("trading"));
    }

    [Fact]
    public async Task SigningOutEndsTheLiveDataOfThatDeviceAlone()
    {
        var app = await AppAsync();
        var (mine, other) = (await app.SignInAsync(), await app.SignInAsync());
        var (one, two) = (await app.PhoneAsync(mine, "trading"), await app.PhoneAsync(other, "trading"));
        Assert.Equal(1, Fake.Connections("trading"));
        await app.SignOutAsync(mine);
        Assert.Equal(4403, await one.ClosedAsync());
        await two.SubscribeAsync("orders");
        await app.SignOutAsync(other);
        Assert.Equal(4403, await two.ClosedAsync());
        await (await Fake.SocketAsync("trading", 1)).OverAsync();
    }

    [Fact]
    public async Task TheOthersGoOnWithATokenThatStillWorks()
    {
        var app = await AppAsync();
        var first = await app.SignInAsync();
        await app.PhoneAsync(first, "trading");
        var second = await app.SignInAsync();
        var two = await app.PhoneAsync(second, "trading");
        var connection = await Fake.SocketAsync("trading", 1);
        Assert.Equal("access-1", connection.Token);
        Fake.Refused.Add("access-1");
        await connection.CloseAsync();
        Assert.Equal(4503, await two.ClosedAsync());

        // The first sign-in is over at TradersPost, so the connection is made with the second.
        Assert.Equal("access-2", (await Fake.SocketAsync("trading", 2)).Token);
        await (await app.PhoneAsync(second, "trading")).SubscribeAsync("orders");
        Assert.Equal(401, (await app.CallAsync("GET", "/v1/account", first)).Status);
    }

    [Fact]
    public async Task ARefusedTicketMovesOnToAnotherSignInAndSignsNobodyOut()
    {
        var app = await AppAsync();
        var (first, second) = (await app.SignInAsync(), await app.SignInAsync());
        await app.PhoneAsync(first, "trading");
        await app.PhoneAsync(second, "trading");
        var connection = await Fake.SocketAsync("trading", 1);
        Fake.RefusedTickets.Add("access-1");
        await connection.CloseAsync();
        Assert.Equal("access-2", (await Fake.SocketAsync("trading", 2)).Token);

        // Also with a single sign-in, or when all are refused.
        Fake.RefusedTickets.Add("access-2");
        var tried = Fake.Handshakes;
        await (await Fake.SocketAsync("trading", 2)).CloseAsync();
        await Until.Async(() => Fake.Handshakes >= tried + 3, "both are tried");
        foreach (var token in new[] { first, second })
        {
            Assert.Equal(200, (await app.CallAsync("GET", "/v1/account", token)).Status);
        }
    }

    [Fact]
    public async Task ATicketWorksOnceAndOnlyForItsEndpoint()
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        var ticket = await app.TicketAsync(token, "trading");
        foreach (var (given, endpoint) in new[] { (ticket, "market"), (ticket, "trading"), ("invented", "trading"), (token, "trading") })
        {
            Assert.Equal(401, await app.RefusedAsync(given, endpoint));
        }

        Assert.Equal(404, await app.RefusedAsync(ticket, "nothing"));
        await app.PhoneAsync(token, "trading");
    }

    [Fact]
    public async Task ADeviceRenewsWithItsOwnTicketOnly()
    {
        var app = await AppAsync();
        var (mine, other) = (await app.SignInAsync(), await app.SignInAsync());
        var phone = await app.PhoneAsync(mine, "market");
        await phone.AskAsync(new { op = "reauthorize", id = "a", ticket = await app.TicketAsync(mine, "market") });
        var got = await phone.NextAsync();
        Assert.Equal(("reauthorized", "a"), (Text(got, "type"), Text(got, "id")));
        foreach (var ticket in new[] { "invented", await app.TicketAsync(other, "market"), await app.TicketAsync(mine, "trading") })
        {
            await phone.AskAsync(new { op = "reauthorize", id = "b", ticket });
            Assert.Equal("invalid_ticket", Text(await phone.NextAsync(), "code"));
        }
    }

    [Fact]
    public async Task TheClientNeverGetsATicketOrAnAddressOfTradersPost()
    {
        var app = await AppAsync();
        var answer = (await app.CallAsync("POST", "/v1/streaming/sessions", await app.SignInAsync(), "{}")).Text;
        Assert.DoesNotContain("access-1", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("/socket/", answer, StringComparison.Ordinal);
        Assert.Contains($"{app.Address.Replace("http:", "ws:", StringComparison.Ordinal)}/stream/market", answer, StringComparison.Ordinal);
        Assert.Contains("\"extra\":{}", answer, StringComparison.Ordinal);
        Assert.Contains("\"limits\":{\"max_connections\":2", answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADeviceThatDoesNotReadIsDropped()
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        var (slow, quick) = (await app.PhoneAsync(token, "market"), await app.PhoneAsync(token, "market"));
        var theirs = await Fake.SocketAsync("market", 1);
        await slow.SubscribeAsync("quotes", new { symbols = new[] { "AAPL" } });
        var mine = await quick.SubscribeAsync("quotes", new { symbols = new[] { "MSFT" } });
        var (first, second) = (await theirs.SubscribedAsync(), await theirs.SubscribedAsync());

        // `slow` is not read, so its messages stay with this server once the buffers of the computer are full.
        for (var i = 0; i < 3000; i++)
        {
            await theirs.SayAsync(new { type = "quote", subscriptions = new[] { first }, text = new string('x', 20_000) });
        }

        await theirs.SayAsync(new { type = "quote", subscriptions = new[] { second }, symbol = "MSFT" });
        Assert.Equal(mine, $"{(await quick.NextAsync())["subscriptions"]![0]}");

        // What it had asked for is over, so it was cut off.
        Assert.Equal(first, Text(await theirs.NextAsync("unsubscribe"), "subscription_id"));
    }

    [Fact]
    public async Task ADeviceThatIsStuckIsDroppedInTime()
    {
        var app = await AppAsync(times: new Times { SlowestWrite = TimeSpan.FromSeconds(0.2) });
        var slow = await app.PhoneAsync(await app.SignInAsync(), "market");
        var theirs = await Fake.SocketAsync("market", 1);
        await slow.SubscribeAsync("quotes", new { symbols = new[] { "AAPL" } });
        var first = await theirs.SubscribedAsync();

        // Fewer than it may be behind.
        for (var i = 0; i < 900; i++)
        {
            await theirs.SayAsync(new { type = "quote", subscriptions = new[] { first }, text = new string('x', 20_000) });
        }

        Assert.Equal(first, Text(await theirs.NextAsync("unsubscribe"), "subscription_id"));
    }

    [Fact]
    public async Task AProcessThatIsFullRefusesADeviceSoftly()
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        app.Devices.Most = 1;
        var phone = await app.PhoneAsync(token, "market");
        var ticket = await app.TicketAsync(token, "market");
        Assert.Equal(503, await app.RefusedAsync(ticket, "market"));
        app.Devices.Most = 2;

        // The ticket was not used up.
        Assert.Equal("hello", Text(await (await app.DialAsync(ticket, "market")).NextAsync(), "type"));
        await phone.CloseAsync();
    }

    [Theory]
    [InlineData(1024L, 256, 64)]
    [InlineData(300L, 25, 6)]
    [InlineData(null, int.MaxValue, int.MaxValue)]
    public void AProcessNeverUsesAllFilesThatTheSystemAllows(long? most, int devices, int calls)
    {
        var room = Room.Of(most);
        Assert.Equal((devices, devices, calls), (room.Devices, room.Lines, room.Calls));
        Assert.True(most is null || room.Devices + room.Lines + room.Callers + room.Calls < most);
    }

    [Fact]
    public async Task AClientThatComesBackSoonFindsTheSameConnection()
    {
        var app = await AppAsync(times: new Times { Linger = TimeSpan.FromSeconds(0.4) });
        var token = await app.SignInAsync();
        await (await app.PhoneAsync(token, "trading")).CloseAsync();
        await Task.Delay(150);
        var phone = await app.PhoneAsync(token, "trading");
        await Task.Delay(500);
        await phone.SubscribeAsync("orders");
        Assert.Equal(1, Fake.Connections("trading"));
    }
}
