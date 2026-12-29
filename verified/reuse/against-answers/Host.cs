// Порядок вызовов ResultCache, как в CompilerHost.CompileHere и CompileNow: ключ, готовый ответ, работа, ключ ещё раз, запись.
using Microsoft.CodeAnalysis.CSharp;
using Sfah.Worker;

namespace Against;

internal sealed class Host
{
    /// <summary>
    /// Нарочные ошибки: сравнить ключи без времён, не брать второго ключа, забыть содержимое дополнительных файлов, взять второй ключ
    /// из того, что проверка уже прочла, и отдать ответ с путём worktree всем.
    /// </summary>
    public static readonly string[] Faults = ["times", "second", "additional", "stale", "root"];

    private readonly string? _fault;
    private readonly FileHashes _hashes = new();
    private readonly ResultCache _results;

    /// <param name="fault">Нарочная ошибка или null.</param>
    public Host(string cache, string? fault)
    {
        _fault = fault;
        _results = new ResultCache(cache, "test", _hashes, new IncludedFiles(_hashes), new PlaceFinder(cache, _hashes));
    }

    /// <summary>Файлы, какими их застанет одна проверка.</summary>
    public CheckedFiles Look() => new(_hashes);

    /// <param name="compile">Работа компилятора.</param>
    /// <param name="done">Компилятор закончил, а второго ключа ещё нет.</param>
    /// <returns>Ответ, взят ли он готовым и мог ли он быть записан.</returns>
    public (Answer Answer, bool IsReady, bool HasKey) Ask(Question question, string root, CheckedFiles? files, Func<Answer> compile, Action done)
    {
        var args = question.Args(root);
        var parsed = Parse(args, root);
        var known = _fault == "additional" ? Parse([.. args.Where(arg => !arg.StartsWith("/additionalfile:", StringComparison.Ordinal))], root) : parsed;
        var request = new Request { Cwd = Question.Folder(root), Root = root, Check = question.Check, Files = files };
        string[] outputs = question.Check ? [] : FilesOf(parsed);

        var key = _results.GetKey(args, known, request);
        if (key is not null && _results.TryRestore(key, request, outputs) is { } ready)
            return (new Answer(true, ready.Output, [.. outputs.Select(System.IO.File.ReadAllText)], false), true, true);

        var answer = compile();
        if (answer.IsGood)
        {
            foreach (var (path, content) in outputs.Zip(answer.Files))
                System.IO.File.WriteAllText(path, content);
        }
        done();
        // Деревья CompileNow смотрит, только если иначе ответ достался бы всем.
        var mentionsRoot = !question.Check && key?.Local is not null && answer.MentionsRoot;
        if (answer.IsGood && key is not null && (question.Check || !ResultCache.HasGeneratedFiles(parsed)) && !Moved())
        {
            var dependsOnRoot = _fault != "root" && (mentionsRoot || ResultCache.HasAuthoredRoot(answer.Output, root, parsed));
            _results.Store(key, dependsOnRoot, request, new Response { Output = answer.Output }, outputs);
        }
        return (answer, false, key is not null);

        bool Moved()
        {
            if (_fault == "second")
                return false;
            var after = _results.GetKey(args, known, _fault == "stale" ? request : request with { Files = null });
            return _fault == "times" ? key.Value != after?.Value : key != after;
        }
    }

    private static CSharpCommandLineArguments Parse(string[] args, string root) => CSharpCommandLineParser.Default.Parse(args, Question.Folder(root), sdkDirectory: null);

    private static string[] FilesOf(CSharpCommandLineArguments parsed)
    {
        var files = new List<string> { parsed.GetOutputFilePath(parsed.OutputFileName!) };
        if (parsed.PdbPath is { } symbols)
            files.Add(symbols);
        if (parsed.DocumentationPath is { } documentation)
            files.Add(documentation);
        return [.. files];
    }
}
