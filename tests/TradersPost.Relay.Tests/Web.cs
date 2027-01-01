using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace TradersPost.Relay.Tests;

/// <summary>A web server on a free port of this computer.</summary>
internal static class Web
{
    public static async Task<(WebApplication App, string Address)> StartAsync(Action<WebApplicationBuilder> prepare, Action<WebApplication> use, string at = "http://127.0.0.1:0")
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls(at);
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(10));
        prepare(builder);
        var app = builder.Build();
        use(app);
        await app.StartAsync();

        return (app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    }

    /// <summary>A port that was free a moment ago, for an app that must know its address before it starts.</summary>
    public static string FreeAddress()
    {
        using var socket = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        socket.Start();

        return $"http://{socket.LocalEndpoint}";
    }
}
