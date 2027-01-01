using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using TradersPost.OAuth;

namespace TradersPost.Relay.Internal;

/// <summary>Talks to TradersPost. All people share one HTTP client, so it remembers nothing: no cookies and no headers.</summary>
internal sealed class Upstream(RelayOptions options, ILogger<Upstream> log) : IDisposable
{
    private static readonly UriCreationOptions AsItCame = new() { DangerousDisablePathAndQueryCanonicalization = true };
    private readonly HttpClient http = MakeHttpClient();

    public string Address { get; } = options.Api.TrimEnd('/');

    /// <summary>It sends a call once and never again by itself.</summary>
    public static HttpClient MakeHttpClient() => new(new SendOnce(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,

        // Else the tracing headers of the client would go along.
        ActivityHeadersPropagator = null,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxConnectionsPerServer = Room.Here.Calls,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }))
    {
        Timeout = Times.Call,
    };

    public TradersPostClient Client(Func<Task<string>> token) => new(new TradersPostClientOptions
    {
        BaseUrl = Address,
        HttpClient = http,
        TokenProvider = _ => token(),
    });

    public OAuthClient OAuth(Registered? app = null)
    {
        var with = new OAuthOptions { BaseUrl = Address, HttpClient = http, ClientId = app?.ClientId };

        return new OAuthClient(app is null ? with : with.WithMetadata(app.Metadata));
    }

    /// <summary>Sends a call of the client on, once. It is never repeated: an order without an answer may have reached the broker.</summary>
    public async Task<(HttpResponseMessage Answer, byte[] Content)> SendAsync(string method, string target, IEnumerable<KeyValuePair<string, string>> headers, string token, byte[] body)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(Address + target, AsItCame));
        request.Content = new ByteArrayContent(body);
        foreach (var (name, value) in headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                request.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            // It takes no token: a call that is on its way is not cut off when the client gives up.
            var answer = await http.SendAsync(request);

            return (answer, await answer.Content.ReadAsByteArrayAsync());
        }
        catch (Exception none) when (none is HttpRequestException or OperationCanceledException)
        {
            log.LogWarning("TradersPost did not answer a call: {Why}", none.Message);

            throw new RefusedException((int)HttpStatusCode.GatewayTimeout, "no_answer", "TradersPost did not answer. The call may have arrived: look before you repeat it.");
        }
    }

    public void Dispose() => http.Dispose();

    /// <summary>
    /// .NET repeats a request without a body when a connection that it uses again closes before the answer. It never repeats one whose body it has started
    /// to send, so each request gets a body, if only an empty one.
    /// </summary>
    private sealed class SendOnce(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Content ??= new ByteArrayContent([]);

            return base.SendAsync(request, cancellationToken);
        }
    }
}
