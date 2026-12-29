#!/usr/bin/env dotnet
// Дополнительные нацеленные проверки, не вошедшие в ExtendedProof.cs:
//   dotnet run --file engine/proof/ExtraProbes.cs -- [--sdk 11.0.100]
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

using System.Text;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "[--sdk 11.0.100]", ["--sdk"]);
    var sdk = options["--sdk"] ?? "11.0.100";
    var tfm = $"net{sdk.Split('.')[0]}.0";
    var sfah = Host.At("artifacts/dist/bin/sfah" + Host.Exe);
    var outDir = Host.At("engine/study/faults-edits");
    Directory.CreateDirectory(outDir);
    var rows = new List<object[]>();

    void RunProbe(string name, Action<string, string, (string Name, string? Value)[], Action<string, string, string>> body)
    {
        var work = Host.At($"artifacts/proof/extra-{sdk}-{name}");
        Host.Delete(work);
        var home = Path.Combine(work, "home");
        (string Name, string? Value)[] baseEnv =
        [
            ("SFAH_HOME", home),
            ("MSBUILDDISABLENODEREUSE", null),
            ("EnableWindowsTargeting", "true"),
            ("NuGetAudit", "false"),
            ("NUGET_HTTP_CACHE_PATH", Host.At("artifacts/proof/http-cache")),
        ];
        void Record(string status, string workLine, string detail)
        {
            Console.WriteLine($"{status,-18} {sdk} {name,-36} | {workLine} | {detail}");
            rows.Add([sdk, name, status, workLine, detail]);
        }
        try
        {
            body(work, home, baseEnv, Record);
        }
        catch (Exception e)
        {
            Record("error", "", e.Message);
        }
        finally
        {
            Probe.Run(sfah, ["stop"], work, baseEnv, seconds: 60);
            Host.Delete(work);
        }
    }

    static bool Has16(string path, string s) => File.Exists(path) && File.ReadAllBytes(path).AsSpan().IndexOf(Encoding.Unicode.GetBytes(s)) >= 0;
    static void Git(string root, params string[] a) => Probe.Run("git", ["-C", root, "-c", "user.name=p", "-c", "user.email=p@localhost", "-c", "commit.gpgsign=false", .. a]).Require();
    static string StockBuild(string root, string target, IEnumerable<(string Name, string? Value)>? extra = null)
    {
        IEnumerable<(string Name, string? Value)> env =
        [
            ("MSBUILDDISABLENODEREUSE", "1"),
            ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"),
            ("NuGetAudit", "false"),
            ("NUGET_HTTP_CACHE_PATH", Host.At("artifacts/proof/http-cache")),
            .. extra ?? [],
        ];
        return Probe.Run("dotnet", ["build", target, "-nologo", "-nodeReuse:false", "-v", "m"], root, env, seconds: 300).Text;
    }
    static Answer StockAnswer(string root, string target, IEnumerable<(string Name, string? Value)>? extra = null)
    {
        IEnumerable<(string Name, string? Value)> env =
        [
            ("MSBUILDDISABLENODEREUSE", "1"),
            ("DOTNET_CLI_USE_MSBUILD_SERVER", "0"),
            ("NuGetAudit", "false"),
            ("NUGET_HTTP_CACHE_PATH", Host.At("artifacts/proof/http-cache")),
            .. extra ?? [],
        ];
        return Probe.Run("dotnet", ["build", target, "-nologo", "-nodeReuse:false", "-v", "m"], root, env, seconds: 300);
    }
    static string LastLine(string s) => s.TrimEnd().Split('\n')[^1];
    static string Diags(string text) => string.Join(",", Regex.Matches(text, @"(warning|error)\s+(CS\d{4})").Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}").Distinct().Order(StringComparer.Ordinal));

    void MakeSimple(string root, string projectTfm, bool writeGlobal = true)
    {
        Directory.CreateDirectory(root);
        if (writeGlobal)
            File.WriteAllText(Path.Combine(root, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""" + "\n");
        File.WriteAllText(Path.Combine(root, "App.csproj"), $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>{projectTfm}</TargetFramework></PropertyGroup></Project>""" + "\n");
        File.WriteAllText(Path.Combine(root, "Code.cs"), "public static class Code { public static int Run() { int unused; return 1; } }\n");
        Git(root, "init", "-q");
        Git(root, "add", "-A");
        Git(root, "commit", "-q", "-m", "base");
    }

    // 1. Directory.Build.props над репозиторием БЕЗ собственного root Directory.Build.props.
    RunProbe("props-above-no-root-props", (work, _, env, record) =>
    {
        var p = Directory.CreateDirectory(Path.Combine(work, "p")).FullName;
        var root = Path.Combine(p, "repo");
        MakeSimple(root, tfm);
        File.WriteAllText(Path.Combine(root, "Code.cs"), "public static class Code { public static string V =>\n#if ABOVE_ON\n\"yes\";\n#else\n\"no\";\n#endif\n}\n");
        var proj = Path.Combine(root, "App.csproj");
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        File.WriteAllText(Path.Combine(p, "Directory.Build.props"), "<Project><PropertyGroup><DefineConstants>$(DefineConstants);ABOVE_ON</DefineConstants></PropertyGroup></Project>\n");
        var ours = Probe.Run(sfah, ["build", proj], root, env).Require();
        var dll = Path.Combine(root, "bin", "Debug", tfm, "App.dll");
        var oYes = Has16(dll, "yes");
        var oNo = Has16(dll, "no");
        var s1p = Directory.CreateDirectory(Path.Combine(work, "s1")).FullName;
        var s1r = Path.Combine(s1p, "repo");
        Host.Copy(root, s1r, "bin", "obj");
        File.Copy(Path.Combine(p, "Directory.Build.props"), Path.Combine(s1p, "Directory.Build.props"));
        StockBuild(s1r, Path.Combine(s1r, "App.csproj"));
        var sYes = Has16(Path.Combine(s1r, "bin", "Debug", tfm, "App.dll"), "yes");
        record(oYes == sYes && !oNo ? "equal" : "diff_files", LastLine(ours), $"ours yes={oYes} no={oNo}, stock yes={sYes}");
    });

    // 2. .editorconfig появляется впервые после чистой сборки без .editorconfig.
    RunProbe("editorconfig-add-after-clean", (work, _, env, record) =>
    {
        var root = Path.Combine(work, "repo");
        MakeSimple(root, tfm);
        var proj = Path.Combine(root, "App.csproj");
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = true\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = error\n");
        var ours = Probe.Run(sfah, ["build", proj], root, env);
        var s1r = Path.Combine(work, "s1");
        Host.Copy(root, s1r, "bin", "obj");
        var stock = StockAnswer(s1r, Path.Combine(s1r, "App.csproj"));
        var ok = (ours.Code == 0) == (stock.Code == 0) && Diags(ours.Text) == Diags(stock.Text);
        record(ok ? "equal" : "diff_diag", LastLine(ours.Text), $"ours exit={ours.Code} [{Diags(ours.Text)}], stock exit={stock.Code} [{Diags(stock.Text)}]");
    });

    // 3. Directory.Build.rsp: добавление, правка и удаление.
    RunProbe("directory-build-rsp-edit", (work, _, env, record) =>
    {
        var root = Path.Combine(work, "repo");
        MakeSimple(root, tfm);
        File.WriteAllText(Path.Combine(root, "Code.cs"), "public static class Code { public static string V =>\n#if RSP_ON\n\"rsp-on\";\n#else\n\"rsp-off\";\n#endif\n}\n");
        var proj = Path.Combine(root, "App.csproj");
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        File.WriteAllText(Path.Combine(root, "Directory.Build.rsp"), "-p:DefineConstants=RSP_ON\n");
        var ours1 = Probe.Run(sfah, ["build", proj], root, env).Require();
        var dll = Path.Combine(root, "bin", "Debug", tfm, "App.dll");
        var onOk = Has16(dll, "rsp-on") && !Has16(dll, "rsp-off");
        Thread.Sleep(150);
        File.Delete(Path.Combine(root, "Directory.Build.rsp"));
        var ours2 = Probe.Run(sfah, ["build", proj], root, env).Require();
        var offOk = Has16(dll, "rsp-off") && !Has16(dll, "rsp-on");
        record(onOk && offOk ? "equal" : "diff_files", LastLine(ours2), $"onOk={onOk} offOk={offOk}");
    });

    // 4. Переменная AI_AGENT и префикс CLAUDE_ (обе в EnvironmentKey.Volatile / Sessions).
    foreach (var (varName, v1, v2) in new[] { ("AI_AGENT", "agent-a", "agent-b"), ("CLAUDE_MODE", "mode-a", "mode-b") })
    {
        RunProbe($"env-volatile-{varName.ToLowerInvariant()}", (work, _, env, record) =>
        {
            var root = Path.Combine(work, "repo");
            MakeSimple(root, tfm);
            File.WriteAllText(Path.Combine(root, "Directory.Build.props"),
                $"<Project><PropertyGroup><DefineConstants Condition=\"'$({varName})' == '{v2}'\">$(DefineConstants);HIT</DefineConstants></PropertyGroup></Project>\n");
            File.WriteAllText(Path.Combine(root, "Code.cs"), "public static class Code { public static string V =>\n#if HIT\n\"val-hit\";\n#else\n\"val-miss\";\n#endif\n}\n");
            var proj = Path.Combine(root, "App.csproj");
            Probe.Run(sfah, ["build", proj], root, [.. env, (varName, v1)]).Require();
            Thread.Sleep(150);
            var ours = Probe.Run(sfah, ["build", proj], root, [.. env, (varName, v2)]).Require();
            var dll = Path.Combine(root, "bin", "Debug", tfm, "App.dll");
            var hit = Has16(dll, "val-hit");
            var miss = Has16(dll, "val-miss");
            record(hit && !miss ? "equal" : "diff_files", LastLine(ours), $"{varName} {v1}->{v2}: ours hit={hit} miss={miss}, stock expects hit=True miss=False");
        });
    }

    // 5. global.json смена версии SDK (11.0.100 -> 10.0.404 -> 11.0.100) для проекта под net10.0.
    if (sdk == "11.0.100")
    {
        RunProbe("global-json-sdk-switch", (work, _, env, record) =>
        {
            var root = Path.Combine(work, "repo");
            MakeSimple(root, "net10.0");
            var proj = Path.Combine(root, "App.csproj");
            var a1 = Probe.Run(sfah, ["build", proj], root, env).Require();
            var dll = Path.Combine(root, "bin", "Debug", "net10.0", "App.dll");
            var h1 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dll)));
            Thread.Sleep(150);
            File.WriteAllText(Path.Combine(root, "global.json"), """{ "sdk": { "version": "10.0.404", "rollForward": "disable" } }""" + "\n");
            var a2 = Probe.Run(sfah, ["build", proj], root, env).Require();
            var h2 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(dll)));
            var s1 = Path.Combine(work, "s1");
            Host.Copy(root, s1, "bin", "obj");
            StockBuild(s1, Path.Combine(s1, "App.csproj"));
            var hs = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(s1, "bin", "Debug", "net10.0", "App.dll"))));
            record(h2 == hs ? "equal" : "diff_files", LastLine(a2), $"after switch to 10.0.404: h1={h1[..8]} h2={h2[..8]} stock={hs[..8]}");
        });
    }

    // 6. Переключение ветки на том же коммите, когда цель читает git rev-parse --abbrev-ref HEAD.
    RunProbe("git-branch-same-commit", (work, _, env, record) =>
    {
        var root = Path.Combine(work, "repo");
        MakeSimple(root, tfm);
        File.WriteAllText(Path.Combine(root, "App.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup>
              <Target Name="StampBranch" AfterTargets="Build">
                <Exec Command="git rev-parse --abbrev-ref HEAD > $(OutDir)branch.txt" />
              </Target>
            </Project>
            """);
        Git(root, "add", "-A");
        Git(root, "commit", "-q", "-m", "branch-stamp");
        Git(root, "checkout", "-q", "-B", "branch-alpha");
        var proj = Path.Combine(root, "App.csproj");
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        Git(root, "checkout", "-q", "-B", "branch-beta");
        var ours = Probe.Run(sfah, ["build", proj], root, env).Require();
        var val = File.ReadAllText(Path.Combine(root, "bin", "Debug", tfm, "branch.txt")).Trim();
        record(val == "branch-beta" ? "equal" : "diff_files", LastLine(ours), $"ours branch.txt={val}, expected=branch-beta");
    });

    // 7. Внешний связанный файл исчезает.
    RunProbe("external-linked-delete", (work, _, env, record) =>
    {
        var root = Path.Combine(work, "repo");
        var outside = Directory.CreateDirectory(Path.Combine(work, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "Ext.cs"), "public static class Ext { public static int X => 1; }\n");
        MakeSimple(root, tfm);
        File.WriteAllText(Path.Combine(root, "App.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup>
              <ItemGroup><Compile Include="../outside/Ext.cs" Link="Ext.cs" /></ItemGroup>
            </Project>
            """);
        var proj = Path.Combine(root, "App.csproj");
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        File.Delete(Path.Combine(outside, "Ext.cs"));
        var ours = Probe.Run(sfah, ["build", proj], root, env);
        var s1 = Path.Combine(work, "s1");
        Host.Copy(root, s1, "bin", "obj");
        var stock = StockAnswer(s1, Path.Combine(s1, "App.csproj"));
        record((ours.Code == 0) == (stock.Code == 0) ? "equal" : "diff_exit", LastLine(ours.Text), $"ours exit={ours.Code}, stock exit={stock.Code}");
    });

    // 8. Два worktree собираются одновременно с пустого состояния.
    RunProbe("two-worktrees-simultaneous", (work, _, env, record) =>
    {
        var a = Path.Combine(work, "a");
        var b = Path.Combine(work, "b");
        MakeSimple(a, tfm);
        Git(a, "worktree", "add", "-q", "--detach", b);
        Answer? aa = null, ab = null;
        Parallel.Invoke(
            () => aa = Probe.Run(sfah, ["build", Path.Combine(a, "App.csproj")], a, env),
            () => ab = Probe.Run(sfah, ["build", Path.Combine(b, "App.csproj")], b, env));
        var ok = aa!.Code == 0 && ab!.Code == 0;
        var s1 = Path.Combine(work, "s1");
        Host.Copy(a, s1, "bin", "obj");
        StockBuild(s1, Path.Combine(s1, "App.csproj"));
        var s2 = Path.Combine(work, "s2");
        Host.Copy(b, s2, "bin", "obj");
        StockBuild(s2, Path.Combine(s2, "App.csproj"));
        var eqA = File.ReadAllBytes(Path.Combine(a, "bin", "Debug", tfm, "App.dll")).SequenceEqual(File.ReadAllBytes(Path.Combine(s1, "bin", "Debug", tfm, "App.dll")));
        var eqB = File.ReadAllBytes(Path.Combine(b, "bin", "Debug", tfm, "App.dll")).SequenceEqual(File.ReadAllBytes(Path.Combine(s2, "bin", "Debug", tfm, "App.dll")));
        record(ok && eqA && eqB ? "equal" : "diff_files", $"{LastLine(aa.Text)} || {LastLine(ab.Text)}", $"ok={ok} eqA={eqA} eqB={eqB}");
    });

    // 9. Смена TargetFramework туда и обратно (на SDK 11: net11.0 -> net10.0 -> net11.0).
    if (sdk == "11.0.100")
    {
        RunProbe("tfm-switch-and-back", (work, _, env, record) =>
        {
            var root = Path.Combine(work, "repo");
            MakeSimple(root, "net11.0");
            var proj = Path.Combine(root, "App.csproj");
            Probe.Run(sfah, ["build", proj], root, env).Require();
            Thread.Sleep(150);
            File.WriteAllText(proj, File.ReadAllText(proj).Replace("net11.0", "net10.0"));
            var a2 = Probe.Run(sfah, ["build", proj], root, env).Require();
            var s1 = Path.Combine(work, "s1");
            Host.Copy(root, s1, "bin", "obj");
            StockBuild(s1, Path.Combine(s1, "App.csproj"));
            var hOurs = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(root, "bin", "Debug", "net10.0", "App.dll"))));
            var hStock = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(s1, "bin", "Debug", "net10.0", "App.dll"))));
            var stale11 = Directory.Exists(Path.Combine(root, "bin", "Debug", "net11.0"));
            record(hOurs == hStock && !stale11 ? "equal" : "diff_files", LastLine(a2), $"dllMatch={hOurs == hStock} staleNet11Dir={stale11}");
        });
    }

    // 10. Добавление и последующее удаление satellite .resx.
    RunProbe("resource-fr-add-then-delete", (work, _, env, record) =>
    {
        var root = Path.Combine(work, "repo");
        MakeSimple(root, tfm);
        static string Resx(string val) =>
            "<root><resheader name=\"resmimetype\"><value>text/microsoft-resx</value></resheader><resheader name=\"version\"><value>2.0</value></resheader>"
            + "<resheader name=\"reader\"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader>"
            + "<resheader name=\"writer\"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader>"
            + $"<data name=\"Hello\" xml:space=\"preserve\"><value>{val}</value></data></root>\n";
        File.WriteAllText(Path.Combine(root, "Strings.resx"), Resx("Hello"));
        var proj = Path.Combine(root, "App.csproj");
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        File.WriteAllText(Path.Combine(root, "Strings.fr.resx"), Resx("Bonjour"));
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        File.Delete(Path.Combine(root, "Strings.fr.resx"));
        var a3 = Probe.Run(sfah, ["build", proj], root, env).Require();
        var leftover = File.Exists(Path.Combine(root, "bin", "Debug", tfm, "fr", "App.resources.dll"));
        record(!leftover ? "equal" : "diff_files", LastLine(a3), $"leftover fr/App.resources.dll={leftover}");
    });

    // 11. Убийство сборки в середине (client / worker / host) и пересборка с правкой.
    RunProbe("kill-mid-build-and-rebuild", (work, home, env, record) =>
    {
        var root = Path.Combine(work, "repo");
        MakeSimple(root, tfm);
        File.WriteAllText(Path.Combine(root, "App.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup>
              <Target Name="Slow" AfterTargets="CoreCompile">
                <Exec Command="sleep 2" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(root, "Code.cs"), "public static class Code { public static string V => \"kill-0001\"; }\n");
        var proj = Path.Combine(root, "App.csproj");
        Probe.Run(sfah, ["build", proj], root, env).Require();
        Thread.Sleep(150);
        File.WriteAllText(Path.Combine(root, "Code.cs"), "public static class Code { public static string V => \"kill-0002\"; }\n");
        var engine = new EnvEngine(home);
        var rng = new Random(42);
        var killed = engine.Interrupt(proj, rng);
        var after = Probe.Run(sfah, ["build", proj], root, env).Require();
        var dll = Path.Combine(root, "bin", "Debug", tfm, "App.dll");
        var ok = Has16(dll, "kill-0002") && !Has16(dll, "kill-0001");
        record(ok ? "equal" : "diff_files", LastLine(after), $"{killed}; has0002={Has16(dll, "kill-0002")}");
    });

    var file = Path.Combine(outDir, $"extra-{sdk}.tsv");
    Table.Write(file, ["sdk", "case", "status", "engine_work", "detail"], rows);
    Console.WriteLine($"wrote {file}");
});

// Небольшая копия EnvEngine.Interrupt, чтобы не тянуть весь ExtendedProof.cs.
internal sealed class EnvEngine(string home)
{
    public string Interrupt(string target, Random random)
    {
        var sfah = Host.At("artifacts/dist/bin/sfah" + Host.Exe);
        var start = new System.Diagnostics.ProcessStartInfo(sfah, ["build", target])
        {
            WorkingDirectory = Path.GetDirectoryName(target)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment["SFAH_HOME"] = home;
        start.Environment["NuGetAudit"] = "false";
        using var client = System.Diagnostics.Process.Start(start)!;
        _ = client.StandardOutput.ReadToEndAsync();
        _ = client.StandardError.ReadToEndAsync();
        var pause = random.Next(100, 1200);
        if (client.WaitForExit(pause))
            return $"finished before kill ({pause} ms)";
        client.Kill();
        client.WaitForExit();
        return $"killed client after {pause} ms";
    }
}
