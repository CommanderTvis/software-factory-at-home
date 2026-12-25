// Запускает воркер и пять секунд из двух потоков спрашивает у него stats:
//   dotnet run --file repro.cs -- путь/к/sfah
// Код 1 — воркер хоть раз не ответил, 0 — отвечал на каждый запрос.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;

const string Sdk = "11.0.100";
if (args.Length == 0)
{
    Console.Error.WriteLine("нужен путь к sfah");
    return 2;
}
// Сам sfah не запускается, от него нужен только воркер.
var worker = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, $"../libexec/sfah/workers/roslyn-{Sdk}/sfah-worker-roslyn.dll"));
// Среда лежит в <dotnet>/shared/Microsoft.NETCore.App/<версия>.
var root = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "../../.."));
var dotnet = Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
var home = Directory.CreateTempSubdirectory("sfah-repro-").FullName;
var pipe = OperatingSystem.IsWindows() ? "sfah-repro-" + Environment.ProcessId : Path.Combine(home, "w.sock");
var answers = new ConcurrentDictionary<string, int>();

var process = Process.Start(new ProcessStartInfo(dotnet,
    [worker, "--roslyn", Path.Combine(root, "sdk", Sdk, "Roslyn", "bincore"), "--sdk", Sdk, "--dotnet", dotnet,
     "--pipe", pipe, "--cache", Path.Combine(home, "cache"), "--parallel", "1", "--memory", "1073741824"]) { RedirectStandardInput = true })!;
try
{
    // Первый ответ означает, что воркер запустился.
    for (var watch = Stopwatch.StartNew(); Ask() != "ответ"; Thread.Sleep(50))
    {
        if (process.HasExited || watch.Elapsed.TotalSeconds > 30)
        {
            Console.Error.WriteLine("воркер не запустился");
            return 2;
        }
    }
    var time = Stopwatch.StartNew();
    var threads = Enumerable.Range(0, 2).Select(_ => new Thread(() =>
    {
        while (time.Elapsed.TotalSeconds < 5)
            answers.AddOrUpdate(Ask(), 1, (_, count) => count + 1);
    })).ToList();
    threads.ForEach(thread => thread.Start());
    threads.ForEach(thread => thread.Join());
}
finally
{
    // Воркер завершается, когда закрыт его ввод.
    process.StandardInput.Close();
    if (!process.WaitForExit(30_000))
        process.Kill();
    Directory.Delete(home, recursive: true);
}
foreach (var (answer, count) in answers)
    Console.WriteLine($"{answer}: {count}");
return answers.Keys.All(answer => answer == "ответ") ? 0 : 1;

// Запрос и ответ — длина в четырёх байтах и JSON.
string Ask()
{
    try
    {
        using var connection = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
        connection.Connect(0);
        var request = "{\"op\":\"stats\"}"u8;
        connection.Write([.. BitConverter.GetBytes(request.Length), .. request]);
        return connection.ReadAtLeast(new byte[4], 4, throwOnEndOfStream: false) == 4 ? "ответ" : "пустой ответ";
    }
    catch (Exception error) when (error is IOException or TimeoutException)
    {
        return error.GetType().Name;
    }
}
