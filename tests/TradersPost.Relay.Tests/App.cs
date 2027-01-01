using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using TradersPost.OAuth;
using TradersPost.Relay.Internal;
using TradersPost.Streaming;

namespace TradersPost.Relay.Tests;

internal sealed record Answer(int Status, string Text, HttpResponseMessage Message)
{
    public JsonNode Json => JsonNode.Parse(Text)!;

    public string Code => $"{Json["code"]}";

    public string Location => $"{Message.Headers.NonValidated["Location"]}";

    /// <summary>What stands in the address that the answer sends the person to.</summary>
    public string Told(string name) => QueryHelpers.ParseQuery(Location[Location.IndexOf('?', StringComparison.Ordinal)..])[name].ToString();
}

/// <summary>The live connection of a device.</summary>
internal sealed class Phone(ClientWebSocket socket)
{
    public async Task<string> TextAsync() => await Sockets.ReadAsync(socket).WaitAsync(TimeSpan.FromSeconds(10)) ?? throw new IOException($"It closed with {socket.CloseStatus}.");

    public async Task<JsonNode> NextAsync() => JsonNode.Parse(await TextAsync())!;

    public Task SendAsync(string text) => socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    public Task AskAsync(object command) => SendAsync(JsonSerializer.Serialize(command));

    public async Task<string> SubscribeAsync(string channel, object? more = null)
    {
        var command = JsonSerializer.SerializeToNode(more ?? new { })!.AsObject();
        (command["op"], command["id"], command["channels"]) = ("subscribe", "mine", new JsonArray(channel));
        await SendAsync(command.ToJsonString());
        var got = await NextAsync();
        Assert.Equal(("subscribed", "mine"), ($"{got["type"]}", $"{got["id"]}"));

        return $"{got["subscription_id"]}";
    }

    /// <summary>Reads until the end, and says with which code.</summary>
    public async Task<int> ClosedAsync()
    {
        while (await Sockets.ReadAsync(socket).WaitAsync(TimeSpan.FromSeconds(10)) is not null)
        {
            // Not of interest.
        }

        return (int)(socket.CloseStatus ?? 0);
    }

    public Task CloseAsync() => socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
}

/// <summary>One process of an app, and the client that calls it. Those with the same store and secret share the sign-ins.</summary>
internal sealed class App
{
    public const string Client = "com.example.app://signed-in";
    public const string Secret = "0123456789abcdef0123456789abcdef";
    public static readonly string Verifier = new('v', 43);

    private readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly FakeTradersPost fake;
    private WebApplication? app;

    private App(FakeTradersPost fake) => this.fake = fake;

    public string Address { get; private set; } = "";

    public People People => app!.Services.GetRequiredService<People>();

    public Devices Devices => app!.Services.GetRequiredService<Devices>();

    public static async Task<App> StartAsync(
        FakeTradersPost fake,
        IRelayStore? store = null,
        string? secret = Secret,
        Times? times = null,
        bool alwaysOn = false,
        Allow[]? more = null,
        Func<Person, CancellationToken, Task>? start = null,
        Func<Person, StreamMessage, CancellationToken, Task>? happened = null,
        Func<Change, CancellationToken, Task>? before = null,
        Func<Change, CancellationToken, Task>? after = null)
    {
        var made = new App(fake);
        var at = Web.FreeAddress();
        (made.app, made.Address) = await Web.StartAsync(
            builder => builder.Services.AddTradersPostRelay(new RelayOptions
            {
                Name = "test",
                Api = fake.Address,

                // All processes of an app have one address.
                Address = store is null ? at : "https://server.test",
                ClientAddresses = [Client, "http://localhost/"],
                Allowed = [new Allow("GET", "/v1(/[A-Za-z0-9%][A-Za-z0-9._~:=!%-]*)+"), new Allow("POST", "/v1/streaming/sessions"), .. more ?? []],
                Scopes = [Scope.ReadAccount, Scope.ReadTrading, Scope.WriteTradingPaper, Scope.StreamMarket, Scope.StreamTrading],
                Store = store,
                Secret = secret,
                AlwaysOn = alwaysOn,
                Start = start,
                Happened = happened,
                Before = before,
                After = after,
                Times = times ?? new Times(),
            }),
            app =>
            {
                app.UseTradersPostRelay();
                app.MapGet("/hello", async (Person who) => new { hello = (await who.Client.Account.GetAsync()).Name });
                app.MapGet("/wrong", (Person who) => Results.Text(who is null ? "" : throw new InvalidOperationException("a secret of yours")));
            },
            at);

        return made;
    }

