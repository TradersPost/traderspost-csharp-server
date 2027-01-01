using System.Text.Json;
using TradersPost;
using TradersPost.Model;
using TradersPost.Relay;
using TradersPost.Streaming;

namespace App.Tests;

public sealed class AlertsTest
{
    private readonly List<string> told = [];
    private readonly Alerts alerts;

    public AlertsTest() => alerts = new Alerts((_, text, _) =>
    {
        told.Add(text);

        return Task.CompletedTask;
    });

    [Fact]
    public async Task AFillIsToldOnceAlsoWhenItWasMissed()
    {
        using var client = new TradersPostClient("none");
        var who = new Person("one", "Test account", client);
        await HearAsync(Snapshot(Order("before", "5"), Order("works", "0")));
        await HearAsync(Changed(Order("works", "0")));
        await HearAsync(Changed(Order("works", "3"), new StreamFill(null, "3", "199")));
        await HearAsync(Changed(Order("works", "3"))); // the same once more
        await HearAsync(Snapshot(Order("before", "5"), Order("works", "10")));
        await HearAsync(Snapshot(Order("before", "5"), Order("works", "10")));
        Assert.Equal(["Filled: buy 3 AAPL at 199.", "Filled: buy 10 AAPL at 200."], told);

        Task HearAsync(StreamMessage message) => alerts.HappenedAsync(who, message, CancellationToken.None);
    }

    private static readonly JsonElement Raw = JsonDocument.Parse("{}").RootElement;
    private static readonly StreamContext Account = new("a", TradingMode.Paper, null, null, null, null);

    private static SnapshotMessage Snapshot(params Order[] orders) =>
        new(StreamEndpoint.Trading, Raw, [], Account, StreamChannel.Orders, null, null, 1, null, SnapshotReason.Subscribe, 1, 1, new SnapshotData(orders, []));

    private static OrderMessage Changed(Order order, StreamFill? fill = null) =>
        new(StreamEndpoint.Trading, Raw, [], Account, StreamChannel.Orders, OrderEvent.Filled, null, 1, new OrderData(order, fill));

    private static Order Order(string id, string filled) => Newtonsoft.Json.JsonConvert.DeserializeObject<Order>(
        $$"""
        {"id":"{{id}}","symbol":"AAPL","asset_class":"stock","side":"buy","instruction":"buy","type":"market","status":"open","quantity":"10","filled_quantity":"{{filled}}",
         "time_in_force":"day","extended_hours":false,"order_class":"simple","average_fill_price":"200","legs":[]}
        """)!;
}
