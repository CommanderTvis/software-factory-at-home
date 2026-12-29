// Способы, которыми второй worktree может получить работу первого. Каждый — окружение cargo и подготовка нового worktree.
#:include Box.cs
#:include Mbx.cs
#:include Corgi.cs

/// <param name="Start">Чем новый worktree отличается от пустого до запуска cargo. Время этой подготовки входит в замер.</param>
/// <param name="Variables">Окружение cargo сверх общего.</param>
/// <param name="Store">Чей кеш, кроме target, надо сохранять и возвращать вместе с ним.</param>
/// <param name="OwnFirst">Первая сборка идёт иначе, чем у стока. Без этого берётся сохранённый target стока.</param>
internal sealed record Setup(string Name, string What, Start Start, (string Name, string Value)[] Variables, bool OwnFirst = false, bool Shared = false, Store Store = Store.None, bool Prototype = false);

internal enum Start { Empty, Copy, CopyAndTimes, None }

internal enum Store { None, Sccache, Mbx, Own, Forge, Corgi }

internal sealed class Setups(Toolchain toolchain)
{
    public static string Cache => Path.Combine(Subject.Work, "cache");

    /// <summary>Версии закреплены здесь, а не в mise.toml: они нужны только замеру.</summary>
    public const string MoldVersion = "3.1.0";
    private const string SccacheVersion = "0.23.0";

    public static string Tool(string name, string version, string file)
    {
        var folder = Host.Output("mise", "where", $"{name}@{version}").Trim();
        return Directory.EnumerateFiles(folder, file, SearchOption.AllDirectories).FirstOrDefault() ?? throw new Refusal($"в {folder} нет {file}");
    }

    public static void Install() => Host.Run("mise", ["install", $"sccache@{SccacheVersion}", $"mold@{MoldVersion}"]);

    public static string Sccache => Tool("sccache", SccacheVersion, "sccache");

    public static string Mold => Tool("mold", MoldVersion, "mold");

    public const string ForgeVersion = "0.2.4", ForgeTool = "github:0xtlt/forge";

    /// <summary>Готовый выпуск через mise, без установочных сценариев этого проекта.</summary>
    public static string Forge(string file) => Path.Combine(Host.Output("mise", "where", $"{ForgeTool}@{ForgeVersion}").Trim(), file);

    public static (string, string)[] ForgeVariables(Toolchain toolchain, string home) =>
        [("FORGE_HOME", home), ("FORGE_BACKEND", Forge("backend/librustc_codegen_forge.so")), ("FORGE_CARGO", toolchain.Cargo), ("FORGE_RUSTC", toolchain.Rustc), ("FORGE_POWER", "max")];

    private static (string, string)[] SccacheVariables(string cache) => [("RUSTC_WRAPPER", Sccache), ("SCCACHE_DIR", cache), ("SCCACHE_CACHE_SIZE", "40G"), ("SCCACHE_IDLE_TIMEOUT", "0")];

    public static string Prototype => Host.At("artifacts/rust/bin/sfah-rust") is var path && File.Exists(path) ? path : throw new Refusal("прототип не собран: mise run rust:build");

    public static readonly string[] Names = ["stock", "shared", "sccache", "sccache-worktrees", "copy", "copy-times", "content", "threads", "mold", "prototype", "prototype-stock-rustc"];

