using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace TradersPost.Relay.Tests;

/// <summary>TradersPost's end of a live connection.</summary>
internal sealed class FakeSocket(WebSocket socket, string endpoint, string token)
{
    private readonly Channel<JsonObject> asked = Channel.CreateUnbounded<JsonObject>();
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim sending = new(1);
    private int count;

    public string Endpoint { get; } = endpoint;

    public string Token { get; } = token;

    /// <summary>A channel that it refuses.</summary>
    public string Refuses { get; set; } = "";

    public async Task ServeAsync()
    {
        await SayAsync("""
            {"type":"hello","protocol":"traderspost.stream.v1","session_id":"theirs","expires_at":"2099-01-01T00:00:00Z","heartbeat_interval_ms":25000,
             "limits":{"max_subscriptions":25,"max_symbols":100,"max_message_bytes":16384},"accounts":[],"sources":[]}
            """);
        while (await Sockets.ReadAsync(socket) is { } text)
        {
            var command = JsonNode.Parse(text)!.AsObject();
            if ($"{command["op"]}" == "subscribe")
            {
                await SubscribedAsync(command);
            }

            asked.Writer.TryWrite(command);
        }

        ended.TrySetResult();
    }

    private async Task SubscribedAsync(JsonObject command)
    {
        if (command["channels"]!.AsArray() is [{ } only] && $"{only}" == Refuses)
        {
            await SayAsync(new { type = "error", id = $"{command["id"]}", code = "not_found", message = "No such thing." });

            return;
        }

        command["given"] = $"theirs-{++count}";
        await SayAsync(new
        {
            type = "subscribed",
            id = $"{command["id"]}",
            subscription_id = $"{command["given"]}",
            channels = command["channels"],

            // Less than the SDK expects.
            accounts = new[] { new { connection_account_id = "a", state = "active" } },
            sources = Array.Empty<string>(),
        });
    }

    public Task SayAsync(object message) => SayAsync(JsonSerializer.Serialize(message));

    public async Task SayAsync(string message)
    {
        await sending.WaitAsync();
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        finally
        {
            sending.Release();
        }
    }

    /// <summary>The next command of this kind that the server sent.</summary>
    public async Task<JsonObject> NextAsync(string op)
    {
        using var late = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var command = await asked.Reader.ReadAsync(late.Token);
            if ($"{command["op"]}" == op)
            {
                return command;
            }
        }
    }

    /// <summary>The id of the next subscription.</summary>
    public async Task<string> SubscribedAsync() => $"{(await NextAsync("subscribe"))["given"]}";

    public Task CloseAsync(int code = 1011) => socket.CloseOutputAsync((WebSocketCloseStatus)code, "", CancellationToken.None);

    /// <summary>Waits until the server has closed it.</summary>
    public Task OverAsync() => ended.Task.WaitAsync(TimeSpan.FromSeconds(10));
}

internal sealed record Call(string Target, string Token, string? Key, string? Cookie, string Body)
{
    public string Path => Target.Split('?')[0];
}

/// <summary>
/// A pretend TradersPost. Each sign-in and each renewal gives new tokens, and a refresh token works once. It writes down what it was asked, and does what the
/// test says.
/// </summary>
internal sealed class FakeTradersPost : IAsyncDisposable
{
    public const string Account = """{"id": "00000000-0000-4000-b000-000000000001", "name": "Test account", "status": "paid", "timezone": "America/New_York", "is_active": true}""";

    private readonly List<FakeSocket> sockets = [];
    private WebApplication? app;
    private int count;

    public string Address { get; private set; } = "";

    public ConcurrentQueue<Call> Calls { get; } = [];

    public ConcurrentDictionary<string, bool> RefreshTokens { get; } = [];

    public int Lasts { get; set; } = 3600;

    /// <summary>It hangs up.</summary>
    public bool Silent { get; set; }

    /// <summary>It is too busy to renew.</summary>
    public bool Busy { get; set; }

    /// <summary>It refuses every token.</summary>
    public bool Closed { get; set; }

    /// <summary>It takes a renewal, and the answer is lost.</summary>
    public bool Lost { get; set; }

    /// <summary>Tokens that open no live data any more.</summary>
    public HashSet<string> Refused { get; } = [];

    /// <summary>Tokens whose tickets do not open a connection.</summary>
    public HashSet<string> RefusedTickets { get; } = [];

    public int Handshakes { get; private set; }

    public async Task StartAsync() => (app, Address) = await Web.StartAsync(_ => { }, app =>
    {
        app.UseWebSockets();
        app.Run(AnswerAsync);
    });

    public ValueTask DisposeAsync() => app!.DisposeAsync();

    public List<Call> To(string path) => Calls.Where(one => one.Path == path).ToList();

    public int Connections(string endpoint)
    {
        lock (sockets)
        {
            return sockets.Count(one => one.Endpoint == endpoint);
        }
    }

