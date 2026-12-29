// Доказанная проверка распределения регистров (verified/regalloc) рядом с компилятором. Включает её SFAH_DIRECT_PROVE=1. Подключается через #:include.
#:include ../../scripts/lib/Probe.cs

internal static class Proof
{
    public const string Library = "libverified_regalloc.so";
    /// <summary>Причина отказа из direct/compiler/Jit/Prover.cs.</summary>
    public const string Refusal = "распределение регистров отвергнуто доказанной проверкой";

    /// <summary>Что не менялось, cargo не пересобирает сам.</summary>
    public static void Place(string folder)
    {
        Host.Run("cargo", ["build", "--release", "--quiet", "--manifest-path", Host.At("verified/Cargo.toml"), "-p", "verified-regalloc", "--lib"]);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Library);
        // Новый файл, а не запись поверх: библиотеку может держать работающий компилятор.
        File.Copy(Host.At("verified/target/release/" + Library), target + ".new", true);
        File.Move(target + ".new", target, true);
    }
}
