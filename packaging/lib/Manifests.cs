// Установщик install.sh, скилл и формула Homebrew по готовым архивам. Ничего не публикует.
// Без адреса релиза вместо адресов и хешей остаются заполнители @...@.
#:include ../../scripts/lib/Host.cs
#:include Archive.cs

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal static class Manifests
{
    private const string Description = "Compiler daemon with a cache shared between git worktrees";

    // Заполнитель: у проекта пока нет публичного адреса.
    private const string Homepage = "@HOMEPAGE@";

    /// <summary>Версия sfah из Cargo.toml: первая в файле, она в разделе [package].</summary>
    public static string Version { get; } = Regex.Match(File.ReadAllText(Host.At("Cargo.toml")), "^version\\s*=\\s*\"([^\"]+)\"", RegexOptions.Multiline).Groups[1].Value;

    public const string SkillArchive = "skill.tar.gz";

    /// <summary>Время в архивах: от него зависят их байты, поэтому берётся время коммита.</summary>
    public static DateTimeOffset CommitTime()
    {
        var seconds = Environment.GetEnvironmentVariable("SOURCE_DATE_EPOCH") is { Length: > 0 } given ? given : Host.Output("git", "log", "-1", "--format=%ct");
        return DateTimeOffset.FromUnixTimeSeconds(long.Parse(seconds, CultureInfo.InvariantCulture));
    }

    public static string ArchiveName(string label, string platform) =>
        $"sfah-{label}-{platform}{(platform.StartsWith("windows-", StringComparison.Ordinal) ? ".zip" : ".tar.gz")}";

    public static string Hash(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    public static void Generate(string release, string target, string label, string? address, DateTimeOffset time)
    {
        Write(Path.Combine(target, "homebrew", "software-factory-at-home.rb"), Formula(release, label, address));
        // Установщик ставит тот релиз, рядом с которым лежит.
        var script = File.ReadAllText(Host.At("packaging/install.sh"));
        Write(Path.Combine(release, "install.sh"), address is null ? script : script.Replace("@URL_BASE@", address));
        Skill(Path.Combine(release, SkillArchive), address, time);
        Console.WriteLine($"установщик и скилл: {release}, формула: {target}");
    }

    /// <summary>Скилл с адресом релиза, из которого он ставит программу. Архив по ссылке понимает bunx skills add.</summary>
    private static void Skill(string archive, string? address, DateTimeOffset time)
    {
        const string name = "software-factory-at-home";
        var source = Host.At($"skills/{name}");
        var files = Host.Files(source).ToDictionary(file => Host.Slashes(Path.GetRelativePath(source, file)), file =>
        {
            var text = File.ReadAllText(file).ReplaceLineEndings("\n");
            return Encoding.UTF8.GetBytes(address is null ? text : text.Replace("@URL_BASE@", address));
        });
        Archive.TarGz(archive, name, files, time);
    }

    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text.ReplaceLineEndings("\n"), new UTF8Encoding(false));
    }

    private static string Formula(string release, string label, string? address)
    {
        return $$"""
            # Создано packaging/manifests.cs, руками не править.
            class SoftwareFactoryAtHome < Formula
              desc "{{Description}}"
              homepage "{{Homepage}}"
              version "{{Version}}"

              on_macos do
                on_arm do
                  {{Url("macos-arm64")}}
                  {{Sum("macos-arm64")}}
                end
                on_intel do
                  {{Url("macos-x64")}}
                  {{Sum("macos-x64")}}
                end
              end

              on_linux do
                on_intel do
                  {{Url("linux-x64")}}
                  {{Sum("linux-x64")}}
                end
                on_arm do
                  {{Url("linux-arm64")}}
                  {{Sum("linux-arm64")}}
                end
              end

              def install
                bin.install "bin/sfah"
                (libexec/"sfah").install "libexec/sfah/workers"
                prefix.install "licenses"
              end

              def caveats
                <<~TEXT
                  Нужен свой .NET SDK. Подключить репозиторий к dotnet build: sfah link в нём
                  После обновления: sfah stop, затем снова sfah link
                TEXT
              end

              test do
                assert_match version.to_s, shell_output("#{bin}/sfah --version")
              end
            end

            """;

        string Url(string platform) => $"url \"{address ?? "@URL_BASE@"}/{ArchiveName(label, platform)}\"";

        // Заполнитель остаётся там, где хеш взять неоткуда.
        string Sum(string platform)
        {
            var file = Path.Combine(release, ArchiveName(label, platform));
            return $"sha256 \"{(address is null || !File.Exists(file) ? $"@SHA256_{platform.ToUpperInvariant().Replace('-', '_')}@" : Hash(file))}\"";
        }
    }
}
