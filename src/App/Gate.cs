using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using TradersPost;
using TradersPost.OAuth;

namespace App;

/// <summary>
/// Stands between the client of this app and TradersPost.
///
/// To the client it looks like TradersPost: the same sign-in and the same calls, so the client only needs this address in place of the real one. But the
/// tokens of TradersPost stay here. The client gets a token of this server, which opens nothing else. It is sent in a header and never in a cookie, so no
/// other page can use it and there is nothing to forge.
///
/// <c>address</c> is that of this server, and <c>clientAddresses</c> are the only ones a sign-in goes back to: a scheme of the app or a page.
///
/// Everything is kept in memory: after a restart people sign in again. To keep it, use a store that encrypts it, and one lock for all processes.
/// </summary>
public sealed partial class Gate(string api, string address, string name, IEnumerable<string> clientAddresses, HttpClient http, TimeProvider clock)
{
    // What the client may call: it can read everything, and open the live stream. Anything else is refused, orders too. Add what your app needs, one line
    // each, such as ("POST", new Regex(@"^/v1/connection-accounts/[^/]+/orders\z")).
    private static readonly (string Method, Regex Path)[] Allowed =
    [
        ("GET", new Regex(@"^/v1(/[A-Za-z0-9%][A-Za-z0-9._~:=!%-]*)+\z")),
        ("POST", new Regex(@"^/v1/streaming/sessions\z")),
    ];

    // What the client may ask for. Trading with real money is not in it.
    private static readonly Scope[] Scopes = [Scope.ReadAccount, Scope.ReadTrading, Scope.WriteTradingPaper, Scope.StreamMarket, Scope.StreamTrading];

    private static readonly string[] SentOn = ["Accept", "Idempotency-Key"];
    private static readonly string[] SentBack = ["Content-Type", "Retry-After", "X-Request-Id"];
    private static readonly TimeSpan SignInTime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SessionTime = TimeSpan.FromDays(30);

    // TradersPost deletes an app that nobody signed in to for 30 days.
    private static readonly TimeSpan RegisteredTime = TimeSpan.FromDays(29);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    private readonly HashSet<string> clientAddresses = [.. clientAddresses.Select(WithoutPort)];
    private readonly ConcurrentDictionary<string, SignIn> signIns = new();
    private readonly ConcurrentDictionary<string, Session> sessions = new();
    private readonly SemaphoreSlim registering = new(1);
    private Registered? registered;

    public void Map(WebApplication app)
    {
        app.MapGet("/.well-known/oauth-authorization-server", About);
        app.MapPost("/oauth/register", Register);
        app.MapGet("/oauth/authorize", Authorize);
        app.MapGet("/oauth/back", Back);
        app.MapPost("/oauth/token", Token);
        app.MapPost("/oauth/revoke", Revoke);
        // Not a route, as routes are matched with the cleaned path.
        app.MapWhen(context => Target(context).StartsWith("/v1/", StringComparison.Ordinal), calls => calls.Run(PassOn));
    }

    // --- For your own calls -----------------------------------------------------------------------------------------------------------

    /// <summary>The SDK for the person who sent the request. Throws a 401 when nobody is signed in, or when the sign-in has ended.</summary>
    public async Task<TradersPostClient> TradersPost(HttpRequest request)
    {
        var session = SessionOf(request);
        await AccessToken(session);

        return new TradersPostClient(new TradersPostClientOptions { TokenProvider = _ => AccessToken(session), BaseUrl = api, HttpClient = http });
    }

    // --- The sign-in, as the client sees it -------------------------------------------------------------------------------------------

    private IResult About() => Results.Json(new
    {
        issuer = address,
        authorization_endpoint = $"{address}/oauth/authorize",
        token_endpoint = $"{address}/oauth/token",
        registration_endpoint = $"{address}/oauth/register",
        revocation_endpoint = $"{address}/oauth/revoke",
        response_types_supported = new[] { "code" },
        grant_types_supported = new[] { "authorization_code" },
        code_challenge_methods_supported = new[] { "S256" },
        token_endpoint_auth_methods_supported = new[] { "none" },
        authorization_response_iss_parameter_supported = true,
    });

