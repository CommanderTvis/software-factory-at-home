#!/usr/bin/env dotnet
// Сколько своей памяти требует вторая компиляция и что она берёт у корня: таблица docs/reuse.md. Linux, 16 ГБ, около получаса.
//
//   mise run reuse:measure                          все проекты, данные и паспорт в reuse/numbers
//   mise run reuse:report [-- --check]              таблицы docs/reuse.md по этим данным
//
// Командные строки csc перехватываются из настоящей сборки проектов. Измеритель reuse/meter проверяет корень и по очереди все
// отличия, снимает дамп кучи и считает, что достижимо только из второй компиляции: «before» — как воркер строил её без
// библиотеки переиспользования, «after» — проверкой по корню.
#:property PublishAot=false
#:property InvariantGlobalization=true
#:include ../scripts/lib/Provenance.cs
#:include ../profiling/lib/Shell.cs
#:include ../profiling/lib/Toolchain.cs

using System.Globalization;
using System.Text.RegularExpressions;

const string Json = "0a2e291c0d9c0c7675d445703e51750363a549ef", Polly = "5f9462dc28e42c8ecacde41b208fdd0ed17b34ec";
// Зависимость строки dependency: у всех проектов это System.Console из их ссылок, с переименованным WriteLine.
const string Dependency = "System.Console";
(string Name, string Url, string Commit, string Project, string Framework)[] clones =
[
    ("json", "https://github.com/JamesNK/Newtonsoft.Json", Json, "Src/Newtonsoft.Json/Newtonsoft.Json.csproj", "net6.0"),
    ("polly", "https://github.com/App-vNext/Polly", Polly, "src/Polly.Core/Polly.Core.csproj", "net8.0"),
];
(string Name, string Assembly)[] corpora = [("json", "Newtonsoft.Json"), ("cs", "Microsoft.CodeAnalysis.CSharp"), ("core", "Microsoft.CodeAnalysis"), ("polly", "Polly.Core")];
string[] code = ["roslyn", "worker/src/Reuse", "reuse/meter", "reuse/build.cs"];

