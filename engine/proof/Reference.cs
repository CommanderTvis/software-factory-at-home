/// <summary>
/// Стоковая сборка с нуля того же состояния исходников. Пути попадают в результат, поэтому она идёт по тому же пути, что и у движка:
/// его дерево на это время переименовывается.
/// </summary>
internal sealed class Reference(string root, string solution)
{
    private readonly string _aside = root + ".aside", _clean = root + ".clean";

    // Проверка уязвимостей спрашивает интернет, и ответ меняется со дня на день.
    private static readonly (string, string?)[] Quiet = [("MSBUILDDISABLENODEREUSE", "1"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"), ("EnableWindowsTargeting", "true"), ("NuGetAudit", "false"),
        // Ответы сервера пакетов движок считает входом сборки, и чужое восстановление рядом меняло бы их у него под рукой.
        ("NUGET_HTTP_CACHE_PATH", Host.At("artifacts/proof/http-cache"))];

    /// <summary>
    /// То же с новым процессом компилятора на каждую компиляцию. Генератор, который перебирает строки в порядке их хешей, в одном сервере
    /// компилятора всегда даёт один и тот же порядок, а в другом другой.
    /// </summary>
    public static Answer FreshStock(string target, params string[] arguments) =>
        Probe.Run("dotnet", ["build", target, "-nologo", "-nodeReuse:false", "-v", "m", .. arguments], Path.GetDirectoryName(target), [.. Quiet, ("UseSharedCompilation", "false")], seconds: 3600);

    public static Answer Stock(string target, params string[] arguments) =>
        Probe.Run("dotnet", ["build", target, "-nologo", "-nodeReuse:false", "-v", "m", .. arguments], Path.GetDirectoryName(target), Quiet, seconds: 1800);

    /// <summary>Результат стоковой сборки с нуля и файлы, которые она оставила.</summary>
    public (bool IsSuccess, string Text, Dictionary<string, string> Files) Build(IReadOnlySet<string> unstable)
    {
        Host.Delete(_clean);
        CopySources(root, _clean);
        Directory.Move(root, _aside);
        try
        {
            Directory.Move(_clean, root);
            var answer = Stock(Path.Combine(root, solution));
            return (answer.Code == 0, answer.Text, answer.Code == 0 ? Trees.Read(root, unstable) : []);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Move(root, _clean);
            Directory.Move(_aside, root);
        }
    }

    /// <summary>Только исходники: то, что git не велено не замечать.</summary>
    private static void CopySources(string from, string to)
    {
        var files = Probe.Run("git", ["-C", from, "ls-files", "-z", "--cached", "--others", "--exclude-standard"]).Require().Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var file in files.Where(file => File.Exists(Path.Combine(from, file))))
        {
            var target = Path.Combine(to, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(from, file), target);
        }
        // Коммит виден сборке: он попадает в версию.
        if (Directory.Exists(Path.Combine(from, ".git")))
            Host.Copy(Path.Combine(from, ".git"), Path.Combine(to, ".git"));
        else
            File.Copy(Path.Combine(from, ".git"), Path.Combine(to, ".git"));
    }
}
