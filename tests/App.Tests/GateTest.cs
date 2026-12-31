using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebUtilities;
using TradersPost.OAuth;
using Xunit;

namespace App.Tests;

public sealed class GateTest : IAsyncLifetime
{
    private const string Here = "http://server.test";
    private const string Client = "com.example.app://signed-in";
    private static readonly string Verifier = new('v', 43);

    private readonly FakeTradersPost fake = new();
    private readonly MovableClock clock = new();
    private readonly HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private WebApplication? app;

    public async ValueTask InitializeAsync()
    {
        app = Server.Make(new Settings("https://api.test", "http://127.0.0.1:0", Here, [Client, "http://localhost/"]), new HttpClient(fake), clock);
        await app.StartAsync(TestContext.Current.CancellationToken);
        client.BaseAddress = new Uri(app.Urls.Single());
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await app!.DisposeAsync();
    }

    [Fact]
    public async Task TheClientGetsATokenOfThisServerAndNeverOneOfTradersPost()
    {
        var back = await ComeBack("code", "tp-code");
        Assert.StartsWith($"{Client}?", back.Headers.Location!.OriginalString);
        Assert.Equal(("mine", Here), (Query(back)["state"], Query(back)["iss"]));
        var answer = await (await Take(Query(back)["code"])).Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("access-1", answer);
        Assert.DoesNotContain("refresh", answer);

        var token = (string)JsonNode.Parse(answer)!["access_token"]!;
        Assert.Equal("Test account", (string?)(await Json(await Send("GET", "/v1/account", token)))["name"]);
        Assert.Equal("Test account", (string?)(await Json(await Send("GET", "/hello", token)))["hello"]);
        Assert.Equal(["Bearer access-1", "Bearer access-1"], fake.To("/v1/account").Select(call => call.Authorization));
    }

