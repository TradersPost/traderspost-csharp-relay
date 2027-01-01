using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.WebUtilities;
using TradersPost.OAuth;

namespace TradersPost.Relay.Internal;

/// <summary>
/// The sign-in, as the client sees it. To the client this server looks like TradersPost. But the tokens of TradersPost stay here. The client gets a token of this
/// server, which opens nothing else. It is sent in a header and never in a cookie, so no other page can use it and there is nothing to forge.
/// </summary>
internal sealed partial class SignIn
{
    private readonly People people;
    private readonly Upstream api;
    private readonly Vault vault;
    private readonly RelayOptions options;
    private readonly string address;
    private readonly string back;
    private readonly string registeredAt;
    private readonly Together<Registered> registered;

    public SignIn(People people, Upstream api, Vault vault)
    {
        (this.people, this.api, this.vault, options) = (people, api, vault, people.Options);
        address = options.Address.TrimEnd('/');
        back = $"{address}/oauth/back";

        // Where the store has this server as an app. It is another app when its address changes.
        registeredAt = $"app/{Secrets.Hash($"{api.Address} {address} {options.Name}")}";
        registered = new Together<Registered>(RegisterAsync);
    }

    private DateTimeOffset Now => people.Times.Now;

    public Task AboutAsync(HttpContext context) => context.Response.WriteAsJsonAsync(new Dictionary<string, object>
    {
        ["issuer"] = address,
        ["authorization_endpoint"] = $"{address}/oauth/authorize",
        ["token_endpoint"] = $"{address}/oauth/token",
        ["registration_endpoint"] = $"{address}/oauth/register",
        ["revocation_endpoint"] = $"{address}/oauth/revoke",
        ["response_types_supported"] = new[] { "code" },
        ["grant_types_supported"] = new[] { "authorization_code" },
        ["code_challenge_methods_supported"] = new[] { "S256" },
        ["token_endpoint_auth_methods_supported"] = new[] { "none" },
        ["authorization_response_iss_parameter_supported"] = true,
    });

    /// <summary>There is one client, this app's own.</summary>
    public static Task RegisterAsync(HttpContext context)
    {
        context.Response.StatusCode = 201;

        return context.Response.WriteAsJsonAsync(new Dictionary<string, string> { ["client_id"] = "client", ["token_endpoint_auth_method"] = "none" });
    }

    /// <summary>Sends the person on to TradersPost. The client proves with its challenge that it is the one that asked.</summary>
    public async Task AuthorizeAsync(HttpContext context)
    {
        var asked = context.Request.Query;
        var client = asked["redirect_uri"].ToString();
        if (!options.ClientAddresses.Select(WithoutPort).Contains(WithoutPort(client)))
        {
            throw new RefusedException(400, "invalid_request", "This address is not one of the client of this app.");
        }

        var challenge = asked["code_challenge"].ToString();
        if (asked["code_challenge_method"] != "S256" || challenge.Length == 0)
        {
            throw new RefusedException(400, "invalid_request", "A sign-in needs a code challenge.");
        }

        var app = await registered.RunAsync();
        var wanted = asked["scope"].ToString().Split(' ');
        var scopes = options.Scopes.Where(scope => wanted.Contains(scope.Value)).DefaultIfEmpty(Scope.ReadAccount).ToList();
        using var oauth = api.OAuth(app);
        var ours = oauth.NewAuthorizationRequest(back, scopes);

        // In the store, as this server can fall asleep or the person can come back to another process.
        var kept = new StartedSignIn(client, asked["state"].ToString(), challenge, app, ours.State, ours.CodeVerifier);
        await vault.SaveAsync($"signin/{Secrets.Hash(ours.State)}", kept, Now + Times.SignIn);
        Redirect(context, $"{ours.Url}");
    }

