# traderspost-csharp-relay

**A .NET package for the server of a trading app on [TradersPost](https://traderspost.io).** It stands between your app and TradersPost. To the app it looks like TradersPost, so the app uses a
[TradersPost SDK](https://docs.traderspost.io) as always, with your address as its base URL. Your server holds the tokens and the live connections, decides
which calls the app may make, and runs your own code. You do not need it for an app that talks to TradersPost by itself.

You need .NET 8 or newer and ASP.NET Core. The package is not on nuget.org yet, so take it from its GitHub release and put it in a folder of your app:

```bash
curl -fL --create-dirs -o packages/TradersPost.Relay.0.1.0.nupkg https://github.com/TradersPost/traderspost-csharp-relay/releases/download/v0.1.0/TradersPost.Relay.0.1.0.nupkg
dotnet new nugetconfig
dotnet nuget add source ./packages --name traderspost-relay --configfile nuget.config
dotnet add package TradersPost.Relay --version 0.1.0
```

The template below brings it along.
[`example/Program.cs`](https://github.com/TradersPost/traderspost-csharp-relay/blob/main/example/Program.cs) is a whole server:

```csharp
builder.Services.AddTradersPostRelay(new RelayOptions { Name = "Example app", /* ... */ });

var app = builder.Build();
app.UseTradersPostRelay();

// A call of your own, for people who are signed in.
app.MapGet("/hello", (Person who) => new { hello = who.Name });
app.Run();
```

**To start an app, copy the template** [traderspost-csharp-server](https://github.com/TradersPost/traderspost-csharp-server): `tp new my-app --server csharp` of the
[TradersPost command line](https://github.com/TradersPost/traderspost-cli) does that. It uses this package, and adds a client, PostgreSQL and tests.

**The public API is not open to everyone yet.** The [documentation](https://docs.traderspost.io) has the news.

- **It can sleep.** It connects to TradersPost when a device connects, and disconnects half a minute after the last one left. Then it holds nothing open, and
  the next device wakes it. With `AlwaysOn` your own code runs for everybody who is signed in, with no device connected and again after a restart. That needs
  a host that never sleeps.
- **You decide where sign-ins are kept.** Without a `Store` they are in memory and end with the process. Write the five functions of `IRelayStore` for your
  database, and set a `Secret` of 32 characters or more: what the store gets is encrypted with it.
- **More than one process can run,** behind any load balancer, with the same store and secret. One of them renews a token at a time, and your own code runs for a
  person in one of them. When that process dies, another goes on with it within two minutes.
- **`Before` sees every change before it is sent,** and can change it or refuse it. `After` gets the answer. A call is never sent twice.
- **`Happened` can hear a thing twice, and miss one.** After an interruption there is a new snapshot: compare it with what you knew, and look at the open orders
  before you send one.
- The devices of a person share one connection for each kind of data in a process, and with it the
  [limits of a connection](https://docs.traderspost.io/docs/developer-resources/public-api-streaming).

Everybody trades only in accounts of their own: never use the sign-in of one person for another.

## Good to know

- **Call `UseTradersPostRelay()` first,** before other middleware. It answers the sign-in, `/v1/` and the live data, and lets any page ask, as only the client has a
  token. The rest goes on to the endpoints of your own. What they throw becomes an error that the client understands, and never tells it what went wrong.
- **Pass on the token that your code gets.** It ends when your code must stop for a person. At the end of the process your code has 5 seconds to finish what it is at,
  before its token ends. Another process waits until it has stopped.
- **The system limits how many connections a process has,** and .NET ends the whole process when it has used them all. So the package shares them out: 256 are for .NET,
  the store and your own code, and of the rest a third is for devices and a third for connections to TradersPost. The next devices are refused with a 503 and try
  again, and with `AlwaysOn` the next people wait until there is room. That is one or two connections for each person. On Linux `ulimit -n` says how many there are,
  and [the setup of the service](https://www.freedesktop.org/software/systemd/man/latest/systemd.exec.html#LimitCPU=) can raise it. Kestrel gets a limit for the callers
  when you set none.
- The addresses of a sign-in have codes in them, so the package turns off the request log of ASP.NET below warnings. Keep them out of the log of a proxy too.

## What it is made with

ASP.NET Core, which you have already, and [TradersPost](https://github.com/TradersPost/traderspost-dotnet-sdk), the SDK. The SDK keeps the live connections to
TradersPost. There is nothing else.

## Work on it

You need the [.NET SDK](https://dotnet.microsoft.com/download) 10, and the runtimes of .NET 8 and 9 for all of the tests.

```bash
dotnet format --verify-no-changes && dotnet test
```

The tests need no account and no network: they start a pretend TradersPost on this computer. `dotnet pack src/TradersPost.Relay -c Release -o out` makes the package.

| File in `src/TradersPost.Relay/` | What is in it |
| ---- | ------------- |
| `RelayExtensions.cs`, `RelayOptions.cs`, `Allow.cs`, `Person.cs`, `Change.cs`, `RefusedException.cs` | What you call |
| `IRelayStore.cs`, `MemoryRelayStore.cs`, `Internal/Vault.cs` | What is kept, and its encryption |
| `Internal/Gate.cs`, `SignIn.cs`, `Calls.cs`, `Upstream.cs`, `Paths.cs` | The sign-in and the calls |
| `Internal/Sessions.cs`, `Session.cs`, `Kept.cs` | Who is signed in, and the renewal of tokens |
| `Internal/People.cs`, `Member.cs`, `Line.cs`, `Tap.cs` | The live data, shared by the devices of a person |
| `Internal/Devices.cs`, `Device.cs`, `DeviceSubscription.cs` | The connections of the devices |
| `Internal/Room.cs`, `OpenFiles.cs` | How many connections of each kind there may be |
| `Internal/OwnCode.cs` | Runs your own code, in one process at a time |

## License

[Apache 2.0](https://github.com/TradersPost/traderspost-csharp-relay/blob/main/LICENSE)
