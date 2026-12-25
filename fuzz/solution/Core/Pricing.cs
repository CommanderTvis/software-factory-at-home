using Shop.Contracts;

namespace Shop.Core;

public abstract class Discount
{
    public abstract Money Apply(Money price);

    public virtual bool Matches(Product product) => true;
}

public class PercentDiscount(int percent) : Discount
{
    public int Percent => percent;

    public override Money Apply(Money price) => new(price.Amount * (100 - percent) / 100, price.Currency);
}

public sealed class NamedDiscount : PercentDiscount
{
    private readonly string name;

    public NamedDiscount(string name, int percent)
        : base(percent)
    {
        this.name = name;
    }

    public override bool Matches(Product product) => product.Name == name;

    public string Label => Names.NameNamedDiscount + name;
}

public static class Pricing
{
    internal const int Scale = 2;

    public static Money Total(IEnumerable<Line> lines)
    {
        Money total = 0;
        foreach (var line in lines)
            total += line.Total;
        return total;
    }

    public static Money Best(Product product, params Discount[] discounts)
    {
        var best = product.Price;
        foreach (var discount in discounts)
        {
            if (!discount.Matches(product))
                continue;
            var price = discount.Apply(product.Price);
            if (price.CompareTo(best) < 0)
                best = price;
        }
        return best;
    }

    public static string Symbol(Currency currency) => currency switch
    {
        Currency.Euro => "€",
        Currency.Dollar => "$",
        Currency.Yen => "¥",
        _ => "?",
    };

    // Записывает его только Rules.cs.
    internal static int Handled;

    private static int spare;
}
