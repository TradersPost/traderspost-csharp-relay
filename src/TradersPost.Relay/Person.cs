using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TradersPost.Relay.Internal;
using TradersPost.Streaming;

namespace TradersPost.Relay;

/// <summary>
/// A TradersPost account that is signed in, with the permissions it gave, on one or more devices. An endpoint of your own gets it as a parameter:
/// <c>app.MapGet("/hello", (Person who) => who.Name)</c>. When nobody is signed in the client gets a 401, and your code is not called.
/// </summary>
public sealed class Person
{
    private readonly Action<StreamSubscription>? subscribe;

    /// <summary>Somebody for a test of your own code. Nothing happens when it subscribes.</summary>
    /// <param name="accountId">The id of the TradersPost account.</param>
    /// <param name="name">The name of the TradersPost account.</param>
    /// <param name="client">The SDK for this person.</param>
    public Person(string accountId, string name, ITradersPostClient client)
        : this(accountId, name, client, null)
    {
    }

    internal Person(string accountId, string name, ITradersPostClient client, Action<StreamSubscription>? subscribe)
    {
        this.AccountId = accountId;
        this.Name = name;
        this.Client = client;
        this.subscribe = subscribe;
    }

    /// <summary>The id of the TradersPost account.</summary>
    public string AccountId { get; }

    /// <summary>The name of the TradersPost account.</summary>
    public string Name { get; }

    /// <summary>The SDK for this person, for your own calls. Do not dispose it.</summary>
    public ITradersPostClient Client { get; }

    /// <summary>
    /// Gets your own code live data, which <see cref="RelayOptions.Happened"/> is told. Call it in <see cref="RelayOptions.Start"/>, or later while your
    /// own code runs. Make a new subscription each time: one object is for one person.
    /// </summary>
    /// <param name="subscription">What to subscribe to.</param>
    public void Subscribe(StreamSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        this.subscribe?.Invoke(subscription);
    }

    /// <summary>The person who sent the request. ASP.NET calls it for a parameter of this type.</summary>
    /// <param name="context">The request.</param>
    /// <exception cref="RefusedException">Nobody is signed in, or the sign-in has ended.</exception>
    public static async ValueTask<Person> BindAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var people = context.RequestServices.GetRequiredService<People>();
        var who = await people.Sessions.OfAsync(context.Request);

        // Renewed here if needed, so that a sign-in that has ended is a 401 and not a failed call.
        await who.AccessTokenAsync();

        return (await people.JoinedAsync(who)).Person;
    }
}
