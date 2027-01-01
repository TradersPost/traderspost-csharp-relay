using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging.Abstractions;
using TradersPost.Relay.Internal;

namespace TradersPost.Relay.Tests;

public sealed class CallsTest : World
{
    private static readonly Allow Orders = new("POST", "/v1/orders");

    [Fact]
    public async Task OnlyAllowedCallsArePassedOn()
    {
        var app = await AppAsync();
        Assert.Equal(401, (await app.CallAsync("GET", "/v1/account")).Status);
        Assert.Equal(401, (await app.CallAsync("GET", "/hello", "invented")).Status);
        var token = await app.SignInAsync();

        // It arrives as it was sent.
        const string path = "/v1/connection-accounts/abc/positions/BTC%2FUSD?cursor=a%2Fb&x=%41+%7E&limit=5";
        Assert.Equal(path, $"{(await app.CallAsync("GET", path, token)).Json["asked"]}");

        var before = Fake.Calls.Count;
        foreach (var (method, refused) in new[] { ("POST", "/v1/connection-accounts/abc/orders"), ("DELETE", "/v1/strategies/abc"), ("GET", "/v1//evil"), ("GET", "/v1/") })
        {
            Assert.Equal((403, refused), ((await app.CallAsync(method, refused, token)).Status, refused));
        }

        Assert.Equal(404, (await app.CallAsync("GET", "/nothing", token)).Status);
        Assert.Equal(before, Fake.Calls.Count);
    }

    [Theory]
    [InlineData("/v1/connection-accounts/../orders")]
    [InlineData("/v1/connection-accounts/./orders")]
    [InlineData("/v1/connection-accounts/%2e%2e/orders")]
    [InlineData("/v1/connection-accounts/.%2E/orders")]
    [InlineData("/v1/connection-accounts/a%2F../orders")]
    [InlineData("/v1/connection-accounts/..%2fa/orders")]
    [InlineData("/v1/connection-accounts/a%5C../orders")]
    [InlineData("/v1/connection-accounts/..%5ca/orders")]
    [InlineData("/v1/connection-accounts/a\\../orders")]
    [InlineData("/v1/connection-accounts/a/orders/..")]
    [InlineData("/v1/../oauth/token")]
    public async Task NoPatternLetsACallLeadElsewhere(string path)
    {
        var app = await AppAsync(more: [new Allow("POST", "/v1/connection-accounts/[^/]+/orders"), new Allow("POST", "/v1/.*")]);
        var token = await app.SignInAsync();
        var before = Fake.Calls.Count;
        var refused = await app.CallAsync("POST", path, token, "{}");
        Assert.Equal((403, "not_allowed_here"), (refused.Status, refused.Code));
        Assert.Equal(before, Fake.Calls.Count);

        // What only looks like it goes through.
        foreach (var fine in new[] { "/v1/connection-accounts/a..b/orders", "/v1/connection-accounts/BTC%2FUSD/orders", "/v1/connection-accounts/BRK.B/orders" })
        {
            Assert.Equal(201, (await app.CallAsync("POST", fine, token, "{}")).Status);
            Assert.Single(Fake.To(fine));
        }
    }

