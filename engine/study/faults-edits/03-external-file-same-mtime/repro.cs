#!/usr/bin/env dotnet
// Минимальное воспроизведение: внешние файлы (связанный .cs, копируемый .txt, родительский .editorconfig),
// изменённые с той же длиной и прежним mtime. Prepare в BuildEngine.cs:548 не обновляет время вне root.
//   dotnet run --file engine/study/faults-edits/03-external-file-same-mtime/repro.cs -- [--sdk 11.0.100]
#:include ../../../../scripts/lib/Options.cs
#:include ../../../../scripts/lib/Probe.cs

using System.Text;
using System.Text.RegularExpressions;

return Host.Script(() =>
{
    var options = new Options(args, "[--sdk 11.0.100]", ["--sdk"]);
    var sdk = options["--sdk"] ?? "11.0.100";
    var tfm = $"net{sdk.Split('.')[0]}.0";
    var sfah = Host.At("artifacts/dist/bin/sfah" + Host.Exe);
    var work = Host.At($"artifacts/proof/repro-03-{sdk}");
    Host.Delete(work);
    var parent = Directory.CreateDirectory(Path.Combine(work, "p")).FullName;
    var root = Directory.CreateDirectory(Path.Combine(parent, "repo")).FullName;
    var outside = Directory.CreateDirectory(Path.Combine(work, "outside")).FullName;
    var home = Path.Combine(work, "home");
    (string Name, string? Value)[] env = [("SFAH_HOME", home), ("MSBUILDDISABLENODEREUSE", null), ("NuGetAudit", "false")];

    File.WriteAllText(Path.Combine(root, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""" + "\n");
    File.WriteAllText(Path.Combine(root, ".editorconfig"), "root = false\n\n[*.cs]\ndotnet_diagnostic.CS0168.severity = warning\n");
    File.WriteAllText(Path.Combine(parent, ".editorconfig"), "[*.cs]\ndotnet_diagnostic.CS0219.severity = none   \n");
    File.WriteAllText(Path.Combine(outside, "Outside.cs"), "public static class Outside { public static string Value() => \"outside-0001\"; }\n");
    File.WriteAllText(Path.Combine(outside, "ext.txt"), "ext-0001\n");
    File.WriteAllText(Path.Combine(root, "Diag.cs"), "public static class Diag { public static int Run() { int unused; int assigned = 1; return 42; } }\n");
    File.WriteAllText(Path.Combine(root, "Core.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup>
          <ItemGroup>
            <Compile Include="../../outside/Outside.cs" Link="Outside.cs" />
            <None Include="../../outside/ext.txt" Link="ext.txt" CopyToOutputDirectory="PreserveNewest" />
          </ItemGroup>
        </Project>
        """);

    void Git(params string[] a) => Probe.Run("git", ["-C", root, "-c", "user.name=r", "-c", "user.email=r@localhost", "-c", "commit.gpgsign=false", .. a]).Require();
    Git("init", "-q");
    Git("add", "-A");
    Git("commit", "-q", "-m", "base");

    bool Has(byte[] data, string s) => data.AsSpan().IndexOf(Encoding.Unicode.GetBytes(s)) >= 0;
    string Diags(string text) => string.Join(",", Regex.Matches(text, @"(warning|error)\s+(CS\d{4})").Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}").Distinct().Order(StringComparer.Ordinal));

    try
    {
        var proj = Path.Combine(root, "Core.csproj");
        Console.WriteLine(Probe.Run(sfah, ["build", proj], root, env).Require().TrimEnd().Split('\n')[^1]);
        Thread.Sleep(150);

        void EditSameMtime(string path, string content)
        {
            var t = File.GetLastWriteTimeUtc(path);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, t);
        }
        EditSameMtime(Path.Combine(outside, "Outside.cs"), "public static class Outside { public static string Value() => \"outside-0002\"; }\n");
        EditSameMtime(Path.Combine(outside, "ext.txt"), "ext-0002\n");
        EditSameMtime(Path.Combine(parent, ".editorconfig"), "[*.cs]\ndotnet_diagnostic.CS0219.severity = warning\n");

        var ours = Probe.Run(sfah, ["build", proj], root, env).Require();
        var dll = File.ReadAllBytes(Path.Combine(root, "bin", "Debug", tfm, "Core.dll"));
        var ext = File.ReadAllText(Path.Combine(root, "bin", "Debug", tfm, "ext.txt")).Trim();
        var oursState = $"cs0001={Has(dll, "outside-0001")} cs0002={Has(dll, "outside-0002")} ext={ext} diags=[{Diags(ours)}]";

        var next = Probe.Run(sfah, ["build", proj], root, env).Require().TrimEnd().Split('\n')[^1];

        string StockCheck(string label)
        {
            var pCopy = Directory.CreateDirectory(Path.Combine(work, label)).FullName;
            var rCopy = Path.Combine(pCopy, "repo");
            Host.Copy(root, rCopy, "bin", "obj");
            File.Copy(Path.Combine(parent, ".editorconfig"), Path.Combine(pCopy, ".editorconfig"));
            // Относительный путь ../../outside указывает на work/outside, поэтому глубина совпадает.
            var text = Probe.Run("dotnet", ["build", Path.Combine(rCopy, "Core.csproj"), "-nologo", "-nodeReuse:false", "-v", "m"], rCopy, [("NuGetAudit", "false"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")]).Require();
            var b = File.ReadAllBytes(Path.Combine(rCopy, "bin", "Debug", tfm, "Core.dll"));
            var e = File.ReadAllText(Path.Combine(rCopy, "bin", "Debug", tfm, "ext.txt")).Trim();
            return $"cs0001={Has(b, "outside-0001")} cs0002={Has(b, "outside-0002")} ext={e} diags=[{Diags(text)}]";
        }
        var stock1 = StockCheck("s1");
        var stock2 = StockCheck("s2");

        Console.WriteLine($"ours:   {oursState}");
        Console.WriteLine($"next:   {next}");
        Console.WriteLine($"stock1: {stock1}");
        Console.WriteLine($"stock2: {stock2}");
        if (stock1 != stock2)
            throw new Refusal("stock builds disagreed");
        if (oursState == stock1)
            throw new Refusal("bug did not reproduce");
        Console.WriteLine("REPRODUCED");
    }
    finally
    {
        Probe.Run(sfah, ["stop"], root, env);
        Host.Delete(work);
    }
});