    [Fact]
    public async Task ASignInOnlyGoesBackToTheClient()
    {
        foreach (var address in new[]
        {
            "https://evil.test/", "com.example.app://other", "http://localhost.evil.test/", "http://localhost/x", "http://localhost/\n", "",
        })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Ask(address)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await Ask("http://localhost:8081")).StatusCode);
    }

    [Fact]
    public async Task ItNeverAsksForRealMoney()
    {
        var asked = Query(await Ask(scope: "read:account write:trading:live write:trading:paper"));
        Assert.Equal("read:account write:trading:paper", asked["scope"]);
    }

    [Fact]
    public async Task ACodeWorksOnceAndOnlyForWhoAsked()
    {
        var code = Query(await ComeBack("code", "tp-code"))["code"];
        Assert.Equal("invalid_grant", (string?)(await Json(await Take(code, new string('w', 43))))["error"]);
        code = Query(await ComeBack("code", "tp-code"))["code"];
        Assert.Equal(HttpStatusCode.OK, (await Take(code)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Take(code)).StatusCode);
    }

    [Fact]
    public async Task ThePersonCanSayNo()
    {
        Assert.Equal("access_denied", Query(await ComeBack("error", "access_denied"))["error"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("GET", "/oauth/back?state=invented&code=x")).StatusCode);
    }

    [Fact]
    public async Task ASignInWithoutAnAnswerGoesBackToTheClient()
    {
        fake.Answers = false;
        var back = Query(await ComeBack("code", "tp-code"));
        Assert.Equal(("server_error", "mine", false), (back["error"], back["state"], back.ContainsKey("code")));
    }

    [Fact]
    public async Task OnlyAllowedCallsArePassedOn()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/v1/account")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/hello", "invented")).StatusCode);
        var token = await SignIn();
        const string target = "/v1/connection-accounts/abc/positions/BTC%2FUSD?cursor=a%2Fb&x=%41+%7E&limit=5";
        Assert.Equal(target, (string?)(await Json(await Send("GET", target, token)))["target"]);
        var before = fake.Calls.Count;
        foreach (var (method, path) in new[]
        {
            ("POST", "/v1/connection-accounts/abc/orders"), ("DELETE", "/v1/strategies/abc"), ("GET", "/v1/%2e%2e/oauth/token"), ("GET", "/v1//evil"),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(method, path, token)).StatusCode);
        }

        Assert.Equal(before, fake.Calls.Count);
    }

    [Fact]
    public async Task OnlyKnownHeadersArePassedOn()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/account");
        request.Headers.Add("Authorization", $"Bearer {await SignIn()}");
        request.Headers.Add("Accept", "application/json");
        request.Headers.Add("Cookie", "a=b");
        await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(["Accept", "Authorization"], fake.To("/v1/account").Single().Headers.Order());
    }

    [Fact]
    public async Task AnAnswerWithoutABodyIsPassedBack() =>
        Assert.Equal(HttpStatusCode.NoContent, (await Send("GET", "/v1/nothing", await SignIn())).StatusCode);

    [Fact]
    public async Task ACallIsSentOnceEvenWithoutAnAnswer()
    {
        var token = await SignIn();
        fake.Answers = false;
        var answer = await Send("POST", "/v1/streaming/sessions", token, new StringContent("""{"stream":"market"}"""), "one");
        Assert.Equal((HttpStatusCode.GatewayTimeout, "no_answer"), (answer.StatusCode, (string?)(await Json(answer))["code"]));
        var sent = fake.To("/v1/streaming/sessions").Single();
        Assert.Equal(("one", """{"stream":"market"}"""), (sent.Key, sent.Body));
    }

    /// <summary>With the real HTTP client: by itself .NET sends the second call again here.</summary>
    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task TheHttpClientDoesNotRepeatACallWhenAConnectionThatItUsesAgainCloses(string method)
    {
        var stop = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var http = Server.Http();
        var address = $"http://{listener.LocalEndpoint}/";

        var first = http.GetAsync(address, stop);
        using (var connection = await listener.AcceptTcpClientAsync(stop))
        {
            var buffer = new byte[4096];
            Assert.NotEqual(0, await connection.GetStream().ReadAsync(buffer, stop));
            await connection.GetStream().WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), stop);
            await first;

            var second = http.SendAsync(new HttpRequestMessage(new HttpMethod(method), address), stop);
            Assert.NotEqual(0, await connection.GetStream().ReadAsync(buffer, stop));
            connection.Close();
            var again = listener.AcceptTcpClientAsync(stop).AsTask();
            Assert.Same(second, await Task.WhenAny(second, again));
            await Assert.ThrowsAsync<HttpRequestException>(() => second);
            Assert.False(listener.Pending());
        }
    }

    [Fact]
    public async Task CallsThatComeTogetherShareOneRenewal()
    {
        fake.Lasts = 30;
        var token = await SignIn();
        fake.Lasts = 3600;
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Send("GET", "/v1/account", token)));
        Assert.All(answers, answer => Assert.Equal(HttpStatusCode.OK, answer.StatusCode));
        Assert.Equal(2, fake.To("/oauth/token").Count);
        Assert.All(fake.To("/v1/account"), call => Assert.Equal("Bearer access-2", call.Authorization));
    }

    [Fact]
    public async Task ARenewalGoesOnWhenTheCallerGivesUp()
    {
        fake.Lasts = 30;
        var token = await SignIn();
        fake.Lasts = 3600;
        fake.Hold = new TaskCompletionSource();
        using var giveUp = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        fake.Renewing = giveUp.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Send("GET", "/v1/account", token, stop: giveUp.Token));
        fake.Hold.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/v1/account", token)).StatusCode);
        Assert.Equal(2, fake.To("/oauth/token").Count);
    }

    [Fact]
    public async Task ARefreshTokenIsNeverSentTwice()
    {
        fake.Lasts = 30;
        var token = await SignIn();
        fake.Answers = false;
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await Send("GET", "/v1/account", token)).StatusCode);
        fake.Answers = true;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/v1/account", token)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/hello", token)).StatusCode);
        Assert.Equal(2, fake.To("/oauth/token").Count);
    }

    [Theory]
    [InlineData("/hello")]
    [InlineData("/v1/account")]
    public async Task ARefusedRenewalEndsTheSignIn(string path)
    {
        fake.Lasts = 30;
        var token = await SignIn();
        fake.RefreshTokens.Clear();
        var answer = await Send("GET", path, token);
        Assert.Equal((HttpStatusCode.Unauthorized, "unauthorized"), (answer.StatusCode, (string?)(await Json(answer))["code"]));
    }

    [Fact]
    public async Task ARenewalThatWasRefusedForNowIsTriedAgain()
    {
        fake.Lasts = 30;
        var token = await SignIn();
        fake.Busy = true;
        Assert.Equal(HttpStatusCode.GatewayTimeout, (await Send("GET", "/v1/account", token)).StatusCode);
        fake.Busy = false;
        Assert.Equal(HttpStatusCode.OK, (await Send("GET", "/v1/account", token)).StatusCode);
    }

    [Fact]
    public async Task SigningOutEndsItAtTradersPostToo()
    {
        var token = await SignIn();
        await Send("POST", "/oauth/revoke", body: new FormUrlEncodedContent([new("token", token)]));
        Assert.Contains("refresh-1", fake.To("/oauth/revoke").Single().Body);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("GET", "/v1/account", token)).StatusCode);
    }

    [Fact]
    public async Task WhatTradersPostRefusesIsRefusedHereToo()
    {
        var token = await SignIn();
        fake.Ended = true;
        foreach (var path in new[] { "/hello", "/v1/account" })
        {
            var answer = await Send("GET", path, token);
            Assert.Equal((HttpStatusCode.Unauthorized, "application/problem+json"), (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType));
        }
    }

    [Fact]
    public async Task ItRegistersAgainBeforeTradersPostForgetsIt()
    {
        await SignIn();
        await SignIn();
        Assert.Single(fake.To("/oauth/register"));
        clock.Passed = TimeSpan.FromDays(29.5);
        await SignIn();
        await SignIn();
        Assert.Equal(2, fake.To("/oauth/register").Count);
    }

    private async Task<HttpResponseMessage> Send(
        string method, string target, string? token = null, HttpContent? body = null, string? key = null, CancellationToken? stop = null)
    {
        // The address goes out as it is written here.
        var address = new Uri($"{client.BaseAddress!.GetLeftPart(UriPartial.Authority)}{target}", new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });
        using var request = new HttpRequestMessage(new HttpMethod(method), address) { Content = body };
        if (token is not null)
        {
            request.Headers.Add("Authorization", $"Bearer {token}");
        }

        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await client.SendAsync(request, stop ?? TestContext.Current.CancellationToken);
    }

    private Task<HttpResponseMessage> Ask(string address = Client, string scope = "read:account") =>
        Send("GET", QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["redirect_uri"] = address,
            ["state"] = "mine",
            ["scope"] = scope,
            ["code_challenge"] = OAuthClient.CodeChallenge(Verifier),
            ["code_challenge_method"] = "S256",
        }));

    private async Task<HttpResponseMessage> ComeBack(string name, string value) =>
        await Send("GET", $"/oauth/back?state={Query(await Ask())["state"]}&iss=https%3A%2F%2Fapi.test&{name}={value}");

    private Task<HttpResponseMessage> Take(string code, string? verifier = null) =>
        Send("POST", "/oauth/token", body: new FormUrlEncodedContent([new("code", code), new("redirect_uri", Client), new("code_verifier", verifier ?? Verifier)]));

    private async Task<string> SignIn() => (string)(await Json(await Take(Query(await ComeBack("code", "tp-code"))["code"])))["access_token"]!;

    private static async Task<JsonNode> Json(HttpResponseMessage answer) =>
        (await answer.Content.ReadFromJsonAsync<JsonNode>(TestContext.Current.CancellationToken))!;

    private static Dictionary<string, string> Query(HttpResponseMessage answer)
    {
        var address = answer.Headers.Location!.OriginalString;

        return QueryHelpers.ParseQuery(address[address.IndexOf('?')..]).ToDictionary(one => one.Key, one => one.Value.ToString());
    }

    private sealed class MovableClock : TimeProvider
    {
        public TimeSpan Passed { get; set; }

        public override long GetTimestamp() => base.GetTimestamp() + (long)(Passed.TotalSeconds * TimestampFrequency);
    }

    private sealed record Call(string Path, string? Authorization, string? Key, string Body, string[] Headers);

    /// <summary>Answers as TradersPost does. Each sign-in and each renewal gives new tokens, and a refresh token works once.</summary>
    private sealed class FakeTradersPost : HttpMessageHandler
    {
        private const string At = "https://api.test";
        private readonly Lock one = new();
        private int count;

        public List<Call> Calls { get; } = [];

        public HashSet<string> RefreshTokens { get; } = [];

        public int Lasts { get; set; } = 3600;

        public bool Answers { get; set; } = true;

        public bool Busy { get; set; }

        public bool Ended { get; set; }

        /// <summary>A renewal waits for this, after it has called <see cref="Renewing"/>.</summary>
        public TaskCompletionSource? Hold { get; set; }

        public Action? Renewing { get; set; }

        public List<Call> To(string path) => [.. Calls.Where(call => call.Path == path)];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            if (body.Contains("grant_type=refresh_token") && Hold is not null)
            {
                Renewing?.Invoke();
                await Hold.Task;
            }

            lock (one)
            {
                return Answer(request, body);
            }
        }

        private HttpResponseMessage Answer(HttpRequestMessage request, string body)
        {
            var target = request.RequestUri!.PathAndQuery;
            var path = target.Split('?')[0];
            var key = request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null;
            Calls.Add(new Call(path, request.Headers.Authorization?.ToString(), key, body, [.. request.Headers.Select(header => header.Key)]));
            switch (path)
            {
                case "/.well-known/oauth-authorization-server":
                    return Json(200, new
                    {
                        issuer = At,
                        authorization_endpoint = $"{At}/oauth/authorize",
                        token_endpoint = $"{At}/oauth/token",
                        registration_endpoint = $"{At}/oauth/register",
                        revocation_endpoint = $"{At}/oauth/revoke",
                    });
                case "/oauth/register":
                    return Json(201, new { client_id = "tp-app" });
                case "/oauth/token":
                    return Tokens(QueryHelpers.ParseQuery(body).GetValueOrDefault("refresh_token").ToString());
                case "/oauth/revoke":
                    return Json(200, new { });
                case var _ when !Answers:
                    throw new HttpRequestException("no answer");
                case var _ when Ended:
                    return Json(401, new { type = "about:blank", title = "Unauthorized", status = 401, code = "unauthorized", detail = "Over." }, "application/problem+json");
                case "/v1/account":
                    return Json(200, new { id = "00000000-0000-4000-b000-000000000001", name = "Test account", status = "paid", timezone = "America/New_York", is_active = true });
                case "/v1/nothing":
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default:
                    return Json(200, new { target });
            }
        }

        private HttpResponseMessage Tokens(string refreshToken)
        {
            if (!Answers)
            {
                throw new HttpRequestException("no answer");
            }

            if (refreshToken.Length > 0)
            {
                if (Busy)
                {
                    return Json(429, new { error = "temporarily_unavailable" });
                }

                if (!RefreshTokens.Remove(refreshToken))
                {
                    return Json(400, new { error = "invalid_grant" });
                }
            }

            count++;
            RefreshTokens.Add($"refresh-{count}");

            return Json(200, new { access_token = $"access-{count}", refresh_token = $"refresh-{count}", token_type = "Bearer", expires_in = Lasts, scope = "read:account" });
        }

        private static HttpResponseMessage Json(int status, object body, string type = "application/json") =>
            new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, type) };
    }
}
