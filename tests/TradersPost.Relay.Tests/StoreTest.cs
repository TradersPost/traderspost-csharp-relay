using System.Text;
using TradersPost.Relay.Internal;

namespace TradersPost.Relay.Tests;

/// <summary>What is shared between the processes of an app, and what is left after a restart.</summary>
public sealed class StoreTest : World
{
    private readonly OpenStore store = new();

    [Fact]
    public async Task ASignInIsStillThereAfterARestart()
    {
        var token = await (await AppAsync(store)).SignInAsync();
        var again = await AppAsync(store);
        Assert.Equal(200, (await again.CallAsync("GET", "/v1/account", token)).Status);
        await again.SignInAsync();
        Assert.Single(Fake.To("/oauth/register"));

        // With another secret nobody is signed in, and people can sign in again.
        var other = await AppAsync(store, new string('x', 32));
        Assert.Equal(401, (await other.CallAsync("GET", "/v1/account", token)).Status);
        Assert.Equal(200, (await other.CallAsync("GET", "/v1/account", await other.SignInAsync())).Status);
    }

    [Fact]
    public async Task ASignInCanBeginInOneProcessAndEndInAnother()
    {
        var (one, two) = (await AppAsync(store), await AppAsync(store));
        var code = (await two.ComeBackAsync((await one.AskAsync()).Told("state"))).Told("code");

        // Of two that come together only one gets it.
        var answers = await Task.WhenAll(one.TakeAsync(code), two.TakeAsync(code));
        Assert.Equal([200, 400], answers.Select(answer => answer.Status).Order());
    }

    [Fact]
    public async Task ProcessesShareOneRenewal()
    {
        var (one, two) = (await AppAsync(store), await AppAsync(store));
        Fake.Lasts = 30;
        var token = await one.SignInAsync();
        Fake.Lasts = 3600;
        var answers = await Task.WhenAll(new[] { one, two, one, two, one, two }.Select(app => app.CallAsync("GET", "/v1/account", token)));
        Assert.All(answers, answer => Assert.Equal(200, answer.Status));
        Assert.Equal(2, Fake.To("/oauth/token").Count);
    }

    [Fact]
    public async Task SigningOutInOneProcessCountsInTheOther()
    {
        var (one, two) = (await AppAsync(store), await AppAsync(store, times: new Times { CheckEvery = TimeSpan.FromSeconds(0.05) }));
        var token = await one.SignInAsync();
        var phone = await two.PhoneAsync(token, "trading");
        await one.SignOutAsync(token);
        Assert.Equal(4403, await phone.ClosedAsync());
        Assert.Equal(401, (await two.CallAsync("GET", "/v1/account", token)).Status);
    }

    [Fact]
    public async Task NobodyIsSignedOutWhenTheStoreFails()
    {
        var one = await AppAsync(store);
        var token = await one.SignInAsync();
        store.Broken = true;
        Assert.Equal(200, (await one.CallAsync("GET", "/v1/account", token)).Status);
        var two = await AppAsync(store);
        var answer = await two.CallAsync("GET", "/v1/account", token);
        Assert.Equal((503, "not_ready"), (answer.Status, answer.Code));
        Assert.DoesNotContain("gone", answer.Text, StringComparison.Ordinal);
        store.Broken = false;
        Assert.Equal(200, (await two.CallAsync("GET", "/v1/account", token)).Status);
    }

    [Fact]
    public async Task TheStoreNeverGetsATokenThatCanBeRead()
    {
        var app = await AppAsync(store);
        var token = await app.SignInAsync();
        var ticket = await app.TicketAsync(token, "trading");
        Assert.Equal(200, (await app.CallAsync("GET", "/hello", token)).Status);
        Assert.True(store.Values.Count >= 6);
        foreach (var (key, value) in store.Values)
        {
            foreach (var secret in new[] { token, ticket, "access-", "refresh-", "Test account" })
            {
                Assert.DoesNotContain(secret, key + Encoding.Latin1.GetString(value), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task AValueOnlyOpensAtItsOwnKeyAndInItsTime()
    {
        var vault = new Vault(store, App.Secret, new Times());
        var later = DateTimeOffset.UtcNow.AddHours(1);
        await vault.SaveAsync("session/one", new Account("1", "mine"), later);
        Assert.Equal(new Account("1", "mine"), await vault.LoadAsync<Account>("session/one"));
        await store.PutAsync("session/two", store.Values["session/one"], later, default);
        Assert.Null(await vault.LoadAsync<Account>("session/two"));
        await store.PutAsync("session/three", [1, 2, 3], later, default);
        Assert.Null(await vault.LoadAsync<Account>("session/three"));

        // Also when the store gives it for too long.
        await vault.SaveAsync("session/old", new Account("1", "mine"), DateTimeOffset.UtcNow.AddSeconds(-1));
        await store.PutAsync("session/old", store.Values["session/old"], later, default);
        Assert.Null(await vault.LoadAsync<Account>("session/old"));
    }

    [Theory]
    [InlineData("short")]
    [InlineData(null)]
    public async Task AStoreNeedsALongSecret(string? secret) =>
        Assert.Contains("32 characters", (await Assert.ThrowsAsync<ArgumentException>(() => AppAsync(store, secret))).Message, StringComparison.Ordinal);

    [Fact]
    public async Task AClientCanUseAnyProcess()
    {
        var (one, two) = (await AppAsync(store), await AppAsync(store));
        var phone = await two.DialAsync(await one.TicketAsync(await one.SignInAsync(), "market"), "market");
        Assert.Equal("hello", $"{(await phone.NextAsync())["type"]}");
        await phone.SubscribeAsync("quotes", new { symbols = new[] { "AAPL" } });
        Assert.Equal(1, Fake.Connections("market"));
    }

    [Fact]
    public async Task OfManyThatComeTogetherTheMemoryGivesAKeyToOne()
    {
        var memory = new MemoryRelayStore();
        await memory.PutAsync("one", [1], DateTimeOffset.UtcNow.AddMinutes(1), default);
        var deleted = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => memory.DeleteAsync("one", default))));
        Assert.Single(deleted, gone => gone);
        var claimed = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => memory.ClaimAsync("one", $"{i}", TimeSpan.FromMinutes(1), default))));
        Assert.Single(claimed, mine => mine);
    }
}
