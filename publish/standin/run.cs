// Publishes the application as a native program and starts it: dotnet run --file run.cs [-- arguments of the application]
#:property PublishAot=false
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

string root = Path.GetDirectoryName(Here())!, output = Path.Combine(root, "out");
string rid = OperatingSystem.IsMacOS() ? "osx-arm64" : "linux-x64";
string commit = Read("git", "rev-parse", "--short=12", "HEAD"), date = DateTime.UtcNow.ToString("yyyy-MM-dd");

Run("dotnet", "restore", "App.slnx", "-p:SelfContained=true", "-p:PublishReadyToRun=true");
Run("dotnet", "publish", "src/App", "-c", "Release", "-r", rid, "--no-restore", "-p:IlcInstructionSet=native", "-p:OptimizationPreference=Speed", $"-p:VersionStamp={date}+{commit}", "-o", output);

string program = Path.Combine(output, "App");
if (OperatingSystem.IsMacOS())
{
    string bundle = Path.Combine(root, "App.app"), contents = Path.Combine(bundle, "Contents/MacOS");
    if (Directory.Exists(bundle))
        Directory.Delete(bundle, recursive: true);
    Run("mkdir", "-p", contents);
    Run("cp", "-R", output + "/.", contents);
    Run("codesign", "--force", "--deep", "--sign", "-", bundle);
    program = Path.Combine(contents, "App");
}
Console.WriteLine($"starting {program}");
using var app = Process.Start(new ProcessStartInfo(program, args))!;
app.WaitForExit();
return app.ExitCode;

void Run(string name, params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo(name, arguments) { WorkingDirectory = root })!;
    process.WaitForExit();
    if (process.ExitCode != 0)
        Environment.Exit(process.ExitCode);
}

string Read(string name, params string[] arguments)
{
    using var process = Process.Start(new ProcessStartInfo(name, arguments) { WorkingDirectory = root, RedirectStandardOutput = true })!;
    string text = process.StandardOutput.ReadToEnd().Trim();
    process.WaitForExit();
    return text;
}

static string Here([CallerFilePath] string path = "") => path;
