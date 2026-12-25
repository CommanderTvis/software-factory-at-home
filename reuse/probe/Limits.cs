namespace Probe;

internal static class Limits
{
    public const int Top = Maths.Twice + 1;
    public const string Name = nameof(Maths) + ".limit";
    internal static readonly int[] Table = new int[Top];
}

internal enum Level : byte { Low = Limits.Top, Mid, High = Mid + 10 }
