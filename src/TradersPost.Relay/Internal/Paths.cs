using System.Text.RegularExpressions;

namespace TradersPost.Relay.Internal;

internal static class Paths
{
    /// <summary>The parts that lead to another path: <c>.</c> and <c>..</c>, also between encoded slashes, and <c>%2e</c>, which stands for a dot.</summary>
    private static readonly Regex Elsewhere = new(
        @"%2e|(?:^|[/\\]|%2f|%5c)\.\.?(?:$|[/\\]|%2f|%5c)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool LeadElsewhere(string path) => Elsewhere.IsMatch(path);
}