    /// <summary>The connection to an endpoint that came as number <paramref name="n"/>, from 1.</summary>
    public async Task<FakeSocket> SocketAsync(string endpoint, int n)
    {
        await Until.Async(() => Connections(endpoint) >= n, $"connection {n} to {endpoint}");
        lock (sockets)
        {
            return sockets.Where(one => one.Endpoint == endpoint).ElementAt(n - 1);
        }
    }

    private async Task AnswerAsync(HttpContext context)
    {
        var request = context.Request;
        if (context.WebSockets.IsWebSocketRequest)
        {
            var ticket = request.Headers.Authorization.ToString()["Bearer ".Length..];
            Handshakes++;
            if (RefusedTickets.Contains(ticket))
            {
                context.Response.StatusCode = 401;

                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync("traderspost.v1");
            var one = new FakeSocket(socket, request.Path.Value!["/socket/".Length..], ticket);
            lock (sockets)
            {
                sockets.Add(one);
            }

            await one.ServeAsync();

            return;
        }

        var body = await new StreamReader(request.Body).ReadToEndAsync();
        var token = request.Headers.Authorization.ToString().Replace("Bearer ", "", StringComparison.Ordinal);
        var call = new Call(context.Features.Get<IHttpRequestFeature>()!.RawTarget, token, request.Headers["Idempotency-Key"], request.Headers.Cookie, body);
        Calls.Enqueue(call);
        var form = call.Path.StartsWith("/oauth/", StringComparison.Ordinal) ? QueryHelpers.ParseQuery(body) : [];
        var renewal = form.TryGetValue("grant_type", out var kind) && kind == "refresh_token";
        var refresh = form.TryGetValue("refresh_token", out var sent) ? $"{sent}" : "";
        context.Response.Headers.SetCookie = "theirs=1";
        switch (call.Path)
        {
            case "/.well-known/oauth-authorization-server":
                await JsonAsync(200, JsonSerializer.Serialize(new
                {
                    issuer = Address,
                    authorization_endpoint = $"{Address}/oauth/authorize",
                    token_endpoint = $"{Address}/oauth/token",
                    registration_endpoint = $"{Address}/oauth/register",
                    revocation_endpoint = $"{Address}/oauth/revoke",
                }));
                break;
            case "/oauth/register":
                await JsonAsync(201, """{"client_id": "tp-app"}""");
                break;
            case "/oauth/revoke":
                break;
            case var path when Silent && (renewal || path != "/oauth/token"):
                context.Abort();
                break;
            case "/oauth/token" when renewal && Busy:
                await JsonAsync(429, """{"error": "temporarily_unavailable"}""");
                break;
            case "/oauth/token" when renewal && !RefreshTokens.TryRemove(refresh, out _):
                await JsonAsync(400, """{"error": "invalid_grant"}""");
                break;
            case "/oauth/token":
                var n = Interlocked.Increment(ref count);
                RefreshTokens[$"refresh-{n}"] = true;
                if (Lost)
                {
                    context.Abort();
                    break;
                }

                await JsonAsync(200, JsonSerializer.Serialize(new { access_token = $"access-{n}", refresh_token = $"refresh-{n}", expires_in = Lasts, scope = "read:account" }));
                break;
            case var path when Closed || (path == "/v1/streaming/sessions" && Refused.Contains(token)):
                await JsonAsync(401, """{"type": "about:blank", "title": "Over", "status": 401, "code": "unauthorized", "detail": "Over."}""", "application/problem+json");
                break;
            case "/v1/account":
                await JsonAsync(200, Account);
                break;
            case "/v1/streaming/sessions":
                await JsonAsync(201, Session(token));
                break;
            case var path when path.EndsWith("/orders", StringComparison.Ordinal):
                await JsonAsync(201, """{"order": {"id": "o1"}}""");
                break;
            default:
                await JsonAsync(200, JsonSerializer.Serialize(new { asked = call.Target }));
                break;
        }

        Task JsonAsync(int status, string text, string type = "application/json")
        {
            context.Response.StatusCode = status;
            context.Response.ContentType = type;

            return context.Response.WriteAsync(text);
        }
    }

    private string Session(string token)
    {
        var at = Address.Replace("http:", "ws:", StringComparison.Ordinal);
        object Endpoint(string name) => new { url = $"{at}/socket/{name}", ticket = token, expires_at = "2099-01-01T00:00:00Z" };

        return JsonSerializer.Serialize(new
        {
            subprotocol = "traderspost.v1",
            endpoints = new { market = Endpoint("market"), trading = Endpoint("trading") },
            accounts = Array.Empty<string>(),
            extra = new { },
            limits = new { max_connections = 2, max_subscriptions = 25, max_symbols = 100, max_message_bytes = 16384 },
        });
    }
}