    /// <summary>TradersPost sends the person here. The tokens stay, and the client gets a code of this server.</summary>
    public async Task ComeBackAsync(HttpContext context)
    {
        var asked = await vault.TakeAsync<StartedSignIn>($"signin/{Secrets.Hash(context.Request.Query["state"].ToString())}")
            ?? throw new RefusedException(400, "invalid_request", "This sign-in is over. Start it again.");
        var answer = new QueryBuilder { { "state", asked.ClientState }, { "iss", address } };
        try
        {
            using var oauth = api.OAuth(asked.App);
            var theirs = OAuthClient.ParseCallback($"{back}{context.Request.QueryString}", asked.State, asked.App.Metadata.Issuer);
            var tokens = Tokens.Of(await oauth.ExchangeAsync(theirs, back, asked.CodeVerifier));
            var code = Secrets.Make();
            await vault.SaveAsync($"code/{Secrets.Hash(code)}", new GivenCode(asked.ClientAddress, asked.ClientChallenge, asked.App, tokens), Now + Times.SignIn);
            await vault.SaveAsync(registeredAt, asked.App, Now + Times.Registered);
            answer.Add("code", code);
        }
        catch (TradersPostException no)
        {
            answer.Add("error", no is OAuthException { Code: "access_denied" } ? "access_denied" : "server_error");
        }

        Redirect(context, asked.ClientAddress + (asked.ClientAddress.Contains('?') ? "&" : "?") + $"{answer}"[1..]);
    }

    /// <summary>Takes the code, once, for a token of this server.</summary>
    public async Task TokenAsync(HttpContext context)
    {
        var sent = await FormAsync(context.Request);
        var code = await vault.TakeAsync<GivenCode>($"code/{Secrets.Hash(sent("code"))}");
        if (code is null || sent("redirect_uri") != code.ClientAddress || !Secrets.Same(OAuthClient.CodeChallenge(sent("code_verifier")), code.ClientChallenge))
        {
            context.Response.StatusCode = 400;
            await context.Response.WriteAsJsonAsync(new Dictionary<string, string> { ["error"] = "invalid_grant" });

            return;
        }

        var token = Secrets.Make();
        var made = new SavedSession(code.App, code.Tokens, code.Tokens.Scopes, Now + Times.Session);
        await vault.SaveAsync($"session/{Secrets.Hash(token)}", made, made.Ends);
        var who = people.Sessions.Remember(Secrets.Hash(token), made);
        if (options.AlwaysOn)
        {
            // Your own code starts at the sign-in, and not only when the client first asks for something.
            people.JoinSoon(who);
        }

        context.Response.Headers.CacheControl = "no-store";
        await context.Response.WriteAsJsonAsync(new Dictionary<string, object>
        {
            ["access_token"] = token,
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)Times.Session.TotalSeconds,
            ["scope"] = string.Join(' ', made.Scopes),
        });
    }

    /// <summary>Signs out: here, and at TradersPost.</summary>
    public async Task RevokeAsync(HttpContext context)
    {
        if (await people.Sessions.FindAsync(Secrets.Hash((await FormAsync(context.Request))("token"))) is not { } who)
        {
            return;
        }

        // A renewal that is going on ends first, and the tokens are read again, as another process may have renewed them.
        await vault.AloneAsync($"renew/{who.Key}", Times.Renewal, people.Log, async () =>
        {
            var kept = await vault.LoadAsync<SavedSession>(who.At);
            await people.Sessions.ForgetAsync(who);
            if (kept is not null)
            {
                using var oauth = api.OAuth(who.App);
                await oauth.RevokeAsync(kept.Tokens.Refresh.Length > 0 ? kept.Tokens.Refresh : kept.Tokens.Access);
            }

            return true;
        });
    }

    private static async Task<Func<string, string>> FormAsync(HttpRequest request)
    {
        var sent = QueryHelpers.ParseQuery(Encoding.UTF8.GetString(await Calls.BodyAsync(request)));

        return name => sent.TryGetValue(name, out var value) ? value.ToString() : "";
    }

    private static void Redirect(HttpContext context, string to)
    {
        context.Response.StatusCode = 302;
        context.Response.Headers.Location = to;
    }

    /// <summary>On this computer the port can change, so it does not count there.</summary>
    private static string WithoutPort(string address) => Here().Match(address) is { Success: true } here ? $"{here.Groups[1]}/" : address;

    [GeneratedRegex(@"^(http://(?:localhost|127\.0\.0\.1))(?::[0-9]+)?/?\z")]
    private static partial Regex Here();

    /// <summary>Makes this server known to TradersPost, at the first sign-in.</summary>
    private async Task<Registered> RegisterAsync()
    {
        if (await vault.LoadAsync<Registered>(registeredAt) is { } known)
        {
            return known;
        }

        using var unknown = api.OAuth();
        var metadata = await unknown.DiscoverAsync();
        using var oauth = api.OAuth(new Registered("", metadata));
        var made = new Registered((await oauth.RegisterAsync(options.Name, [back])).ClientId, metadata);
        await vault.SaveAsync(registeredAt, made, Now + Times.Registered);

        return made;
    }
}
