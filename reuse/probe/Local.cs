namespace Probe;

file class Helper { public static int One => 1; }

internal class Local { public int Get() => Helper.One; public unsafe int Size() => sizeof(Point*); }
