namespace Sfah.Fuzz;

/// <summary>Небольшое публичное решение с пакетами NuGet. Коммит закреплён.</summary>
internal static class PublicSolution
{
    private const string Url = "https://github.com/ardalis/GuardClauses";
    private const string Commit = "7a5cbc075fe80066682359b2d086ad3b86864c44";

    /// <summary>Скачивает решение, если его ещё нет, и дополняет им параметры поиска.</summary>
    public static Dictionary<string, string> Prepare(IReadOnlyDictionary<string, string> options, string repository)
    {
        var whole = options.ContainsKey("--as-is");
        var code = Path.Combine(repository, "artifacts/fuzz/public", Commit + (whole ? "-as-is" : ""));
        var solution = Path.Combine(code, "GuardClauses.slnx");
        if (!File.Exists(solution))
        {
            // Готовая папка появляется сразу целиком: прерванную загрузку следующий запуск начнёт заново.
            var partial = code + ".new";
            Tool.Delete(partial);
            Tool.Delete(code);
            Directory.CreateDirectory(partial);
            Tool.Git(partial, "init", "-q");
            Tool.Git(partial, "fetch", "-q", "--depth", "1", Url, Commit);
            Tool.Git(partial, "checkout", "-q", "FETCH_HEAD");
            if (!whole)
            {
                var project = Path.Combine(partial, "src/GuardClauses/GuardClauses.csproj");
                File.WriteAllText(project, File.ReadAllText(project).Replace(";netstandard2.0<", "<", StringComparison.Ordinal));
            }
            Directory.Move(partial, code);
        }
        // Решение собирается под net11.0, поэтому SDK только 11. Явные параметры важнее.
        var result = new Dictionary<string, string> { ["--solution"] = solution, ["--root"] = code, ["--sdk"] = "11.0.100" };
        foreach (var (name, value) in options)
            result[name] = value;
        return result;
    }
}
