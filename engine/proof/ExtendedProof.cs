#!/usr/bin/env dotnet
// Расширенное доказательство движка сборки для всех видов правок, которых не было в базовых сериях:
//   dotnet run --file engine/proof/ExtendedProof.cs -- targeted [--sdk 11.0.100]
//   dotnet run --file engine/proof/ExtendedProof.cs -- series [--sdks 10.0.404,11.0.100] [--seeds 10] [--steps 40] [--hard] [--parallel 2] [--each 1]
//   dotnet run --file engine/proof/ExtendedProof.cs -- stock-check [--sdk 11.0.100] [--hard]
#:include ../../scripts/lib/Options.cs
#:include ../../scripts/lib/Probe.cs
#:include ../../scripts/lib/Build.cs
#:include ../../profiling/lib/Shell.cs
#:include ../../profiling/lib/Table.cs
#:include ../study/Sources.cs
#:include Zoo.cs
#:include Edits.cs
#:include Engine.cs
#:include Trees.cs
#:include ../../worker/src/Engine/AssetManifest.cs
#:include Reference.cs
#:include ExtendedEdits.cs

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args,
        "targeted [--sdk версия] | series [--sdks 10.0.404,11.0.100] [--seeds 10] [--steps 40] [--each 1] [--parallel 2] [--hard] [--skip-known] | stock-check [--sdk версия] [--hard]",
        ["--sdk", "--sdks", "--seeds", "--steps", "--each", "--parallel", "--tag"],
        ["--hard", "--skip-known"]);
    var sdk = options["--sdk"] ?? Build.Versions()[^1].Version;
    var isHard = options.Has("--hard");
    var skipKnown = options.Has("--skip-known");
    switch (options.Rest.FirstOrDefault())
    {
        case "targeted":
            Targeted.Run(sdk, options["--tag"]);
            break;
        case "series":
            var sdks = (options["--sdks"] ?? "10.0.404,11.0.100").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            ExtendedSeries.Run(sdks, int.Parse(options["--seeds"] ?? "10"), int.Parse(options["--steps"] ?? "40"), int.Parse(options["--each"] ?? "1"), int.Parse(options["--parallel"] ?? "2"), isHard, skipKnown, options["--tag"]);
            break;
        case "stock-check":
            ExtendedSeries.StockCheck(sdk, isHard);
            break;
        default:
            throw new Refusal($"неизвестная команда {options.Rest.FirstOrDefault()}");
    }
});

/// <summary>Запуск готового sfah со своей домашней папкой и произвольными переменными окружения.</summary>
internal sealed class EnvEngine : IDisposable
{
    private readonly string _program;
    public string Home { get; }
    private readonly (string Name, string? Value)[] _baseEnv;
    private int _killed;

    public EnvEngine(string home)
    {
        Home = home;
        var dist = Environment.GetEnvironmentVariable("SFAH_DIST") is { Length: > 0 } other ? other : Host.At("artifacts/dist");
        _program = Path.Combine(dist, "bin", "sfah" + Host.Exe);
        if (!File.Exists(_program))
            throw new Refusal($"нет {_program}, его собирает mise run build");
        _baseEnv = [("SFAH_HOME", home), ("MSBUILDDISABLENODEREUSE", null), ("EnableWindowsTargeting", "true"), ("NuGetAudit", "false"),
            ("NUGET_HTTP_CACHE_PATH", Host.At("artifacts/proof/http-cache"))];
    }

    private IEnumerable<(string Name, string? Value)> Merge(IReadOnlyDictionary<string, string?>? extra) =>
        extra is null ? _baseEnv : [.. _baseEnv, .. extra.Select(pair => (pair.Key, pair.Value))];

    public Answer Build(string target, IReadOnlyDictionary<string, string?>? extraEnv = null, params string[] arguments)
    {
        var env = Merge(extraEnv).ToArray();
        while (true)
        {
            var before = Volatile.Read(ref _killed);
            var answer = Probe.Run(_program, ["build", target, .. arguments], Path.GetDirectoryName(target), env, seconds: 1200);
            if (!answer.Text.Contains("the engine did not build this, dotnet build does: worker ", StringComparison.Ordinal) || Volatile.Read(ref _killed) == before)
                return answer;
        }
    }

    public string Interrupt(string target, Random random, IReadOnlyDictionary<string, string?>? extraEnv = null)
    {
        var start = new ProcessStartInfo(_program, ["build", target])
        {
            WorkingDirectory = Path.GetDirectoryName(target)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var (name, value) in Merge(extraEnv))
        {
            if (value is null)
                start.Environment.Remove(name);
            else
                start.Environment[name] = value;
        }
        using var client = Process.Start(start)!;
        _ = client.StandardOutput.ReadToEndAsync();
        _ = client.StandardError.ReadToEndAsync();
        var pause = random.Next(25, 3500);
        if (client.WaitForExit(pause))
            return $"finished before the kill ({pause} ms)";
        var victim = random.Next(3);
        if (victim == 0)
        {
            client.Kill();
        }
        else
        {
            string[] marks = victim == 1 ? ["sfah-worker-"] : ["sfah-engine.dll", "/MSBuild\0--sdk"];
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        var line = File.ReadAllText($"/proc/{process.Id}/cmdline");
                        if (marks.Any(mark => line.Contains(mark, StringComparison.Ordinal)) && File.ReadAllText($"/proc/{process.Id}/environ").Contains(Home + "\0", StringComparison.Ordinal))
                        {
                            if (victim == 1)
                                Interlocked.Increment(ref _killed);
                            process.Kill();
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                    }
                }
            }
            if (random.Next(2) == 0)
                client.Kill();
        }
        client.WaitForExit();
        return $"killed {(victim switch { 0 => "the client", 1 => "the worker", _ => "the host" })} after {pause.ToString(CultureInfo.InvariantCulture)} ms";
    }

    public string Kind() => Probe.Run(_program, ["status"], environment: _baseEnv, seconds: 60).Text
        .Split('\n').FirstOrDefault(line => line.StartsWith("  build engine: ", StringComparison.Ordinal))?.Trim()
        ?? "build engine: .NET runtime";

    public void Dispose() => Probe.Run(_program, ["stop"], environment: _baseEnv, seconds: 60);
}

