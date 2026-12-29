#!/usr/bin/env dotnet
// Минимальное воспроизведение: перенацеливание симлинка на файл с тем же размером, mtime и ctime (другим inode).
//   dotnet run --file engine/study/faults-edits/01-symlink-retarget-inode/repro.cs -- [--sdk 11.0.100]
#:include ../../../../scripts/lib/Options.cs
#:include ../../../../scripts/lib/Probe.cs

using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "[--sdk 11.0.100]", ["--sdk"]);
    var sdk = options["--sdk"] ?? "11.0.100";
    var tfm = $"net{sdk.Split('.')[0]}.0";
    var sfah = Host.At("artifacts/dist/bin/sfah" + Host.Exe);
    var work = Host.At($"artifacts/proof/repro-01-{sdk}");
    Host.Delete(work);
    var root = Directory.CreateDirectory(Path.Combine(work, "repo")).FullName;
    var home = Path.Combine(work, "home");
    var shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
    (string Name, string? Value)[] env = [("SFAH_HOME", home), ("MSBUILDDISABLENODEREUSE", null), ("NuGetAudit", "false")];

    File.WriteAllText(Path.Combine(root, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""" + "\n");
    File.WriteAllText(Path.Combine(root, "Core.csproj"), $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup><ItemGroup><Compile Remove="shared/**/*.cs" /></ItemGroup></Project>""" + "\n");
    // Создаём два файла одной длины подряд, чтобы mtime и ctime совпали в пределах одного тика ФС.
    File.WriteAllText(Path.Combine(shared, "SymA.cs"), "public static class SymTarget { public static string Value() => \"symA-0001\"; }\n");
    File.WriteAllText(Path.Combine(shared, "SymB.cs"), "public static class SymTarget { public static string Value() => \"symB-0001\"; }\n");
    var link = Path.Combine(root, "SymLink.cs");
    File.CreateSymbolicLink(link, "shared/SymA.cs");

    void Git(params string[] a) => Probe.Run("git", ["-C", root, "-c", "user.name=r", "-c", "user.email=r@localhost", "-c", "commit.gpgsign=false", .. a]).Require();
    Git("init", "-q");
    Git("add", "-A");
    Git("commit", "-q", "-m", "base");

    try
    {
        var proj = Path.Combine(root, "Core.csproj");
        Console.WriteLine(Probe.Run(sfah, ["build", proj], root, env).Require().TrimEnd().Split('\n')[^1]);

        File.Delete(link);
        File.CreateSymbolicLink(link, "shared/SymB.cs");
        Thread.Sleep(150);

        var ours = Probe.Run(sfah, ["build", proj], root, env).Require();
        var oursLine = ours.TrimEnd().Split('\n')[^1];
        var dll = Path.Combine(root, "bin", "Debug", tfm, "Core.dll");
        var oursBytes = File.ReadAllBytes(dll);
        bool Has(byte[] data, string s) => data.AsSpan().IndexOf(Encoding.Unicode.GetBytes(s)) >= 0;
        var oursState = $"symA={Has(oursBytes, "symA-0001")} symB={Has(oursBytes, "symB-0001")}";

        // Две чистые стоковые сборки.
        string StockCheck(string label)
        {
            var copy = Path.Combine(work, label);
            Host.Copy(root, copy, "bin", "obj");
            Probe.Run("dotnet", ["build", Path.Combine(copy, "Core.csproj"), "-nologo", "-nodeReuse:false", "-v", "q"], copy, [("NuGetAudit", "false"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")]).Require();
            var b = File.ReadAllBytes(Path.Combine(copy, "bin", "Debug", tfm, "Core.dll"));
            return $"symA={Has(b, "symA-0001")} symB={Has(b, "symB-0001")}";
        }
        var stock1 = StockCheck("stock1");
        var stock2 = StockCheck("stock2");

        Console.WriteLine($"ours:   {oursState} | {oursLine}");
        Console.WriteLine($"stock1: {stock1}");
        Console.WriteLine($"stock2: {stock2}");
        if (stock1 != stock2)
            throw new Refusal("stock builds disagreed");
        if (oursState == stock1)
            throw new Refusal("bug did not reproduce (check that SymA.cs and SymB.cs share mtime/ctime)");
        Console.WriteLine("REPRODUCED");
    }
    finally
    {
        Probe.Run(sfah, ["stop"], root, env);
        Host.Delete(work);
    }
});
