using TradersPost.Relay.Internal;

namespace TradersPost.Relay.Tests;

public sealed class SignInTest : World
{
    [Fact]
    public async Task TheClientGetsATokenOfThisServerAndNeverOneOfTradersPost()
    {
        var app = await AppAsync();
        var back = await app.ComeBackAsync();
        Assert.StartsWith($"{App.Client}?", back.Location, StringComparison.Ordinal);
        Assert.Equal(("mine", app.Address), (back.Told("state"), back.Told("iss")));
        var taken = (await app.TakeAsync(back.Told("code"))).Text;
        Assert.DoesNotContain("access-1", taken, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh", taken, StringComparison.Ordinal);

        var token = await app.SignInAsync();
        Assert.Equal(FakeTradersPost.Account, (await app.CallAsync("GET", "/v1/account", token)).Text);
        Assert.Equal("""{"hello":"Test account"}""", (await app.CallAsync("GET", "/hello", token)).Text);

        // Once more to learn who it is.
        Assert.Equal(["access-2", "access-2", "access-2"], Fake.To("/v1/account").Select(one => one.Token));
    }

    [Fact]
    public async Task ASignInOnlyGoesBackToTheClient()
    {
        var app = await AppAsync();
        foreach (var evil in new[] { "https://evil.test/", "com.example.app://other", "http://localhost.evil.test/", "http://localhost/x", "" })
        {
            Assert.Equal(400, (await app.AskAsync(evil)).Status);
        }

        Assert.Equal(302, (await app.AskAsync("http://localhost:8081")).Status);
    }

    [Fact]
    public async Task ItNeverAsksForRealMoney()
    {
        var asked = await (await AppAsync()).AskAsync(scope: "read:account write:trading:live write:trading:paper");
        Assert.Equal("read:account write:trading:paper", asked.Told("scope"));
    }

    [Fact]
    public async Task ACodeWorksOnceAndOnlyForWhoAsked()
    {
        var app = await AppAsync();
        Assert.Equal("""{"error":"invalid_grant"}""", (await app.TakeAsync((await app.ComeBackAsync()).Told("code"), new string('w', 43))).Text);
        var code = (await app.ComeBackAsync()).Told("code");
        Assert.Equal(200, (await app.TakeAsync(code)).Status);
        Assert.Equal(400, (await app.TakeAsync(code)).Status);
    }

    [Fact]
    public async Task ThePersonCanSayNo()
    {
        var app = await AppAsync();
        Assert.Equal("access_denied", (await app.ComeBackAsync(answer: "error=access_denied")).Told("error"));
        Assert.Equal(400, (await app.CallAsync("GET", "/oauth/back?state=invented&code=x")).Status);
    }

    [Fact]
    public async Task SigningOutEndsItAtTradersPostToo()
    {
        var app = await AppAsync();
        var token = await app.SignInAsync();
        Assert.Equal(200, (await app.SignOutAsync(token)).Status);
        Assert.Contains("refresh-1", Fake.To("/oauth/revoke").Single().Body, StringComparison.Ordinal);
        Assert.Equal(401, (await app.CallAsync("GET", "/v1/account", token)).Status);
    }

    [Fact]
    public async Task ItRegistersAgainBeforeTradersPostForgetsIt()
    {
        var clock = new Clock();
        var app = await AppAsync(times: new Times { Clock = clock });
        await app.SignInAsync();
        Fake.Lasts = 40 * 24 * 3600;
        var token = await app.SignInAsync();
        Assert.Single(Fake.To("/oauth/register"));
        clock.Ahead = Times.Registered + TimeSpan.FromSeconds(1);
        await app.SignInAsync();
        await app.SignInAsync();
        Assert.Equal(2, Fake.To("/oauth/register").Count);
        Assert.Equal(200, (await app.CallAsync("GET", "/v1/account", token)).Status);
        clock.Ahead = Times.Session + TimeSpan.FromSeconds(1);
        Assert.Equal(401, (await app.CallAsync("GET", "/v1/account", token)).Status);
    }

    [Fact]
    public async Task APageOfTheClientMayAsk()
    {
        var app = await AppAsync();
        foreach (var path in new[] { "/.well-known/oauth-authorization-server", "/v1/account", "/hello", "/nothing" })
        {
            Assert.Equal(["*"], (await app.CallAsync("GET", path)).Message.Headers.GetValues("Access-Control-Allow-Origin"));
        }
    }
}