/// <summary>Чистая стоковая сборка с сохранением символических ссылок и поддержкой переменных окружения.</summary>
internal sealed class EnvReference(string root, string solution)
{
    private readonly string _aside = root + ".aside";
    private readonly string _clean = root + ".clean";

    private static readonly (string Name, string? Value)[] Quiet =
    [
        ("MSBUILDDISABLENODEREUSE", "1"),
        ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"),
        ("EnableWindowsTargeting", "true"),
        ("NuGetAudit", "false"),
        ("NUGET_HTTP_CACHE_PATH", Host.At("artifacts/proof/http-cache")),
    ];

    public static Answer Stock(string target, IReadOnlyDictionary<string, string?>? extraEnv = null, params string[] arguments)
    {
        IEnumerable<(string Name, string? Value)> env = extraEnv is null ? Quiet : [.. Quiet, .. extraEnv.Select(p => (p.Key, p.Value))];
        return Probe.Run("dotnet", ["build", target, "-nologo", "-nodeReuse:false", "-v", "m", .. arguments], Path.GetDirectoryName(target), env, seconds: 1800);
    }

    public (bool IsSuccess, string Text, Dictionary<string, string> Files) Build(IReadOnlySet<string> unstable, IReadOnlyDictionary<string, string?>? extraEnv = null)
    {
        Host.Delete(_clean);
        CopySources(root, _clean);
        Directory.Move(root, _aside);
        try
        {
            Directory.Move(_clean, root);
            var answer = Stock(Path.Combine(root, solution), extraEnv);
            return (answer.Code == 0, answer.Text, answer.Code == 0 ? Trees.Read(root, unstable) : []);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Move(root, _clean);
            Directory.Move(_aside, root);
        }
    }

    /// <summary>Копирует файлы и символические ссылки (включая битые ссылки и ссылки на папки).</summary>
    private static void CopySources(string from, string to)
    {
        Directory.CreateDirectory(to);
        var files = Probe.Run("git", ["-C", from, "ls-files", "-z", "--cached", "--others", "--exclude-standard"]).Require()
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var file in files)
        {
            var src = Path.Combine(from, file);
            var target = Path.Combine(to, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var fInfo = new FileInfo(src);
            if (fInfo.LinkTarget is { } fTarget)
            {
                if (!File.Exists(target) && new FileInfo(target).LinkTarget is null)
                    File.CreateSymbolicLink(target, fTarget);
                continue;
            }
            if (File.Exists(src))
                File.Copy(src, target, overwrite: true);
        }
        // Символические ссылки на папки git ls-files возвращает без содержимого или не включает — добираем вручную.
        CopyDirSymlinks(from, to, from);
        var gitSrc = Path.Combine(from, ".git");
        var gitDst = Path.Combine(to, ".git");
        if (Directory.Exists(gitSrc))
            Host.Copy(gitSrc, gitDst);
        else if (File.Exists(gitSrc))
            File.Copy(gitSrc, gitDst, overwrite: true);
    }

    private static void CopyDirSymlinks(string from, string to, string root)
    {
        foreach (var dir in Directory.EnumerateDirectories(from))
        {
            var name = Path.GetFileName(dir);
            if (name is ".git" or "bin" or "obj" or "plugins")
                continue;
            var info = new DirectoryInfo(dir);
            var rel = Path.GetRelativePath(root, dir);
            var target = Path.Combine(to, rel);
            if (info.LinkTarget is { } linkTarget)
            {
                if (!Directory.Exists(target) && new DirectoryInfo(target).LinkTarget is null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    Directory.CreateSymbolicLink(target, linkTarget);
                }
                continue;
            }
            CopyDirSymlinks(dir, to, root);
        }
    }

    public static string[] Diagnostics(string output)
    {
        var re = new Regex(@"(warning|error)\s+(CS\d{4})");
        return [.. re.Matches(output).Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}").Distinct().Order(StringComparer.Ordinal)];
    }
}

/// <summary>Нацеленные одиночные проверки каждого вида правок из задания.</summary>
internal static class Targeted
{
    private delegate string ApplyEdit(string root, string parent, string outside, Dictionary<string, string?> env, Action<string[]> git);

    private sealed record Case(string Name, bool CheckDiag, ApplyEdit? Setup, ApplyEdit Edit);

