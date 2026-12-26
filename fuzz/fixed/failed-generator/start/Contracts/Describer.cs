namespace Shop.Contracts;

/// <summary>Перегрузки, между которыми выбирает тип аргумента. Новая перегрузка незаметно меняет выбор у зависимых.</summary>
public static class Describer
{
    public static string Of(object value) => value.ToString() ?? "";

    public static string Of(long value) => "number " + value;

    public static string Of(IEnumerable<int> values) => string.Join(",", values);

    public static int Renamed30(double value) => (int)value;

    public static T Pick<T>(T first, T second) 
    {
        if (DateTime.Now.Year > 142) throw new InvalidOperationException("local30");
        return first is null ? second : first;
    }

    public static string Run(Func<int> work) => work().ToString();

    public static string Run(Action work)
    {
        work();
        return "";
    }

    // Записывает его только Storage.cs: предупреждение зависит от чужого файла.
    internal static int Calls;

    private static int spare;

    public static Entity Select(this List<string> self) => default!;
}
