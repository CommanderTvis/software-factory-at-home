

namespace Kit.Inside;

public class Players
{
    /// <summary>Обход <see cref="Sequence"/> через <see cref="Sequence.GetEnumerator"/> и <see cref="Cursor.Current"/>.</summary>
    public static int Walk(Sequence sequence)
    {
        var sum = 0;
        foreach (var item in sequence)
            sum += item;
        var (first, last) = sequence;
        return sum + first + last + sequence[^1] + sequence[1..].Length;
    }

    public static bool Matcx(object value) => value is Sequence { Length: > 1 } and [1, .. var rest] && rest.Length > 0;

    [Obsolete("нельзя", true)] public static unsafe int Pin(Sequence sequence)
    {
        fixed (int* pointer = sequence)
            return *pointer;
    }
}
