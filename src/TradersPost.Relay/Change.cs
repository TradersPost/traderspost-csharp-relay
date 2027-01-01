namespace TradersPost.Relay;

/// <summary>A call of the client that changes something.</summary>
public sealed class Change
{
    /// <summary>A change, such as one for a test of your own code.</summary>
    /// <param name="person">Who sent it.</param>
    /// <param name="method">The method, such as POST.</param>
    /// <param name="path">The path as it was sent, without the query.</param>
    /// <param name="body">What was sent, mostly JSON.</param>
    public Change(Person person, string method, string path, byte[] body)
    {
        this.Person = person;
        this.Method = method;
        this.Path = path;
        this.Body = body;
    }

    /// <summary>Who sent it.</summary>
    public Person Person { get; }

    /// <summary>The method, such as POST.</summary>
    public string Method { get; }

    /// <summary>The path as it was sent, without the query.</summary>
    public string Path { get; }

    /// <summary>What is sent to TradersPost. <see cref="RelayOptions.Before"/> can change it.</summary>
#pragma warning disable CA1819 // It is the body of a request: bytes, as ASP.NET and HttpClient take them.
    public byte[] Body { get; set; }

    /// <summary>What TradersPost answered, for <see cref="RelayOptions.After"/>.</summary>
    public byte[] Answer { get; internal set; } = [];
#pragma warning restore CA1819

    /// <summary>The HTTP status of the answer, for <see cref="RelayOptions.After"/>.</summary>
    public int Status { get; internal set; }
}
