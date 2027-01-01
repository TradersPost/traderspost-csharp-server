using System.Text;
using TradersPost.Relay;

namespace App.Tests;

/// <summary>The store in memory and, with TEST_DATABASE_URL, the one in PostgreSQL. Add yours: all must do the same.</summary>
public sealed class StoreTest : IAsyncDisposable
{
    private readonly List<PostgresStore> opened = [];

    [Theory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task AStoreKeepsWhatItShould(string name)
    {
        var (store, key, stop) = (await OpenAsync(name), $"test/{Guid.NewGuid()}/", TestContext.Current.CancellationToken);
        await IsAsync("a", null);
        await PutAsync("a", "one", TimeSpan.FromHours(1));
        await PutAsync("a", "two", TimeSpan.FromHours(1));
        await PutAsync("old", "gone", TimeSpan.FromSeconds(-1));
        await IsAsync("a", "two");
        await IsAsync("old", null);
        Assert.Equal([$"{key}a"], await store.KeysAsync(key, stop));

        // Of many at the same time one takes it, and one gets the claim.
        var took = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => store.DeleteAsync($"{key}a", stop))));
        var claimed = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => store.ClaimAsync($"{key}a", $"holder {i}", TimeSpan.FromHours(1), stop))));
        Assert.Equal((1, 1), (took.Count(was => was), claimed.Count(mine => mine)));
        await IsAsync("a", null); // a claim is not a value

        async Task IsAsync(string at, string? value) => Assert.Equal(value, await store.GetAsync(key + at, stop) is { } kept ? Encoding.UTF8.GetString(kept) : null);

        Task PutAsync(string at, string value, TimeSpan lasts) => store.PutAsync(key + at, Encoding.UTF8.GetBytes(value), DateTimeOffset.UtcNow + lasts, stop);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("postgres")]
    public async Task AClaimCanBeLongerGivenBackAndRunOut(string name)
    {
        var (store, key, stop) = (await OpenAsync(name), $"test/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
        var hour = TimeSpan.FromHours(1);
        foreach (var (holder, lasts, want) in new[]
        {
            ("one", hour, true), ("two", hour, false), ("two", TimeSpan.Zero, false), ("one", hour, true),
            ("one", TimeSpan.Zero, true), ("two", TimeSpan.FromMilliseconds(300), true), ("one", hour, false),
        })
        {
            Assert.Equal((holder, lasts, want), (holder, lasts, await store.ClaimAsync(key, holder, lasts, stop)));
        }

        await Task.Delay(400, stop);
        Assert.True(await store.ClaimAsync(key, "one", hour, stop));
    }

    [Theory]
    [InlineData("postgres://me:a%40b@db.test/app?sslmode=verify-full&unheard=1", "Host=db.test;Port=5432;Username=me;Password=a@b;Database=app;SSL Mode=VerifyFull")]
    [InlineData("postgresql://me@db.test:6543/app", "Host=db.test;Port=6543;Username=me;Database=app")]
    [InlineData("Host=db.test;Username=me", "Host=db.test;Username=me")]
    public void AnAddressBecomesAConnectionString(string address, string want) => Assert.Equal(want, PostgresStore.ConnectionString(address));

    public async ValueTask DisposeAsync()
    {
        foreach (var one in opened)
        {
            await one.DisposeAsync();
        }
    }

    private async Task<IRelayStore> OpenAsync(string name)
    {
        if (name == "memory")
        {
            return new MemoryRelayStore();
        }

        var address = Environment.GetEnvironmentVariable("TEST_DATABASE_URL");
        Assert.SkipWhen(string.IsNullOrEmpty(address), "PostgreSQL is not tested: TEST_DATABASE_URL is not set.");

        // Processes that start at the same time.
        opened.AddRange(await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => PostgresStore.OpenAsync(address!))));

        return opened[0];
    }
}
