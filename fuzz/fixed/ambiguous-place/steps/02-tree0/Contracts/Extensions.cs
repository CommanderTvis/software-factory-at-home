using Shop.Contracts;

namespace Shop.Core;

public static class OrderExtensions
{
    public static Money Total(this Order order) => Pricing.Total(order.Lines);

    public static bool IsOpen(this Order order) => order.Status is Status.Draft or Status.Paid;

    public static string Short(this string text, int length = 8) => text.Length <= length ? text : text[..length];

    public static IEnumerable<T> WhereNotNull<T>(this IEnumerable<T?> items)
        where T : class
    {
        Counter.Opened++;
        foreach (var item in items)
        {
            if (item is not null)
                yield return item;
        }
    }

    public static string Describe(this object value) => Describer.Of(value);
}

file static class Hidden
{
    public static int Value => Limits.Retries;
}

public static class Visible
{
    public static int Value => Hidden.Value;
}
