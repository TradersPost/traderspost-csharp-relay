# Rules for working on this package

For AI coding agents and for people. To build an app, use the template [traderspost-csharp-server](https://github.com/TradersPost/traderspost-csharp-server) instead. It does
the same as [traderspost-go-relay](https://github.com/TradersPost/traderspost-go-relay), and there is one for other languages too: a change of what it does belongs in all of
them.

`dotnet format --verify-no-changes && dotnet test` has to pass before a change is done. The README says what is in which file.

1. **A token or ticket of TradersPost never leaves the server.** Not in an answer, a log or an error, and into the store only encrypted.
2. **A call is sent once.** `tests/TradersPost.Relay.Tests/CallsTest.cs` has a test that .NET does not repeat one by itself. Keep it.
3. **A path is judged and sent as it came.** ASP.NET decodes it and resolves its dots, so use the raw target. No pattern can allow a path that leads to another one.
4. **One renewal of a token at a time,** in all processes together. A refresh token works once.
5. **An outage signs nobody out.** Neither TradersPost nor the store may be down and cost somebody their sign-in.
6. **Your own code runs for a person in one process at a time.** The claim is given back only when the code has stopped.
7. **Nothing waits while it holds a lock.** All live data of a person is under `Member.Gate`. The lock of `People` comes before it, never after. After an `await`,
   check again what was true before.
8. **One slow device holds up nobody.** What is written to a device goes into its own queue.
9. **The app is told when data is old.** When the connection to TradersPost is lost, the devices are disconnected.
10. **Never cancel a receive of a WebSocket.** .NET then cuts the connection, and the device does not hear why.
11. **Never use all files that the system allows.** .NET then ends the process. What opens connections gets its part in `Internal/Room.cs`.
12. **No other packages.** Who uses this one gets them all.
13. A change of what it does comes with a test, and the tests use no account and no network.
