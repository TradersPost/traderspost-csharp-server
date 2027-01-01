using System.Globalization;
using TradersPost;

namespace App;

/// <summary><c>Url</c> is where the server listens, and <c>Address</c> is how the client and TradersPost reach it.</summary>
public sealed record Settings(string Api, string Url, string Address, string[] ClientAddresses, string? Database, string? Secret, bool AlwaysOn)
{
    // Where a sign-in may go back to: the client of this app, in a browser on this computer and on a phone. The last is the `scheme` in its app.json.
    private const string DefaultClientAddresses = "http://localhost/ http://127.0.0.1/ com.example.traderspostcsharpserver://signed-in";

    public static Settings FromEnvironment(string[] args)
    {
        var port = int.Parse(Read("PORT") ?? "8000", CultureInfo.InvariantCulture);

        // With --demo it talks to the pretend TradersPost server that `npm run demo` of the client starts.
        var api = args.Contains("--demo") ? "http://127.0.0.1:8898" : TradersPostClient.DefaultBaseUrl;

        return new Settings(
            Read("TRADERSPOST_BASE_URL") ?? api,
            $"http://{Read("HOST") ?? "127.0.0.1"}:{port}",
            Read("ADDRESS") ?? $"http://127.0.0.1:{port}",
            (Read("CLIENT_ADDRESSES") ?? DefaultClientAddresses).Split(' ', StringSplitOptions.RemoveEmptyEntries),

            // Without a database sign-ins are in memory, and gone when the server stops.
            Read("DATABASE_URL"),
            Read("SECRET"),
            Read("ALWAYS_ON") == "true");
    }

    private static string? Read(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
}
