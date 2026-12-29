#!/usr/bin/env dotnet
// Минимальное воспроизведение: добавление нового satellite .resx оставляет *.deps.json без новой культуры
// относительно чистой стоковой сборки (совпадает со стоковой инкрементальной сборкой MSBuild).
//   dotnet run --file engine/study/faults-edits/04-new-satellite-resx-deps-json/repro.cs -- [--sdk 11.0.100]
#:include ../../../../scripts/lib/Options.cs
#:include ../../../../scripts/lib/Probe.cs

return Host.Script(() =>
{
    var options = new Options(args, "[--sdk 11.0.100]", ["--sdk"]);
    var sdk = options["--sdk"] ?? "11.0.100";
    var tfm = $"net{sdk.Split('.')[0]}.0";
    var sfah = Host.At("artifacts/dist/bin/sfah" + Host.Exe);
    var work = Host.At($"artifacts/proof/repro-04-{sdk}");
    Host.Delete(work);
    var root = Directory.CreateDirectory(Path.Combine(work, "repo")).FullName;
    var home = Path.Combine(work, "home");
    (string Name, string? Value)[] env = [("SFAH_HOME", home), ("MSBUILDDISABLENODEREUSE", null), ("NuGetAudit", "false")];

    static string Resx(string val) =>
        "<root><resheader name=\"resmimetype\"><value>text/microsoft-resx</value></resheader><resheader name=\"version\"><value>2.0</value></resheader>"
        + "<resheader name=\"reader\"><value>System.Resources.ResXResourceReader, System.Windows.Forms</value></resheader>"
        + "<resheader name=\"writer\"><value>System.Resources.ResXResourceWriter, System.Windows.Forms</value></resheader>"
        + $"<data name=\"Hello\" xml:space=\"preserve\"><value>{val}</value></data></root>\n";

    File.WriteAllText(Path.Combine(root, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""" + "\n");
    File.WriteAllText(Path.Combine(root, "Core.csproj"), $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup></Project>""" + "\n");
    File.WriteAllText(Path.Combine(root, "Strings.resx"), Resx("Hello"));
    File.WriteAllText(Path.Combine(root, "Strings.de.resx"), Resx("Hallo"));

    void Git(params string[] a) => Probe.Run("git", ["-C", root, "-c", "user.name=r", "-c", "user.email=r@localhost", "-c", "commit.gpgsign=false", .. a]).Require();
    Git("init", "-q");
    Git("add", "-A");
    Git("commit", "-q", "-m", "base");

    try
    {
        var proj = Path.Combine(root, "Core.csproj");
        var inc = Path.Combine(work, "stock-inc");
        Host.Copy(root, inc);

        Probe.Run(sfah, ["build", proj], root, env).Require();
        Probe.Run("dotnet", ["build", Path.Combine(inc, "Core.csproj"), "-nologo", "-nodeReuse:false", "-v", "q"], inc, [("NuGetAudit", "false"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")]).Require();
        Thread.Sleep(150);

        File.WriteAllText(Path.Combine(root, "Strings.fr.resx"), Resx("Bonjour"));
        File.WriteAllText(Path.Combine(inc, "Strings.fr.resx"), Resx("Bonjour"));

        Probe.Run(sfah, ["build", proj], root, env).Require();
        Probe.Run("dotnet", ["build", Path.Combine(inc, "Core.csproj"), "-nologo", "-nodeReuse:false", "-v", "q"], inc, [("NuGetAudit", "false"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")]).Require();

        string StockClean(string label)
        {
            var copy = Path.Combine(work, label);
            Host.Copy(root, copy, "bin", "obj");
            Probe.Run("dotnet", ["build", Path.Combine(copy, "Core.csproj"), "-nologo", "-nodeReuse:false", "-v", "q"], copy, [("NuGetAudit", "false"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")]).Require();
            return File.ReadAllText(Path.Combine(copy, "bin", "Debug", tfm, "Core.deps.json"));
        }
        var ours = File.ReadAllText(Path.Combine(root, "bin", "Debug", tfm, "Core.deps.json"));
        var stockInc = File.ReadAllText(Path.Combine(inc, "bin", "Debug", tfm, "Core.deps.json"));
        var clean1 = StockClean("c1");
        var clean2 = StockClean("c2");

        Console.WriteLine($"clean1 has fr: {clean1.Contains("fr/Core.resources.dll")}");
        Console.WriteLine($"clean2 has fr: {clean2.Contains("fr/Core.resources.dll")}");
        Console.WriteLine($"stock-inc has fr: {stockInc.Contains("fr/Core.resources.dll")}");
        Console.WriteLine($"ours has fr: {ours.Contains("fr/Core.resources.dll")}");
        Console.WriteLine($"ours == stock-inc: {ours == stockInc}");
        if (clean1 != clean2)
            throw new Refusal("clean stock builds disagreed");
        if (ours == clean1)
            throw new Refusal("difference did not reproduce");
        Console.WriteLine("REPRODUCED");
    }
    finally
    {
        Probe.Run(sfah, ["stop"], root, env);
        Host.Delete(work);
    }
});
