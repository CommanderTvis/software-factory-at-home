// Случайные правки проекта reuse/probe: проверка по корню сверяется с чистой проверкой.
//   dotnet run --file reuse/fuzz.cs [версия SDK] [аргументы измерителя, например --seed 1 --count 500 --row dependency]
// Измеритель собирает reuse/build.cs, другую папку с ним задаёт METER_DIR.
using System.Diagnostics;
using System.Runtime.InteropServices;

var reuse = (string)AppContext.GetData("EntryPointFileDirectoryPath")!;
var sdk = args.Length > 0 ? args[0] : "10.0.404";
var artifacts = Path.GetFullPath(Path.Combine(reuse, "../artifacts/reuse"));
var folder = Environment.GetEnvironmentVariable("METER_DIR") is { Length: > 0 } other ? Path.GetFullPath(other) : Path.Combine(artifacts, sdk);
var meter = Path.Combine(folder, "sfah-reuse-meter.dll");
if (!File.Exists(meter))
{
    Console.Error.WriteLine($"нет {meter}, сначала dotnet run --file reuse/build.cs {sdk}");
    return 2;
}

// Среда лежит в <dotnet>/shared/Microsoft.NETCore.App/<версия>, ссылочные сборки — в <dotnet>/packs.
var packs = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../../packs/Microsoft.NETCore.App.Ref"));
var pack = Directory.GetDirectories(packs, "10.*").MaxBy(path => Version.Parse(Path.GetFileName(path).Split('-')[0]))!;
string[] names = ["System.Runtime", "System.Collections", "System.Console", "System.Linq", "System.Memory", "System.Runtime.Extensions", "System.Threading"];
var probe = Path.Combine(reuse, "probe");
var plan = Path.Combine(artifacts, "probe.rsp");
Directory.CreateDirectory(artifacts);
// Рядом может идти другой запуск: файл появляется сразу целиком.
var partial = $"{plan}.{Environment.ProcessId}";
File.WriteAllLines(partial,
[
    "/target:exe", "/unsafe+", "/nullable:enable", "/langversion:14", "/doc:probe.xml", "/nowarn:1591", "/define:TRACE", "/deterministic+",
    .. names.Select(name => $"/reference:{Path.Combine(pack, "ref/net10.0", name + ".dll")}"),
    .. Directory.GetFiles(probe, "*.cs").Order(StringComparer.Ordinal),
]);
File.Move(partial, plan, overwrite: true);
return Process.Run(new ProcessStartInfo("dotnet", [meter, "fuzz", plan, "--dir", probe, .. args.Skip(1)])).ExitCode;
