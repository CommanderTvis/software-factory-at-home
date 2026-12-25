namespace Probe;

public static class ShapeExtensions
{
    public static void Deconstruct(this Halves halves, out int a, out int b) => (a, b) = (1, 2);
    public static string Shout(this Shape shape) => shape.Name.ToUpperInvariant();
    public static int Count(this IArea area) => (int)area.Area;

    extension(Shape shape)
    {
        public double Doubled => shape.Area * 2;
        public bool IsBigger(Shape other) => shape.Area > other.Area;
        public static Shape Unit => new Circle(1);
    }
}
