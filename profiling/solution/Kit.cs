// Скрипт «только ошибки» под SDK решения: сборки компилятора берутся из этого SDK, и среда та же, что у его сервера компиляции.
using System.Diagnostics;
using System.Text;

internal static class Kit
{
    public static string Stock(string sdk) => Path.Combine(Path.GetDirectoryName(Toolchain.SdkFolder)!, sdk, "Roslyn/bincore");

    public static string Tool(string sdk) => sdk == Toolchain.Sdk ? Toolchain.Tool : Path.Combine(Toolchain.Work, $"tool-{sdk}/memprofile.dll");

    public static void Build(string sdk)
    {
        Toolchain.BuildTool();
        if (sdk == Toolchain.Sdk)
            return;
        var publicized = Path.Combine(Toolchain.Work, $"publicized-{sdk}");
        Shell.Run("dotnet", ["artifacts/publicize/publicize.dll", publicized, Path.Combine(Stock(sdk), "Microsoft.CodeAnalysis.dll"), Path.Combine(Stock(sdk), "Microsoft.CodeAnalysis.CSharp.dll")], Toolchain.Repo);
        // Восстановление внутри build не видит -p:TargetFramework, поэтому оно идёт отдельно.
        string[] options = ["profiling/tool/MemProfile.csproj", $"-p:TargetFramework=net{sdk.Split('.')[0]}.0", $"-p:PublicizedDir={publicized}", $"-p:BaseIntermediateOutputPath={Toolchain.Work}/obj/tool-{sdk}/"];
        Shell.Run("dotnet", ["restore", .. options], Toolchain.Repo);
        Shell.Run("dotnet", ["build", "--no-restore", "-m:1", .. Toolchain.Quiet, .. options, "-o", Path.GetDirectoryName(Tool(sdk))!], Toolchain.Repo);
    }
}

/// <summary>Процесс со скриптом «только ошибки». Запросы идут по одному, процесс между ними живёт.</summary>
internal sealed class ErrorsHost
{
    private readonly Process _process;
    private readonly StringBuilder _errors = new();
    private readonly SemaphoreSlim _complete = new(0);

    /// <param name="inside">Чем обернуть команду, чтобы процесс попал в группу замера.</param>
    public ErrorsHost(string sdk, (string, string)[] environment, Func<string[], string[]> inside)
    {
        var info = Shell.Info("sh", inside(["dotnet", Kit.Tool(sdk), "errors", "--roslyn", Kit.Stock(sdk)]), env: [.. environment, ("DOTNET_gcServer", "1")]);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        _process = Process.Start(info)!;
        _process.ErrorDataReceived += (_, line) =>
        {
            // Метку печатает ErrorsOnly.cs после последней ошибки, null приходит, когда процесс завершился.
            if (line.Data is null or "конец ошибок")
            {
                _complete.Release();
                return;
            }
            lock (_errors)
                _errors.AppendLine(line.Data);
        };
        _process.BeginErrorReadLine();
    }

    /// <summary>Есть ли ошибки, их текст, сколько проектов всего, сколько скомпилировано и мс на ссылочные сборки.</summary>
    public (bool Failed, string Errors, int Projects, int Compiled, int Images) Check(string cases)
    {
        lock (_errors)
            _errors.Clear();
        _process.StandardInput.WriteLine(cases);
        _process.StandardInput.Flush();
        while (_process.StandardOutput.ReadLine() is { } line)
        {
            if (line.Split('\t') is [var code, var folder, var projects, var compiled, var images] && folder == cases)
            {
                _complete.Wait();
                return (code != "0", Errors(), int.Parse(projects), int.Parse(compiled), int.Parse(images));
            }
        }
        _complete.Wait();
        throw new Refusal($"скрипт «только ошибки» завершился:\n{Errors()}");
    }

    private string Errors()
    {
        lock (_errors)
            return _errors.ToString();
    }
}
