// Сборка прототипа: и настоящего, и с ошибкой, внесённой для проверки.
#:include Subjects.cs

internal static class Prototype
{
    private static readonly string[] Programs = ["sfah-rust", "sfah-rustc"];

    /// <summary>engine/trace с именами переменных окружения.</summary>
    public static void Tracer(Toolchain toolchain, string sources, string target, string bin)
    {
        Host.Run(toolchain.Cargo, ["build", "--release", "--locked", "-q", "--features", "rust", "--manifest-path", Path.Combine(sources, "Cargo.toml"), "--target-dir", target], [("PATH", $"{toolchain.Bin}:{Environment.GetEnvironmentVariable("PATH")}")]);
        // Новый файл, а не запись в старый: библиотеку может держать идущая сборка.
        File.Delete(Path.Combine(bin, "libsfah_trace.so"));
        File.Copy(Path.Combine(target, "release", "libsfah_trace.so"), Path.Combine(bin, "libsfah_trace.so"));
    }

    /// <param name="driver">Папка driver. Рядом с ней .rustc/current с исходниками rustc_metadata.</param>
    public static void Build(Toolchain toolchain, string driver, string target, string bin, params string[] arguments)
    {
        Host.Run(toolchain.Cargo, ["build", "--release", "--manifest-path", Path.Combine(driver, "Cargo.toml"), "--target-dir", target, .. arguments],
        [
            ("PATH", $"{toolchain.Bin}:{Environment.GetEnvironmentVariable("PATH")}"),
            ("CFG_RELEASE_CHANNEL", "stable"),
            // rustc_private есть только у nightly. Готовая программа сама ничего нестабильного пользователю не разрешает.
            ("RUSTC_BOOTSTRAP", "1"),
            ("RUSTFLAGS", $"-Clink-arg=-Wl,-rpath,{toolchain.Root}/lib"),
        ]);
        Directory.CreateDirectory(bin);
        foreach (var name in Programs)
        {
            File.Delete(Path.Combine(bin, name));
            File.Copy(Path.Combine(target, "release", name), Path.Combine(bin, name));
        }
        File.WriteAllText(Path.Combine(bin, "rustc-version"), Host.Output(toolchain.Rustc, "-vV"));
    }
}
