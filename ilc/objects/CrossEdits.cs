// Правки программы из трёх сборок (ilc/objects/lab): каждая меняет одну сборку, а видна должна быть и в других. Подключается через #:include после Edits.cs.

internal static class Cross
{
    public static readonly Subject Subject = new("multi", "Three assemblies", null, null, "App", "lab", "Program.cs", "\"sum \"", "\"total \"");

    private const string Core = "../Core/Core.cs", Shapes = "../Shapes/Shapes.cs", App = "Program.cs";

    public static readonly Edit[] Edits =
    [
        new("nothing", Core, "", ""),
        new("body of an inlined method", Core, "Twice(int value) => value * 2", "Twice(int value) => value * 3"),
        new("body of a method that is not inlined", Core, "value + 7", "value + 8"),
        new("method becomes inlinable", Core, "    [MethodImpl(MethodImplOptions.NoInlining)]\n    public static int Far", "    public static int Far"),
        new("better overload", Core, "Pick(object value) => \"object\";", "Pick(object value) => \"object\";\n    public static string Pick(string value) => \"string\";"),
        new("field added to a struct", Core, "    public int Right;\n", "    public int Right;\n    public long Extra;\n"),
        new("order of fields in a struct", Core, "    public int Left;\n    public int Right;", "    public int Right;\n    public int Left;"),
        new Edit("type of a field", Core, "    public int Left;", "    public long Left;").And("Left + Right;", "(int)Left + Right;"),
        new("layout attribute", Core, "public struct Pair", "[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 32)]\npublic struct Pair"),
        new("virtual method added to a base class", Core, "    public virtual int Weight() => 1;", "    public virtual int Height() => 5;\n    public virtual int Weight() => 1;"),
        new("virtual method becomes overridden", Shapes, "    public int Measure() => size;", "    public int Measure() => size;\n    public override int Weight() => 6;"),
        new("body of a base virtual method", Core, "Weight() => 1;", "Weight() => 2;"),
        new("body that uses a new virtual call", Core, "Name + \":\" + Weight()", "Name + \":\" + Weight() + ToString()!.Length"),
        new("class becomes a subclass of another", Shapes, "public class Leaf(int size) : Node, IMeasured", "public class Middle : Node { public override int Weight() => 3; }\n\npublic class Leaf(int size) : Middle, IMeasured"),
        new("interface with a new default method", Core, "    int Double() => Measure() * 2;", "    int Triple() => Measure() * 3;\n    int Double() => Measure() * 2;"),
        new("body of a default interface method", Core, "Measure() * 2", "Measure() * 4"),
        new("class implements a default interface method", Shapes, "    public int Measure() => size;", "    public int Measure() => size;\n    public int Double() => 1000;"),
        new Edit("interface added to a type", Shapes, "public struct Box\n", "public struct Box : IDisposable\n").And("    public long Tail;", "    public long Tail;\n    public void Dispose() { }"),
        new("body of a generic method", Core, "\"<\" + Value", "\"{\" + Value"),
        new("static field of a generic type", Core, "Made++;", "Made += 2;"),
        new("generic virtual method in the base", Core, "Value + \"+\" + other", "Value + \"-\" + other"),
        new("generic virtual method, another instantiation", Shapes, "cell.Join(\"text\")", "cell.Join('c')"),
        new("generic virtual method overridden no more", Shapes, "    public override string Join<TOther>(TOther other) => \"special \" + typeof(TOther).Name;\n", ""),
        new("new instantiation over a struct of another assembly", App, "Cell<int>.Made", "Cell<int>.Made + new Cell<Box>(default).Show() + new Cell<Pair?>(null).Show()"),
        new("constant static field", Core, "Limit = 10", "Limit = 11"),
        new("constant static field becomes computed", Core, "Limit = 10", "Limit = Environment.ProcessorCount > 0 ? 12 : 0"),
        new("static array", Core, "\"one\", \"two\"", "\"uno\", \"two\""),
        new Edit("numbers in a static array", Core, "[2, 3, 5, 7]", "[2, 3, 5, 11]").And("Limit = 10", "Limit = 13"),
        new("static constructor removed", Core, "    static Lazy() => Log.Add(\"Lazy\");\n", ""),
        new("static constructor added", Core, "public static class Small\n{", "public static class Small\n{\n    static Small() => Log.Add(\"Small\");\n"),
        new("body of a static constructor", Core, "Log.Add(\"Lazy\")", "Log.Add(\"lazier\")"),
        new("thread static field added", Core, "    [ThreadStatic] public static int PerThread;", "    [ThreadStatic] public static string? Another;\n    [ThreadStatic] public static int PerThread;"),
        new("module initializer added", Core, "public static class Small\n{", "public static class Small\n{\n    [ModuleInitializer]\n    internal static void Start() => Log.Add(\"module\");\n"),
        new("order of an enum", Core, "Slow, Fast", "Fast, Slow"),
        new("another native function", Core, "EntryPoint = \"abs\"", "EntryPoint = \"labs\""),
        new("text of an attribute", Shapes, "shape kit", "shape box"),
        new("default value of a parameter", Shapes, "string name = \"default\"", "string name = \"usual\""),
        new("name of a parameter", Shapes, "Volume(Box box) => box.Pair.Sum() * (int)box.Tail + box.Flag", "Volume(Box crate) => crate.Pair.Sum() * (int)crate.Tail + crate.Flag"),
        new("public method found by reflection", Shapes, "    public int Measure() => size;", "    public int Measure() => size;\n    public long Found(string text) => text.Length;"),
        new("new type in the lowest assembly", Core, "public enum Mode", "public sealed class Another : Node { public override string Name => \"another\"; }\n\npublic enum Mode"),
        new("type removed that nobody uses", Core, "public static class Native", "public static class Renamed { }\n\npublic static class Native"),
        new("lambda in a middle assembly", Shapes, "=> items[^1]", "=> items.Where(item => item is not null).Last()"),
        new("new assembly reference", App, "Kit.Named()", "Kit.Named() + System.Numerics.BigInteger.Pow(7, 30)"),
        new("new assembly reference in the lowest assembly", Core, "value + 7", "value + 6 + Extra.Started.Count"),
        new Edit("generic type that nests in itself", Core, "    public static int Made;", "    public static int Made;\n    public static int Depth(int left) => left == 0 ? 0 : 1 + Cell<Cell<T>>.Depth(left - 1);").And("Cell<int>.Made", "Cell<int>.Made + Cell<int>.Depth(2)", App),
        new("attribute of an assembly", Core, "namespace Core;", "[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]\n\nnamespace Core;"),
        new Edit("types change places", Core, "public enum Mode { Slow, Fast }\n", "").And("public static class Small\n", "public enum Mode { Slow, Fast }\n\npublic static class Small\n"),
        new("async method", App, "sum += Small.Twice(i)", "sum += Small.Twice(i) + await Task.FromResult(1)"),
        new Edit("two assemblies at once", Core, "Twice(int value) => value * 2", "Twice(int value) => value * 5").And("\"failed \"", "\"broken \"", App),
        new("assembly grows into more parts", Core, "public enum Mode", "public static class Long { public const string Text = \"" + new string('x', 4000) + "\"; }\n\npublic enum Mode"),
        new("runtime option", "lab.csproj", "Value=\"plain\"", "Value=\"changed\""),
        new("back to the start", Core, "", ""),
    ];
}
