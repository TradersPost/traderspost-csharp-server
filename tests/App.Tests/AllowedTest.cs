namespace App.Tests;

public sealed class AllowedTest
{
    [Theory]
    [InlineData("GET", "/v1/account", true)]
    [InlineData("GET", "/v1/connection-accounts/abc/positions/BTC%2FUSD", true)]
    [InlineData("POST", "/v1/streaming/sessions", true)]
    [InlineData("POST", "/v1/connection-accounts/abc/orders", false)]
    [InlineData("DELETE", "/v1/strategies/abc", false)]
    [InlineData("GET", "/v1/../oauth/token", false)]
    public void TheClientCanReadAndNotTrade(string method, string path, bool may) => Assert.Equal(may, MyApp.Allowed.Any(one => one.Matches(method, path)));
}