return Provenance.Run(() =>
{
    if (args.Length > 0)
        throw new Refusal("параметров нет");
    if (Shell.Output("git", ["-C", Provenance.Root, "status", "--porcelain", "--", .. code]) is { Length: > 0 } changed)
        throw new Refusal($"замер на незакоммиченном коде не повторить:\n{changed}");
    var work = Path.Combine(Provenance.Root, "artifacts/reuse/measure");
    Shell.Delete(work);
    Directory.CreateDirectory(work);
    Shell.Run("dotnet", ["run", "--file", "reuse/build.cs", Toolchain.Sdk], Provenance.Root);
    var meter = Path.Combine(Provenance.Root, "artifacts/reuse", Toolchain.Sdk, "sfah-reuse-meter.dll");

    Toolchain.PrepareRoslyn();
    Toolchain.BuildAndCapture(Path.Combine(work, "capture/roslyn"), Path.Combine(Toolchain.RoslynSource, "src/roslyn/src/Compilers/CSharp/Portable"), "Microsoft.CodeAnalysis.CSharp.csproj",
        Path.Combine(work, "roslyn.log"), ["-m:1", "-noAutoResponse", .. Toolchain.RoslynProperties, $"-p:CompilerObj={work}/obj/roslyn", "-p:EmitCompilerGeneratedFiles=true", "-o", $"{work}/out/roslyn"]);
    foreach (var clone in clones)
    {
        var folder = Path.Combine(work, "subjects", clone.Name);
        Toolchain.Checkout(folder, clone.Url, clone.Commit);
        File.WriteAllText(Path.Combine(folder, "global.json"), $$$"""{"sdk":{"version":"{{{Toolchain.Sdk}}}"}}""");
        Toolchain.BuildAndCapture(Path.Combine(work, "capture", clone.Name), folder, clone.Project, Path.Combine(work, clone.Name + ".log"), "-m:1", $"-p:TargetFramework={clone.Framework}");
    }

    var data = new List<string>();
    var files = new List<(string, string)>();
    foreach (var (name, assembly) in corpora)
    {
        var (plan, directory) = Plan(Path.Combine(work, "capture", name is "cs" or "core" ? "roslyn" : name), assembly);
        var sources = File.ReadLines(plan).Count(line => line.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(line, "^[/-][a-z]+:"));
        files.Add(($"files {name}", $"{sources}"));
        var reference = File.ReadLines(plan).Select(line => Regex.Match(line, $@"^[/-]r(?:eference)?:(.*[/\\]{Regex.Escape(Dependency)}\.dll)$")).FirstOrDefault(m => m.Success)?.Groups[1].Value
            ?? throw new Refusal($"{assembly}: нет ссылки на {Dependency}");
        var next = Path.Combine(work, "next", name, Dependency + ".dll");
        Directory.CreateDirectory(Path.GetDirectoryName(next)!);
        Shell.Run("dotnet", [meter, "touch", Path.GetFullPath(reference, directory), Dependency, "WriteLine", next]);

        var table = new List<string> { "side\trow\town\tall\tshared\trepeated\tgreen\tred\ttexts\tdeclarations\tsource_symbols\twrappers\tattributes\tbinding\tmetadata\tdiagnostics\tother" };
        foreach (var side in new[] { "before", "after" })
        {
            var dump = Path.Combine(work, "heap.dmp");
            var rows = Path.Combine(work, "rows.tsv");
            File.Delete(rows);
            Console.WriteLine($"{assembly}, {side}");
            var log = Shell.Output("dotnet", [meter, "rows", plan, "all", "--dir", directory, "--next", next, "--dump", dump, .. side == "before" ? new[] { "--today" } : []]);
            Console.Write(log);
            if (log.Contains("в корне ошибки", StringComparison.Ordinal))
                throw new Refusal($"{assembly}: корень не компилируется без ошибок, числа были бы не о переиспользовании");
            Shell.Run("dotnet", [meter, "heap", dump, "--rows", rows]);
            File.Delete(dump);
            var repeated = Regex.Matches(log, @"^([a-z-]+): [\d.,]+ с, повторено файлов (\d+)", RegexOptions.Multiline).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
            foreach (var fields in File.ReadLines(rows).Select(line => line.Split('\t')))
                table.Add(string.Join('\t', [side, .. fields[..4], repeated.GetValueOrDefault(fields[0], ""), .. fields[4..]]));
        }
        var path = Path.Combine(Provenance.Root, "reuse/numbers", name + ".tsv");
        File.WriteAllLines(path, table);
        data.Add(path);
    }
    Console.WriteLine(Provenance.Write(data, "mise run reuse:measure",
        [("roslyn", $"https://github.com/dotnet/dotnet@{Toolchain.RoslynCommit}"), .. clones.Select(c => (c.Name, $"{c.Url}@{c.Commit}"))],
        [("sdk", Toolchain.Sdk), ("dependency", Dependency), .. files], code));
});

// Командная строка компиляции этой сборки, по аргументу в строке, и папка, от которой в ней пути.
static (string Plan, string Directory) Plan(string capture, string assembly)
{
    var found = System.IO.Directory.GetDirectories(capture).Select(folder => (Folder: folder, Arguments: Split(File.ReadAllText(Path.Combine(folder, "args.rsp")))))
        .Where(c => c.Arguments.Any(a => Regex.IsMatch(a, $@"^[/-]out:(.*[/\\])?{Regex.Escape(assembly)}\.dll$"))).ToArray();
    if (found is not [var (folder, arguments)])
        throw new Refusal($"{assembly}: перехвачено компиляций {found.Length}, нужна одна");
    var plan = Path.Combine(folder, "plan.rsp");
    var directory = File.ReadAllText(Path.Combine(folder, "cwd")).Trim();
    // Измеритель не запускает генераторы, поэтому их файлы встают в план обычными исходниками. Только из папки по умолчанию
    // рядом с выходом: если проект сам пишет их в другое место (компилятор C#), они уже есть среди его исходников.
    string Value(string option) => arguments.Select(a => Regex.Match(a, $"^[/-]{option}:(.+)$")).FirstOrDefault(m => m.Success) is { } match ? Path.GetFullPath(match.Groups[1].Value, directory) : "";
    var (generated, output) = (Value("generatedfilesout"), Value("out"));
    var extra = generated.StartsWith(Path.GetDirectoryName(output)! + Path.DirectorySeparatorChar, StringComparison.Ordinal) && System.IO.Directory.Exists(generated)
        ? System.IO.Directory.GetFiles(generated, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray() : [];
    File.WriteAllLines(plan, [.. arguments, .. extra]);
    return (plan, directory);
}

// MSBuild пишет файл ответов в одну строку: аргументы разделены пробелами, кавычки держат пробел внутри аргумента.
static string[] Split(string line) => [.. Regex.Matches(line, """(?:"[^"]*"|[^\s"])+""").Select(m => m.Value.Replace("\"", ""))];
