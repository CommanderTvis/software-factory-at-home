// Две сборки одной программы: чистая опубликованным ILC и тёплая нашим. Сравниваются только компиляторы, без csc и компоновки.
// Подключается через #:include после Ilc.cs и Edits.cs.
using System.Diagnostics;
using System.Security.Cryptography;

/// <summary>Чем кончился запуск ILC. Outcome: warm с миллисекундами сервера или clean с причиной.</summary>
internal sealed record Compiled(int Code, string Hash, string Text, double Seconds, string Outcome);

internal sealed class WarmPair : IDisposable
{
    private readonly Subject subject;
    private readonly string tools, project, log;
    private readonly Dictionary<string, string> originals = [];

    /// <param name="copy">Номер рабочей копии: копии проверяются одновременно.</param>
    public WarmPair(Subject subject, string tools, int copy = 0)
    {
        this.subject = subject;
        this.tools = tools;
        if (subject == Lab.Subject)
        {
            project = Host.At($"artifacts/ilc/work/lab-{copy}");
            Host.Delete(project);
            Host.Copy(Host.At("ilc/lab"), project);
        }
        else
        {
            project = Ilc.Prepare(subject);
        }
        log = Host.At($"artifacts/ilc/warm-{subject.Name}-{copy}.log");
        File.Delete(log);
        Host.Delete(Path.Combine(project, "bin"));
        Host.Delete(Path.Combine(project, "obj/Release"));
        subject.Edit(project, apply: false);
        Ilc.Restore(project, subject);
        // Полная публикация готовит файл ответов ILC. Дальше компилятор запускается напрямую.
        Probe.Run("dotnet", Ilc.Publish(project, subject), project, Ilc.Quiet, 1800).Require();
        var arguments = File.ReadAllLines(Path.Combine(Ilc.Native(project), subject.Assembly + ".ilc.rsp"));
        foreach (var kind in new[] { "clean", "warm" })
            File.WriteAllLines(Response(kind), arguments.Select(line => line.StartsWith("-o:", StringComparison.Ordinal) ? "-o:" + Output(kind)
                : line.StartsWith("--exportsfile:", StringComparison.Ordinal) ? $"--exportsfile:{Output(kind)}.exports" : line));
    }

    public string Output(string kind) => Path.Combine(Ilc.Native(project), kind + ".o");

    private string Response(string kind) => Path.Combine(Ilc.Native(project), kind + ".rsp");

    /// <summary>Возвращает исходный текст, вносит правку и пересобирает сборку программы.</summary>
    public void Apply(Edit edit)
    {
        var path = Path.Combine(project, edit.File);
        if (!originals.TryGetValue(path, out var original))
            originals.Add(path, original = File.ReadAllText(path));
        if (edit.From.Length > 0 && !original.Contains(edit.From, StringComparison.Ordinal))
            throw new Refusal($"{path}: нет текста для правки «{edit.Name}»");
        File.WriteAllText(path, edit.From.Length > 0 ? original.Replace(edit.From, edit.To) : original);
        Probe.Run("dotnet", ["build", .. Ilc.Publish(project, subject).Skip(1)], project, Ilc.Quiet).Require();
    }

    public Compiled Clean(string? compiler = null) => Run(compiler ?? Ilc.Stock, "clean", []);

    public Compiled Warm()
    {
        var before = File.Exists(log) ? File.ReadAllLines(log).Length : 0;
        var result = Run(tools, "warm", [("ILC_WARM", "1"), ("ILC_WARM_LOG", log)]);
        var lines = File.Exists(log) ? File.ReadAllLines(log).Skip(before) : [];
        // Первый запуск ничего не пишет: сервера ещё не было.
        return result with { Outcome = string.Join("; ", lines.Select(line => line.Replace('\t', ' '))) is { Length: > 0 } text ? text : "clean first build" };
    }

    private Compiled Run(string directory, string kind, (string, string?)[] environment)
    {
        File.Delete(Output(kind));
        var answer = Probe.Run(Path.Combine(directory, "ilc"), ["@" + Response(kind)], project, environment, 1800);
        var hash = File.Exists(Output(kind)) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Output(kind)))) : "";
        return new Compiled(answer.Code, hash, answer.Text, answer.Seconds, "");
    }

    /// <summary>Процесс, который остался в памяти после тёплой сборки.</summary>
    public Process? Server()
    {
        foreach (var process in Process.GetProcessesByName("ilc"))
        {
            if (File.ReadAllText($"/proc/{process.Id}/cmdline").Contains(Response("warm"), StringComparison.Ordinal))
                return process;
            process.Dispose();
        }
        return null;
    }

    /// <summary>Останавливает свой сервер и возвращает исходный текст.</summary>
    public void Dispose()
    {
        using (var server = Server())
        {
            server?.Kill();
            server?.WaitForExit();
        }
        foreach (var (path, text) in originals)
            File.WriteAllText(path, text);
    }
}

internal static class Planted
{
    /// <summary>Собирает компилятор с ошибкой из патча. Исходники возвращаются в прежний вид.</summary>
    public static string Build(string patch)
    {
        Ilc.Fetch();
        var name = Path.GetFileNameWithoutExtension(patch);
        Host.Run("git", ["-C", Ilc.Source, "apply", "--whitespace=nowarn", patch]);
        try
        {
            return Ilc.Compile($"artifacts/ilc/planted/{name}", $"ilc-planted-{name}");
        }
        finally
        {
            Host.Run("git", ["-C", Ilc.Source, "apply", "-R", "--whitespace=nowarn", patch]);
        }
    }
}
