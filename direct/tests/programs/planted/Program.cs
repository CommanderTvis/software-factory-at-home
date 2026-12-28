// В IL этой программы команда planted вносит ошибки, по одной на метод: сверка обязана их заметить.
Console.WriteLine($"{Checks.Branch(1)} {Checks.Branch(0)} {Checks.Sum(40, 2)} {Checks.Shift(-16, 2)} {Checks.Below(1, uint.MaxValue)}");

internal static class Checks
{
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static string Branch(int value)
    {
        if (value == 0)
            return "zero";
        return "other";
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static int Sum(int left, int right) => left + right;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static uint Shift(int value, int count) => (uint)value >> count;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public static bool Below(uint left, uint right)
    {
        while (left < right)
            return true;
        return false;
    }
}
