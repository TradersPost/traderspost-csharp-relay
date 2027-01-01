namespace TradersPost.Relay.Internal;

/// <summary>
/// How many connections of each kind this process may have. It must never use all that the system lets it have: .NET then cannot start a thread, and that ends the
/// whole process with "Out of memory", and with it the live data of everybody.
/// </summary>
/// <param name="Devices">The live connections of devices.</param>
/// <param name="Lines">The live connections to TradersPost.</param>
/// <param name="Callers">What is connected to this server and is not a device, such as a browser that keeps its connection for the next call.</param>
/// <param name="Calls">The connections to TradersPost for calls. More calls than that wait for each other.</param>
internal sealed record Room(int Devices, int Lines, int Callers, int Calls)
{
    /// <summary>What .NET itself, the store and your own code use.</summary>
    private const int Rest = 256;

    public static Room Here { get; } = Of(OpenFiles.Most());

    public static Room Of(long? most)
    {
        if (most is not { } all)
        {
            return new Room(int.MaxValue, int.MaxValue, int.MaxValue, int.MaxValue);
        }

        var room = (int)Math.Min(Math.Max(all - Rest, all / 4), int.MaxValue);

        return new Room(Part(3), Part(3), Part(6), Part(12));

        int Part(int of) => Math.Max(1, room / of);
    }
}
