using TradersPost.OAuth;
using TradersPost.Streaming;

namespace TradersPost.Relay;

/// <summary>What an app decides.</summary>
public sealed class RelayOptions
{
    /// <summary>What people see when they allow the app.</summary>
    public required string Name { get; init; }

    /// <summary>The address of TradersPost.</summary>
    public string Api { get; init; } = TradersPostClient.DefaultBaseUrl;

    /// <summary>The public address of this server.</summary>
    public required string Address { get; init; }

    /// <summary>Where a sign-in may go back to. On this computer, as with <c>http://localhost/</c>, the port does not count.</summary>
    public required IReadOnlyList<string> ClientAddresses { get; init; }

    /// <summary>The calls the client may make. Anything else is refused.</summary>
    public required IReadOnlyList<Allow> Allowed { get; init; }

    /// <summary>What the client may ask for.</summary>
    public required IReadOnlyList<Scope> Scopes { get; init; }

    /// <summary>
    /// Keeps the sign-ins, so that they are still there after this server slept or started again, and shares them between processes. Without one they are
    /// in memory, which is for your own computer.
    /// </summary>
    public IRelayStore? Store { get; init; }

    /// <summary>Encrypts what goes into the store: 32 characters or more, and the same in every process. With another one people sign in again.</summary>
    public string? Secret { get; init; }

    /// <summary>
    /// Keeps your own code running for everybody who is signed in, with no client connected. It needs a host that does not sleep. Without it your own
    /// code runs while a client of the person is connected, and then this server holds nothing open and can sleep.
    /// </summary>
    public bool AlwaysOn { get; init; }

    /// <summary>
    /// Called when your own code begins for a person, before anything is heard: each time a client opens live data after there was none, and with
    /// <see cref="AlwaysOn"/> at the sign-in and when a process starts. Call <see cref="Person.Subscribe"/> in it. With more than one process it runs in
    /// one of them.
    /// </summary>
    public Func<Person, CancellationToken, Task>? Start { get; init; }

    /// <summary>
    /// Called with what <see cref="Person.Subscribe"/> asked for, one message after the other. For one person it is never called twice at a time. The token
    /// ends when your own code must stop for the person, as another process may go on with it.
    /// </summary>
    public Func<Person, StreamMessage, CancellationToken, Task>? Happened { get; init; }

    /// <summary>Called before the client changes something. It can change the body, or refuse the call with a <see cref="RefusedException"/>.</summary>
    public Func<Change, CancellationToken, Task>? Before { get; init; }

    /// <summary>Called when TradersPost answered.</summary>
    public Func<Change, CancellationToken, Task>? After { get; init; }

    /// <summary>Shorter in the tests.</summary>
    internal Internal.Times Times { get; init; } = new();
}
