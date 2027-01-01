using TradersPost.OAuth;

namespace TradersPost.Relay.Internal;

/// <summary>This server, as an app that TradersPost knows. Tokens are only renewed by the app they were given to.</summary>
internal sealed record Registered(string ClientId, OAuthMetadata Metadata);

/// <summary>The tokens of TradersPost. They leave this server only to TradersPost, and into the store only encrypted.</summary>
internal sealed record Tokens(string Access, string Refresh, string[] Scopes, DateTimeOffset? Ends)
{
    public static Tokens Of(TokenSet set) => new(set.AccessToken, set.RefreshToken, set.Scopes.Select(scope => scope.Value).ToArray(), set.ExpiresAt);

    public bool Expired(DateTimeOffset now) => Ends - now <= Times.RenewBefore;

    // Never with the tokens in it, as it could end up in a log.
    public override string ToString() => nameof(Tokens);
}

/// <summary>What is kept while the person is at TradersPost: what the client asked, and what this server asked for it.</summary>
internal sealed record StartedSignIn(string ClientAddress, string ClientState, string ClientChallenge, Registered App, string State, string CodeVerifier);

/// <summary>What the code of this server stands for, until the client takes its token.</summary>
internal sealed record GivenCode(string ClientAddress, string ClientChallenge, Registered App, Tokens Tokens);

/// <summary>A sign-in as the store has it.</summary>
internal sealed record SavedSession(Registered App, Tokens Tokens, string[] Scopes, DateTimeOffset Ends);

/// <summary>Whose sign-in it is. It is asked once.</summary>
internal sealed record Account(string Id, string Name);

/// <summary>A ticket opens one connection for the device that asked. It is in the store, as the connection can go to another process than the question.</summary>
internal sealed record Ticket(string Session, string Endpoint);
