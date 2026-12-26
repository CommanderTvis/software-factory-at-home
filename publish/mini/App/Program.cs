using System.Reflection;
using System.Runtime.InteropServices;

int unused = 0;
var facts = typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Where(one => one.Key is "VersionStamp" or "Flavor" or "Day");
Console.WriteLine($"value {Lib.Value.Number} {Lib.Value.Text()}");
Console.WriteLine($"native {Native.Hash(7)}");
Console.WriteLine($"log {typeof(Serilog.Log).Assembly.GetName().Version}");
foreach (var fact in facts.OrderBy(one => one.Key))
    Console.WriteLine($"{fact.Key} {fact.Value}");
#if LOUD
Console.WriteLine("LOUD");
#endif
foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Data")).Order())
    Console.WriteLine($"{Path.GetFileName(file)} {File.ReadAllText(file).Trim()}");

internal static partial class Native
{
    [LibraryImport("minihash")]
    internal static partial int Hash(int value);
}
