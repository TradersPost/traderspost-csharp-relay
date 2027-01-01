using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace TradersPost.Relay.Internal;

/// <summary>Stands between the client of this app and TradersPost, and answers what is for it. The rest goes on to the endpoints of your own.</summary>
internal sealed class Gate(RequestDelegate next, People people, SignIn signIn, Calls calls, Devices devices)
{
    public static RefusedException NotFound() => new(404, "not_found", "There is nothing here.");

    public async Task InvokeAsync(HttpContext context)
    {
        var (request, response) = (context.Request, context.Response);

        // Any page may ask, as only the client has a token. There are no cookies.
        response.Headers.AccessControlAllowOrigin = "*";
        response.Headers.AccessControlExposeHeaders = "*";
        if (HttpMethods.IsOptions(request.Method) && request.Headers.ContainsKey("Access-Control-Request-Method"))
        {
            response.StatusCode = 204;
            response.Headers.AccessControlAllowMethods = "GET, POST, PUT, PATCH, DELETE";
            response.Headers.AccessControlAllowHeaders = request.Headers.AccessControlRequestHeaders;
            response.Headers.AccessControlMaxAge = "600";

            return;
        }

        try
        {
            await RouteAsync(context);
            if (response is { HasStarted: false, StatusCode: 404 } && context.GetEndpoint() is null)
            {
                throw NotFound();
            }
        }
        catch (Exception why) when (!response.HasStarted)
        {
            await RefusalOf(why).WriteAsync(response);
        }
        catch (Exception why)
        {
            people.Log.LogError(why, "A request failed after its answer began");
            context.Abort();
        }
    }

    private Task RouteAsync(HttpContext context)
    {
        // As it came. ASP.NET decodes the path and resolves the dots in it, so what it shows is not what would be sent.
        var target = context.Features.Get<IHttpRequestFeature>()!.RawTarget;
        var path = target.Split('?', 2)[0];
        if (path.StartsWith("/v1/", StringComparison.Ordinal))
        {
            return calls.PassOnAsync(context, path, target);
        }

        // One that says one thing and means another reaches nothing.
        if (Paths.LeadElsewhere(path) || context.Request.Path.StartsWithSegments("/v1"))
        {
            throw NotFound();
        }

        return (context.Request.Method, path) switch
        {
            ("GET", "/.well-known/oauth-authorization-server") => signIn.AboutAsync(context),
            ("POST", "/oauth/register") => SignIn.RegisterAsync(context),
            ("GET", "/oauth/authorize") => signIn.AuthorizeAsync(context),
            ("GET", "/oauth/back") => signIn.ComeBackAsync(context),
            ("POST", "/oauth/token") => signIn.TokenAsync(context),
            ("POST", "/oauth/revoke") => signIn.RevokeAsync(context),
            ("GET", _) when path.StartsWith("/stream/", StringComparison.Ordinal) => devices.ConnectAsync(context, path["/stream/".Length..]),
            _ => next(context),
        };
    }

    private RefusedException RefusalOf(Exception why)
    {
        switch (why)
        {
            case RefusedException no:
                return no;
            case TradersPostException { InnerException: RefusedException no }:
                return no; // there was no token for a call of your own
            case StoreFailedException:
                people.Log.LogWarning("{Why}", why.Message);

                return RefusedException.NotReady();
            case BadHttpRequestException bad:
                return new RefusedException(bad.StatusCode, "invalid_request", "The call is not as it should be.");
            case TradersPostException:
                // TradersPost refused a call of your own, or did not answer.
                people.Log.LogWarning("TradersPost did not do something: {Why}", why.Message);

                return new RefusedException(why is TradersPostApiException { Status: >= 400 } refused ? refused.Status : 502, "traderspost_failed", "TradersPost did not do this.");
            default:
                people.Log.LogError(why, "A request failed");

                return new RefusedException(500, "failed", "This did not work.");
        }
    }
}
