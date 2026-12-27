// Рабочая копия малого примера со своим хранилищем и сравнение нашего ответа с чистой обычной сборкой. Подключается через #:include.
#:include ../../scripts/lib/Probe.cs
#:include Twins.cs

using System.Text.RegularExpressions;

/// <summary>Проверка не сошлась: наш результат не тот, что у чистой обычной сборки.</summary>
internal sealed class Mismatch(string message) : Exception(message);

internal enum Likeness
{
    /// <summary>Те же байты.</summary>
    Exact,
    /// <summary>В готовую программу вписан новый штамп: удостоверения в ней прежние.</summary>
    Stamped,
    /// <summary>То же с новым коммитом. Файлы .pdb целиком от той сборки, которая дала код: в них лежит и текст атрибутов.</summary>
    Renewed,
    /// <summary>Собрано в другой рабочей копии: пути исходников есть в отладочных сведениях, а от них зависит MVID и порядок методов.</summary>
    Moved,
}

/// <param name="Sfah">Программа, работающая под именем dotnet.</param>
/// <param name="Logger">Приёмник событий MSBuild.</param>
internal sealed record Setup(string Sfah, string Logger, string Dotnet)
{
    /// <summary>Сборка с признаком planted: в ней есть известные ошибки и подменяемый процессор.</summary>
    public static Setup Build(bool isPlanted)
    {
        string[] planted = isPlanted ? ["--features", "planted", "--target-dir", Host.At("target/planted")] : [];
        Host.Run("cargo", ["build", "--release", "--quiet", .. planted]);
        foreach (var project in new[] { "publish/logger", "publish/front" })
            Host.Run("dotnet", ["build", Host.At(project), "-c", "Release", "-v", "q", .. Host.Frugal]);
        var dotnet = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Select(folder => Path.Combine(folder, "dotnet")).First(File.Exists);
        return new Setup(Host.At(isPlanted ? "target/planted/release/sfah" : "target/release/sfah"), Host.At("artifacts/publish/logger/Sfah.Publish.Logger.dll"), dotnet);
    }
}

/// <summary>Одна рабочая копия. Всё своё: исходники, хранилище, папка с dotnet.</summary>
internal sealed class Trial
{
    public const string Stamp = "2026-01-01+0123456789ab";

    private readonly Setup _setup;
    private readonly string _home, _front;
    private readonly bool _isNative;

    public string Root { get; }
    public Dictionary<string, string?> Environment { get; } = [];
    public List<string> Properties { get; } = [];
    public string VersionStamp { get; set; } = Stamp;

    public Trial(Setup setup, string folder, bool isNative, string? bug)
    {
        (_setup, _isNative, _home, _front) = (setup, isNative, Path.Combine(folder, "home"), Path.Combine(folder, "front"));
        Root = Path.Combine(folder, "app");
        Host.Copy(Host.At("publish/mini"), Root, "bin", "obj", "out");
        Directory.CreateDirectory(_front);
        File.CreateSymbolicLink(Path.Combine(_front, "dotnet"), setup.Sfah);
        Git("init", "-q");
        Commit("first");
        Environment["SFAH_PUBLISH_BUG"] = bug;
        Environment["SFAH_PUBLISH_PROCESSOR"] = "this";
    }

    private Trial(Trial other, string root)
    {
        (_setup, _isNative, _home, _front, Root, VersionStamp) = (other._setup, other._isNative, other._home, other._front, root, other.VersionStamp);
        Environment = new(other.Environment);
        Properties = [.. other.Properties];
    }

    /// <summary>Вторая рабочая копия с тем же хранилищем.</summary>
    public Trial Worktree(string name)
    {
        var root = Path.Combine(Path.GetDirectoryName(Root)!, name);
        Git("worktree", "add", "-q", "--detach", root, "HEAD");
        return new Trial(this, root);
    }

    public string At(string name) => Path.Combine(Root, name);

    public string Home => _home;

    public void Edit(string name, string from, string to)
    {
        var text = File.ReadAllText(At(name));
        if (!text.Contains(from, StringComparison.Ordinal))
            throw new Refusal($"{name}: нет «{from}»");
        File.WriteAllText(At(name), text.Replace(from, to, StringComparison.Ordinal));
    }

