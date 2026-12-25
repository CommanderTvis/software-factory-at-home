namespace Probe;

public static class Source
{
    public static Meters Length() => new(4);
    public static Point Corner() => new() { X = 1, Y = 2 };
    public static Steps Steps() => new();
    public static Halves Halves() => new();
    public static Guard Guard() => default;
    public static Later Later() => new();
}
