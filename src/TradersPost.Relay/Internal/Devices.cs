using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using TradersPost.Streaming;

namespace TradersPost.Relay.Internal;

/// <summary>Where the devices of people connect for live data.</summary>
internal sealed class Devices(People people)
{
    private const string Protocol = "traderspost.v1";

    /// <summary>A ticket opens one connection, soon after it was given.</summary>
    private static readonly TimeSpan TicketLasts = TimeSpan.FromMinutes(1);

    private static readonly Dictionary<string, StreamEndpoint> Endpoints = new()
    {
        ["market"] = StreamEndpoint.Market,
        ["trading"] = StreamEndpoint.Trading,
        ["events"] = StreamEndpoint.Events,
    };

    private readonly string address = $"ws{people.Options.Address.TrimEnd('/')["http".Length..]}";
    private int count;

    /// <summary>How many may be connected to this process.</summary>
    public int Most { get; set; } = Room.Here.Devices;

    /// <summary>
    /// The answer for the call that opens the live data. It went to TradersPost with the token of the device, so somebody who lost access gets no further. Here
    /// the addresses and the tickets of TradersPost are replaced by those of this server.
    /// </summary>
    public async Task<byte[]> SessionAsync(Session who, byte[] content)
    {
        if (Json.Read(content) is not { } body || Json.Object(body, "endpoints") is not { ValueKind: JsonValueKind.Object } theirs)
        {
            throw new RefusedException(502, "traderspost_failed", "TradersPost did not do this.");
        }

        var ends = people.Times.Now + TicketLasts;
        var ours = new List<(string, object?)>();
        foreach (var endpoint in theirs.EnumerateObject().Where(one => one.Value.ValueKind == JsonValueKind.Object))
        {
            var secret = Secrets.Make();
            await people.Vault.SaveAsync($"ticket/{Secrets.Hash(secret)}", new Ticket(who.Key, endpoint.Name), ends);
            var changed = Json.With(endpoint.Value, ("url", $"{address}/stream/{endpoint.Name}"), ("ticket", secret), ("expires_at", Times.Written(ends)));
            ours.Add((endpoint.Name, Json.Read(changed)));
        }

        return Json.With(body, ("endpoints", Json.Read(Json.With(default, [.. ours]))));
    }

    /// <summary>The sign-in of a ticket, once, or null when it is not for this endpoint or too old, or the person signed out.</summary>
    public async Task<Session?> TakeAsync(string secret, StreamEndpoint endpoint) =>
        await people.Vault.TakeAsync<Ticket>($"ticket/{Secrets.Hash(secret)}") is { } one && Endpoints.TryGetValue(one.Endpoint, out var is_) && is_ == endpoint
            ? await people.Sessions.FindAsync(one.Session, now: true)
            : null;

    /// <summary>Where a device connects. A browser can send the ticket only as a protocol, and others send a header. It is not a cookie, so any page may ask.</summary>
    public async Task ConnectAsync(HttpContext context, string name)
    {
        if (!Endpoints.TryGetValue(name, out var endpoint) || !context.WebSockets.IsWebSocketRequest)
        {
            throw Gate.NotFound();
        }

        try
        {
            if (Interlocked.Increment(ref count) > Most)
            {
                people.Log.LogWarning("This process has {Count} devices, and takes no more", Most);

                // The ticket still counts. Its connection is closed, as one that stays open would take the room of another.
                context.Response.Headers.Connection = "close";

                throw new RefusedException(503, "too_many_connections", "Try again in a moment.");
            }

            var protocols = context.WebSockets.WebSocketRequestedProtocols;
            var ticket = protocols.LastOrDefault(one => one.StartsWith("ticket.", StringComparison.Ordinal))?["ticket.".Length..]
                ?? context.Request.Headers.Authorization.ToString().Split(' ', 2)[^1];
            var who = await TakeAsync(ticket, endpoint) ?? throw new RefusedException(401, "unauthorized", "Open a new streaming session.");
            var member = await people.JoinedAsync(who);

            // Devices ping by themselves.
            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = protocols.Contains(Protocol) ? Protocol : null,
                KeepAliveInterval = Timeout.InfiniteTimeSpan,
            });
            await new Device(who, member, endpoint, socket, this).ServeAsync();
        }
        finally
        {
            Interlocked.Decrement(ref count);
        }
    }
}
