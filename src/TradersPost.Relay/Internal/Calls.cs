using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TradersPost.Relay.Internal;

/// <summary>Passes the allowed calls on to TradersPost.</summary>
internal sealed class Calls(People people, Upstream api, Devices devices)
{
    private const int Largest = 1 << 20;
    private static readonly string[] SentOn = ["Accept", "Content-Type", "Idempotency-Key"];
    private static readonly string[] SentBack = ["Content-Type", "Retry-After", "X-Request-Id"];

    /// <summary>What the client sent, when it is not too large.</summary>
    public static async Task<byte[]> BodyAsync(HttpRequest request)
    {
        var tooLarge = new RefusedException(413, "too_large", "The call is too large.");
        if (request.ContentLength > Largest)
        {
            throw tooLarge;
        }

        var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        try
        {
            // Kestrel ends one that comes too slowly.
            while (await request.Body.ReadAsync(buffer) is var size and > 0)
            {
                body.Write(buffer, 0, size);
                if (body.Length > Largest)
                {
                    throw tooLarge;
                }
            }
        }
        catch (Exception lost) when (lost is IOException or OperationCanceledException)
        {
            throw new RefusedException(400, "invalid_request", "The call did not arrive whole.");
        }

        return body.ToArray();
    }

    /// <summary>The target is as it came: nothing in it is decoded, and no dots are resolved.</summary>
    public async Task PassOnAsync(HttpContext context, string path, string target)
    {
        var request = context.Request;
        var who = await people.Sessions.OfAsync(request);
        var options = people.Options;
        if (!options.Allowed.Any(one => one.Matches(request.Method, path)))
        {
            throw new RefusedException(403, "not_allowed_here", "The server of this app does not pass on this call.");
        }

        var body = await BodyAsync(request);

        // Opening live data changes nothing, and is not for your own code.
        var opening = request.Method == "POST" && path == "/v1/streaming/sessions";
        Change? change = null;
        if (request.Method != "GET" && !opening && options is not { Before: null, After: null })
        {
            change = new Change((await people.JoinedAsync(who)).Person, request.Method, path, body);
            if (options.Before is { } before)
            {
                await before(change, context.RequestAborted);
                body = change.Body;
            }
        }

        var headers = SentOn.Where(request.Headers.ContainsKey).Select(name => KeyValuePair.Create(name, request.Headers[name].ToString()));
        var (answer, content) = await api.SendAsync(request.Method, target, headers, await who.AccessTokenAsync(), body);
        using var _ = answer;
        var status = (int)answer.StatusCode;
        if (opening && status == 201)
        {
            content = await devices.SessionAsync(who, content);
            context.Response.Headers.CacheControl = "no-store";
        }

        if (change is not null && options.After is { } after)
        {
            (change.Status, change.Answer) = (status, content);
            try
            {
                // It goes on when the client is gone, as the call was made.
                await after(change, CancellationToken.None);
            }
            catch (Exception fault)
            {
                // The client must hear what came of it.
                people.Log.LogError(fault, "Your own code failed");
            }
        }

        context.Response.StatusCode = status;
        foreach (var name in SentBack)
        {
            if (answer.Headers.TryGetValues(name, out var values) || answer.Content.Headers.TryGetValues(name, out values))
            {
                context.Response.Headers[name] = values.ToArray();
            }
        }

        if (content.Length > 0)
        {
            await context.Response.Body.WriteAsync(content);
        }
    }
}
