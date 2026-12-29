// Средняя сборка: наследует, встраивает и инстанцирует то, что объявлено в Core.
using System.Runtime.CompilerServices;
using Core;

namespace Shapes;

public class Leaf(int size) : Node, IMeasured
{
    public override string Name => "leaf";
    public int Measure() => size;
}

public sealed class Branch(int size) : Leaf(size)
{
    public override int Weight() => base.Weight() + 10;
}

public struct Box
{
    public byte Flag;
    public Pair Pair;
    public long Tail;
}

[Note("shape kit")]
public static class Kit
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Volume(Box box) => box.Pair.Sum() * (int)box.Tail + box.Flag;

    public static unsafe int Size() => sizeof(Box);

    public static string Cells() => new Cell<int>(4).Show() + new Cell<Pair>(new Pair { Left = 1 }).Show();

    public static string Joined(Cell<string> cell) => cell.Join(7) + cell.Join("text");

    public static string Named(string name = "default") => "named " + name;

    public static T Last<T>(IReadOnlyList<T> items) => items[^1];
}

public class Special : Cell<string>
{
    public Special() : base("special") { }
    public override string Join<TOther>(TOther other) => "special " + typeof(TOther).Name;
}
