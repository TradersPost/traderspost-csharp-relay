// The server of an app: the app signs in and trades through it, and it hears what happens to their orders. Start it with `dotnet run --project example`.
using TradersPost.OAuth;
using TradersPost.Relay;
using TradersPost.Streaming;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://localhost:8010");
builder.Services.AddTradersPostRelay(new RelayOptions
{
    Name = "Example app",
    Address = "http://localhost:8010",
    ClientAddresses = ["http://localhost/"],
    Scopes = [Scope.ReadAccount, Scope.ReadTrading, Scope.StreamTrading],
    Allowed =
    [
        new Allow("GET", "/v1/(account|connections|connection-accounts)"),
        new Allow("POST", "/v1/streaming/sessions"),
    ],

    // Your own code. It runs while the app is open, or with AlwaysOn for as long as somebody is signed in.
    Start = (who, stop) =>
    {
        who.Subscribe(StreamSubscription.Trading());

        return Task.CompletedTask;
    },
    Happened = (who, message, stop) =>
    {
        if (message is OrderMessage order)
        {
            Console.WriteLine($"An order of {who.Name}: {order.Event}");
        }

        return Task.CompletedTask;
    },
});

var app = builder.Build();
app.UseTradersPostRelay();

// A call of your own, for people who are signed in.
app.MapGet("/hello", (Person who) => new { hello = who.Name });
app.Run();