    public void Write(string name, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(name))!);
        File.WriteAllText(At(name), text);
    }

    public void Git(params string[] arguments) =>
        Probe.Run("git", ["-C", Root, "-c", "user.name=check", "-c", "user.email=check@example.com", "-c", "commit.gpgsign=false", .. arguments]).Require();

    public void Commit(string name)
    {
        Git("add", "-A");
        Git("commit", "-q", "--allow-empty", "-m", name);
    }

    /// <summary>Пустой коммит, начало которого подходит под условие: случай не должен зависеть от удачи.</summary>
    public void Commit(Func<string, bool> isFit)
    {
        for (var number = 0; ; number++)
        {
            Git("commit", "-q", "--allow-empty", "-m", $"empty {number}");
            if (isFit(Head))
                return;
        }
    }

    public string Head => Probe.Run("git", ["-C", Root, "rev-parse", "--short=8", "HEAD"]).Require().Trim();

    public void Tag(string name) => Git("tag", name);

    public void Branch(string name) => Git("switch", "-q", "-c", name);

    /// <summary>Удаляет результаты: рабочая копия снова такая, как после клонирования.</summary>
    public void Clean(bool withOutput = true)
    {
        foreach (var name in new[] { "App/obj", "App/bin", "Lib/obj", "Lib/bin", "Made/obj", "Made/bin" }.Concat(withOutput ? ["out"] : []))
            Host.Delete(At(name));
    }

    private string[] Common => ["-r", "linux-x64", $"-p:PublishAot={(_isNative ? "true" : "false")}", .. Properties];

    private string[] PublishArguments =>
        ["publish", "App", "-c", "Release", .. Common, "--no-restore", "--self-contained", _isNative ? "true" : "false", $"-p:VersionStamp={VersionStamp}", "-o", At("out")];

    private IEnumerable<(string, string?)> Variables(bool isOurs)
    {
        var path = System.Environment.GetEnvironmentVariable("PATH");
        return Environment.Select(pair => (pair.Key, pair.Value)).Concat(
        [
            ("PATH", isOurs ? $"{_front}{Path.PathSeparator}{path}" : path),
            ("SFAH_HOME", _home),
            ("SFAH_PUBLISH_LOGGER", _setup.Logger),
            ("MSBUILDDISABLENODEREUSE", "1"),
            ("UseSharedCompilation", "false"),
        ]);
    }

    private Answer Call(bool isOurs, params string[] arguments) =>
        Probe.Run(isOurs ? Path.Combine(_front, "dotnet") : _setup.Dotnet, arguments, Root, Variables(isOurs), 180);

    /// <summary>Ждёт работы после ответа. Замки держит тот процесс, который её делает.</summary>
    /// <returns>Почему прошлый результат не запомнился.</returns>
    public string? Settle() => Settle(_home);

    public static string? Settle(string home)
    {
        var store = Path.Combine(home, "cache/publish");
        foreach (var pattern in new[] { ("roots", "*.lock"), ("roots", "*.restore"), ("fronts", "lock") })
            if (Directory.Exists(Path.Combine(store, pattern.Item1)))
                foreach (var file in Directory.EnumerateFiles(Path.Combine(store, pattern.Item1), pattern.Item2, SearchOption.AllDirectories))
                    while (true)
                        try
                        {
                            using var held = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                            break;
                        }
                        catch (IOException)
                        {
                            Thread.Sleep(20);
                        }
        var note = Directory.Exists(Path.Combine(store, "roots")) ? Directory.EnumerateFiles(Path.Combine(store, "roots"), "*.publish.note").FirstOrDefault() : null;
        return note is null ? null : File.ReadAllText(note);
    }

    public Answer Restore(bool isOurs = true) => Call(isOurs, ["restore", "App", .. Common]);

    public Answer Publish(bool isOurs = true) => Call(isOurs, PublishArguments);

    /// <summary>Восстановление и публикация. Ответ — ответ публикации, а если до неё не дошло, восстановления.</summary>
    public Answer Both(bool isOurs = true) => Restore(isOurs) is { Code: not 0 } failed ? failed : Publish(isOurs);

    /// <summary>Публикация взята из хранилища: настоящая команда не запускалась.</summary>
    public static bool IsHit(Answer answer) => answer.Text.Contains("Software Factory at Home: published to", StringComparison.Ordinal);

    public Answer Hit()
    {
        var answer = Both();
        answer.Require();
        return IsHit(answer) ? answer : throw new Mismatch($"ждали готового результата, а прошла сборка\n{answer.Text}");
    }

    public Answer Miss()
    {
        var answer = Both();
        answer.Require();
        if (IsHit(answer))
            throw new Mismatch($"ждали сборки, а отдан готовый результат\n{answer.Text}");
        // Случай, в котором хранилище не работает, прошёл бы, ничего не проверив.
        return Settle() is { } note ? throw new Refusal($"результат не запомнен: {note}") : answer.Text.Contains("is not kept", StringComparison.Ordinal) || answer.Text.Contains("not used for this command", StringComparison.Ordinal)
            ? throw new Refusal($"результат не запомнен\n{answer.Text}") : answer;
    }

    /// <summary>Наш ответ на теперешние исходники против чистой обычной сборки в этой же папке: файлы, их права, вывод программы, предупреждения, код.</summary>
    /// <param name="likeness">Насколько похожими обязаны быть файлы.</param>
    public void Verify(Answer ours, Likeness likeness = Likeness.Exact)
    {
        var (files, printed) = (Files(), ours.Code == 0 ? Start() : "");
        Settle();
        var kept = At("out") + ".ours";
        Host.Delete(kept);
        if (Directory.Exists(At("out")))
            Directory.Move(At("out"), kept);
        Clean();
        var stock = Both(isOurs: false);
        if ((ours.Code == 0) != (stock.Code == 0))
            throw new Mismatch($"код {ours.Code}, у обычной сборки {stock.Code}\n{ours.Text}\n---\n{stock.Text}");
        // Неполная сборка, наша или обычная, не повторяет предупреждений нетронутых проектов. Лишних или других ошибок быть не может.
        var (said, known) = (Messages(ours.Text).ToHashSet(), Messages(stock.Text).ToHashSet());
        if (!said.IsSubsetOf(known) || known.Except(said).Any(line => line.Contains(" error ", StringComparison.Ordinal)))
            Same("сообщения", said, known);
        if (stock.Code == 0)
        {
            var clean = Files();
            // Штамп лежит только в главной сборке, а новый коммит SDK пишет в каждую.
            string[] own = likeness switch
            {
                Likeness.Stamped => ["App/obj/Release/net11.0/linux-x64/App.dll"],
                Likeness.Renewed => ["App/obj/Release/net11.0/linux-x64/App.dll", "Lib/obj/Release/net11.0/Lib.dll"],
                _ => [],
            };
            var mvids = own.Length > 0 ? own.Select(name => Twins.Mvid(At(name))).ToArray() : null;
            Same("файлы", files.Keys, clean.Keys);
            foreach (var (name, (mode, data)) in clean)
            {
                if (files[name].Mode != mode)
                    throw new Mismatch($"{name}: права {files[name].Mode}, у обычной сборки {mode}");
                if (name.EndsWith(".resources.dll", StringComparison.Ordinal) && !Twins.IsSigned(files[name].Data))
                    throw new Mismatch($"{name}: подпись строгого имени неверна");
                if (likeness == Likeness.Renewed && name.EndsWith(".pdb", StringComparison.Ordinal))
                    continue;
                if (likeness != Likeness.Moved && Differs(files[name].Data, data, mvids) is { } where)
                    throw new Mismatch($"{name}: {where}");
            }
            Same("вывод программы", printed.Split('\n'), Start().Split('\n'));
        }
        Host.Delete(kept);
    }

    /// <summary>Папки результатов двух рабочих копий одинаковы до байта.</summary>
    public void SameAs(Trial other)
    {
        var (mine, others) = (Files(), other.Files());
        Same("файлы", mine.Keys, others.Keys);
        if (mine.FirstOrDefault(file => file.Value.Mode != others[file.Key].Mode || !file.Value.Data.AsSpan().SequenceEqual(others[file.Key].Data)).Key is { } name)
            throw new Mismatch($"{name} не тот, что в соседней рабочей копии");
    }

    private Dictionary<string, (UnixFileMode Mode, byte[] Data)> Files() => Host.Files(At("out"))
        .ToDictionary(file => Path.GetRelativePath(At("out"), file), file => (OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(file), File.ReadAllBytes(file)));

    private string Start() => Probe.Run(At("out/App"), [], At("out"), seconds: 30).Require();

    /// <summary>Байты вокруг различия, чтобы понять, что это за место.</summary>
    private static string Around(byte[] data, Span span) => string.Concat(data.AsSpan(Math.Max(0, span.Start - 60)..Math.Min(data.Length, span.Start + Math.Min(span.Length, 40) + 40))
        .ToArray().Select(value => value is >= 32 and < 127 ? ((char)value).ToString() : $"<{value:x2}>"));

    private static string? Differs(byte[] ours, byte[] clean, Guid[]? mvids)
    {
        if (Twins.Differences(ours, clean) is not { } spans)
            return $"{ours.Length} байт, у обычной сборки {clean.Length}";
        var other = spans.FirstOrDefault(span => mvids is not { } known || !Twins.IsIdentity(clean, span, known));
        return other.Length > 0 ? $"другие байты с {other.Start}, длина {other.Length}: {Around(ours, other)} вместо {Around(clean, other)}" : null;
    }

    private static void Same(string what, IEnumerable<string> ours, IEnumerable<string> clean)
    {
        var (left, right) = (ours.ToHashSet(), clean.ToHashSet());
        if (!left.SetEquals(right))
            throw new Mismatch($"{what}: только у нас [{string.Join("; ", left.Except(right))}], только у обычной сборки [{string.Join("; ", right.Except(left))}]");
    }

    /// <summary>Строки с предупреждениями и ошибками: порядок параллельной сборки случаен.</summary>
    public static IEnumerable<string> Messages(string text) => text.Split('\n').Select(line => line.Trim()).Where(line => Regex.IsMatch(line, @"\b(warning|error) [A-Z]+\d+:"));
}
