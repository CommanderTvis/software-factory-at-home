// Чем заменить LLVM или компоновщик. Каждый способ — набор инструментов, окружение cargo и, если есть, своё хранилище.
#:include Setups.cs

/// <param name="Nightly">Cranelift есть только у nightly, поэтому рядом с ним измеряется и LLVM того же выпуска.</param>
/// <param name="Store">Папка его кеша: очищается перед первой сборкой и входит в место на диске.</param>
/// <param name="Shares">Берёт ли новый worktree что-то у первого. Если нет, его сборка — та же, что с нуля.</param>
internal sealed record Backend(string Name, string What, bool Nightly, string Program, (string Name, string Value)[] Variables, string? Store = null, bool Shares = false);

internal sealed class Backends(Toolchain stable)
{
    public const string NightlyVersion = "nightly-2026-12-26", WildVersion = "0.11.0";
    private const string WildTool = "github:wild-linker/wild";

    public static readonly string[] Alone = ["ld", "lld", "wild", "mold", "nightly", "cranelift", "forge"], Ours = ["prototype", "prototype-cranelift", "prototype-forge", "prototype-none"];

    /// <summary>Готовые выпуски через mise, без установочных сценариев этих проектов.</summary>
    public static void Install()
    {
        Setups.Install();
        Host.Run("mise", ["install", $"{Setups.ForgeTool}@{Setups.ForgeVersion}", $"{WildTool}@{WildVersion}"]);
        Host.Run("rustup", ["toolchain", "install", NightlyVersion, "--profile", "minimal", "-c", "rustc-codegen-cranelift-preview", "--no-self-update"]);
    }

    public static Toolchain Nightly => new(Host.Output("rustup", "run", NightlyVersion, "rustc", "--print", "sysroot").Trim());

    public Toolchain Of(Backend backend) => backend.Nightly ? Nightly : stable;

    /// <summary>gcc не знает имени wild, поэтому находит его как обычный ld в отдельной папке.</summary>
    private static string Wild
    {
        get
        {
            var folder = Directory.CreateDirectory(Path.Combine(Subject.Work, "wild")).FullName;
            File.Delete(Path.Combine(folder, "ld"));
            File.CreateSymbolicLink(Path.Combine(folder, "ld"), Setups.Tool(WildTool, WildVersion, "wild"));
            return folder;
        }
    }

    private static (string, string) Linker(string argument) => ("CARGO_ENCODED_RUSTFLAGS", $"-Clinker-features=-lld\x1f-Clink-arg={argument}");

    private static (string, string) Cranelift => ("CARGO_ENCODED_RUSTFLAGS", "-Zcodegen-backend=cranelift");

    /// <summary>Только перенос между worktree и хранилище: свой rustc на сборку с кодом не влияет.</summary>
    private static Backend Own(string name, string what, bool nightly, params (string, string)[] more) =>
        new(name, what, nightly, Setups.Prototype, [("SFAH_RUST_STORE", Setups.Cache), .. more], Setups.Cache, Shares: true);

    public Backend Get(string name)
    {
        switch (name)
        {
            case "ld": return new(name, "LLVM, GNU ld", false, stable.Cargo, [("CARGO_ENCODED_RUSTFLAGS", "-Clinker-features=-lld")]);
            // Так собирает сток: на Linux x64 rustc сам берёт lld.
            case "lld": return new(name, "LLVM, lld", false, stable.Cargo, []);
            case "wild": return new(name, $"LLVM, Wild {WildVersion}", false, stable.Cargo, [Linker($"-B{Wild}")]);
            case "mold": return new(name, $"LLVM, mold {Setups.MoldVersion}", false, stable.Cargo, [Linker("-fuse-ld=mold"), ("PATH", $"{Path.GetDirectoryName(Setups.Mold)}:{stable.Bin}:/usr/bin:/bin")]);
            case "nightly": return new(name, "LLVM, lld, nightly", true, Nightly.Cargo, []);
            case "cranelift": return new(name, "Cranelift, nightly", true, Nightly.Cargo, [Cranelift]);
            case "forge":
                var home = Path.Combine(Subject.Work, "forge");
                return new(name, $"Forge {Setups.ForgeVersion}", false, Setups.Forge("bin/forge"), Setups.ForgeVariables(stable, home), home, Shares: true);
            case "prototype": return Own(name, "prototype, LLVM, lld", false);
            case "prototype-cranelift": return Own(name, "prototype, Cranelift, nightly", true, Cranelift);
            // Внешние крейты остаются у LLVM: прототип управляет только крейтами проекта.
            case "prototype-forge": return Own(name, $"prototype, Forge {Setups.ForgeVersion}", false, ("SFAH_RUST_BACKEND", Setups.Forge("backend/librustc_codegen_forge.so")));
            // Граница для любого генератора кода: крейты проекта проверены, но кода и компоновки нет.
            case "prototype-none": return Own(name, "prototype, no machine code for the workspace", false, ("SFAH_RUST_BACKEND", "none"));
            default: throw new Refusal($"нет способа {name}, есть: {string.Join(", ", [.. Alone, .. Ours])}");
        }
    }

    public Command Cargo(Backend backend, string worktree, params string[] arguments)
    {
        var environment = new Dictionary<string, string>
        {
            ["PATH"] = $"{Of(backend).Bin}:/usr/bin:/bin", ["HOME"] = Environment.GetEnvironmentVariable("HOME")!, ["LANG"] = "C.UTF-8", ["CARGO_TERM_COLOR"] = "never",
        };
        if (Environment.GetEnvironmentVariable("CARGO_HOME") is { Length: > 0 } cargoHome)
            environment["CARGO_HOME"] = cargoHome;
        foreach (var (name, value) in backend.Variables)
            environment[name] = value;
        return new(backend.Program, [arguments[0], "--locked", "--offline", .. arguments[1..]], worktree, environment);
    }
}
