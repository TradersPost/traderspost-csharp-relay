using Microsoft.Extensions.Hosting;

namespace TradersPost.Relay.Internal;

/// <summary>Begins and ends with the server.</summary>
internal sealed class RelayService(People people, IHostApplicationLifetime lifetime) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        people.Start();

        // Kestrel waits for the connections to end, so the devices hear before it stops.
        lifetime.ApplicationStopping.Register(people.Close);

        return Task.CompletedTask;
    }

    /// <summary>Waits until your own code has stopped for everybody, so that another process can go on with it at once.</summary>
    public Task StopAsync(CancellationToken cancellationToken) => people.StopAsync().WaitAsync(cancellationToken);
}
