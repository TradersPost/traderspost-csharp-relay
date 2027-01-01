using System.Text.RegularExpressions;
using TradersPost.Relay.Internal;

namespace TradersPost.Relay;

/// <summary>A call that the client may make, such as <c>new Allow("POST", "/v1/connection-accounts/[^/]+/orders")</c>.</summary>
/// <param name="method">The method, such as GET.</param>
/// <param name="path">A regular expression for the whole path, as it is sent: a slash in a symbol is <c>%2F</c>. It cannot look ahead or behind.</param>
public sealed class Allow(string method, string path)
{
    // It takes no longer for a path that somebody made to be slow.
    private readonly Regex path = new($@"^(?:{path})\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private readonly string method = method;

    /// <summary>Whether it is this call. One that leads to another path is none, whatever the pattern says.</summary>
    /// <param name="method">The method of the call.</param>
    /// <param name="path">The path of the call, as it was sent and without the query.</param>
    public bool Matches(string method, string path) => method == this.method && !Paths.LeadElsewhere(path) && this.path.IsMatch(path);
}