    [Theory]
    [InlineData("/oauth/../v1/account")]
    [InlineData("/x/../hello")]
    [InlineData("/%76%31/account")]
    public async Task WhatSaysOneThingAndMeansAnotherReachesNothing(string path)
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        var before = Fake.Calls.Count;
        Assert.Equal(404, (await app.CallAsync("GET", path, token)).Status);
        Assert.Equal(before, Fake.Calls.Count);
    }

    [Fact]
    public async Task ACallIsSentOnceEvenWithoutAnAnswer()
    {
        var app = await AppAsync(more: [Orders]);
        var token = await app.SignInAsync();
        Fake.Silent = true;
        var answer = await app.CallAsync("POST", "/v1/orders", token, """{"symbol": "AAPL"}""");
        Assert.Equal((504, "no_answer"), (answer.Status, answer.Code));
        var sent = Fake.To("/v1/orders").Single();
        Assert.Equal(("one", """{"symbol": "AAPL"}"""), (sent.Key, sent.Body));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task TheHttpClientDoesNotRepeatACallWhenAConnectionThatItUsesAgainCloses(string method)
    {
        var count = 0;
        var (web, address) = await Web.StartAsync(_ => { }, app => app.Run(context =>
        {
            if (context.Request.Path != "/first")
            {
                Interlocked.Increment(ref count);
                context.Abort();
            }

            return Task.CompletedTask;
        }));
        await using var stop = web;
        using var api = new Upstream(new RelayOptions { Name = "", Api = address, Address = "", ClientAddresses = [], Allowed = [], Scopes = [] }, NullLogger<Upstream>.Instance);
        var (first, _) = await api.SendAsync("GET", "/first", [], "", []);
        Assert.Equal(200, (int)first.StatusCode);
        var no = await Assert.ThrowsAsync<RefusedException>(() => api.SendAsync(method, "/", [KeyValuePair.Create("Idempotency-Key", "one")], "", []));
        Assert.Equal((504, 1), (no.Status, count));
    }

    /// <summary>All people share the connections to TradersPost.</summary>
    [Fact]
    public async Task NoCookieIsRemembered()
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        for (var i = 0; i < 2; i++)
        {
            Assert.False((await app.CallAsync("GET", "/v1/account", token)).Message.Headers.Contains("Set-Cookie"));
        }

        Assert.All(Fake.Calls, one => Assert.Null(one.Cookie));
    }

    [Fact]
    public async Task CallsThatComeTogetherShareOneRenewal()
    {
        var app = await AppAsync();
        Fake.Lasts = 30;
        var token = await app.SignInAsync();
        Fake.Lasts = 3600;
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.CallAsync("GET", "/v1/account", token)));
        Assert.All(answers, one => Assert.Equal(200, one.Status));
        Assert.Equal(2, Fake.To("/oauth/token").Count);
        Assert.All(Fake.To("/v1/account"), one => Assert.Equal("access-2", one.Token));
    }

    [Fact]
    public async Task ARenewalGoesOnWhenTheCallerGivesUp()
    {
        var app = await AppAsync();
        Fake.Lasts = 30;
        var token = await app.SignInAsync();
        Fake.Lasts = 3600;
        using (var caller = new TcpClient())
        {
            var at = new Uri(app.Address);
            await caller.ConnectAsync(at.Host, at.Port);
            await caller.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"GET /v1/account HTTP/1.1\r\nHost: here\r\nAuthorization: Bearer {token}\r\n\r\n"));
            await Task.Delay(5);
        }

        Assert.Equal(200, (await app.CallAsync("GET", "/v1/account", token)).Status);
        Assert.Equal(2, Fake.To("/oauth/token").Count);
    }

    [Fact]
    public async Task NobodyIsSignedOutWhileTradersPostIsDown()
    {
        var app = await AppAsync();
        Fake.Lasts = 30;
        var token = await app.SignInAsync();
        Fake.Silent = true;
        Assert.Equal(503, (await app.CallAsync("GET", "/v1/account", token)).Status);
        Assert.Equal(503, (await app.CallAsync("GET", "/hello", token)).Status);
        Assert.Empty(Fake.To("/v1/account"));
        Fake.Silent = false;
        Assert.Equal(200, (await app.CallAsync("GET", "/v1/account", token)).Status);
    }

    [Fact]
    public async Task ASignInEndsWhenTheNewTokensWereLost()
    {
        var app = await AppAsync();
        Fake.Lasts = 30;
        var token = await app.SignInAsync();
        Fake.Lost = true;
        Assert.Equal(503, (await app.CallAsync("GET", "/v1/account", token)).Status);
        Fake.Lost = false;
        Assert.Equal(401, (await app.CallAsync("GET", "/v1/account", token)).Status);
        Assert.Equal(401, (await app.CallAsync("GET", "/hello", token)).Status);
        Assert.Equal(3, Fake.To("/oauth/token").Count);
    }

    [Fact]
    public async Task ACallCanBeTooLarge()
    {
        var app = await AppAsync(more: [Orders]);
        var token = await app.SignInAsync();
        Assert.Equal(201, (await app.CallAsync("POST", "/v1/orders", token, new string('x', 1 << 20))).Status);
        Assert.Equal(413, (await app.CallAsync("POST", "/v1/orders", token, new string('x', (1 << 20) + 1))).Status);
        Assert.Single(Fake.To("/v1/orders"));
    }

    [Theory]
    [InlineData("/hello")]
    [InlineData("/v1/account")]
    public async Task ARefusedRenewalIsA401(string path)
    {
        var app = await AppAsync();
        Fake.Lasts = 30;
        var token = await app.SignInAsync();
        Fake.RefreshTokens.Clear();
        Assert.Equal(401, (await app.CallAsync("GET", path, token)).Status);
        Assert.Empty(Fake.To("/v1/account"));
    }

    [Fact]
    public async Task ARefreshTokenThatWasNotSpentIsKept()
    {
        var app = await AppAsync();
        Fake.Lasts = 30;
        var token = await app.SignInAsync();
        Fake.Busy = true;
        Assert.Equal(503, (await app.CallAsync("GET", "/v1/account", token)).Status);
        Fake.Busy = false;
        Assert.Equal(200, (await app.CallAsync("GET", "/v1/account", token)).Status);
    }

    [Theory]
    [InlineData("/hello")]
    [InlineData("/v1/account")]
    public async Task WhatTradersPostRefusesIsRefusedHereToo(string path)
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        Fake.Closed = true;
        var answer = await app.CallAsync("GET", path, token);
        Assert.Equal((401, "application/problem+json"), (answer.Status, $"{answer.Message.Content.Headers.ContentType?.MediaType}"));
    }

    [Fact]
    public async Task YourOwnCodeCanChangeOrRefuseAnOrder()
    {
        const string path = "/v1/connection-accounts/a/orders";
        Change? told = null;
        var app = await AppAsync(
            more: [new Allow("POST", "/v1/connection-accounts/[^/]+/orders")],
            before: (change, _) =>
            {
                var body = Encoding.UTF8.GetString(change.Body);
                if (body.Contains("GME", StringComparison.Ordinal))
                {
                    throw new RefusedException(403, "not_this_one", "This app does not trade it.");
                }

                change.Body = Encoding.UTF8.GetBytes(body.Replace("100", "10", StringComparison.Ordinal));

                return Task.CompletedTask;
            },
            after: (change, _) =>
            {
                told = change;

                throw new InvalidOperationException("your code is wrong");
            });
        var token = await app.SignInAsync();
        Assert.Equal("not_this_one", (await app.CallAsync("POST", path, token, """{"symbol": "GME"}""")).Code);
        Assert.Equal(201, (await app.CallAsync("POST", path, token, """{"symbol": "AAPL", "quantity": "100"}""")).Status);
        Assert.Equal("""{"symbol": "AAPL", "quantity": "10"}""", Fake.To(path).Single().Body);
        Assert.Equal(("Test account", 201, """{"order": {"id": "o1"}}"""), (told!.Person.Name, told.Status, Encoding.UTF8.GetString(told.Answer)));
    }

    [Fact]
    public async Task AnErrorInACallOfYourOwnTellsNothing()
    {
        var app = await AppAsync();
        var answer = await app.CallAsync("GET", "/wrong", await app.SignInAsync());
        Assert.Equal((500, "This did not work."), (answer.Status, $"{answer.Json["detail"]}"));
    }
}