    /// <summary>There is one client, this app's own.</summary>
    private static IResult Register() => Results.Json(new { client_id = "client", token_endpoint_auth_method = "none" }, statusCode: 201);

    /// <summary>Sends the person on to TradersPost. The client proves with its challenge that it is the one that asked.</summary>
    private async Task<IResult> Authorize(HttpRequest request)
    {
        var asked = request.Query;
        var clientAddress = asked["redirect_uri"].ToString();
        if (!clientAddresses.Contains(WithoutPort(clientAddress)))
        {
            throw new Refused(400, "invalid_request", "This address is not one of the client of this app.");
        }

        var challenge = asked["code_challenge"].ToString();
        if (asked["code_challenge_method"] != "S256" || challenge.Length == 0)
        {
            throw new Refused(400, "invalid_request", "A sign-in needs a code challenge.");
        }

        var traderspost = await RegisterHere();
        var wanted = asked["scope"].ToString().Split(' ');
        var scopes = Scopes.Where(scope => wanted.Contains(scope.Value)).ToArray();
        var ours = traderspost.OAuth.NewAuthorizationRequest($"{address}/oauth/back", scopes.Length > 0 ? scopes : [Scope.ReadAccount]);
        ForgetOld();
        signIns[ours.State] = new SignIn(clientAddress, asked["state"].ToString(), challenge, traderspost, ours, clock.GetTimestamp());

        return Results.Redirect(ours.Url);
    }

    /// <summary>TradersPost sends the person here. The tokens stay, and the client gets a code of this server.</summary>
    private async Task<IResult> Back(HttpRequest request)
    {
        ForgetOld();
        if (!signIns.TryRemove(request.Query["state"].ToString(), out var signIn))
        {
            throw new Refused(400, "invalid_request", "This sign-in is over. Start it again.");
        }

        var (traderspost, ours) = (signIn.TradersPost, signIn.Ours);
        var answer = new Dictionary<string, string?> { ["state"] = signIn.ClientState, ["iss"] = address };
        try
        {
            var code = OAuthClient.ParseCallback($"{address}/oauth/back{request.QueryString}", ours.State, traderspost.Issuer);
            signIn.Tokens = await traderspost.OAuth.ExchangeAsync(code, $"{address}/oauth/back", ours.CodeVerifier);
            traderspost.Used = clock.GetTimestamp();
            answer["code"] = NewSecret();
            signIns[Hash(answer["code"]!)] = signIn;
        }
        catch (TradersPostException error)
        {
            // It said no, or did not answer.
            answer["error"] = error is OAuthException { Code: "access_denied" } ? "access_denied" : "server_error";
        }

        return Results.Redirect(QueryHelpers.AddQueryString(signIn.ClientAddress, answer));
    }

    /// <summary>Takes the code, once, for a token of this server.</summary>
    private async Task<IResult> Token(HttpRequest request)
    {
        ForgetOld();
        var sent = await Form(request);
        if (!signIns.TryRemove(Hash(sent["code"].ToString()), out var signIn)
            || signIn.Tokens is not { } tokens
            || sent["redirect_uri"] != signIn.ClientAddress
            || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(OAuthClient.CodeChallenge(sent["code_verifier"].ToString())), Encoding.UTF8.GetBytes(signIn.ClientChallenge)))
        {
            return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
        }

        var token = NewSecret();
        sessions[Hash(token)] = new Session(signIn.TradersPost.OAuth, tokens, clock.GetTimestamp());
        request.HttpContext.Response.Headers.CacheControl = "no-store";

