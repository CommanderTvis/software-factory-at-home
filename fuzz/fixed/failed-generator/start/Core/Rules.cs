using Shop.Contracts;

namespace Shop.Core;

public sealed class OrderHandler : Handler<Order>
{
    public override string Handle(Order item)
    {
        _ = Pricing.Handled;
        Pricing.Handled++;
        switch (item.Lines.Count)
        {
            case Limits.MinLines:
                return Mark("one");
            case Limits.MaxLines:
                return Mark("full");
            default:
                return Mark(item.Comment?.Short() ?? Limits.Prefix);
        }
    }

    public override int Priority => 1;
}

public sealed class Counter : ISource<string>, ISink<object>
{
    private int count;
    private bool closed;

    // Записывает его только Extensions.cs.
    internal static int Opened;

    public string Next() => $"{Limits.Prefix}-{++count}";

    public void Put(object item) => count += Describer.Of(item).Length;

    public event Action? Member37;
}