    public Setup Get(string name) => name switch
    {
        "stock" => new(name, "own target", Start.Empty, []),
        "shared" => new(name, "one CARGO_TARGET_DIR", Start.None, [], Shared: true),
        "sccache" => new(name, $"sccache {SccacheVersion}", Start.Empty, SccacheVariables(Cache), OwnFirst: true, Store: Store.Sccache),
        // Всё, что документация sccache предлагает для нескольких worktree и что по умолчанию выключено.
        "sccache-worktrees" => new(name, $"sccache {SccacheVersion}, worktree switches on", Start.Empty,
            [.. SccacheVariables(Cache), ("SCCACHE_BASEDIRS_GIT_ROOT", "true"), ("SCCACHE_ALLOW_INCREMENTAL", "cache"), ("SCCACHE_CACHE_PROC_MACROS", "1")], OwnFirst: true, Store: Store.Sccache),
        "copy" => new(name, "target copied", Start.Copy, []),
        "copy-times" => new(name, "target copied, file times restored", Start.CopyAndTimes, []),
        // Обе нестабильные возможности просят nightly; RUSTC_BOOTSTRAP=1 даёт их выпущенной версии только для замера.
        "content" => new(name, "target copied, cargo compares content", Start.Copy, [("RUSTC_BOOTSTRAP", "1"), ("CARGO_UNSTABLE_CHECKSUM_FRESHNESS", "true"), ("CARGO_BUILD_FINGERPRINT", "content")], OwnFirst: true),
        "threads" => new(name, "parallel frontend, 4 threads", Start.Empty, [("RUSTC_BOOTSTRAP", "1"), ("CARGO_ENCODED_RUSTFLAGS", "-Zthreads=4")], OwnFirst: true),
        "mold" => new(name, $"target copied, mold {MoldVersion}", Start.Copy, [("CARGO_ENCODED_RUSTFLAGS", "-Clinker-features=-lld\x1f-Clink-arg=-fuse-ld=mold"), ("PATH", $"{Path.GetDirectoryName(Mold)}:{toolchain.Bin}:/usr/bin:/bin")], OwnFirst: true),
        "prototype" => new(name, "prototype", Start.Empty, [("SFAH_RUST_STORE", Cache)], OwnFirst: true, Store: Store.Own, Prototype: true),
        // Без своего rustc: только перенос target и состояние, которое годится в другой папке.
        "prototype-stock-rustc" => new(name, "prototype with the stock rustc", Start.Empty, [("SFAH_RUST_OFF", "driver"), ("SFAH_RUST_STORE", Cache)], OwnFirst: true, Store: Store.Own, Prototype: true),
        // Только для проверки ответов: время и память Forge меряет rust/backends.cs.
        "forge" => new(name, $"Forge {ForgeVersion}", Start.Empty, ForgeVariables(toolchain, Cache), OwnFirst: true, Store: Store.Forge),
        _ => Mbx.Get(name) ?? Corgi.Get(name) ?? throw new Refusal($"нет способа {name}, есть: {string.Join(", ", [.. Names, .. Mbx.Names, .. Corgi.Names])}"),
    };

    public Command Cargo(Setup setup, Subject subject, string command, int worktree) => Cargo(setup, subject.At(worktree), subject.At(1), command);

    /// <param name="first">Первый worktree: у общего target он там.</param>
    public Command Cargo(Setup setup, string worktree, string first, string command)
    {
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = $"{toolchain.Bin}:/usr/bin:/bin", ["HOME"] = Environment.GetEnvironmentVariable("HOME")!, ["LANG"] = "C.UTF-8", ["CARGO_TERM_COLOR"] = "never",
        };
        if (Environment.GetEnvironmentVariable("CARGO_HOME") is { Length: > 0 } cargoHome)
            environment["CARGO_HOME"] = cargoHome;
        foreach (var (name, value) in setup.Variables)
            environment[name] = value;
        if (setup.Shared)
            environment["CARGO_TARGET_DIR"] = Path.Combine(first, "target");
        return new(setup.Prototype ? Prototype : setup.Store == Store.Corgi ? Corgi.Program : setup.Store == Store.Mbx ? Mbx.Program : setup.Store == Store.Forge ? Forge("bin/forge") : toolchain.Cargo, [command, "--locked", "--offline"], worktree, environment);
    }

    /// <summary>Готовит новый worktree и запускает в нём cargo.</summary>
    public static void Seed(Setup setup, string first, string second)
    {
        if (setup.Start is Start.Copy or Start.CopyAndTimes)
            Directories.Copy(Path.Combine(first, "target"), Path.Combine(second, "target"));
        if (setup.Start is Start.CopyAndTimes)
            Times(first, second);
    }

    /// <summary>
    /// Даёт файлам нового worktree время первого, если содержимое то же. cargo сравнивает время исходника со временем прошлой сборки,
    /// а git worktree add ставит всем файлам текущее.
    /// </summary>
    private static void Times(string first, string second)
    {
        foreach (var file in Host.Output("git", "-C", second, "ls-files", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            FileInfo old = new(Path.Combine(first, file)), now = new(Path.Combine(second, file));
            if (old.Exists && now.Exists && now.LinkTarget is null && old.Length == now.Length && File.ReadAllBytes(old.FullName).AsSpan().SequenceEqual(File.ReadAllBytes(now.FullName)))
                now.LastWriteTimeUtc = old.LastWriteTimeUtc;
        }
    }

    public static void ClearStore() => Directories.Delete(Cache);

    public static void SaveStore(string directory) => Directories.Copy(Cache, directory);

    public static void RestoreStore(string directory) => Directories.Copy(directory, Cache);

    public static double StoreSize() => Directories.Size(Cache);
}
