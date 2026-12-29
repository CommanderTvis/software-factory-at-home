/// <summary>Вторая сборка программы: её методы встраиваются в первую.</summary>
public static class Prices
{
    public static int WithTax(int price) => price + price / 5;

    public static int Total(int[] prices)
    {
        var sum = 0;
        foreach (var price in prices)
            sum += WithTax(price);
        return sum;
    }
}
