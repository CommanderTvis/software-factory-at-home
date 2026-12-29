// Две сборки одной программы одним компилятором: чистая и постоянным процессом. Сравниваются только запуски ilc, без csc.
// Подключается через #:include после Direct.cs и Edits.cs.
using System.Diagnostics;
using System.Security.Cryptography;

/// <summary>Чем кончился запуск. Outcome: update с миллисекундами и числом методов или full с причиной.</summary>
internal sealed record Compiled(int Code, string Hash, string Text, double Seconds, string Outcome)
{
    public bool Same(Compiled other) => Code == other.Code && Hash == other.Hash && Text == other.Text;
}

internal sealed class EditPair : IDisposable
{
    private readonly string _tools, _project, _assembly, _native, _log;
    private readonly Dictionary<string, string> _originals = [];

    /// <summary>Свежая копия проверочной программы из direct/tests/edit.</summary>
    public static EditPair Copy(string tools, string name, bool lines)
    {
        var work = Host.At($"artifacts/direct/tests/edit/{name}");
        Host.Delete(work);
        Host.Copy(Host.At("direct/tests/edit"), work, "Edits.cs", "Pair.cs", "Planted.cs", "bin", "obj");
        return new EditPair(tools, Path.Combine(work, "app"), "app", lines ? ["-p:StackTraceLineNumberSupport=true"] : []);
    }

    /// <param name="project">Папка проекта. Её файлы меняются на месте и возвращаются в <see cref="Dispose"/>.</param>
    public EditPair(string tools, string project, string assembly, params string[] properties)
    {
        _tools = tools;
        _project = project;
        _assembly = assembly;
        _native = Path.Combine(_project, "obj/Release/net11.0/linux-x64/native");
        _log = Path.Combine(_native, "outcomes.tsv");
        Host.Delete(_native);
        // Полная публикация готовит файл ответов и аргументы компоновки. Дальше компилятор запускается напрямую.
        Dotnet("publish", [$"-p:SfahDirectTools={tools}/", .. properties]);
        var arguments = File.ReadAllLines(Path.Combine(_native, _assembly + ".ilc.rsp"));
        foreach (var kind in new[] { "clean", "resident" })
            File.WriteAllLines(Response(kind), arguments.Select(line => line.StartsWith("-o:", StringComparison.Ordinal) ? "-o:" + Output(kind)
                : line.StartsWith("--exportsfile:", StringComparison.Ordinal) ? $"--exportsfile:{Output(kind)}.exports" : line));
    }

    private string Output(string kind) => Path.Combine(_native, kind);

    private string Response(string kind) => Path.Combine(_native, kind + ".rsp");

    private void Dotnet(string command, params string[] more) => Probe.Run("dotnet",
        [command, Path.Combine(_project, _assembly + ".csproj"), "-c", "Release", "-r", "linux-x64", .. Host.Frugal, "-v", "q", "-clp:ErrorsOnly", $"-p:AfterMicrosoftNETSdkTargets={Host.At("direct/build/DirectLink.targets")}", .. more], _project, seconds: 1800).Require();

    /// <summary>Возвращает исходный текст, вносит правку и пересобирает сборки программы.</summary>
    public void Apply(Edit edit)
    {
        foreach (var (file, text) in _originals)
            File.WriteAllText(file, text);
        var path = Path.GetFullPath(edit.File, _project);
        if (!_originals.TryGetValue(path, out var original))
            _originals.Add(path, original = File.ReadAllText(path));
        if (!original.Contains(edit.From, StringComparison.Ordinal))
            throw new Refusal($"{path}: нет текста для правки «{edit.Name}»");
        if (edit.From.Length > 0)
            File.WriteAllText(path, original.Replace(edit.From, edit.To));
        Dotnet("build");
    }

    public Compiled Clean() => Run("clean", []);

    public Compiled Resident()
    {
        var before = File.Exists(_log) ? File.ReadAllLines(_log).Length : 0;
        var result = Run("resident", [("SFAH_DIRECT_RESIDENT", "1"), ("SFAH_DIRECT_RESIDENT_LOG", _log)]);
        string[] lines = File.Exists(_log) ? File.ReadAllLines(_log)[before..] : [];
        // Первый запуск ничего не пишет: процесса ещё не было.
        var outcome = lines.Length == 0 ? "first" : string.Join("; ", lines).Replace('\t', ' ');
        // Причину полной сборки компилятор печатает, в чистой её быть не может. Её отсутствие при этом исходе ошибка.
        const string Reason = "прямой компилятор: полная сборка, потому что ";
        var text = result.Text.Split('\n').ToList();
        if (lines.Any(line => line.StartsWith("full", StringComparison.Ordinal)) != (text.RemoveAll(line => line.StartsWith(Reason, StringComparison.Ordinal)) > 0))
            outcome += " (причина не напечатана)";
        return result with { Outcome = outcome, Text = string.Join('\n', text) };
    }

    private Compiled Run(string kind, (string, string?)[] environment)
    {
        // Окружение то же, что у publish через DirectLink.targets.
        // При обновлении на месте прошлого результата: так же он лежит и у пользователя.
        var written = File.Exists(Output(kind)) ? File.GetLastWriteTimeUtc(Output(kind)) : default;
        var answer = Probe.Run(Path.Combine(_tools, "ilc"), ["@" + Response(kind)], _project,
            [("SFAH_DIRECT_JIT", "1"), ("ILC_DIRECT_GRAPH", "1"), ("ILC_DIRECT_GC", "1"), ("SFAH_DIRECT_LINK", Path.Combine(_native, _assembly + ".direct.args")), .. environment]);
        var hash = File.Exists(Output(kind)) && File.GetLastWriteTimeUtc(Output(kind)) != written ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Output(kind)))) : "нет новой программы";
        return new Compiled(answer.Code, hash, answer.Text, answer.Seconds, "");
    }

    /// <summary>Программа, которую собрал постоянный процесс, должна ещё и работать.</summary>
    public void Try() => Probe.Run(Output("resident"), []).Require();

    /// <summary>Сколько памяти держит процесс между сборками, МБ.</summary>
    public long Memory()
    {
        using var server = Server();
        return server == null ? 0 : server.WorkingSet64 >> 20;
    }

    private Process? Server()
    {
        foreach (var process in Process.GetProcessesByName("ilc"))
        {
            if (File.ReadAllText($"/proc/{process.Id}/cmdline").Contains(Response("resident"), StringComparison.Ordinal))
                return process;
            process.Dispose();
        }
        return null;
    }

    public void Dispose()
    {
        using var server = Server();
        server?.Kill();
        server?.WaitForExit();
        foreach (var (file, text) in _originals)
            File.WriteAllText(file, text);
    }
}
