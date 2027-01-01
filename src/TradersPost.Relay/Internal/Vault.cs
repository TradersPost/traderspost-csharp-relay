using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TradersPost.Relay.Internal;

/// <summary>The store did not answer, or said no. <c>InnerException</c> says why.</summary>
internal sealed class StoreFailedException(Exception why) : Exception($"The store failed: {why.Message}", why);

/// <summary>
/// Encrypts what goes into the store, with AES-256-GCM. The key of a value is sealed with it, so nobody who can write to the store can put the sign-in of
/// one person in the place of another.
/// </summary>
internal sealed class Vault
{
    private const int ShortestSecret = 32;
    private const int TimeSize = 8;
    private static readonly int NonceSize = AesGcm.NonceByteSizes.MaxSize;
    private static readonly int TagSize = AesGcm.TagByteSizes.MaxSize;

    private readonly IRelayStore store;
    private readonly byte[] key;
    private readonly Times times;

    public Vault(IRelayStore? store, string? secret, Times times)
    {
        if (store is null)
        {
            (store, secret) = (new MemoryRelayStore(), Secrets.Make());
        }

        if (secret is null || secret.Length < ShortestSecret)
        {
            throw new ArgumentException("A store needs a Secret of 32 characters or more, such as what `openssl rand -hex 32` prints.", nameof(secret));
        }

        this.store = store;
        this.times = times;
        key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32, info: "traderspost server store"u8.ToArray());
    }

    public Task SaveAsync<T>(string at, T value, DateTimeOffset ends)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value);
        var plain = new byte[TimeSize + json.Length];

        // When it ends is sealed too, for a store that gives a value for too long.
        BinaryPrimitives.WriteInt64BigEndian(plain, ends.ToUnixTimeSeconds());
        json.CopyTo(plain, TimeSize);

        return AskAsync(async stop =>
        {
            await store.PutAsync(at, Seal(at, plain), ends, stop);

            return true;
        });
    }

    /// <summary>The value, or null when there is none. One that was sealed with another secret counts as none, so that people sign in again.</summary>
    public async Task<T?> LoadAsync<T>(string at)
        where T : class
    {
        var plain = await AskAsync(stop => store.GetAsync(at, stop)) is { Length: > 0 } kept ? Open(at, kept) : null;

        return plain is null || times.Now.ToUnixTimeSeconds() >= BinaryPrimitives.ReadInt64BigEndian(plain)
            ? null
            : JsonSerializer.Deserialize<T>(plain.AsSpan(TimeSize));
    }

    /// <summary>Loads a value that works once.</summary>
    public async Task<T?> TakeAsync<T>(string at)
        where T : class
    {
        var value = await LoadAsync<T>(at);

        return value is not null && await DeleteAsync(at) ? value : null;
    }

    public Task<bool> DeleteAsync(string at) => AskAsync(stop => store.DeleteAsync(at, stop));

    public Task<IReadOnlyList<string>> KeysAsync(string prefix) => AskAsync(stop => store.KeysAsync(prefix, stop));

    public Task<bool> ClaimAsync(string at, string holder, TimeSpan lasts) => AskAsync(stop => store.ClaimAsync(at, holder, lasts, stop));

    /// <summary>Waits until this process has the key for itself, and gives it back at the end.</summary>
    public async Task<T> AloneAsync<T>(string at, TimeSpan lasts, ILogger log, Func<Task<T>> work)
    {
        var holder = Secrets.Make();
        for (var left = 2 * lasts; !await ClaimAsync(at, holder, lasts); left -= TimeSpan.FromMilliseconds(200))
        {
            if (left <= TimeSpan.Zero)
            {
                throw RefusedException.NotReady();
            }

            await Task.Delay(200);
        }

        try
        {
            return await work();
        }
        finally
        {
            await GiveBackAsync(at, holder, log);
        }
    }

    public async Task GiveBackAsync(string at, string holder, ILogger log)
    {
        try
        {
            await ClaimAsync(at, holder, TimeSpan.Zero);
        }
        catch (StoreFailedException failed)
        {
            log.LogWarning(failed.InnerException, "A claim was not given back, and runs out by itself");
        }
    }

    private static async Task<T> AskAsync<T>(Func<CancellationToken, Task<T>> ask)
    {
        using var stop = new CancellationTokenSource(Times.Store);
        try
        {
            // Also when the store does not look at the token.
            return await ask(stop.Token).WaitAsync(Times.Store);
        }
        catch (Exception why)
        {
            throw new StoreFailedException(why);
        }
    }

    private byte[] Seal(string at, byte[] plain)
    {
        var kept = new byte[NonceSize + plain.Length + TagSize];
        var nonce = kept.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, kept.AsSpan(NonceSize, plain.Length), kept.AsSpan(NonceSize + plain.Length), Encoding.UTF8.GetBytes(at));

        return kept;
    }

    private byte[]? Open(string at, byte[] kept)
    {
        if (kept.Length < NonceSize + TimeSize + TagSize)
        {
            return null;
        }

        var plain = new byte[kept.Length - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        try
        {
            aes.Decrypt(kept.AsSpan(0, NonceSize), kept.AsSpan(NonceSize, plain.Length), kept.AsSpan(NonceSize + plain.Length), plain, Encoding.UTF8.GetBytes(at));

            return plain;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }
}
