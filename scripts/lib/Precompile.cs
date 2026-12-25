// Машинный код воркеров: иначе первая проверка почти целиком уходит на JIT, а SDK поступает со своим компилятором так же.
// Что это даёт и сколько весит, измерено в docs/first-check.md. IL остаётся в сборках: горячий код среда выполнения всё равно
// оптимизирует заново, а на неподходящей версии .NET берёт IL.
#:include Host.cs

using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

internal static class Precompile
{
    /// <summary>От чего, кроме самого воркера, зависит результат.</summary>
    public static string State => Host.Hash(Host.Root, [Host.At("scripts/lib/Precompile.cs")]);

    /// <summary>Эта машина, как её называет .NET: linux-x64, osx-arm64, win-x64.</summary>
    public static string Here { get; } =
        (OperatingSystem.IsWindows() ? "win-" : OperatingSystem.IsMacOS() ? "osx-" : "linux-") + RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();

    /// <summary>Кладёт в <paramref name="output"/> воркер из <paramref name="worker"/> в машинном коде платформы <paramref name="target"/>.</summary>
    /// <remarks>Компилятор crossgen2 и сборки .NET целевой платформы скачиваются с nuget.org и сверяются с хешами ниже.</remarks>
    public static void Run(string worker, string output, string target)
    {
        // Код годится только для той старшей версии .NET, для которой сделан. Младшая может быть любой.
        var major = Path.GetFileName(worker)["roslyn-".Length..].Split('.')[0];
        var version = Hashes.Keys.Select(key => key.Version).FirstOrDefault(known => known.Split('.')[0] == major)
            ?? throw new Refusal($"{worker}: для .NET {major} нет закреплённого crossgen2, добавьте его в scripts/lib/Precompile.cs");
        if (!Hashes.TryGetValue((version, Here), out var tool) || !Hashes.TryGetValue((version, target), out var runtime))
            throw new Refusal($"платформы {Here} или {target} нет в scripts/lib/Precompile.cs");

        string core = Path.Combine(worker, "Microsoft.CodeAnalysis.dll"), csharp = Path.Combine(worker, "Microsoft.CodeAnalysis.CSharp.dll"),
            own = Path.Combine(worker, "sfah-worker-roslyn.dll");
        foreach (var file in (string[])[core, csharp, own])
        {
            using var image = new PEReader(File.OpenRead(file));
            if (image.PEHeaders.CorHeader is not { } header || header.ManagedNativeHeaderDirectory.Size != 0)
                throw new Refusal($"{file}: уже в машинном коде, нужна сборка с IL");
        }
        var compiler = Path.Combine(Fetch("crossgen2", version, Here, tool.Compiler), "tools", "crossgen2" + Host.Exe);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(compiler, File.GetUnixFileMode(compiler) | UnixFileMode.UserExecute);
        var framework = Directory.GetDirectories(Path.Combine(Fetch("runtime", version, target, runtime.Runtime), "runtimes", target, "lib")).Single();
        // CoreLib лежит в пакете рядом с машинным кодом среды выполнения.
        var native = Path.Combine(framework, "..", "..", "native");

        string[] compiled = [core, csharp, own];
        Host.Copy(worker, output, [.. compiled.Select(file => Path.GetFileName(file))]);
        // Обе сборки Roslyn лежат рядом и меняются только вместе, поэтому код одной встраивается в другую.
        // Воркер в эту пару не входит: скомпилированный вместе с ними, он не запускается.
        Task.WaitAll(
            Compile(core, "--inputbubble", "--inputbubbleref", csharp),
            Compile(csharp, "--inputbubble", "--inputbubbleref", core),
            Compile(own));

        async Task Compile(string input, params string[] options)
        {
            var dash = target.LastIndexOf('-');
            var start = new ProcessStartInfo(compiler, [
                input, "-o", Path.Combine(output, Path.GetFileName(input)), "-O",
                "--targetos", target[..dash] switch { "win" => "windows", var os => os }, "--targetarch", target[(dash + 1)..],
                "-r", Path.Combine(framework, "*.dll"), "-r", Path.Combine(native, "*.dll"), "-r", Path.Combine(worker, "*.dll"), .. options,
            ]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            var log = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new Refusal($"crossgen2 {input}: код {process.ExitCode}\n{log}{await errors}");
        }
    }

    /// <summary>Пакет nuget.org, распакованный в artifacts/crossgen.</summary>
    private static string Fetch(string kind, string version, string platform, string hash)
    {
        var name = $"microsoft.netcore.app.{kind}.{platform}";
        var directory = Host.At($"artifacts/crossgen/{name}.{version}");
        // Папка появляется целиком, поэтому прерванная загрузка начинается сначала.
        if (Directory.Exists(directory))
            return directory;
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        var address = $"https://api.nuget.org/v3-flatcontainer/{name}/{version}/{name}.{version}.nupkg";
        byte[] package;
        try
        {
            package = client.GetByteArrayAsync(address).GetAwaiter().GetResult();
        }
        catch (HttpRequestException e)
        {
            throw new Refusal($"не скачать {address}: {e.Message}");
        }
        if (Convert.ToBase64String(SHA512.HashData(package)) != hash)
            throw new Refusal($"{address}: хеш не совпал с закреплённым");
        var partial = $"{directory}.{Guid.NewGuid():N}";
        using (var archive = new ZipArchive(new MemoryStream(package)))
            archive.ExtractToDirectory(partial);
        Directory.Move(partial, directory);
        return directory;
    }

    /// <summary>SHA-512 пакетов microsoft.netcore.app.crossgen2 и microsoft.netcore.app.runtime, как их называет каталог nuget.org.</summary>
    private static readonly Dictionary<(string Version, string Platform), (string Compiler, string Runtime)> Hashes = new()
    {
        [("10.0.15", "linux-x64")] = (
            "gkB3UfLLb/+9KAb1/YK56HRKoieFkj9MTZBTLn0GRVrCx5WkoogVSKfIpIoxOWf0LJ1QbgrT6GOv+jueFAPKhg==",
            "Ak6y3EEqwNT/ZL5WEAoGbjxju8MisXpnRxYRynRifotaKEadhhWk5/z2KTvNbnRyAvMqrbN21TSnJY4NxZShxQ=="),
        [("10.0.15", "linux-arm64")] = (
            "btXdn8lQ4CPmQjM8TQQMyTaSQlKLcfTPOVj0BsbJZFdbR34hconW1RWdXfKjfSafHIZHOv3IJo6yu9GEbYgS3A==",
            "uyFmBiC5sVKn7/EIraL/ZL7/4jbEi6FBvfnZ5yh5hkBN4vd+72Dgggfl+wVOSdkCQWKj0Nq/MSRYNYZFTmtgng=="),
        [("10.0.15", "osx-arm64")] = (
            "hnYcF8i539at9SWnB9t1b0ENkIt3lMsao1o6rlTA6ng50/DPuRCdvV4cNuQ2JCCWfaG64wC6iSvQf/ZomP6d9g==",
            "UDRfvR+u0bf/7cn/gbFxOG+2Py6pAGXHBK4p//mrEGJopfTQ6cohTPL7LCcXdyaaOSMw0ggYfUwKh5EyjzTQmg=="),
        [("10.0.15", "win-x64")] = (
            "J3llcLiMPAo2OLdbxfPOgC3KZQcpgZ+xmdz+fKLQIfyaqQVNWP9bJ6xhR9JOybv2OzaA5Ep+WRI29/dq5+3k+Q==",
            "MEGAkRGHrAXYA2t/Lo0mDxH+/O5NLqgWTcVh70iOZJTpoOCL/jKfOgDqYoDi3W9WcnviL4DhMl+5lWC8cxttSw=="),
        [("10.0.15", "win-arm64")] = (
            "6AqVp5hOHLYjCjGLHU7n0yLNDFfU3801/s6O0mWXgvNa4NLRv/DwHgFlDdS8zls6sAyhDfssj+uSaFmuBm53tg==",
            "EJ1Qv3iyGDMmnHAOVHiRwDXYCGTLO1Jq0+EnNnqLh6fWunT5Xz1MZA5v0BPWDjqGUuE9Z/V0xm3E8WvEzAtYmA=="),
        [("11.0.0", "linux-x64")] = (
            "Q+UdOC3WgtWBYQGeqZvXnK1yleWvjUATwO4dZ4jeyvZsO7o0MtuFEgLG7Zk4Rwpiv2kU/Hg6KG4JRZHNTrQzGg==",
            "92vCWKQbiW9T2QgCRTwiHVHpxpv8fDAOiCRUnlO9QkLhd2oWGKJt9zhHN4mbd7Al/WmBwD+tF0Jt8Ux5Ofox7g=="),
        [("11.0.0", "linux-arm64")] = (
            "NmDXtioFmF/8XbCH/jTtoX8vGoa4Pw60vmqfsUHF9kiZ0eS88oOajDJcL/T+GY1NFUYqZlzP4v1euHO5Ew9WFQ==",
            "lTVX2CM57vfwDLs49QSjmRzalPWmilKqia9f0BTMHPnj9oJogZC01zJwajpPJwnEUAFQJ2BxjzA1n4+QASpw4w=="),
        [("11.0.0", "osx-arm64")] = (
            "v+ZwkFL7RNA8zITberrf5S2VmavnnEsa1Qwjv59x+W/t13UOtGPadz9MqOotEw1kPqjw15FUL0tmidd8P9YWVA==",
            "9T8ZXN3SkJm44FH8jTmnLzA0mko1En59lwP44/+EYFRE3XicwNA+jmMD/69YOHhRl7IU/AH58wtbCuBjVERKNQ=="),
        [("11.0.0", "win-x64")] = (
            "S/6imyAhWNQ5lauOZ6lkR8FzHeeHQQnghY3q2kLWaTScQQfAerUeOWT/wUgOGEOT1YUhdO/qtC7GSatCrF4ENQ==",
            "ZZQq6Upo0OyYCtNDsF/n4msWEOetdGlbPim6KMdKVQpJ+6pliMmVcw8sIIf7WJZhbc5FQAA9q9Xavs0I/RubSA=="),
        [("11.0.0", "win-arm64")] = (
            "nPMMPwd99663FCtMcny86KgvBHYrAN6sNAm7jTAEOrh/mhNWAKpaOKj6mcwapx3bCZsmhUbIBUuo9vBnwmu5Zw==",
            "AMtsb1rl/hpFfXVWujltjWVnBx9lBCxWOExGtvDwmQ5uEo+JBEqZiNrfxH1uTTgYWR6ul9DQnpCoIzolHUUaPg=="),
    };
}
