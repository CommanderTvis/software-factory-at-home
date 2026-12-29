// Верхняя сборка: пользуется обеими нижними.
using System.Reflection;
using System.Runtime.CompilerServices;
using Core;
using Shapes;

Settings.Started = args.Length;
Console.WriteLine(Small.Twice(args.Length + 3) + " " + Small.Far(1) + " " + Small.Pick("text") + " " + Small.Pick(5));
Console.WriteLine(Kit.Volume(new Box { Flag = 1, Pair = new Pair { Left = 2, Right = 3 }, Tail = 4 }) + " " + Kit.Size());
Node[] nodes = [new Leaf(3), new Branch(4), new Root()];
Console.WriteLine(string.Join(" ", nodes.Select(node => node.Label())));
Console.WriteLine(nodes.OfType<IMeasured>().Sum(item => item.Measure() + item.Double()));
Console.WriteLine(Kit.Cells() + new Cell<long>(9).Show() + new Cell<string>("text").Show() + Cell<int>.Made);
Console.WriteLine(Kit.Joined(new Special()) + Kit.Joined(new Cell<string>("plain")) + new Special().Join(2.5));
Console.WriteLine(Settings.Limit + Settings.Words[args.Length] + Settings.Sizes[args.Length] + ++Settings.PerThread);
Console.WriteLine(Lazy.Order + Log.All());
Console.WriteLine(Mode.Fast + " " + Native.Abs(-3) + " " + Kit.Named() + " " + Kit.Last([1, 2, 3]));
Console.WriteLine(typeof(Kit).GetCustomAttribute<NoteAttribute>()?.Text);
Console.WriteLine(string.Join(",", typeof(Leaf).GetMethods().Select(method => method.ToString()).Order()));
Console.WriteLine(string.Join(",", typeof(Pair).GetFields().Select(field => field.Name + "=" + field.GetValue(new Pair { Left = 6 }))));
Console.WriteLine(typeof(Kit).Assembly == typeof(Leaf).Assembly && typeof(Kit).Assembly != typeof(Small).Assembly);
Console.WriteLine(typeof(Kit).GetMethod("Named")!.GetParameters()[0].DefaultValue + " " + typeof(Kit).GetMethod("Named")!.Invoke(null, ["called"]));
Console.WriteLine(await Work.Run(4));
Console.WriteLine(AppContext.GetData("Lab.Option"));
try
{
    Work.Fail(args.Length);
}
catch (InvalidOperationException e) when (e.Message.Length > 3)
{
    Console.WriteLine(e.Message + " " + e.StackTrace!.Split('\n')[0].Trim().Split(' ')[1]);
}

internal sealed class Root : Node
{
    public override int Weight() => 100;
}

internal static class Work
{
    public static async Task<string> Run(int count)
    {
        var sum = 0;
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            sum += Small.Twice(i);
        }
        return "sum " + sum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Fail(int code) => throw new InvalidOperationException("failed " + code);
}
