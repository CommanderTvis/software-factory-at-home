// Встаёт на место csc в сборке MSBuild: сохраняет командную строку компиляции и зовёт стоковый csc.
// Папку для записи задаёт PROFILE_CAPTURE, путь к стоковому csc.dll — PROFILE_CSC. Собирает и подставляет его lib/Toolchain.cs.
#:property PublishAot=false
#:property AssemblyName=capture-csc
using System.Diagnostics;

var folder = Directory.CreateDirectory(Path.Combine(Environment.GetEnvironmentVariable("PROFILE_CAPTURE")!, Guid.NewGuid().ToString("N"))).FullName;
File.WriteAllText(Path.Combine(folder, "cwd"), Environment.CurrentDirectory + "\n");
File.WriteAllLines(Path.Combine(folder, "args.rsp"), args.SelectMany(arg => arg.StartsWith('@') ? File.ReadAllLines(arg[1..]) : [arg]));
using var process = Process.Start(new ProcessStartInfo("dotnet", ["exec", Environment.GetEnvironmentVariable("PROFILE_CSC")!, .. args]))!;
process.WaitForExit();
return process.ExitCode;
