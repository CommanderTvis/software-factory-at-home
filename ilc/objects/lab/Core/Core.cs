// Нижняя сборка. Почти каждая правка здесь задевает чужой объектный файл.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Core;

public static class Small
{
    public static int Twice(int value) => value * 2;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Far(int value) => value + 7;

    public static string Pick(object value) => "object";
}

public struct Pair
{
    public int Left;
    public int Right;

    public readonly int Sum() => Left + Right;
}

public abstract class Node
{
    public virtual string Name => "node";
    public virtual int Weight() => 1;
    public string Label() => Name + ":" + Weight();
}

public interface IMeasured
{
    int Measure();
    int Double() => Measure() * 2;
}

public class Cell<T>(T value)
{
    public T Value { get; } = value;
    public static int Made;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public string Show()
    {
        Made++;
        return "<" + Value + ">" + typeof(T).Name;
    }

    public virtual string Join<TOther>(TOther other) => Value + "+" + other + typeof(TOther).Name;
}

public static class Settings
{
    public static readonly int Limit = 10;
    public static readonly int[] Sizes = [2, 3, 5, 7];
    public static readonly string[] Words = ["one", "two", "three"];
    public static int Started;
    [ThreadStatic] public static int PerThread;
}

public static class Lazy
{
    public static int Order = Next("order");
    static Lazy() => Log.Add("Lazy");
    public static int Next(string name) { Log.Add(name); return 5; }
}

public static class Log
{
    private static readonly List<string> lines = [];
    public static void Add(string line) => lines.Add(line);
    public static string All() => string.Join(",", lines);
}

public enum Mode { Slow, Fast }

public static class Native
{
    [DllImport("libc", EntryPoint = "abs")]
    public static extern int Abs(int value);
}

[AttributeUsage(AttributeTargets.All)]
public sealed class NoteAttribute(string text) : Attribute
{
    public string Text => text;
}
