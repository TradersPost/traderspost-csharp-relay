using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using TradersPost.Relay.Internal;

namespace TradersPost.Relay;

/// <summary>Puts the relay into an ASP.NET Core app.</summary>
public static class RelayExtensions
{
    /// <summary>Adds the relay. It connects to nothing before it is needed.</summary>
    /// <param name="services">The services of the app.</param>
    /// <param name="options">What the app decides.</param>
    /// <exception cref="ArgumentException">There is a store without a secret of 32 characters or more.</exception>
    public static IServiceCollection AddTradersPostRelay(this IServiceCollection services, RelayOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var vault = new Vault(options.Store, options.Secret, options.Times);
        services.TryAddSingleton(options);
        services.AddSingleton(vault);
        services.AddSingleton<Upstream>();
        services.AddSingleton<People>();
        services.AddSingleton<Devices>();
        services.AddSingleton<Calls>();
        services.AddSingleton<SignIn>();
        services.AddHostedService<RelayService>();

        // Without a limit of your own there is one that leaves room for the live data. A device does not count once it is connected.
        if (Room.Here.Callers < int.MaxValue)
        {
            services.PostConfigure<KestrelServerOptions>(server => server.Limits.MaxConcurrentConnections ??= Room.Here.Callers);
        }

        // ASP.NET writes the address of each request, and that of a sign-in has a code in it.
        services.AddLogging(logging => logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning));

        return services;
    }

    /// <summary>
    /// Answers the client: the sign-in, the calls and the live data. What is not for the relay goes on to the endpoints of your own, and what they throw becomes
    /// an answer that the client understands. Use it first.
    /// </summary>
    /// <param name="app">The app.</param>
    public static IApplicationBuilder UseTradersPostRelay(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.UseWebSockets();

        return app.UseMiddleware<Gate>();
    }
}
