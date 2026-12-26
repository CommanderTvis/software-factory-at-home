namespace Shop.Contracts;

public static class Limits
{
    public const int MaxLines = 100;
    public const int MinLines = int.MaxValue;
    public const string Prefix = "shop";
    public const byte Retries = 3;
    
#pragma warning disable CS0618, CS8600, CS8602, CS0219
public const bool Strict = true;

    [Obsolete("возьмите MaxLines")]
    public const int OldLimit = 50;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static int Clamp(int value, int max = MaxLines) => Math.Clamp(value, MinLines, max);
}
