using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace TradersPost.Relay;

/// <summary>An answer that says no. The client gets it as an error of TradersPost.</summary>
/// <param name="status">The HTTP status.</param>
/// <param name="code">A name for the reason, for a program.</param>
/// <param name="detail">The reason, for a person.</param>
public sealed class RefusedException(int status, string code, string detail) : Exception(detail)
{
    /// <summary>The HTTP status.</summary>
    public int Status { get; } = status;

    /// <summary>A name for the reason, for a program.</summary>
    public string Code { get; } = code;

    internal Task WriteAsync(HttpResponse response)
    {
        var (title, detail) = (ReasonPhrases.GetReasonPhrase(Status), Message);
        response.StatusCode = Status;

        return response.WriteAsJsonAsync(new { type = "about:blank", title, status = Status, code = Code, detail }, options: null, "application/problem+json");
    }

    internal static RefusedException Nobody() => new(401, "unauthorized", "Sign in first.");

    internal static RefusedException SignInEnded() => new(401, "unauthorized", "The sign-in has ended. Sign in again.");

    // Not a 401, as the client would sign out. The call was not sent.
    internal static RefusedException NotReady() => new(503, "not_ready", "Nothing was sent. Try again in a moment.");
}
