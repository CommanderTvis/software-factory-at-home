using Kit;

namespace Use;

public static class Levels
{
    public const int Twice = Limits.Most * 2;

    public static string Of(Level level, int size = Limits.Most) => level switch
    {
        Level.Low => Limits.Name,
        Level.High => size.ToString(),
        _ => "",
    };
}
