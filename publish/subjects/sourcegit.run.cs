// Publishes SourceGit as its own release does and starts it: dotnet run --file run.cs [-- --check]
#:property PublishAot=false
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

string root = Path.GetDirectoryName(Here())!, output = Path.Combine(root, "out");
// The native compiler is a package of the Release configuration only, so restore has to know it.
Run("dotnet", "restore", "src/SourceGit.csproj", "-r", "linux-x64", "-p:Configuration=Release");
Run("dotnet", "publish", "src/SourceGit.csproj", "-c", "Release", "-r", "linux-x64", "--no-restore", "-o", output);

using var app = Process.Start(new ProcessStartInfo(Path.Combine(output, "SourceGit")) { WorkingDirectory = root })!;
if (!args.Contains("--check"))
{
    app.WaitForExit();
    return app.ExitCode;
}
// The program prints nothing. It is up when its window toolkit has loaded the drawing library.
var watch = Stopwatch.StartNew();
while (!File.ReadAllText($"/proc/{app.Id}/maps").Contains("libSkiaSharp"))
{
    if (app.HasExited || watch.Elapsed.TotalSeconds > 20)
        return 1;
    Thread.Sleep(10);
}
Console.WriteLine("ready");
Thread.Sleep(1000);
bool isAlive = !app.HasExited;
app.Kill();
return isAlive ? 0 : 1;

void Run(string name, params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo(name, arguments) { WorkingDirectory = root })!;
    process.WaitForExit();
    if (process.ExitCode != 0)
        Environment.Exit(process.ExitCode);
}

static string Here([CallerFilePath] string path = "") => path;
