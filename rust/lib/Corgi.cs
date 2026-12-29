// Corgi (https://github.com/zed-industries/corgi, MIT) — отдельная команда вместо cargo с общим кешем на машину. Здесь только замер.
// Собирается из исходников закреплённого выпуска: установочные сценарии чужих проектов здесь не запускаются.

internal static class Corgi
{
    public const string Url = "https://github.com/zed-industries/corgi", Commit = "d4c55274ee4ff809b04f86db11e0e75c0a754b70";

    public static readonly string[] Names = ["corgi"];

    private static string Sources => Path.Combine(Subject.Work, "corgi");

    public static string Program => Path.Combine(Sources, "target/release/corgi");

    public static void Install(Toolchain toolchain)
    {
        if (!Directory.Exists(Sources))
        {
            Host.Run("git", ["init", "-q", Sources]);
            Host.Run("git", ["-C", Sources, "fetch", "-q", "--depth", "1", Url, Commit]);
            Host.Run("git", ["-C", Sources, "-c", "advice.detachedHead=false", "checkout", "-q", Commit]);
        }
        if (Host.Output("git", "-C", Sources, "rev-parse", "HEAD").Trim() is var head && head != Commit)
            throw new Refusal($"{Sources}: коммит {head}, а закреплён {Commit}");
        if (!File.Exists(Program))
            Host.Run(toolchain.Cargo, ["build", "--release", "--locked", "-q", "--manifest-path", Path.Combine(Sources, "Cargo.toml"), "--target-dir", Path.Combine(Sources, "target")], [("PATH", $"{toolchain.Bin}:/usr/bin:/bin")]);
    }

    public static Setup? Get(string name) => name switch
    {
        // Загрузки компилятора и системных библиотек, которые Corgi делает сам, лежат вне хранилища и во время не входят.
        "corgi" => new(name, "Corgi", Start.Empty, [("CORGI_STORE", Setups.Cache), .. Network()], OwnFirst: true, Store: Store.Corgi),
        _ => null,
    };

    /// <summary>Правки, без которых проект не собирается, и тот же компилятор, что у остальных: Corgi берёт версию из rust-toolchain.toml.</summary>
    public static void Adapt(string worktree, Toolchain toolchain)
    {
        File.WriteAllText(Path.Combine(worktree, "rust-toolchain.toml"), $"[toolchain]\nchannel = \"{Host.Output(toolchain.Rustc, "--version").Split(' ')[1]}\"\n");
        // «[lints] check-cfg configuration is not supported yet».
        var manifest = Path.Combine(worktree, "Cargo.toml");
        var text = File.ReadAllText(manifest);
        var without = System.Text.RegularExpressions.Regex.Replace(text, @"^unexpected_cfgs = \{.*?\] \}\n", "", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Singleline);
        if (without != text)
            File.WriteAllText(manifest, without);
    }

    /// <summary>
    /// Компилятор, zig и системные библиотеки Corgi скачивает сам, раз на машину, и держит в хранилище. Чтобы первая сборка их не ждала,
    /// один малый крейт собирается заранее, а всё собранное стирается.
    /// </summary>
    public static void Forget(string store)
    {
        foreach (var folder in Directory.GetDirectories(store).Where(folder => !new[] { "tools", "sysroots", "cargo-home" }.Contains(Path.GetFileName(folder))))
            Directories.Delete(folder);
    }

    /// <summary>Загрузкам нужна сеть, а окружение замера чистое.</summary>
    public static IEnumerable<(string, string)> Network() =>
        new[] { "HTTPS_PROXY", "SSL_CERT_FILE", "CURL_CA_BUNDLE", "CARGO_HTTP_CAINFO" }.Select(name => (name, Environment.GetEnvironmentVariable(name) ?? "")).Where(pair => pair.Item2.Length > 0);
}
