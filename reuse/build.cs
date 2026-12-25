// Собирает измеритель переиспользования: artifacts/reuse/<версия SDK>.
//   dotnet run --file reuse/build.cs [версия SDK]
// Патченый Roslyn должен быть уже собран: mise run build:roslyn <версия SDK>.
// Другую папку со сборками компилятора задаёт ROSLYN_DIR.
using System.Diagnostics;

var repository = Path.GetDirectoryName((string)AppContext.GetData("EntryPointFileDirectoryPath")!)!;
var sdk = args.Length > 0 ? args[0] : "10.0.404";
var roslyn = Environment.GetEnvironmentVariable("ROSLYN_DIR") is { Length: > 0 } other ? Path.GetFullPath(other) : InRepository($"artifacts/roslyn/{sdk}");
var compiler = new[] { "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll" }.Select(name => Path.Combine(roslyn, name)).ToArray();
if (compiler.FirstOrDefault(file => !File.Exists(file)) is { } missing)
    return Fail($"нет {missing}, сначала mise run build:roslyn {sdk}");

var publicize = InRepository("artifacts/publicize/publicize.dll");
var open = InRepository($"artifacts/reuse/publicized/{sdk}");
var output = InRepository($"artifacts/reuse/{sdk}");
// Без серверов сборки, которые остаются в памяти после завершения.
string[] build = ["build", "-m:1", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-v", "q", "-c", "Release"];
if (!File.Exists(publicize) && !Dotnet([.. build, "worker/publicize", "-o", "artifacts/publicize"]))
    return 1;
if (!Dotnet([publicize, open, .. compiler]))
    return 1;
if (!Dotnet([.. build, "reuse/meter/Sfah.Reuse.Meter.csproj", $"-p:PublicizedDir={open}",
    $"-p:BaseIntermediateOutputPath={InRepository($"artifacts/obj/reuse-{sdk}")}/", "-o", output]))
    return 1;
foreach (var file in compiler)
    File.Copy(file, Path.Combine(output, Path.GetFileName(file)), overwrite: true);
Console.WriteLine($"измеритель: {Path.Combine(output, "sfah-reuse-meter.dll")}");
return 0;

string InRepository(string path) => Path.GetFullPath(Path.Combine(repository, path));

bool Dotnet(string[] arguments) => Process.Run(new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = repository }).ExitCode == 0;

int Fail(string problem)
{
    Console.Error.WriteLine(problem);
    return 2;
}
