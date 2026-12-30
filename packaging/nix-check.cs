#!/usr/bin/env dotnet
// Проверка подмены dotnet через Nix на чистой машине: mise run packaging:nix -- [папка сборки] [адрес nixpkgs]
// Строит пакет sfah из архива релиза (packaging/nix/sfah.nix), собирает пример проекта (packaging/nix/example/flake.nix) и смотрит,
// что `nix develop --command dotnet build` и `dotnet test` идут через sfah. Вывод и код выхода сравниваются с стоковым SDK из того же nixpkgs.
// Адрес nixpkgs по умолчанию — канал NixOS: ссылка github: в этой среде недоступна. Пустая строка вместо адреса берёт github:NixOS/nixpkgs.
#:include ../scripts/lib/Probe.cs
#:include lib/Substitute.cs

return Host.Script(() =>
{
    var dist = args.Length > 0 ? Path.GetFullPath(args[0]) : Host.At("artifacts/dist");
    var channel = args.Length > 1 ? args[1] : "https://channels.nixos.org/nixpkgs-unstable/nixexprs.tar.zst";
    if (!File.Exists(Path.Combine(dist, "bin", "sfah")))
        throw new Refusal($"нет программы {Path.Combine(dist, "bin", "sfah")}: сначала mise run build");
    const string profile = "/nix/var/nix/profiles/default/bin";
    if (!File.Exists(Path.Combine(profile, "nix")))
        throw new Refusal($"нет nix в {profile}");

    var work = Directory.CreateTempSubdirectory("sfah-nix.").FullName;
    var home = Path.Combine(work, "home");
    Directory.CreateDirectory(home);
    // Чистое окружение: новая домашняя папка, системный PATH с nix, эксперименты flakes включены только здесь.
    var clean = Substitute.Clean(home, $"{profile}:{Substitute.SystemPath}").Append(("NIX_CONFIG", "experimental-features = nix-command flakes")).ToArray();
    var trace = Path.Combine(work, "trace.log");
    var traced = clean.Append(("SFAH_BUILD_LOG", trace)).ToArray();
    var nix = Path.Combine(profile, "nix");
    try
    {
        // Архив релиза, как его выложат: nix берёт его как входы flake вместо адреса релиза.
        var archive = Substitute.Archive(dist, work);
        var sfahFlake = Path.Combine(work, "sfah-flake");
        Host.Copy(Host.At("packaging/nix"), sfahFlake, "example");
        var project = Path.Combine(work, "project");
        Host.Copy(Host.At("packaging/sample"), project);
        File.Copy(Host.At("packaging/nix/example/flake.nix"), Path.Combine(project, "flake.nix"));
        var stock = Path.Combine(work, "stock");
        Host.Copy(Host.At("packaging/sample"), stock);

        // Адреса, которых в этой среде нет, подменяются архивом. Блокировка пишется в папку проекта, а не в репозиторий.
        var locking = new List<string> { "flake", "lock", "--override-input", "nixpkgs", channel, "--override-input", "sfah", "path:" + sfahFlake };
        foreach (var input in new[] { "release-linux-x64", "release-linux-arm64", "release-macos-arm64", "release-macos-x64" })
            locking.AddRange(["--override-input", "sfah/" + input, "tarball+file://" + archive]);
        Probe.Run(nix, locking, project, clean, seconds: 1200).Require();

        // Первый вход в окружение строит его и пишет сообщения nix в вывод: пусть это уйдёт до сравнения, как первый запуск dotnet.
        Probe.Run(nix, ["develop", "--command", "true"], project, clean, seconds: 1200).Require();
        // Стоковый SDK из того же nixpkgs: пакет dotnet примера, без sfah в PATH.
        // Вывод и ошибки приходят вместе, поэтому берётся строка с путём из хранилища.
        var sdk = Probe.Run(nix, ["build", "--no-link", "--print-out-paths", ".#dotnet"], project, clean, seconds: 1200).Require().Split('\n').Last(line => line.StartsWith("/nix/store/", StringComparison.Ordinal)).Trim();
        var dotnet = Path.Combine(sdk, "bin", "dotnet");
        var plain = Substitute.Clean(home, $"{Path.Combine(sdk, "bin")}:{Substitute.SystemPath}");
        // Первый запуск печатает приветствие: пусть оно уйдёт до сравнения. Restore обе стороны делает стоковый dotnet.
        Substitute.Warm(dotnet, stock, plain);
        Substitute.Warm(dotnet, project, plain);

        Answer Served(string label, Func<Answer> run)
        {
            var before = Substitute.Trace(trace).Length;
            var answer = run();
            var added = Substitute.Trace(trace).Skip(before).ToList();
            if (added.Count == 0)
                throw new Refusal($"{label}: команда не дошла до sfah, журнал не вырос\n{answer.Text}");
            if (added.Any(line => line.Split('\t')[2] is not ("sfah" or "engine")))
                throw new Refusal($"{label}: сборка пошла стоковой: {string.Join(" | ", added)}");
            return answer;
        }

        var answers = new List<string>();
        var trees = new[] { stock, project };
        var stockBuild = Probe.Run(dotnet, ["build"], stock, plain, seconds: 900);
        var servedBuild = Served("build", () => Probe.Run(nix, ["develop", "--command", "dotnet", "build"], project, traced, seconds: 900));
        answers.Add(Substitute.Same("build", stockBuild, servedBuild, trees));

        var stockTest = Probe.Run(dotnet, ["test"], stock, plain, seconds: 900);
        if (stockTest.Code != 0)
            throw new Refusal("стоковый dotnet test не прошёл, проверка не значит ничего:\n" + stockTest.Text);
        var servedTest = Served("test", () => Probe.Run(nix, ["develop", "--command", "dotnet", "test"], project, traced, seconds: 900));
        answers.Add(Substitute.Same("test", stockTest, servedTest, trees));

        foreach (var tree in trees)
            File.WriteAllText(Path.Combine(tree, "Core", "Broken.cs"), "namespace Core;\npublic static class Broken { public static int Value = \"text\"; }\n");
        var stockBroken = Probe.Run(dotnet, ["build"], stock, plain, seconds: 900);
        var servedBroken = Served("build with an error", () => Probe.Run(nix, ["develop", "--command", "dotnet", "build"], project, traced, seconds: 900));
        answers.Add(Substitute.Same("build with an error", stockBroken, servedBroken, trees));
        if (stockBroken.Code != 1)
            throw new Refusal($"стоковая сборка с ошибкой должна кончиться кодом 1, а не {stockBroken.Code}");

        Console.WriteLine(string.Join("\n", answers));
        Console.WriteLine($"trace: {Substitute.Trace(trace).Length} runs in this check, all through sfah");
        Console.WriteLine("OK: nix develop serves dotnet build and test through sfah, with the output and exit code of the stock SDK.");
    }
    finally
    {
        Probe.Run(nix, ["develop", "--command", "sfah", "stop"], Path.Combine(work, "project"), traced, seconds: 120);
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