        return Results.Json(new
        {
            access_token = token,
            token_type = "Bearer",
            expires_in = (int)SessionTime.TotalSeconds,
            scope = string.Join(' ', tokens.Scopes),
        });
    }

    /// <summary>Signs out: here, and at TradersPost.</summary>
    private async Task<IResult> Revoke(HttpRequest request)
    {
        if (sessions.TryRemove(Hash((await Form(request))["token"].ToString()), out var session))
        {
            await session.Lock.WaitAsync();
            try
            {
                var tokens = session.Tokens;
                await session.OAuth.RevokeAsync(tokens.RefreshToken.Length > 0 ? tokens.RefreshToken : tokens.AccessToken);
            }
            finally
            {
                session.Lock.Release();
            }
        }

        return Results.Ok();
    }

    // --- The calls --------------------------------------------------------------------------------------------------------------------

    /// <summary>Sends an allowed call to TradersPost, once. It is never repeated: an order without an answer may have reached the broker.</summary>
    private async Task PassOn(HttpContext context)
    {
        var (request, response) = (context.Request, context.Response);
        var session = SessionOf(request);
        var target = Target(context);
        var path = target.Split('?')[0];
        if (path.Contains("%2e", StringComparison.OrdinalIgnoreCase) || !Allowed.Any(one => one.Method == request.Method && one.Path.IsMatch(path)))
        {
            throw new Refused(403, "not_allowed_here", "The server of this app does not pass on this call.");
        }

        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, context.RequestAborted);
        // "Dangerous" is to leave the address as it is, which is what is wanted here: the path was checked in this form.
        var to = new Uri($"{api}{target}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var call = new HttpRequestMessage(new HttpMethod(request.Method), to) { Content = new ByteArrayContent(body.ToArray()) };
        call.Content.Headers.TryAddWithoutValidation("Content-Type", (IEnumerable<string?>)request.Headers.ContentType);
        foreach (var header in SentOn)
        {
            call.Headers.TryAddWithoutValidation(header, (IEnumerable<string?>)request.Headers[header]);
        }

        HttpResponseMessage answer;
        try
        {
            call.Headers.Authorization = new("Bearer", await AccessToken(session));
            answer = await http.SendAsync(call, CancellationToken.None);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or TradersPostException)
        {
            throw new Refused(504, "no_answer", "TradersPost did not answer. The call may have arrived: look before you repeat it.");
        }

        using (answer)
        {
            response.StatusCode = (int)answer.StatusCode;
            foreach (var (header, values) in answer.Headers.Concat(answer.Content.Headers))
            {
                if (SentBack.Contains(header, StringComparer.OrdinalIgnoreCase))
                {
                    response.Headers[header] = values.ToArray();
                }
            }

            // ASP.NET refuses to write even nothing to an answer that has no body, such as a 204.
            if (await answer.Content.ReadAsByteArrayAsync() is { Length: > 0 } content)
            {
                await response.Body.WriteAsync(content);
            }
        }
    }

    /// <summary>The path and the query as they were sent. ASP.NET decodes and cleans <c>Request.Path</c>.</summary>
    private static string Target(HttpContext context) => context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;

    private Session SessionOf(HttpRequest request)
    {
        var sent = request.Headers.Authorization.ToString().Split(' ', 2);
        if (sent.Length == 2
            && sent[0].Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            && sessions.TryGetValue(Hash(sent[1]), out var session)
            && !Over(session.Started, SessionTime))
        {
            return session;
        }

        throw new Refused(401, "unauthorized", "Sign in first.");
    }

    /// <summary>The token for TradersPost, renewed when it is about to end. The renewal goes on when the caller gives up.</summary>
    private static async Task<string> AccessToken(Session session)
    {
        if (session.Tokens.Expired(RenewBefore))
        {
            await Renew(session);
        }

        return session.Tokens.AccessToken;
    }

    // It takes no CancellationToken, so nothing stops it halfway.
    private static async Task Renew(Session session)
    {
        await session.Lock.WaitAsync();
        try
        {
            var tokens = session.Tokens;
            if (!tokens.Expired(RenewBefore))
            {
                return;
            }

            if (tokens.RefreshToken.Length == 0)
            {
                throw new Refused(401, "unauthorized", "The sign-in has ended. Sign in again.");
            }

            // Gone before it is sent: sending one twice ends the whole sign-in.
            session.Tokens = new TokenSet(tokens.AccessToken, tokens.TokenType, "", tokens.Scopes, tokens.ExpiresAt);
            try
            {
                session.Tokens = await session.OAuth.RefreshAsync(tokens.RefreshToken);
            }
            catch (OAuthException error) when (error.Retryable)
            {
                session.Tokens = tokens; // it was refused before it was spent
                throw;
            }
            catch (OAuthException)
            {
                throw new Refused(401, "unauthorized", "The sign-in has ended. Sign in again.");
            }
        }
        finally
        {
            session.Lock.Release();
        }
    }

    /// <summary>Makes this server known to TradersPost, at the first sign-in.</summary>
    private async Task<Registered> RegisterHere()
    {
        await registering.WaitAsync();
        try
        {
            if (registered is null || Over(registered.Used, RegisteredTime))
            {
                var options = new OAuthOptions { BaseUrl = api, HttpClient = http };
                using var unknown = new OAuthClient(options);
                var metadata = await unknown.DiscoverAsync();
                options.ClientId = (await unknown.RegisterAsync(name, [$"{address}/oauth/back"])).ClientId;
                registered = new Registered(new OAuthClient(options.WithMetadata(metadata)), metadata.Issuer) { Used = clock.GetTimestamp() };
            }

            return registered;
        }
        finally
        {
            registering.Release();
        }
    }

    private void ForgetOld()
    {
        foreach (var one in signIns.Where(one => Over(one.Value.Started, SignInTime)))
        {
            signIns.TryRemove(one);
        }

        foreach (var one in sessions.Where(one => Over(one.Value.Started, SessionTime)))
        {
            sessions.TryRemove(one);
        }
    }

    private bool Over(long started, TimeSpan time) => clock.GetElapsedTime(started) > time;

    private static string NewSecret() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>On this computer the port can change, so it does not count there.</summary>
    private static string WithoutPort(string address) => Here().Match(address) is { Success: true } here ? $"{here.Groups[1]}/" : address;

    [GeneratedRegex(@"^(http://(?:localhost|127\.0\.0\.1))(?::[0-9]+)?/?\z")]
    private static partial Regex Here();

    private static async Task<IFormCollection> Form(HttpRequest request) =>
        request.HasFormContentType ? await request.ReadFormAsync() : FormCollection.Empty;

    /// <summary>This server, as an app that TradersPost knows. Tokens are only renewed by the app they were given to.</summary>
    private sealed class Registered(OAuthClient oauth, string issuer)
    {
        public OAuthClient OAuth { get; } = oauth;

        public string Issuer { get; } = issuer;

        public long Used { get; set; }
    }

    /// <summary>What is kept while the person is at TradersPost: what the client asked, and what this server asked for it.</summary>
    private sealed class SignIn(
        string clientAddress, string clientState, string clientChallenge, Registered traderspost, AuthorizationRequest ours, long started)
    {
        public string ClientAddress { get; } = clientAddress;

        public string ClientState { get; } = clientState;

        public string ClientChallenge { get; } = clientChallenge;

        public Registered TradersPost { get; } = traderspost;

        public AuthorizationRequest Ours { get; } = ours;

        public long Started { get; } = started;

        public TokenSet? Tokens { get; set; }
    }

    /// <summary>Somebody who is signed in.</summary>
    private sealed class Session(OAuthClient oauth, TokenSet tokens, long started)
    {
        private volatile TokenSet tokens = tokens;

        public OAuthClient OAuth { get; } = oauth;

        public TokenSet Tokens
        {
            get => tokens;
            set => tokens = value;
        }

        public long Started { get; } = started;

        public SemaphoreSlim Lock { get; } = new(1);
    }
}

/// <summary>An answer that says no, as TradersPost writes it.</summary>
public sealed class Refused(int status, string code, string detail) : Exception(detail)
{
    public IResult Answer { get; } = Results.Json(
        new { type = "about:blank", title = detail, status, code, detail }, contentType: "application/problem+json", statusCode: status);
}
