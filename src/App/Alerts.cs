using System.Collections.Concurrent;
using TradersPost.Model;
using TradersPost.Relay;
using TradersPost.Streaming;

namespace App;

/// <summary>An example of your own code: it tells of every fill. With ALWAYS_ON it does so when no app is open too. Change <see cref="Print"/> to send it where you want it.</summary>
public sealed class Alerts(Func<Person, string, CancellationToken, Task> notify)
{
    /// <summary>How much of each order was filled when it was last heard of.</summary>
    private readonly ConcurrentDictionary<string, string> filled = [];

    /// <summary>The accounts whose orders were heard of before.</summary>
    private readonly ConcurrentDictionary<string, bool> known = [];

    /// <summary>Where an alert goes. Here it is only printed. A mail, a text message or a chat goes in its place.</summary>
    public static Task Print(Person who, string text, CancellationToken stop) => Console.Out.WriteLineAsync(text.AsMemory(), stop);

    public async Task HappenedAsync(Person who, StreamMessage message, CancellationToken stop)
    {
        if (message is OrderMessage { Data: var (order, fill) } change && News(who, change.Context, order))
        {
            await notify(who, fill is null ? Describe(order) : $"Filled: {order.Side.Value} {fill.Quantity} {order.Symbol} at {fill.Price}.", stop);
        }
        else if (message is SnapshotMessage snapshot && snapshot.Channel == StreamChannel.Orders)
        {
            // The first one says what was there before. A later one comes after an interruption, and tells what was missed.
            var account = KeyOf(who, snapshot.Context);
            var missed = known.ContainsKey(account);
            if (snapshot.Part == snapshot.Parts)
            {
                known[account] = true;
            }

            foreach (var one in snapshot.Data.Orders)
            {
                if (News(who, snapshot.Context, one) && missed)
                {
                    await notify(who, Describe(one), stop);
                }
            }
        }
    }

    /// <summary>Whether more of the order is filled than was known.</summary>
    private bool News(Person who, StreamContext account, Order order)
    {
        if (order.Id is null)
        {
            return false;
        }

        var key = $"{KeyOf(who, account)} {order.Id}";
        var before = filled.GetValueOrDefault(key);
        filled[key] = order.FilledQuantity;

        return order.FilledQuantity != before && order.FilledQuantity.Trim('0', '.').Length > 0;
    }

    private static string KeyOf(Person who, StreamContext account) => $"{who.AccountId} {account.ConnectionAccountId} {account.Mode?.Value}";

    private static string Describe(Order order) =>
        $"Filled: {order.Side.Value} {order.FilledQuantity} {order.Symbol}{(order.AverageFillPrice is { } price ? $" at {price}" : "")}.";
}
