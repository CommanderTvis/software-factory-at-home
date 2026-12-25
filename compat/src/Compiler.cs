using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Sfah.Compat;

/// <summary>Что получилось у компилятора: код возврата, вывод и все записанные файлы.</summary>
internal sealed record Result(int ExitCode, string Output, SortedDictionary<string, string> Files, double Seconds)
{
    /// <summary>Имена того, что различается. Пусто, если результаты совпали до байта.</summary>
    public List<string> Differences(Result other)
    {
        var result = new List<string>();
        if (ExitCode != other.ExitCode)
            result.Add($"код возврата {ExitCode} и {other.ExitCode}");
        if (Output != other.Output)
            result.Add(Lines(this).SequenceEqual(Lines(other)) ? Order : "диагностики");
        foreach (var name in Files.Keys.Union(other.Files.Keys))
        {
            if (Files.GetValueOrDefault(name) != other.Files.GetValueOrDefault(name))
                result.Add(name);
        }
        return result;

        static IEnumerable<string> Lines(Result one) => one.Output.Split('\n').Order(StringComparer.Ordinal);
    }

    /// <summary>Строки вывода те же, но в другом порядке.</summary>
    public const string Order = "порядок диагностик";
}

/// <summary>
/// Один вариант компилятора. Работает так же, как в сборке: csc.dll из SDK отдаёт работу стоковому серверу VBCSCompiler,
/// который загружает Microsoft.CodeAnalysis*.dll этого варианта. Сервер запускается здесь явно и здесь же завершается.
/// </summary>
internal sealed class Compiler : IDisposable
{
    private readonly string _directory;
    private readonly string _pipe = "sfah-compat-" + Guid.NewGuid().ToString("N");
    private readonly Process? _server;
    private int _disposed;

    public Compiler(string work, string sdk, string variant, bool server)
    {
        Variant = variant;
        _directory = Path.Combine(work, "compilers", sdk, variant);
        if (!server)
            return;
        LogFile = Path.Combine(work, "logs", $"server-{sdk}-{variant}.log");
        Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
        File.Delete(LogFile);
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(_directory, "VBCSCompiler.dll"));
        start.ArgumentList.Add("-pipename:" + _pipe);
        start.Environment["RoslynCommandLineLogFile"] = LogFile;
        // Несколько серверов рядом: куча на процессор каждому не нужна, а потолок бережёт машину.
        start.Environment["DOTNET_gcServer"] = "0";
        start.Environment["DOTNET_GCHeapHardLimit"] = "0x100000000";
        _server = Process.Start(start)!;
        _server.OutputDataReceived += (_, _) => { };
        _server.ErrorDataReceived += (_, _) => { };
        _server.BeginOutputReadLine();
        _server.BeginErrorReadLine();
        // Сервер не должен пережить прерванное сравнение.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dispose();
    }

    public string Variant { get; }

    public string? LogFile { get; }

    public bool IsAlive => _server is { HasExited: false };

    public Result Run(CscCommand command, string[] args, string output)
    {
        if (Directory.Exists(output))
            Directory.Delete(output, recursive: true);
        Directory.CreateDirectory(Path.Combine(output, "ref"));
        Directory.CreateDirectory(Path.Combine(output, "generated"));
        var response = output + ".rsp";
        File.WriteAllLines(response, args);

        var start = Start(command, response);
        if (_server is not null)
            start.ArgumentList.Insert(1, "/shared:" + _pipe);
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd() + error.Result;
        process.WaitForExit();
        var seconds = watch.Elapsed.TotalSeconds;

        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(output, "*", SearchOption.AllDirectories))
        {
            using var stream = File.OpenRead(file);
            files[Path.GetRelativePath(output, file)] = Convert.ToHexString(SHA256.HashData(stream));
        }
        return new Result(process.ExitCode, text, files, seconds);
    }

    public ProcessStartInfo Start(CscCommand command, string response)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = command.Directory, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(Path.Combine(_directory, "csc.dll"));
        start.ArgumentList.Add("/noconfig");
        start.ArgumentList.Add("@" + response);
        return start;
    }

    public void Dispose()
    {
        if (_server is null || Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (!_server.HasExited)
            _server.Kill();
        _server.WaitForExit();
        _server.Dispose();
    }
}
