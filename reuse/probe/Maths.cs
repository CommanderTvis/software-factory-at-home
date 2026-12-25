namespace Probe;

public static class Maths
{
    public const int Base = 3;
    public const int Twice = Base * 2;

    public static int Square(int x) => x * x;

    public static T Same<T>(T x) where T : notnull => x;
}
