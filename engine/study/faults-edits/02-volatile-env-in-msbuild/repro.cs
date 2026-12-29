#!/usr/bin/env dotnet
// Минимальное воспроизведение: переменная из EnvironmentKey.Volatile (TERM) читается в Directory.Build.props.
//   dotnet run --file engine/study/faults-edits/02-volatile-env-in-msbuild/repro.cs -- [--sdk 11.0.100]
#:include ../../../../scripts/lib/Options.cs
#:include ../../../../scripts/lib/Probe.cs

using System.Text;

return Host.Script(() =>
{
    var options = new Options(args, "[--sdk 11.0.100]", ["--sdk"]);
    var sdk = options["--sdk"] ?? "11.0.100";
    var tfm = $"net{sdk.Split('.')[0]}.0";
    var sfah = Host.At("artifacts/dist/bin/sfah" + Host.Exe);
    var work = Host.At($"artifacts/proof/repro-02-{sdk}");
    Host.Delete(work);
    var root = Directory.CreateDirectory(Path.Combine(work, "repo")).FullName;
    var home = Path.Combine(work, "home");

    (string Name, string? Value)[] Env(string term) =>
        [("SFAH_HOME", home), ("TERM", term), ("MSBUILDDISABLENODEREUSE", null), ("NuGetAudit", "false")];

    File.WriteAllText(Path.Combine(root, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""" + "\n");
    File.WriteAllText(Path.Combine(root, "Directory.Build.props"), """
        <Project><PropertyGroup>
          <DefineConstants Condition="'$(TERM)' == 'zoo-loud'">$(DefineConstants);TERM_LOUD</DefineConstants>
        </PropertyGroup></Project>
        """);
    File.WriteAllText(Path.Combine(root, "Core.csproj"), $"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup></Project>""" + "\n");
    File.WriteAllText(Path.Combine(root, "Flag.cs"), """
        public static class Flag
        {
        #if TERM_LOUD
            public static string Value => "term-loud";
        #else
            public static string Value => "term-plain";
        #endif
        }
        """);

    void Git(params string[] a) => Probe.Run("git", ["-C", root, "-c", "user.name=r", "-c", "user.email=r@localhost", "-c", "commit.gpgsign=false", .. a]).Require();
    Git("init", "-q");
    Git("add", "-A");
    Git("commit", "-q", "-m", "base");

    try
    {
        var proj = Path.Combine(root, "Core.csproj");
        Console.WriteLine(Probe.Run(sfah, ["build", proj], root, Env("xterm")).Require().TrimEnd().Split('\n')[^1]);
        Thread.Sleep(150);

        var ours = Probe.Run(sfah, ["build", proj], root, Env("zoo-loud")).Require();
        var oursLine = ours.TrimEnd().Split('\n')[^1];
        var bytes = File.ReadAllBytes(Path.Combine(root, "bin", "Debug", tfm, "Core.dll"));
        bool Has(byte[] data, string s) => data.AsSpan().IndexOf(Encoding.Unicode.GetBytes(s)) >= 0;
        var oursState = $"plain={Has(bytes, "term-plain")} loud={Has(bytes, "term-loud")}";

        string StockCheck(string label)
        {
            var copy = Path.Combine(work, label);
            Host.Copy(root, copy, "bin", "obj");
            Probe.Run("dotnet", ["build", Path.Combine(copy, "Core.csproj"), "-nologo", "-nodeReuse:false", "-v", "q"], copy, [("TERM", "zoo-loud"), ("NuGetAudit", "false"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")]).Require();
            var b = File.ReadAllBytes(Path.Combine(copy, "bin", "Debug", tfm, "Core.dll"));
            return $"plain={Has(b, "term-plain")} loud={Has(b, "term-loud")}";
        }
        var stock1 = StockCheck("stock1");
        var stock2 = StockCheck("stock2");

        Console.WriteLine($"ours:   {oursState} | {oursLine}");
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
        Probe.Run(sfah, ["stop"], root, Env("xterm"));
        Host.Delete(work);
    }
});
