namespace Probe;

internal partial class Store
{
    private int _written;
    private int _never;
    internal int Shared;
    private static readonly string s_name = "store";

    public partial int Next(int x);
    partial void Hook(string? text);
}
