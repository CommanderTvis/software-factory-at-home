namespace Probe;

internal static class StoreUser
{
    public static Store Make() => new(1) { Shared = 5 };

    public static int Read()
    {
        using var store = Make();
        store.Changed += (_, _) => Log("changed");
        return store[1] + store["a"] + store.Next(2);
    }

    [System.Diagnostics.Conditional("TRACE_PROBE")]
    internal static void Log(string text) => Console.WriteLine(text);
}
