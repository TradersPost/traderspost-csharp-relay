using System.Text.Json;
using TradersPost.Streaming;

namespace TradersPost.Relay.Internal;

/// <summary>What a device subscribed to. It changes only under the lock of the person.</summary>
/// <param name="device">Whose it is.</param>
/// <param name="id">What the device calls it.</param>
/// <param name="asked">The id of the command of the device, if it had one.</param>
/// <param name="command">The command as the device sent it.</param>
internal sealed class DeviceSubscription(Device device, string id, JsonElement? asked, JsonElement command)
{
    public Device Device { get; } = device;

    public string Id { get; } = id;

    public JsonElement? Asked { get; } = asked;

    public JsonElement Command { get; } = command;

    /// <summary>What the SDK is told to subscribe to, and its name. A resync gives it another one, and so it does with the next two.</summary>
    public StreamSubscription? StandIn { get; set; }

    public string Name { get; set; } = "";

    /// <summary>The id of the command that the SDK sent for it.</summary>
    public string Sent { get; set; } = "";

    /// <summary>The id that TradersPost gave it.</summary>
    public string Known { get; set; } = "";

    /// <summary>When the device last asked for a resync.</summary>
    public long? Resynced { get; set; }

    /// <summary>The accounts and channels whose first snapshot since the resync has arrived. That one was asked for, and the later ones say why they come themselves.</summary>
    public HashSet<string> Answered { get; } = [];
}
