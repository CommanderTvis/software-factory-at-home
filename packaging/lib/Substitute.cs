// Общее для проверок подмены dotnet через mise и Nix: чистая домашняя папка, установка sfah скриптом install.sh из архива
// и сравнение с настоящим dotnet. Проверки ставят SDK и пакеты NuGet в свою домашнюю папку, поэтому запускаются в контейнере или на CI.

using System.Collections;
using System.Text.RegularExpressions;

internal static class Substitute
{
    /// <summary>Переменные, которые меняют сборку или подменяют dotnet. Остальные окружения сохраняются.</summary>
    private static readonly string[] Leaking = ["MISE_", "DOTNET_", "MSBUILD", "NUGET_", "SFAH_", "NIX_"];

    /// <summary>Системный PATH без чего-либо от пользователя: dotnet из mise или nix должен прийти только из своего менеджера.</summary>
    public const string SystemPath = "/usr/local/bin:/usr/bin:/bin";

    /// <summary>Окружение чистой машины: домашняя папка новая, PATH системный, переменные инструментов убраны.</summary>
    public static (string Name, string? Value)[] Clean(string home, string path)
    {
        var changes = new List<(string Name, string? Value)>();
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (Leaking.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
                changes.Add((name, null));
        }
        changes.Add(("HOME", home));
        changes.Add(("PATH", path));
        changes.Add(("DOTNET_CLI_TELEMETRY_OPTOUT", "1"));
        return [.. changes];
    }

    /// <summary>Делает из папки репозиторий git с одним коммитом: такими и бывают проекты пользователей.</summary>
    public static void Commit(string tree)
    {
        foreach (var arguments in new[] { new[] { "init", "-q" }, ["add", "-A"], ["-c", "user.name=check", "-c", "user.email=check@localhost", "-c", "commit.gpgsign=false", "commit", "-qm", "sample"] })
            Probe.Run("git", ["-C", tree, .. arguments]).Require();
    }

    /// <summary>Архив релиза из папки сборки, как его выкладывают: папка sfah-ВЕРСИЯ-linux-x64 и SHA256SUMS рядом. Возвращает путь к архиву.</summary>
    public static string Archive(string dist, string work)
    {
        var version = Probe.Run(Path.Combine(dist, "bin", "sfah"), ["--version"]).Require().Trim().Split(' ').Last();
        var name = $"sfah-{version}-linux-x64";
        var release = Path.Combine(work, "release");
        Host.Copy(dist, Path.Combine(release, name));
        Probe.Run("tar", ["-czf", $"{name}.tar.gz", name], release).Require();
        File.WriteAllText(Path.Combine(release, "SHA256SUMS"), Probe.Run("sha256sum", [$"{name}.tar.gz"], release).Require());
        return Path.Combine(release, $"{name}.tar.gz");
    }

    /// <summary>Ставит sfah из архива скриптом packaging/install.sh, как это делает агент у пользователя.</summary>
    public static void Install(string dist, string work, string home, (string Name, string? Value)[] environment)
    {
        Archive(dist, work);
        var release = Path.Combine(work, "release");
        var base_ = "file://" + Host.Slashes(release);
        var settings = new List<(string Name, string? Value)>(environment)
        {
            ("SFAH_URL_BASE", base_),
            ("SFAH_INSTALL", Path.Combine(home, ".local", "share", "sfah")),
            ("SFAH_BIN", Path.Combine(home, ".local", "bin")),
        };
        var answer = Probe.Run("/bin/sh", [Host.At("packaging/install.sh")], work, settings);
        if (answer.Code != 0 || !answer.Text.Contains("Installed ", StringComparison.Ordinal))
            throw new Refusal($"install.sh не установил sfah: {answer.Text}");
    }

    /// <summary>
    /// Первый запуск dotnet в новой домашней папке печатает приветствие, и бывает, что он выходит с кодом 1, не сделав своего дела
    /// (проверено со стоковым SDK 11.0.101 без sfah: 1 из 4 новых домашних папок). Поэтому первый запуск идёт на --version, а restore
    /// повторяется один раз.
    /// </summary>
    public static void Warm(string dotnet, string directory, (string Name, string? Value)[] environment)
    {
        Probe.Run(dotnet, ["--version"], directory, environment);
        for (var attempt = 1; ; attempt++)
        {
            var answer = Probe.Run(dotnet, ["restore"], directory, environment, seconds: 900);
            if (answer.Code == 0 || attempt == 2)
            {
                answer.Require();
                return;
            }
        }
    }

    /// <summary>Строки, которые зависят от времени, пути и порядка загрузки. Они не сравниваются.</summary>
    public static string Normalize(string text, params string[] trees)
    {
        foreach (var tree in trees)
            text = text.Replace(tree.TrimEnd('/') + "/", "<TREE>/").Replace(tree.TrimEnd('/'), "<TREE>");
        var lines = text.Split('\n')
            .Where(line => !line.Contains("Time Elapsed", StringComparison.Ordinal))
            .Select(line => Regex.Replace(line, @"\b\d+(\.\d+)? ?(ms|sec|s)\b", "<T>"));
        return string.Join('\n', lines).TrimEnd();
    }

    /// <summary>Сравнивает две команды: стоковую и с подменой. Вывод и код выхода должны совпасть.</summary>
    public static string Same(string label, Answer stock, Answer served, params string[] trees)
    {
        var left = Normalize(stock.Text, trees);
        var right = Normalize(served.Text, trees);
        if (stock.Code != served.Code)
            throw new Refusal($"{label}: код выхода {stock.Code} у стокового и {served.Code} с подменой\n{served.Text}");
        if (left != right)
            throw new Refusal($"{label}: вывод отличается\n--- stock\n{left}\n--- sfah\n{right}");
        return $"{label}: same output ({left.Split('\n').Length} lines), exit {stock.Code}";
    }

    /// <summary>
    /// Останавливает процессы, которые проверка запустила в своей папке: демон sfah и узлы MSBuild с включённым повторным использованием.
    /// Узлы из чужой папки nix не находятся по пути и гаснут сами через несколько минут бездействия.
    /// </summary>
    public static void StopUnder(string folder)
    {
        if (OperatingSystem.IsWindows())
            return;
        foreach (var line in Probe.Run("ps", ["-axo", "pid=,args="]).Text.Split('\n'))
        {
            var text = line.Trim();
            var pid = text.Split(' ', 2)[0];
            if (text.Contains(folder, StringComparison.Ordinal) && int.TryParse(pid, out _))
                Probe.Run("kill", ["-9", pid]);
        }
    }

    /// <summary>Строки журнала SFAH_BUILD_LOG: команда, папка и кто собирал: engine, sfah (MSBuild с нашим компилятором) или stock с причиной.</summary>
    public static string[] Trace(string file) => File.Exists(file) ? File.ReadAllLines(file) : [];

    /// <summary>Все сборки должен был выполнить движок: любая другая строка — провал подмены, а не результат.</summary>
    public static int Served(string file)
    {
        var lines = Trace(file);
        var others = lines.Where(line => line.Split('\t')[2] != "engine").ToList();
        if (others.Count > 0)
            throw new Refusal("сборки не прошли через движок:\n" + string.Join('\n', others));
        return lines.Length;
    }
}
