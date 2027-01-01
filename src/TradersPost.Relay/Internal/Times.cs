using System.Globalization;

namespace TradersPost.Relay.Internal;

/// <summary>How long things last. Some are shorter in the tests, which can also put the clock ahead.</summary>
internal sealed record Times
{
    public static readonly TimeSpan SignIn = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Session = TimeSpan.FromDays(30);

    /// <summary>TradersPost deletes an app that nobody signed in to for 30 days.</summary>
    public static readonly TimeSpan Registered = TimeSpan.FromDays(29);

    /// <summary>A token that ends this soon is renewed first.</summary>
    public static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    /// <summary>A call to TradersPost.</summary>
    public static readonly TimeSpan Call = TimeSpan.FromSeconds(30);

    /// <summary>A question to the store.</summary>
    public static readonly TimeSpan Store = TimeSpan.FromSeconds(10);

    /// <summary>A renewal is one call, a look in the store and a few tries to save, and no other process renews meanwhile.</summary>
    public static readonly TimeSpan Renewal = Call + (4 * Store);

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>How long a connection to TradersPost stays when the last device left. A page that is loaded again, or a short loss, then costs nothing.</summary>
    public TimeSpan Linger { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A process that dies without a word keeps its people this long. Then another process goes on.</summary>
    public TimeSpan ClaimLasts { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan ClaimEvery { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a process goes on with a sign-in that ended in another one.</summary>
    public TimeSpan CheckEvery { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>What your own code has to finish when it must stop, before its token ends.</summary>
    public TimeSpan Finish { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>A device that takes nothing for so long is cut off.</summary>
    public TimeSpan SlowestWrite { get; init; } = TimeSpan.FromSeconds(10);

    public DateTimeOffset Now => Clock.GetUtcNow();

    /// <summary>A time as TradersPost writes it.</summary>
    public static string Written(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
