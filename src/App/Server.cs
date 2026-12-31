using System.Globalization;
using TradersPost;

namespace App;

public static class Server
{
    /// <summary>Makes the server. It closes <paramref name="http"/> when it stops.</summary>
    public static WebApplication Make(Settings settings, HttpClient http, TimeProvider? clock = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        // Warnings only: below that ASP.NET writes each address, and an address of a sign-in has a code in it.
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddCors();

        var app = builder.Build();
        var gate = new Gate(settings.Api, settings.Address, "traderspost-csharp-server", settings.ClientAddresses, http, clock ?? TimeProvider.System);
        app.Urls.Add(settings.Url);
        app.Lifetime.ApplicationStopped.Register(http.Dispose);
        // Any page may ask, as only the client has a token. There are no cookies.
        app.UseCors(any => any.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader().WithExposedHeaders("*"));
        app.Use(AnswerRefusals);
        gate.Map(app);

        // A call of your own, made with the SDK for the person who is signed in. Your server starts here.
        app.MapGet("/hello", async (HttpRequest request) =>
        {
            using var traderspost = await gate.TradersPost(request);
            var account = await traderspost.Account.GetAsync();

            return Results.Json(new { hello = account.Name });
        });

        return app;
    }

    /// <summary>What talks to TradersPost. It sends a call once and never again by itself.</summary>
    public static HttpClient Http() => new(new SendOnce(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        // Else the tracing headers of the client would go along.
        ActivityHeadersPropagator = null,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }))
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private static async Task AnswerRefusals(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (Exception error) when (error is Refused or TradersPostException && !context.Response.HasStarted)
        {
            var refused = error switch
            {
                Refused here => here,
                // The SDK wraps what it is told when it asks for the token again, in work that takes long.
                TradersPostException { InnerException: Refused here } => here,
                // TradersPost refused a call of your own, or did not answer.
                TradersPostApiException { Status: >= 400 } there => Failed(there.Status),
                _ => Failed(502),
            };
            await refused.Answer.ExecuteAsync(context);
        }
    }

    private static Refused Failed(int status) => new(status, "traderspost_failed", "TradersPost did not do this.");

    /// <summary>
    /// .NET repeats a request without a body when a connection that it uses again closes before the answer. It never repeats one whose body it has
    /// started to send, so each request gets a body, if only an empty one.
    /// </summary>
    private sealed class SendOnce(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Content ??= new ByteArrayContent([]);

            return base.SendAsync(request, cancellationToken);
        }
    }
}

/// <summary><c>Url</c> is where the server listens, and <c>Address</c> is how the client and TradersPost reach it.</summary>
public sealed record Settings(string Api, string Url, string Address, string[] ClientAddresses)
{
    // Where a sign-in may go back to: the client of this app, in a browser on this computer and on a phone. The last is the `scheme` in its app.json.
    private const string DefaultClientAddresses = "http://localhost/ http://127.0.0.1/ com.example.traderspostcsharpserver://signed-in";

    public static Settings FromEnvironment(string[] args)
    {
        var port = int.Parse(Read("PORT") ?? "8000", CultureInfo.InvariantCulture);
        // With --demo it talks to the pretend TradersPost server that `npm run demo` of the client starts.
        var api = args.Contains("--demo") ? "http://127.0.0.1:8898" : "https://api.traderspost.io";

        return new Settings(
            Read("TRADERSPOST_BASE_URL") ?? api,
            $"http://{Read("HOST") ?? "127.0.0.1"}:{port}",
            Read("ADDRESS") ?? $"http://127.0.0.1:{port}",
            (Read("CLIENT_ADDRESSES") ?? DefaultClientAddresses).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string? Read(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
