namespace TradersPost.Relay.Internal;

/// <summary>Those who ask while the work is done share it. It goes on when one of them gives up.</summary>
internal sealed class Together<T>(Func<Task<T>> work)
{
    private readonly object gate = new();
    private Task<T>? running;

    public Task<T> RunAsync()
    {
        lock (gate)
        {
            if (running is null or { IsCompleted: true })
            {
                running = Task.Run(work);
            }

            return running;
        }
    }
}
