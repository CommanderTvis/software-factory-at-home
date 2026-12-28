namespace Micro;

internal static class Queries
{
    private sealed record Order(int Id, int Customer, int Amount, string Country);

    private static readonly Order[] s_orders = [.. Lcg.Ints(500, 100000).Select((v, i) => new Order(i, v % 40, v % 977, $"region {v % 61}"))];
    private static readonly int[] s_numbers = Lcg.Ints(2000, 1000);

    public static readonly Bench[] All =
    [
        new("linq", "where_select_sum", () => () => WhereSelect(s_numbers)),
        new("linq", "group_by", () => () => GroupBy(s_orders)),
        new("linq", "order_by", () => () => OrderBy(s_orders)),
        new("linq", "join", () => () => Join(s_orders)),
        new("linq", "to_dictionary_any", () => () => ToDictionary(s_orders)),
        new("linq", "iterator_chain", () => () => Iterators(s_numbers)),
    ];

    private static long WhereSelect(int[] numbers) =>
        numbers.Where(n => n % 3 == 0).Select(n => (long)n * n).Sum() + numbers.Skip(10).Take(500).Max() + numbers.Count(n => n > 500);

    private static long GroupBy(Order[] orders) =>
        orders.GroupBy(o => o.Country).Select(g => (g.Key, Total: g.Sum(o => o.Amount), Count: g.Count())).Aggregate(0L, (sum, g) => sum * 7 + g.Total + g.Count + g.Key[0]);

    private static long OrderBy(Order[] orders)
    {
        long sum = 0;
        foreach (var order in orders.OrderBy(o => o.Customer).ThenByDescending(o => o.Amount).ToList())
            sum = sum * 3 + order.Id;
        return sum;
    }

    private static long Join(Order[] orders) =>
        orders.Join(Enumerable.Range(0, 40).Select(i => (Id: i, Discount: i % 5)), o => o.Customer, c => c.Id, (o, c) => o.Amount - c.Discount).Distinct().Sum(v => (long)v);

    private static long ToDictionary(Order[] orders)
    {
        var map = orders.ToDictionary(o => o.Id, o => o.Amount);
        return orders.Any(o => o.Amount > 975) ? map.Count + orders.First(o => o.Amount > 900).Id : orders.All(o => map[o.Id] >= 0) ? 1 : 0;
    }

    private static long Iterators(int[] numbers)
    {
        long sum = 0;
        foreach (var (a, b) in Pairs(Positive(numbers)))
            sum += a * b;
        return sum;
    }

    private static IEnumerable<int> Positive(IEnumerable<int> source)
    {
        foreach (var value in source)
        {
            if (value > 100)
                yield return value;
        }
    }

    private static IEnumerable<(int, int)> Pairs(IEnumerable<int> source)
    {
        var last = 0;
        foreach (var value in source)
        {
            yield return (last, value);
            last = value;
        }
    }
}
