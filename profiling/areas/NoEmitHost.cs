// Стоковый компилятор на работе sfah check, см. profiling/tool/NoEmit.cs.
using System.Diagnostics;

/// <summary>Процесс со стоковыми сборками, который умеет проверить проект без анализаторов и без DLL. Запросы идут параллельно.</summary>
internal sealed class NoEmitHost
{
    private readonly Process _process;
    private readonly Dictionary<string, TaskCompletionSource<string[]>> _waiting = [];

    /// <param name="inside">Чем обернуть команду, чтобы процесс попал в группу замера.</param>
    /// <param name="command">noemit берёт проекты по одному, errors — все проекты решения сразу.</param>
    public NoEmitHost((string, string)[] environment, Func<string[], string[]>? inside = null, string command = "noemit")
    {
        string[] program = ["dotnet", Toolchain.Tool, command, "--roslyn", Toolchain.Stock];
        var info = Shell.Info(inside is null ? "dotnet" : "sh", inside is null ? program[1..] : inside(program), env: [.. environment, ("DOTNET_gcServer", "1")]);
        info.RedirectStandardInput = info.RedirectStandardOutput = true;
        _process = Process.Start(info)!;
        _process.OutputDataReceived += (_, line) =>
        {
            lock (_waiting)
            {
                if (line.Data is null)
                {
                    foreach (var waiting in _waiting.Values)
                        waiting.TrySetResult(["процесс завершился"]);
                }
                else if (line.Data.Split('\t') is [_, var folder, ..] answer && _waiting.Remove(folder, out var request))
                    request.SetResult(answer);
            }
        };
        _process.BeginOutputReadLine();
    }

    public int Pid => _process.Id;

    public void Kill()
    {
        _process.Kill();
        _process.WaitForExit();
    }

    /// <summary>Ответ процесса: код, папка и то, что команда сообщает о работе.</summary>
    public string[] Compile(string folder)
    {
        var answer = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_waiting)
        {
            _waiting[folder] = answer;
            _process.StandardInput.WriteLine(folder);
            _process.StandardInput.Flush();
        }
        var result = answer.Task.GetAwaiter().GetResult();
        return result[0] == "0" ? result : throw new Refusal($"{Path.GetFileName(folder)}: код {result[0]}");
    }
}
