using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace TradersPost.Relay.Internal;

/// <summary>The sign-ins. They are in the store, and those that this process used are here too. <c>left</c> is told when one is over.</summary>
internal sealed class Sessions(Upstream api, Vault vault, Times times, ILogger log, Action<Session> left)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Session> known = [];

    /// <summary>Who sent the request. It is a 401 when nobody is signed in.</summary>
    public async Task<Session> OfAsync(HttpRequest request)
    {
        var sent = request.Headers.Authorization.ToString().Split(' ', 2);
        var token = sent.Length == 2 && sent[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? sent[1].Trim() : "";

        return (token.Length > 0 ? await FindAsync(Secrets.Hash(token)) : null) ?? throw RefusedException.Nobody();
    }

    /// <summary>A sign-in by its key, or null when there is none. What this process knows is compared with the store once a minute, or <paramref name="now"/>.</summary>
    public async Task<Session?> FindAsync(string key, bool now = false)
    {
        Session? who;
        lock (gate)
        {
            if (known.TryGetValue(key, out who) && who.Ends > times.Now && !now && times.Now - who.Checked < times.CheckEvery)
            {
                return who;
            }
        }

        if (who is not null && who.Ends <= times.Now)
        {
            Drop(who);

            return null;
        }

        SavedSession? saved;
        try
        {
            saved = await vault.LoadAsync<SavedSession>($"session/{key}");
        }
        catch (StoreFailedException failed) when (who is not null)
        {
            log.LogWarning(failed.InnerException, "The store did not say whether a sign-in still counts, so it does");

            return who;
        }

        if (saved is not null)
        {
            return Remember(key, saved);
        }

        if (who is not null)
        {
            Drop(who);
        }

        return null;
    }

    /// <summary>Makes the one session of this process for a sign-in. Two would renew the same token.</summary>
    public Session Remember(string key, SavedSession saved)
    {
        List<Session> old;
        Session? who;
        lock (gate)
        {
            if (known.TryGetValue(key, out who))
            {
                who.Checked = times.Now;

                return who;
            }

            old = known.Values.Where(one => one.Ends <= times.Now).ToList();
            known[key] = who = new Session(key, saved, api, vault, times, log);
        }

        old.ForEach(Drop);

        return who;
    }

    /// <summary>Ends a sign-in, here and in the store. The other processes find out within a minute.</summary>
    public async Task ForgetAsync(Session who)
    {
        foreach (var at in new[] { who.At, who.PersonAt })
        {
            try
            {
                await vault.DeleteAsync(at);
            }
            catch (StoreFailedException failed)
            {
                log.LogWarning(failed.InnerException, "A sign-in that is over is still in the store");
            }
        }

        Drop(who);
    }

    /// <summary>Ends a sign-in in this process.</summary>
    public void Drop(Session who)
    {
        lock (gate)
        {
            if (known.TryGetValue(who.Key, out var one) && one == who)
            {
                known.Remove(who.Key);
            }
        }

        left(who);
    }

    /// <summary>Those that this process knows, by their key in the store.</summary>
    public Dictionary<string, Session> Known()
    {
        lock (gate)
        {
            return known.Values.ToDictionary(who => who.At);
        }
    }
}
