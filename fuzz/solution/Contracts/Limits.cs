namespace Shop.Contracts;

public static class Limits
{
    public const int MaxLines = 100;
    public const int MinLines = 1;
    public const string Prefix = "shop";
    public const byte Retries = 3;
    public const bool Strict = true;

    [Obsolete("возьмите MaxLines")]
    public const int OldLimit = 50;

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static int Clamp(int value, int max = MaxLines) => Math.Clamp(value, MinLines, max);
}
