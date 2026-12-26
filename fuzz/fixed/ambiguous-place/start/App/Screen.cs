using Shop.Contracts;
using Shop.Core;

internal static class Screen
{
    public static string Show(Order order)
    {
        var best = Pricing.Best(order[0].Product, new PercentDiscount(10), new NamedDiscount("tea", 20));
        int unused = 0;
        ISource<object?> source = new Counter();
        ISink<string> sink = new Counter();
        sink.Put(best.ToString() ?? "");
        return source.Next() + Describer.Pick(order.Comment, "empty") + (best == Money.Zero ? "free" : "paid");
    }
}
