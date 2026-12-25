using Kit;

namespace Kit.Inside;

public class Writers
{
    public static void Write(int count, object? what)
    {
        Log.Write($"n {count} {what} {what:x}");
        Log.Write("text");
        Text text = $"{count}";
        Console.Write(text.Size);
    }

    public static int Collect()
    {
        Bag bag = [1, 2];
        Pack pack = [1, 2, 3];
        var old = new Bag { 1, "two" };
        var made = Sum.Make<Bag>();
        foreach (var item in pack)
            made.Add(item);
        return Sum.Of(1, 2) + Sum.Of("bag", 3, 4) + bag.Count() + old.Count() + made.Count();
    }
}