    public async Task StopAsync()
    {
        http.Dispose();
        await app!.StopAsync();
        await app.DisposeAsync();
    }

    public async Task<Answer> CallAsync(string method, string target, string token = "", string body = "")
    {
        // As it is: .NET would resolve the dots.
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(Address + target, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
        request.Content = new StringContent(body, Encoding.UTF8, target.StartsWith("/oauth/", StringComparison.Ordinal) ? "application/x-www-form-urlencoded" : "application/json");
        request.Headers.Add("Idempotency-Key", "one");
        if (token.Length > 0)
        {
            request.Headers.Add("Authorization", $"Bearer {token}");
        }

        var answer = await http.SendAsync(request);

        return new Answer((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(), answer);
    }

    // --- The sign-in ---------------------------------------------------------------------------------------------------------------------

    public Task<Answer> AskAsync(string address = Client, string scope = "read:account") => CallAsync("GET", "/oauth/authorize" + QueryString.Create(new Dictionary<string, string?>
    {
        ["redirect_uri"] = address,
        ["state"] = "mine",
        ["scope"] = scope,
        ["code_challenge"] = OAuthClient.CodeChallenge(Verifier),
        ["code_challenge_method"] = "S256",
    }));

    /// <summary>TradersPost sends the person back.</summary>
    public async Task<Answer> ComeBackAsync(string? state = null, string answer = "code=tp-code") =>
        await CallAsync("GET", $"/oauth/back?state={state ?? (await AskAsync()).Told("state")}&iss={Uri.EscapeDataString(fake.Address)}&{answer}");

    public Task<Answer> TakeAsync(string code, string? verifier = null) => CallAsync("POST", "/oauth/token", "", $"code={code}&redirect_uri={Uri.EscapeDataString(Client)}&code_verifier={verifier ?? Verifier}");

    public async Task<string> SignInAsync() => $"{(await TakeAsync((await ComeBackAsync()).Told("code"))).Json["access_token"]}";

    public Task<Answer> SignOutAsync(string token) => CallAsync("POST", "/oauth/revoke", "", $"token={token}");

    // --- The live data -------------------------------------------------------------------------------------------------------------------

    public async Task<string> TicketAsync(string token, string endpoint)
    {
        var answer = await CallAsync("POST", "/v1/streaming/sessions", token, "{}");
        Assert.Equal(201, answer.Status);

        return $"{answer.Json["endpoints"]![endpoint]!["ticket"]}";
    }

    /// <summary>A device connects, as a browser does.</summary>
    public async Task<Phone> DialAsync(string ticket, string endpoint)
    {
        var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("traderspost.v1");
        socket.Options.AddSubProtocol($"ticket.{ticket}");
        socket.Options.CollectHttpResponseDetails = true;
        try
        {
            await socket.ConnectAsync(new Uri($"{Address.Replace("http:", "ws:", StringComparison.Ordinal)}/stream/{endpoint}"), CancellationToken.None);
        }
        catch (WebSocketException) when (socket.HttpStatusCode != HttpStatusCode.SwitchingProtocols)
        {
            throw new HttpRequestException("It was refused.", null, socket.HttpStatusCode);
        }

        return new Phone(socket);
    }

    /// <summary>The status that a device is refused with.</summary>
    public async Task<int> RefusedAsync(string ticket, string endpoint) => (int)(await Assert.ThrowsAsync<HttpRequestException>(() => DialAsync(ticket, endpoint))).StatusCode!;

    public async Task<Phone> PhoneAsync(string token, string endpoint)
    {
        var phone = await DialAsync(await TicketAsync(token, endpoint), endpoint);
        Assert.Equal("hello", $"{(await phone.NextAsync())["type"]}");

        return phone;
    }
}