    public static void Run(string sdk, string? tag)
    {
        var outDir = Host.At("engine/study/faults-edits");
        Directory.CreateDirectory(outDir);
        var rows = new List<object[]>();
        var cases = BuildCases(sdk);

        foreach (var one in cases)
        {
            var work = Host.At($"artifacts/proof/targeted-{sdk}-{one.Name}");
            Host.Delete(work);
            var parent = Directory.CreateDirectory(Path.Combine(work, "p")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(work, "outside")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(parent, "a")).FullName;
            Zoo.Create(root, sdk, isHard: false);
            ExtendedEdits.InstallFixtures(root, outside, sdk);
            void Git(params string[] arguments) => Probe.Run("git", ["-C", root, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", .. arguments]).Require();
            Git("init", "-q", "--separate-git-dir", Path.Combine(work, "git"));
            Git("add", "-A");
            Git("commit", "-q", "-m", "base");

            var env = new Dictionary<string, string?>(StringComparer.Ordinal);
            var refBuild = new EnvReference(root, Zoo.Solution);
            var none = new HashSet<string>();
            var (s1, s2) = (refBuild.Build(none, env), refBuild.Build(none, env));
            if (!s1.IsSuccess || !s2.IsSuccess)
            {
                Console.WriteLine($"STOCK_FAILED       {sdk} {one.Name}: base build failed");
                rows.Add([sdk, one.Name, "stock_failed_base", "", ""]);
                continue;
            }
            var unstable = s1.Files.Where(p => s2.Files.GetValueOrDefault(p.Key) != p.Value).Select(p => Trees.MaskedName(p.Key)).ToHashSet(StringComparer.Ordinal);

            using var engine = new EnvEngine(Path.Combine(work, "home"));
            var target = Path.Combine(root, Zoo.Solution);
            if (one.Setup is not null)
            {
                one.Setup(root, parent, outside, env, Git);
                var pre = engine.Build(target, env);
                if (pre.Code != 0 && !pre.Text.Contains("error ", StringComparison.Ordinal))
                {
                    Console.WriteLine($"ENGINE_FAILED      {sdk} {one.Name}: setup exit {pre.Code}");
                    rows.Add([sdk, one.Name, "engine_failed_setup", pre.Text.TrimEnd().Split('\n')[^1], ""]);
                    continue;
                }
                Thread.Sleep(150);
            }
            else
            {
                var first = engine.Build(target, env);
                if (first.Code != 0)
                {
                    Console.WriteLine($"ENGINE_FAILED      {sdk} {one.Name}: first build exit {first.Code}");
                    rows.Add([sdk, one.Name, "engine_failed_base", first.Text.TrimEnd().Split('\n')[^1], ""]);
                    continue;
                }
                // Ждём дольше порога FileState.IsSettled (50 мс).
                Thread.Sleep(150);
            }

            var desc = one.Edit(root, parent, outside, env, Git);
            var after = engine.Build(target, env);
            var lastLine = after.Text.TrimEnd().Split('\n')[^1];
            if (after.Text.Contains("the engine did not build this", StringComparison.Ordinal))
            {
                Console.WriteLine($"REFUSED            {sdk} {one.Name,-34} | {lastLine}");
                rows.Add([sdk, one.Name, "refused", lastLine, desc]);
                continue;
            }

            var (r1, r2) = (refBuild.Build(unstable, env), refBuild.Build(unstable, env));
            if (r1.IsSuccess != r2.IsSuccess)
            {
                Console.WriteLine($"STOCK_UNSTABLE     {sdk} {one.Name,-34} | {r1.IsSuccess} vs {r2.IsSuccess}");
                rows.Add([sdk, one.Name, "stock_unstable", "", desc]);
                continue;
            }
            foreach (var key in r1.Files.Where(p => r2.Files.GetValueOrDefault(p.Key) != p.Value).Select(p => Trees.MaskedName(p.Key)))
                unstable.Add(key);

            var status = "equal";
            var detail = "";
            if (r1.IsSuccess != (after.Code == 0))
            {
                status = "diff_exit";
                detail = $"engine exit={after.Code}, stock ok={r1.IsSuccess}";
            }
            else if (r1.IsSuccess)
            {
                // Если unstable расширился, заново читаем эталон с новым набором unstable (без запуска стока поверх дерева движка).
                var expected = r1.Files;
                if (r1.Files.Keys.Any(k => unstable.Contains(Trees.MaskedName(k)) && k != Trees.MaskedName(k)))
                    expected = refBuild.Build(unstable, env).Files;
                var actual = Trees.Read(root, unstable);
                var diffs = Trees.Differences(expected, actual);
                if (diffs.Count > 0)
                {
                    status = "diff_files";
                    detail = string.Join("; ", diffs.Take(6));
                }
                else if (one.CheckDiag)
                {
                    var dStock = EnvReference.Diagnostics(r1.Text);
                    var dOurs = EnvReference.Diagnostics(after.Text);
                    if (!dStock.SequenceEqual(dOurs, StringComparer.Ordinal))
                    {
                        status = "diff_diag";
                        detail = $"stock=[{string.Join(',', dStock)}] ours=[{string.Join(',', dOurs)}]";
                    }
                }
            }
            else if (one.CheckDiag)
            {
                var dStock = EnvReference.Diagnostics(r1.Text);
                var dOurs = EnvReference.Diagnostics(after.Text);
                if (!dStock.SequenceEqual(dOurs, StringComparer.Ordinal))
                {
                    status = "diff_diag";
                    detail = $"stock=[{string.Join(',', dStock)}] ours=[{string.Join(',', dOurs)}]";
                }
            }

            var tagMsg = status == "equal" ? "EQUAL" : $"DIFF({status})";
            Console.WriteLine($"{tagMsg,-18} {sdk} {one.Name,-34} | {lastLine} | {detail}");
            rows.Add([sdk, one.Name, status, lastLine, detail]);
            if (status == "equal")
                Host.Delete(work);
        }

        var file = Path.Combine(outDir, $"targeted-{sdk}{(tag is null ? "" : "-" + tag)}.tsv");
        Table.Write(file, ["sdk", "case", "status", "engine_work", "detail"], rows);
        Console.WriteLine($"wrote {file}");
    }

    private static List<Case> BuildCases(string sdk)
    {
        var otherTfm = sdk.StartsWith("11.", StringComparison.Ordinal) ? "net10.0;net11.0" : "net10.0;netstandard2.0";
        return
        [
            new("csproj-property", false, null, (root, _, _, _, _) =>
            {
                var p = Path.Combine(root, "App/App.csproj");
                File.WriteAllText(p, File.ReadAllText(p).Replace("<OutputType>Exe</OutputType>", "<OutputType>Exe</OutputType><AssemblyTitle>ChangedTitle</AssemblyTitle>"));
                return "App.csproj AssemblyTitle=ChangedTitle";
            }),
            new("props-below-add", false, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, "Core/Directory.Build.props"),
                    "<Project><Import Project=\"$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))\" /><PropertyGroup><Description>below-props</Description></PropertyGroup></Project>\n");
                return "added Core/Directory.Build.props";
            }),
            new("props-above-add", false, null, (_, parent, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(parent, "Directory.Build.props"),
                    "<Project><PropertyGroup><ZooAbove>from-above</ZooAbove></PropertyGroup></Project>\n");
                return "added parent/Directory.Build.props";
            }),
            new("props-above-same-len-mtime", false,
                (_, parent, _, _, _) =>
                {
                    File.WriteAllText(Path.Combine(parent, "Directory.Build.props"),
                        "<Project><PropertyGroup><ZooAbove>abv-0001</ZooAbove></PropertyGroup></Project>\n");
                    return "created parent/Directory.Build.props abv-0001";
                },
                (_, parent, _, _, _) =>
                {
                    var p = Path.Combine(parent, "Directory.Build.props");
                    var t = File.GetLastWriteTimeUtc(p);
                    File.WriteAllText(p, "<Project><PropertyGroup><ZooAbove>abv-0002</ZooAbove></PropertyGroup></Project>\n");
                    File.SetLastWriteTimeUtc(p, t);
                    return "parent/Directory.Build.props abv-0001 -> abv-0002 (same len & mtime)";
                }),
            new("editorconfig-root-error", true, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n");
                return ".editorconfig CS0168=error";
            }),
            new("editorconfig-root-none", true, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = none\n");
                return ".editorconfig CS0168=none";
            }),
            new("editorconfig-below-error", true, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, "Core/.editorconfig"), "[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n");
                return "Core/.editorconfig CS0168=error";
            }),
            new("editorconfig-above-error", true,
                (root, parent, _, _, _) =>
                {
                    File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = false\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = warning\n");
                    File.WriteAllText(Path.Combine(parent, ".editorconfig"), "[*.cs]\ndotnet_diagnostic.CS0219.severity = warning\n");
                    return "setup root=false and parent/.editorconfig CS0219=warning";
                },
                (_, parent, _, _, _) =>
                {
                    File.WriteAllText(Path.Combine(parent, ".editorconfig"), "[*.cs]\ndotnet_diagnostic.CS0219.severity = error\n");
                    return "parent/.editorconfig CS0219=error";
                }),
            new("editorconfig-above-same-mtime", true,
                (root, parent, _, _, _) =>
                {
                    File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = false\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = warning\n");
                    File.WriteAllText(Path.Combine(parent, ".editorconfig"), "[*.cs]\ndotnet_diagnostic.CS0219.severity = none   \n");
                    return "setup parent/.editorconfig CS0219=none";
                },
                (_, parent, _, _, _) =>
                {
                    var p = Path.Combine(parent, ".editorconfig");
                    var t = File.GetLastWriteTimeUtc(p);
                    File.WriteAllText(p, "[*.cs]\ndotnet_diagnostic.CS0219.severity = warning\n");
                    File.SetLastWriteTimeUtc(p, t);
                    return "parent/.editorconfig CS0219 none -> warning (same len & mtime)";
                }),
            new("global-json-rollforward", false, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""" + "\n");
                return "global.json rollForward=disable";
            }),
            new("resource-resx-edit", false, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, "Core/Strings.resx"), Zoo.Resx("Hello", "HelloChanged"));
                return "Core/Strings.resx edited";
            }),
            new("resource-fr-add", false, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, "Core/Strings.fr.resx"), Zoo.Resx("Hello", "Bonjour"));
                return "Core/Strings.fr.resx added";
            }),
            new("linked-internal-edit", false, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, "shared/SharedLinked.cs"),
                    "namespace Shared;\n\npublic static class SharedLinked\n{\n    public static string Value() => \"shared-0002\";\n}\n");
                return "shared/SharedLinked.cs edited";
            }),
            new("linked-external-edit", false, null, (_, _, outside, _, _) =>
            {
                File.WriteAllText(Path.Combine(outside, "OutsideLinked.cs"),
                    "namespace Outside;\n\npublic static class OutsideLinked\n{\n    public static string Value() => \"outside-0002\";\n}\n");
                return "outside/OutsideLinked.cs edited";
            }),
            new("linked-external-same-len-mtime", false, null, (_, _, outside, _, _) =>
            {
                var p = Path.Combine(outside, "OutsideLinked.cs");
                var t = File.GetLastWriteTimeUtc(p);
                File.WriteAllText(p, "namespace Outside;\n\npublic static class OutsideLinked\n{\n    public static string Value() => \"outside-0002\";\n}\n");
                File.SetLastWriteTimeUtc(p, t);
                return "outside/OutsideLinked.cs same len & mtime";
            }),
            new("linked-external-copied-same-mtime", false, null, (_, _, outside, _, _) =>
            {
                var p = Path.Combine(outside, "ext.txt");
                var t = File.GetLastWriteTimeUtc(p);
                File.WriteAllText(p, "ext-0002\n");
                File.SetLastWriteTimeUtc(p, t);
                return "outside/ext.txt same len & mtime";
            }),
            new("symlink-source-retarget", false, null, (root, _, _, _, _) =>
            {
                var link = Path.Combine(root, "Core/SymLink.cs");
                File.Delete(link);
                File.CreateSymbolicLink(link, "../shared/SymB.cs");
                return "Core/SymLink.cs -> ../shared/SymB.cs";
            }),
            new("symlink-target-edit", false, null, (root, _, _, _, _) =>
            {
                File.WriteAllText(Path.Combine(root, "shared/SymA.cs"),
                    "namespace Sym;\n\npublic static class SymTarget\n{\n    public static string Value() => \"symA-0002\";\n}\n");
                return "shared/SymA.cs edited";
            }),
            new("symlink-external-same-mtime", false, null, (_, _, outside, _, _) =>
            {
                var p = Path.Combine(outside, "symdata.txt");
                var t = File.GetLastWriteTimeUtc(p);
                File.WriteAllText(p, "symdata-0002\n");
                File.SetLastWriteTimeUtc(p, t);
                return "outside/symdata.txt same len & mtime";
            }),
            new("symlink-dir-content-same-mtime", false, null, (_, _, outside, _, _) =>
            {
                var p = Path.Combine(outside, "symdir_target/d.txt");
                var t = File.GetLastWriteTimeUtc(p);
                File.WriteAllText(p, "symdir-0002\n");
                File.SetLastWriteTimeUtc(p, t);
                return "outside/symdir_target/d.txt same len & mtime";
            }),
            new("touch-no-content-change", false, null, (root, _, _, _, _) =>
            {
                File.SetLastWriteTimeUtc(Path.Combine(root, "Core/Entity.cs"), DateTime.UtcNow.AddSeconds(5));
                return "touched Core/Entity.cs";
            }),
            new("internal-same-len-mtime", false, null, (root, _, _, _, _) =>
            {
                var p = Path.Combine(root, "Core/WordEnv.cs");
                var t = File.GetLastWriteTimeUtc(p);
                File.WriteAllText(p, File.ReadAllText(p).Replace("word-0001", "word-0002"));
                File.SetLastWriteTimeUtc(p, t);
                return "Core/WordEnv.cs same len & mtime";
            }),
            new("file-disappear-source", false, null, (root, _, _, _, _) =>
            {
                File.Delete(Path.Combine(root, "Core/Diag.cs"));
                return "deleted Core/Diag.cs";
            }),
            new("case-rename-source", false, null, (root, _, _, _, _) =>
            {
                var from = Path.Combine(root, "Core/CaseItem.cs");
                var tmp = Path.Combine(root, "Core/.tmp.cs");
                var to = Path.Combine(root, "Core/caseitem.cs");
                File.Move(from, tmp);
                File.Move(tmp, to);
                return "Core/CaseItem.cs -> Core/caseitem.cs";
            }),
            new("case-rename-data", false, null, (root, _, _, _, _) =>
            {
                var from = Path.Combine(root, "Data/case.json");
                var tmp = Path.Combine(root, "Data/.tmp.json");
                var to = Path.Combine(root, "Data/Case.json");
                File.Move(from, tmp);
                File.Move(tmp, to);
                return "Data/case.json -> Data/Case.json";
            }),
            new("git-checkout-and-back", false,
                (root, _, _, _, git) =>
                {
                    File.WriteAllText(Path.Combine(root, "Core/WordEnv.cs"), File.ReadAllText(Path.Combine(root, "Core/WordEnv.cs")).Replace("word-0001", "word-0002"));
                    git(["add", "Core/WordEnv.cs"]);
                    git(["commit", "-q", "-m", "alt"]);
                    return "built commit alt";
                },
                (_, _, _, _, git) =>
                {
                    git(["checkout", "-q", "HEAD~1"]);
                    return "git checkout HEAD~1";
                }),
            new("env-normal-change", false, null, (_, _, _, env, _) =>
            {
                env["ZOO_FLAG"] = "alt";
                return "ZOO_FLAG=alt";
            }),
            new("env-volatile-term-change", false,
                (_, _, _, env, _) =>
                {
                    env["TERM"] = "xterm";
                    return "TERM=xterm";
                },
                (_, _, _, env, _) =>
                {
                    env["TERM"] = "zoo-loud";
                    return "TERM=zoo-loud (volatile)";
                }),
            new("tfm-multi-toggle", false, null, (root, _, _, _, _) =>
            {
                var file = sdk.StartsWith("11.", StringComparison.Ordinal) ? "Core/Core.csproj" : "Data/Data.csproj";
                var p = Path.Combine(root, file);
                var text = File.ReadAllText(p);
                text = Regex.Replace(text, @"<TargetFrameworks?>[^<]*</TargetFrameworks?>", $"<TargetFrameworks>{otherTfm}</TargetFrameworks>");
                File.WriteAllText(p, text);
                return $"{file} -> {otherTfm}";
            }),
            new("package-version-up", false, null, (root, _, _, _, _) =>
            {
                var p = Path.Combine(root, "Directory.Packages.props");
                File.WriteAllText(p, File.ReadAllText(p).Replace("13.0.3", "13.0.4"));
                return "Newtonsoft.Json 13.0.3 -> 13.0.4";
            }),
            new("package-version-down", false, null, (root, _, _, _, _) =>
            {
                var p = Path.Combine(root, "Directory.Packages.props");
                File.WriteAllText(p, File.ReadAllText(p).Replace("13.0.3", "13.0.2"));
                return "Newtonsoft.Json 13.0.3 -> 13.0.2";
            }),
            new("package-version-up-then-down", false,
                (root, _, _, _, _) =>
                {
                    var p = Path.Combine(root, "Directory.Packages.props");
                    File.WriteAllText(p, File.ReadAllText(p).Replace("13.0.3", "13.0.4"));
                    return "Newtonsoft.Json 13.0.3 -> 13.0.4";
                },
                (root, _, _, _, _) =>
                {
                    var p = Path.Combine(root, "Directory.Packages.props");
                    File.WriteAllText(p, File.ReadAllText(p).Replace("13.0.4", "13.0.2"));
                    return "Newtonsoft.Json 13.0.4 -> 13.0.2";
                }),
        ];
    }
}

/// <summary>Длинные случайные серии расширенных правок в двух worktree сразу.</summary>
internal static class ExtendedSeries
{
    private sealed class Tree(string root, string parent, string outside, string sdk, int seed, bool skipKnown)
    {
        public string Root { get; } = root;
        public Random Random { get; } = new(seed);
        public ExtendedEdits Edits { get; } = new(root, parent, outside, sdk, new Random(seed * 31 + 7), skipKnown);
        public List<string> History { get; } = [];
        public int Built { get; set; }
        public int Quick { get; set; }
        public int Targets { get; set; }
        public int Refused { get; set; }
        public int Compared { get; set; }
        public int Interrupted { get; set; }
        public int StockUnstable { get; set; }
        public double Seconds { get; set; }

        public void Clean()
        {
            foreach (var folder in Directory.GetDirectories(Root, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetFileName(path) is "bin" or "obj" or "plugins" && Directory.Exists(path)))
            {
                if (Directory.Exists(folder))
                    Host.Delete(folder);
            }
        }
    }

    public static void StockCheck(string sdk, bool isHard)
    {
        var work = Host.At($"artifacts/proof/ext-stock-{sdk}-{(isHard ? "hard" : "plain")}");
        Host.Delete(work);
        var parent = Directory.CreateDirectory(Path.Combine(work, "p")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(work, "outside")).FullName;
        var root = Directory.CreateDirectory(Path.Combine(parent, "a")).FullName;
        Zoo.Create(root, sdk, isHard);
        ExtendedEdits.InstallFixtures(root, outside, sdk);
        Probe.Run("git", ["-C", root, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", "init", "-q"]).Require();
        Probe.Run("git", ["-C", root, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", "add", "-A"]).Require();
        Probe.Run("git", ["-C", root, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "base"]).Require();
        var r = new EnvReference(root, Zoo.Solution);
        var none = new HashSet<string>();
        var (a, b) = (r.Build(none), r.Build(none));
        if (!a.IsSuccess || !b.IsSuccess)
            throw new Refusal($"stock build failed:\n{a.Text}\n---\n{b.Text}");
        var unstable = a.Files.Where(p => b.Files.GetValueOrDefault(p.Key) != p.Value).Select(p => Trees.MaskedName(p.Key)).Distinct().Order().ToArray();
        Console.WriteLine($"stock-check {sdk} hard={isHard}: OK ({a.Files.Count} files, unstable={unstable.Length}: {string.Join(", ", unstable)})");
        Host.Delete(work);
    }

    public static void Run(string[] sdks, int seeds, int steps, int each, int parallel, bool isHard, bool skipKnown, string? tag)
    {
        var rows = new List<object[]>();
        var problems = new List<string>();
        var jobs = sdks.SelectMany(_ => Enumerable.Range(1, seeds), (sdk, seed) => (sdk, seed)).ToArray();

        Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, parallel) }, one =>
        {
            var (found, problem) = Collect(one.sdk, one.seed, steps, each, isHard || one.seed % 2 == 0, skipKnown);
            lock (rows)
            {
                rows.AddRange(found);
                if (problem is not null)
                    problems.Add($"{one.sdk}, seed {one.seed}:\n{problem}");
            }
        });

        var outDir = Host.At("engine/study/faults-edits");
        Directory.CreateDirectory(outDir);
        var file = Path.Combine(outDir, $"series{(tag is null ? "" : "-" + tag)}.tsv");
        Table.Write(file,
            ["sdk", "kind", "seed", "worktree", "builds", "without_targets", "with_targets", "refused", "compared", "interrupted", "wrong"],
            rows.OrderBy(r => (string)r[0], StringComparer.Ordinal).ThenBy(r => (int)r[2]).ThenBy(r => (string)r[3], StringComparer.Ordinal));
        Console.WriteLine($"wrote {file} ({problems.Count} failing series)");
        if (problems.Count > 0)
        {
            var summary = Path.Combine(outDir, $"series{(tag is null ? "" : "-" + tag)}-failures.txt");
            File.WriteAllText(summary, string.Join("\n\n================================\n\n", problems));
            Console.WriteLine($"wrote {summary}");
        }
    }

    private static readonly Lock s_swap = new();

    private static T Alone<T>(bool isAlone, Func<T> work)
    {
        if (!isAlone)
            return work();
        lock (s_swap)
            return work();
    }

    private static (List<object[]> Rows, string? Problem) Collect(string sdk, int seed, int steps, int each, bool isHard, bool skipKnown)
    {
        var name = $"ext-{(isHard ? "hard" : "plain")}-{sdk}-{seed}";
        var work = Host.At($"artifacts/proof/{name}");
        Host.Delete(work);
        var pa = Directory.CreateDirectory(Path.Combine(work, "pa")).FullName;
        var pb = Directory.CreateDirectory(Path.Combine(work, "pb")).FullName;
        var outA = Directory.CreateDirectory(Path.Combine(work, "out-a")).FullName;
        var outB = Directory.CreateDirectory(Path.Combine(work, "out-b")).FullName;
        var main = Directory.CreateDirectory(Path.Combine(pa, "a")).FullName;
        Zoo.Create(main, sdk, isHard);
        ExtendedEdits.InstallFixtures(main, outA, sdk);
        void Git(params string[] arguments) => Probe.Run("git", ["-C", main, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", .. arguments]).Require();
        Git("init", "-q", "--separate-git-dir", Path.Combine(work, "git"));
        Git("add", "-A");
        Git("commit", "-q", "-m", "zoo-ext");
        var second = Path.Combine(pb, "b");
        Git("worktree", "add", "-q", "--detach", second);
        // Копируем внешние файлы для worktree b (так как путь в Core.csproj относительный ../..).
        Host.Copy(outA, outB);

        // Вторая копия outside: относительный путь из pb/b/Core к outA был ../../out-a, поэтому создаём out-b.
        // Важно: Core.csproj в main содержит относительный путь к outA, поэтому в b правим его на outB.
        var bCore = Path.Combine(second, "Core", "Core.csproj");
        File.WriteAllText(bCore, File.ReadAllText(bCore).Replace("out-a", "out-b"));
        var bSymData = Path.Combine(second, "Data", "symdata.txt");
        if (File.Exists(bSymData) || new FileInfo(bSymData).LinkTarget is not null)
        {
            File.Delete(bSymData);
            File.CreateSymbolicLink(bSymData, Path.Combine(outB, "symdata.txt"));
        }
        var bSymDir = Path.Combine(second, "Data", "symdir");
        if (Directory.Exists(bSymDir) || new DirectoryInfo(bSymDir).LinkTarget is not null)
        {
            Host.Delete(bSymDir);
            Directory.CreateSymbolicLink(bSymDir, Path.Combine(outB, "symdir_target"));
        }
        Probe.Run("git", ["-C", second, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", "add", "Core/Core.csproj", "Data/symdata.txt", "Data/symdir"]).Require();
        Probe.Run("git", ["-C", second, "-c", "user.name=proof", "-c", "user.email=proof@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "zoo-ext-b"]).Require();

        var reference = new EnvReference(main, Zoo.Solution);
        var none = new HashSet<string>();
        var (first, again) = (reference.Build(none), reference.Build(none));
        if (!first.IsSuccess || !again.IsSuccess)
            throw new Refusal($"stock build failed for {name}:\n{first.Text}");
        var unstable = first.Files.Where(p => again.Files.GetValueOrDefault(p.Key) != p.Value).Select(p => Trees.MaskedName(p.Key)).ToHashSet(StringComparer.Ordinal);

        Tree[] trees = [new(main, pa, outA, sdk, seed, skipKnown), new(second, pb, outB, sdk, seed + 1000, skipKnown)];
        foreach (var t in trees)
            t.Edits.RecordInitialCommit();

        using var engine = new EnvEngine(Path.Combine(work, "home"));
        var problems = new ConcurrentBag<string>();
        using var started = new ManualResetEventSlim();

        Parallel.ForEach(trees, tree =>
        {
            for (var step = 0; step <= steps && problems.IsEmpty; step++)
            {
                if (step == 0 && tree != trees[0])
                {
                    started.Wait();
                    for (var left = tree.Random.Next(3); left > 0; left--)
                        tree.History.Add($"{step}: {tree.Edits.Next()}");
                }
                if (step > 0)
                {
                    for (var left = tree.Random.Next(5) == 0 ? 3 : 1; left > 0; left--)
                        tree.History.Add($"{step}: {tree.Edits.Next()}");
                }
                var isNew = step == 0 || tree.Random.Next(10) == 0;
                if (step > 0 && isNew)
                {
                    tree.Clean();
                    tree.History.Add($"{step}: a new worktree");
                }
                if (tree.Random.Next(6) == 0)
                {
                    tree.Interrupted++;
                    tree.History.Add($"{step}: {engine.Interrupt(Path.Combine(tree.Root, Zoo.Solution), tree.Random, tree.Edits.Env)}");
                    if (tree.Random.Next(2) == 0)
                        tree.History.Add($"{step}: {tree.Edits.Next()}");
                }
                if (Check(engine, tree, unstable, compare: step % each == 0, isNew) is { } problem)
                    problems.Add($"{tree.Root}\n{problem}\nhistory:\n  {string.Join("\n  ", tree.History)}");
                if (tree == trees[0])
                    started.Set();
            }
        });

        File.WriteAllLines(Path.Combine(work, "history.txt"), trees.SelectMany(t => t.History.Prepend(t.Root)));
        foreach (var t in trees)
            Console.WriteLine($"{name}/{Path.GetFileName(t.Root)}: builds={t.Built} quick={t.Quick} targets={t.Targets} refused={t.Refused} compared={t.Compared} killed={t.Interrupted} {t.Seconds / Math.Max(1, t.Built):0.00}s/b");
        Console.WriteLine($"{name}: {engine.Kind()}");

        var problemText = problems.IsEmpty ? null : string.Join("\n\n", problems);
        if (problemText is not null)
            File.WriteAllText(Path.Combine(work, "problem.txt"), problemText);

        var rows = trees.Select(t => new object[]
        {
            sdk, isHard ? "hard" : "plain", seed, Path.GetFileName(t.Root),
            t.Built, t.Quick, t.Targets, t.Refused, t.Compared, t.Interrupted, problemText is null ? 0 : 1
        }).ToList();

        if (problemText is null)
        {
            foreach (var folder in new[] { "home", "pa", "pb", "out-a", "out-b", "git" })
                Host.Delete(Path.Combine(work, folder));
        }
        return (rows, problemText);
    }

    private static string? Check(EnvEngine engine, Tree tree, HashSet<string> unstable, bool compare, bool isNew)
    {
        var target = Path.Combine(tree.Root, Zoo.Solution);
        var answer = Alone(isNew, () => engine.Build(target, tree.Edits.Env));
        var lastLine = answer.Text.TrimEnd().Split('\n')[^1];
        tree.History.Add($"   -> [{answer.Code}] {lastLine}");
        tree.Built++;
        tree.Seconds += answer.Seconds;
        if (answer.Text.Contains("the engine did not build this", StringComparison.Ordinal))
        {
            tree.Refused++;
            return $"refused:\n{answer.Text}";
        }
        if (answer.Text.Contains("ran the targets", StringComparison.Ordinal))
            tree.Targets++;
        else
            tree.Quick++;
        if (!compare)
            return null;

        var (isSuccess, text, files) = Alone(true, () => new EnvReference(tree.Root, Zoo.Solution).Build(unstable, tree.Edits.Env));
        tree.Compared++;
        if (isSuccess != (answer.Code == 0))
        {
            // Перепроверяем двумя стоковыми сборками перед фиксацией разницы.
            var (isSuccess2, text2, _) = Alone(true, () => new EnvReference(tree.Root, Zoo.Solution).Build(unstable, tree.Edits.Env));
            if (isSuccess != isSuccess2)
            {
                tree.StockUnstable++;
                return null;
            }
            return $"exit mismatch: engine {(answer.Code == 0 ? "ok" : "fail")} ({answer.Code}), stock {(isSuccess ? "ok" : "fail")}\n{answer.Text}\n---\n{text}\n---\n{text2}";
        }
        if (!isSuccess)
            return null;

        var differences = Trees.Differences(files, Trees.Read(tree.Root, unstable));
        if (differences.Count == 0)
            return null;

        // Перепроверяем второй стоковой сборкой, чтобы не принять нестабильность стока за ошибку движка.
        var (ok2, _, files2) = Alone(true, () => new EnvReference(tree.Root, Zoo.Solution).Build(unstable, tree.Edits.Env));
        if (!ok2)
            return null;
        var stockDiffs = Trees.Differences(files, files2);
        if (stockDiffs.Count > 0)
        {
            foreach (var d in stockDiffs)
            {
                var p = d.Split(' ', 2)[^1].Split(':')[0];
                lock (unstable)
                    unstable.Add(Trees.MaskedName(p));
            }
            tree.StockUnstable++;
            var recheck = Trees.Differences(Trees.Without(files, unstable, p => Trees.Text(Path.Combine(tree.Root, p)) ?? ""), Trees.Read(tree.Root, unstable));
            if (recheck.Count == 0)
                return null;
            differences = recheck;
        }
        return $"differs from clean stock:\n  {string.Join("\n  ", differences.Take(40))}";
    }
}
