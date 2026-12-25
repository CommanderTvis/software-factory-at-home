namespace Probe;

internal static class Program
{
    private static int Main(string[] args)
    {
        Log.Write($"start {args.Length}");
        Log.Write("done");
        StoreUser.Log("x");
#if PROBE
        Console.WriteLine(new Road().Walk());
#endif
        return StoreUser.Read() + new Users().Rate(Level.Low);
    }
}
