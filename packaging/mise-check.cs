#!/usr/bin/env dotnet
// Проверка подмены dotnet через mise на чистой машине: mise run packaging:mise -- [папка сборки] [программа mise]
// Ставит mise и sfah в новую домашнюю папку (sfah скриптом packaging/install.sh из архива), кладёт в пример packaging/mise/mise.toml
// и смотрит, что обычные `dotnet build` и `dotnet test` идут через sfah. Вывод и код выхода сравниваются с настоящим dotnet,
// которого ставит тот же mise. Нужен только .NET SDK на этой машине, остальное mise и sfah приносят сами.
#:include ../scripts/lib/Probe.cs
#:include lib/Substitute.cs

return Host.Script(() =>
{
    var dist = args.Length > 0 ? Path.GetFullPath(args[0]) : Host.At("artifacts/dist");
    var mise = args.Length > 1 ? Path.GetFullPath(args[1]) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/share/mise/bootstrap/mise-2026.12.6");
    if (!File.Exists(Path.Combine(dist, "bin", "sfah")))
        throw new Refusal($"нет программы {Path.Combine(dist, "bin", "sfah")}: сначала mise run build");
    if (!File.Exists(mise))
        throw new Refusal($"нет программы mise: {mise}");

    var work = Directory.CreateTempSubdirectory("sfah-mise.").FullName;
    var home = Path.Combine(work, "home");
    var bin = Path.Combine(home, ".local", "bin");
    Directory.CreateDirectory(bin);
    var miseHere = Path.Combine(bin, "mise");
    File.Copy(mise, miseHere);
    if (!OperatingSystem.IsWindows())
        File.SetUnixFileMode(miseHere, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    var sfah = Path.Combine(bin, "sfah");
    var trace = Path.Combine(work, "trace.log");
    // Чистое окружение: новая домашняя папка, системный PATH, и никаких переменных от этой машины.
    var clean = Substitute.Clean(home, $"{bin}:{Substitute.SystemPath}");
    var traced = clean.Append(("SFAH_BUILD_LOG", trace)).ToArray();
    // Неинтерактивная оболочка агента: в PATH только shims mise, без activate.
    var shimsPath = $"{Path.Combine(home, ".local", "share", "mise", "shims")}:{bin}:{Substitute.SystemPath}";
    var shims = clean.Append(("PATH", shimsPath)).Append(("SFAH_BUILD_LOG", trace)).ToArray();
    try
    {
        Substitute.Install(dist, work, home, clean);
        Console.WriteLine(Probe.Run(sfah, ["--version"], home, clean).Require().Trim());
        // Один раз перед первой сборкой, как написано в примере mise.toml.
        Probe.Run(sfah, ["front"], home, clean).Require();

        var served = Path.Combine(work, "served");
        var stock = Path.Combine(work, "stock");
        Host.Copy(Host.At("packaging/sample"), served);
        Host.Copy(Host.At("packaging/sample"), stock);
        File.Copy(Host.At("packaging/mise/mise.toml"), Path.Combine(served, "mise.toml"));

        // Движок собирает только в репозитории git: без него не отличить исходник от результата прошлой сборки.
        foreach (var tree in new[] { served, stock })
            Substitute.Commit(tree);

        Probe.Run(miseHere, ["trust"], served, clean).Require();
        Probe.Run(miseHere, ["install"], served, clean, seconds: 900).Require();
        Probe.Run(miseHere, ["reshim"], served, clean).Require();
        var sdk = Probe.Run(miseHere, ["where", "dotnet"], served, clean).Require().Trim();
        var dotnet = Path.Combine(sdk, "dotnet");
        // Настоящий dotnet без mise в PATH: это то, что получил бы пользователь без sfah.
        var plain = Substitute.Clean(home, $"{sdk}:{Substitute.SystemPath}");
        // Первый запуск dotnet в домашней папке печатает приветствие: пусть оно уйдёт до сравнения. Restore обе стороны делает стоковый dotnet.
        Substitute.Warm(dotnet, stock, plain);
        Substitute.Warm(dotnet, served, plain);

        // Запуск через подмену должен добавить строку в журнал, и только с sfah. Без этого тихий откат на стоковую сборку не виден.
        Answer Through(string label, Func<Answer> run)
        {
            var before = Substitute.Trace(trace).Length;
            var answer = run();
            var added = Substitute.Trace(trace).Skip(before).ToList();
            if (added.Count == 0)
                throw new Refusal($"{label}: команда не дошла до sfah, журнал не вырос\n{answer.Text}");
            if (added.Any(line => line.Split('\t')[2] != "engine"))
                throw new Refusal($"{label}: собирал не движок: {string.Join(" | ", added)}");
            return answer;
        }

        // Shims: так dotnet видит неинтерактивная оболочка агента. mise запускает SDK из своей папки напрямую, и env._.path до него не доходит.
        // Это не провал проверки: путь записывается как стоковый, и вывод всё равно должен совпасть.
        var before = Substitute.Trace(trace).Length;
        var shim = Probe.Run("/bin/sh", ["-c", "command -v dotnet && dotnet build"], served, shims, seconds: 900);
        var shimRuns = Substitute.Trace(trace).Length - before;
        if (shim.Code != 0)
            throw new Refusal("dotnet build через shims не прошёл:\n" + shim.Text);
        Console.WriteLine("shims resolve: " + shim.Text.Split('\n')[0].Trim());
        Console.WriteLine(shimRuns == 0
            ? "shims: NOT served, the build ran the stock SDK (mise shims skip env._.path; use mise exec or activate)"
            : $"shims: served by sfah ({shimRuns} runs)");

        // Путь mise activate: в оболочке, где mise подключён, dotnet из проекта идёт через подмену.
        var activated = Through("activate", () => Probe.Run("/bin/bash", ["-c", $"eval \"$({miseHere} activate bash)\" && command -v dotnet && dotnet test"], served, traced, seconds: 900));
        Console.WriteLine("activate resolve: " + activated.Text.Split('\n')[0].Trim());
        Console.WriteLine("activate: served by sfah");

        var answers = new List<string>();
        var trees = new[] { stock, served };
        // Сравнение через mise exec: так агент вызывает dotnet, когда shims не подключают подмену. Стоковая сборка — тот же SDK без mise в PATH.
        var stockBuild = Probe.Run(dotnet, ["build"], stock, plain, seconds: 900);
        var servedBuild = Through("build", () => Probe.Run(miseHere, ["exec", "--", "dotnet", "build"], served, traced, seconds: 900));
        answers.Add(Substitute.Same("build", stockBuild, servedBuild, trees));

        var stockTest = Probe.Run(dotnet, ["test"], stock, plain, seconds: 900);
        if (stockTest.Code != 0)
            throw new Refusal("стоковый dotnet test не прошёл, проверка не значит ничего:\n" + stockTest.Text);
        var servedTest = Through("test", () => Probe.Run(miseHere, ["exec", "--", "dotnet", "test"], served, traced, seconds: 900));
        answers.Add(Substitute.Same("test", stockTest, servedTest, trees));

        // Ошибка в коде: вывод компилятора и код выхода тоже должны совпасть.
        foreach (var tree in trees)
            File.WriteAllText(Path.Combine(tree, "Core", "Broken.cs"), "namespace Core;\npublic static class Broken { public static int Value = \"text\"; }\n");
        var stockBroken = Probe.Run(dotnet, ["build"], stock, plain, seconds: 900);
        var servedBroken = Through("build with an error", () => Probe.Run(miseHere, ["exec", "--", "dotnet", "build"], served, traced, seconds: 900));
        answers.Add(Substitute.Same("build with an error", stockBroken, servedBroken, trees));
        if (stockBroken.Code != 1)
            throw new Refusal($"стоковая сборка с ошибкой должна кончиться кодом 1, а не {stockBroken.Code}");

        Console.WriteLine(string.Join("\n", answers));
        Console.WriteLine($"trace: {Substitute.Trace(trace).Length} runs in this check, all through sfah except the shims run above");
        Console.WriteLine("OK: mise exec and mise activate serve dotnet build and test through sfah, with the output and exit code of the stock SDK.");
    }
    finally
    {
        Probe.Run(sfah, ["stop"], home, clean, seconds: 120);
        Substitute.StopUnder(work);
        try
        {
            Host.Delete(work);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Файлы демона на Linux держатся, пока процесс не завершился. Папка временная.
        }
    }
});
