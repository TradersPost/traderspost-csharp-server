using TradersPost;
using TradersPost.OAuth;
using TradersPost.Relay;
using TradersPost.Streaming;

namespace App;

/// <summary>Your own code. Your server starts here.</summary>
public sealed class MyApp(Alerts alerts)
{
    /// <summary>
    /// What the client may call: it can read everything, and open the live data. Anything else is refused, orders too. Add what your app needs, one line each,
    /// such as <c>new Allow("POST", "/v1/connection-accounts/[^/]+/orders")</c>.
    /// </summary>
    public static readonly Allow[] Allowed =
    [
        new("GET", "/v1(/[A-Za-z0-9%][A-Za-z0-9._~:=!%-]*)+"),
        new("POST", "/v1/streaming/sessions"),
    ];

    /// <summary>What the client may ask for. Trading with real money is not in it.</summary>
    private static readonly Scope[] Scopes = [Scope.ReadAccount, Scope.ReadTrading, Scope.WriteTradingPaper, Scope.StreamMarket, Scope.StreamTrading];

    /// <summary>
    /// Called when your code begins for a person: when their app opens live data, or with ALWAYS_ON as soon as they signed in and after each restart. What it
    /// subscribes to goes on until they close the app, or with ALWAYS_ON for as long as they are signed in.
    /// </summary>
    private Task Start(Person who, CancellationToken stop)
    {
        who.Subscribe(StreamSubscription.Trading());

        // Prices for a strategy of your own come the same way, from the data of TradersPost or of a broker account:
        //
        //     who.Subscribe(StreamSubscription.Bars(["AAPL"], "1m", sources: ["traderspost"]));
        return Task.CompletedTask;
    }

    /// <summary>Gets all of it, in order: orders, positions and prices. <c>who.Client</c> is the SDK for the person. Pass on <c>stop</c> to what takes a while.</summary>
    private Task Happened(Person who, StreamMessage message, CancellationToken stop) => alerts.HappenedAsync(who, message, stop);

    /// <summary>Called before the client changes something, such as an order. Throw a <see cref="RefusedException"/> to refuse it, or change its Body.</summary>
    private Task Before(Change change, CancellationToken stop) => Task.CompletedTask;

    public static WebApplication Make(Settings settings, IRelayStore? store)
    {
        var mine = new MyApp(new Alerts(Alerts.Print));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(settings.Url);

        // Warnings only: below that ASP.NET writes each address, and an address of a sign-in has a code in it.
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddTradersPostRelay(new RelayOptions
        {
            Name = "traderspost-csharp-server",
            Api = settings.Api,
            Address = settings.Address,
            ClientAddresses = settings.ClientAddresses,
            Allowed = Allowed,
            Scopes = Scopes,
            Store = store,
            Secret = settings.Secret,
            AlwaysOn = settings.AlwaysOn,
            Start = mine.Start,
            Happened = mine.Happened,
            Before = mine.Before,
        });

        var app = builder.Build();
        app.UseTradersPostRelay();

        // A call of your own. With a Person in it, it is only for people who are signed in.
        app.MapGet("/hello", (Person who) => new { hello = who.Name });

        return app;
    }
}
