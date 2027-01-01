namespace TradersPost.Relay.Internal;

/// <summary>Why a stream ends, as TradersPost says it.</summary>
internal sealed record Close(int Code, string Reason)
{
    public static readonly Close Done = new(1000, "");
    public static readonly Close Protocol = new(4400, "protocol_error");
    public static readonly Close SessionEnded = new(4401, "session_expired");
    public static readonly Close Removed = new(4403, "access_removed");
    public static readonly Close Idle = new(4410, "idle");
    public static readonly Close Restart = new(4503, "going_away");
    public static readonly Close Behind = new(4509, "slow_consumer");
}
