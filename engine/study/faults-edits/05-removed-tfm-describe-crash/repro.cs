#!/usr/bin/env dotnet
// Минимальное воспроизведение: удаление TargetFramework оставляет старую компиляцию в earlier.Compilations,
// и BuildEngine.Describe падает с FileNotFoundException при вызове IncludedFiles (BuildEngine.cs:470-476).
//   dotnet run --file engine/study/faults-edits/05-removed-tfm-describe-crash/repro.cs -- [--sdk 11.0.100]
#:include ../../../../scripts/lib/Options.cs
#:include ../../../../scripts/lib/Probe.cs

return Host.Script(() =>
{
    var options = new Options(args, "[--sdk 11.0.100]", ["--sdk"]);
    var sdk = options["--sdk"] ?? "11.0.100";
    var tfms = sdk.StartsWith("11.", StringComparison.Ordinal) ? "net10.0;net11.0" : "net10.0;netstandard2.0";
    var keep = sdk.StartsWith("11.", StringComparison.Ordinal) ? "net11.0" : "net10.0";
    var drop = sdk.StartsWith("11.", StringComparison.Ordinal) ? "net10.0" : "netstandard2.0";
    var sfah = Host.At("artifacts/dist/bin/sfah" + Host.Exe);
    var work = Host.At($"artifacts/proof/repro-05-{sdk}");
    Host.Delete(work);
    var root = Directory.CreateDirectory(Path.Combine(work, "repo")).FullName;
    var home = Path.Combine(work, "home");
    (string Name, string? Value)[] env = [("SFAH_HOME", home), ("MSBUILDDISABLENODEREUSE", null), ("NuGetAudit", "false")];

    File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\nobj/\n");
    File.WriteAllText(Path.Combine(root, "global.json"), $$"""{ "sdk": { "version": "{{sdk}}", "rollForward": "disable" } }""" + "\n");
    File.WriteAllText(Path.Combine(root, "App.csproj"), $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFrameworks>{tfms}</TargetFrameworks>
            <ImplicitUsings>enable</ImplicitUsings>
            <LangVersion>latest</LangVersion>
            <GenerateDocumentationFile>true</GenerateDocumentationFile>
            <NoWarn>$(NoWarn);CS1591</NoWarn>
          </PropertyGroup>
        </Project>
        """);
    File.WriteAllText(Path.Combine(root, "Code.cs"), "public static class Code { public static int X => 1; }\n");

    void Git(params string[] a) => Probe.Run("git", ["-C", root, "-c", "user.name=r", "-c", "user.email=r@localhost", "-c", "commit.gpgsign=false", .. a]).Require();
    Git("init", "-q");
    Git("add", "-A");
    Git("commit", "-q", "-m", "base");

    try
    {
        var proj = Path.Combine(root, "App.csproj");
        Console.WriteLine(Probe.Run(sfah, ["build", proj], root, env).Require().TrimEnd().Split('\n')[^1]);
        Thread.Sleep(150);

        // Убираем один из TFM и очищаем его obj (так происходит при пересборке с пустых папок).
        File.WriteAllText(proj, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>{keep}</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <LangVersion>latest</LangVersion>
                <GenerateDocumentationFile>true</GenerateDocumentationFile>
                <NoWarn>$(NoWarn);CS1591</NoWarn>
              </PropertyGroup>
            </Project>
            """);
        var dropObj = Path.Combine(root, "obj", "Debug", drop);
        if (Directory.Exists(dropObj))
            Host.Delete(dropObj);

        var ours = Probe.Run(sfah, ["build", proj], root, env);
        Console.WriteLine($"ours exit={ours.Code}");
        var crashed = ours.Text.Contains("the engine did not build this", StringComparison.Ordinal)
            && ours.Text.Contains("FileNotFoundException", StringComparison.Ordinal);
        Console.WriteLine(string.Join('\n', ours.Text.TrimEnd().Split('\n').TakeLast(5)));

        // Проверяем две чистые стоковые сборки.
        int Stock(string label)
        {
            var copy = Path.Combine(work, label);
            Host.Copy(root, copy, "bin", "obj");
            return Probe.Run("dotnet", ["build", Path.Combine(copy, "App.csproj"), "-nologo", "-nodeReuse:false", "-v", "q"], copy, [("NuGetAudit", "false"), ("DOTNET_CLI_USE_MSBUILD_SERVER", "0")]).Code;
        }
        var s1 = Stock("s1");
        var s2 = Stock("s2");
        Console.WriteLine($"stock1={s1} stock2={s2}");
        if (s1 != 0 || s2 != 0)
            throw new Refusal("stock build failed");
        if (!crashed)
            throw new Refusal("crash did not reproduce");
        Console.WriteLine("REPRODUCED");
    }
    finally
    {
        Probe.Run(sfah, ["stop"], root, env);
        Host.Delete(work);
    }
});
