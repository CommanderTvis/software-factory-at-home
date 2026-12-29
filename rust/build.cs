#!/usr/bin/env dotnet
// Собирает прототип в artifacts/rust: sfah-rust, rustc с хешем интерфейса и библиотеку, которая следит за build.rs и макросами.
//
//   mise run rust:build
//
// Сам компилятор не собирается. Из компонента rustc-dev берётся один крейт, rustc_metadata, на копию накладываются патчи
// из rust/patches, и он собирается рядом с готовыми крейтами того же выпуска.
#:property PublishAot=false
#:include lib/Prototype.cs

return Host.Script(() =>
{
    var toolchain = Toolchain.Find();
    var version = Host.Output(toolchain.Rustc, "-vV");
    var release = version.Split('\n').First(line => line.StartsWith("release: ", StringComparison.Ordinal))["release: ".Length..];
    var patches = Host.At($"rust/patches/{release}");
    if (!Directory.Exists(patches))
        throw new Refusal($"нет патчей для rustc {release}: {patches}");
    if (!Directory.Exists(Path.Combine(toolchain.Root, "lib/rustlib/rustc-src")))
        Host.Run("rustup", ["component", "add", "--toolchain", release, "rustc-dev", "llvm-tools"]);

    var sources = Host.At($"rust/.rustc/{release}");
    Host.Delete(sources);
    Host.Copy(Path.Combine(toolchain.Root, "lib/rustlib/rustc-src/rust/compiler/rustc_metadata"), Path.Combine(sources, "rustc_metadata"));
    // Своё хранилище, иначе git apply искал бы пути в нашем. В индексе исходный код, поэтому новый патч после правок в этой папке
    // даёт git -C rust/.rustc/<версия> diff.
    Host.Run("git", ["init", "-q", sources]);
    Host.Run("git", ["-C", sources, "add", "-A"]);
    foreach (var patch in Directory.GetFiles(patches, "*.patch").Order(StringComparer.Ordinal))
        Host.Run("git", ["-C", sources, "apply", "--whitespace=nowarn", patch]);
    var current = Host.At("rust/.rustc/current");
    File.Delete(current);
    File.CreateSymbolicLink(current, release);

    var bin = Host.At("artifacts/rust/bin");
    Prototype.Build(toolchain, Host.At("rust/driver"), Host.At("artifacts/rust/target"), bin, "--locked");
    if (OperatingSystem.IsLinux())
        Prototype.Tracer(toolchain, Host.At("engine/trace"), Host.At("artifacts/rust/trace"), bin);
    Console.WriteLine($"готово: {bin}/sfah-rust");
});
