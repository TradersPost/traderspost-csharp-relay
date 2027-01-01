using Microsoft.Extensions.Logging;
using TradersPost.OAuth;

namespace TradersPost.Relay.Internal;

/// <summary>A device that is signed in, as this process knows it. The store has the truth.</summary>
internal sealed class Session
{
    private readonly Upstream api;
    private readonly Vault vault;
    private readonly Times times;
    private readonly ILogger log;
    private readonly Together<string> renewing;
    private volatile Tokens tokens;

    public Session(string key, SavedSession saved, Upstream api, Vault vault, Times times, ILogger log)
    {
        Key = key;
        App = saved.App;
        Scopes = saved.Scopes;
        Ends = saved.Ends;
        Checked = times.Now;
        tokens = saved.Tokens;
        this.api = api;
        this.vault = vault;
        this.times = times;
        this.log = log;
        renewing = new Together<string>(RenewAsync);
    }

    public string Key { get; }

    public Registered App { get; }

    public string[] Scopes { get; }

    public DateTimeOffset Ends { get; }

    public string At => $"session/{Key}";

    public string PersonAt => $"person/{Key}";

    /// <summary>When the store last said that it still counts. Under the lock of <see cref="Sessions"/>.</summary>
    public DateTimeOffset Checked { get; set; }

    /// <summary>The person, once they are looked up. This and the next two are under the lock of <see cref="People"/>.</summary>
    public Member? Member { get; set; }

    /// <summary>One that is over joins nobody.</summary>
    public bool Over { get; set; }

    public Together<Member>? Joining { get; set; }

    /// <summary>
    /// The token for TradersPost, renewed when it is about to end. The renewal goes on when the caller gives up. After a renewal the access token from before
    /// works until its own end, so another process can go on with it.
    /// </summary>
    public Task<string> AccessTokenAsync() => tokens is var now && now.Expired(times.Now) ? renewing.RunAsync() : Task.FromResult(now.Access);

    // Only with the claim, as a refresh token works once.
    private Task<string> RenewAsync() => vault.AloneAsync($"renew/{Key}", Times.Renewal, log, async () =>
    {
        var saved = await vault.LoadAsync<SavedSession>(At) ?? throw RefusedException.SignInEnded();
        tokens = saved.Tokens;
        if (!saved.Tokens.Expired(times.Now))
        {
            return saved.Tokens.Access; // another process renewed it
        }

        if (saved.Tokens.Refresh.Length == 0)
        {
            throw RefusedException.SignInEnded();
        }

        try
        {
            using var oauth = api.OAuth(App);
            tokens = Tokens.Of(await oauth.RefreshAsync(saved.Tokens.Refresh));
        }
        catch (OAuthException no) when (no.Status is >= 400 and < 500 and not 429)
        {
            await vault.DeleteAsync(At);

            throw RefusedException.SignInEnded();
        }
        catch (TradersPostException no)
        {
            // It is tried again at the next call. When TradersPost did renew it and only the answer was lost, that ends the sign-in, which nobody could have
            // used any more. When it did not, such as while it was down, nobody is signed out.
            log.LogWarning("A token was not renewed, and is tried again: {Why}", no.Message);

            throw RefusedException.NotReady();
        }

        await SaveAsync(saved with { Tokens = tokens });

        return tokens.Access;
    });

    /// <summary>Keeps the new tokens. Without it the sign-in ends with this process, so it tries more than once.</summary>
    private async Task SaveAsync(SavedSession saved)
    {
        for (var left = 2; ; left--)
        {
            try
            {
                await vault.SaveAsync(At, saved, saved.Ends);

                return;
            }
            catch (StoreFailedException failed) when (left == 0)
            {
                log.LogError(failed.InnerException, "New tokens were not saved, so somebody has to sign in again later");

                return;
            }
            catch (StoreFailedException)
            {
                await Task.Delay(500);
            }
        }
    }
}
