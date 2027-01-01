namespace TradersPost.Relay;

/// <summary>
/// Keeps what this server must still know after it slept or started again, and shares it with the other processes of the app. Make one for the database
/// that you have. The values are encrypted before they come here, so it only has to keep bytes.
/// </summary>
public interface IRelayStore
{
    /// <summary>The value of a key, or null when there is none or its time is over.</summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">Ends after a few seconds.</param>
    Task<byte[]?> GetAsync(string key, CancellationToken cancellationToken);

    /// <summary>Keeps a value until <paramref name="ends"/>, in place of the one before.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    /// <param name="ends">When it is over, in UTC.</param>
    /// <param name="cancellationToken">Ends after a few seconds.</param>
    Task PutAsync(string key, byte[] value, DateTimeOffset ends, CancellationToken cancellationToken);

    /// <summary>Takes a value away, and says whether there was one. Of two calls at the same time only one may hear that there was.</summary>
    /// <param name="key">The key.</param>
    /// <param name="cancellationToken">Ends after a few seconds.</param>
    Task<bool> DeleteAsync(string key, CancellationToken cancellationToken);

    /// <summary>The keys that begin with <paramref name="prefix"/>. Only a server that is always on asks.</summary>
    /// <param name="prefix">How they begin.</param>
    /// <param name="cancellationToken">Ends after a few seconds.</param>
    Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken);

    /// <summary>
    /// Gives a key to <paramref name="holder"/> for as long as <paramref name="lasts"/> says, and says whether it did. It does not when another holder has
    /// the key and their time is not over. The one who has it may claim it again, for longer, and gives it back with zero. It must do this in one step, as an
    /// SQL <c>INSERT ... ON CONFLICT ... DO UPDATE ... WHERE</c> does. Claims and values are apart: a key can have both.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="holder">Who wants it.</param>
    /// <param name="lasts">For how long.</param>
    /// <param name="cancellationToken">Ends after a few seconds.</param>
    Task<bool> ClaimAsync(string key, string holder, TimeSpan lasts, CancellationToken cancellationToken);
}
