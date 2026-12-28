// Свои программы из direct/tests/programs. Папка с .csproj публикуется целиком, остальные собираются здесь же.
//   //:run a b        запуск с этими аргументами, строк может быть несколько; без них один запуск без аргументов
//   //:stdin текст    ввод для всех запусков, \n — перевод строки
//   //:env ИМЯ=знач   переменная для всех запусков
//   //:ilc --флаг     дополнительный аргумент ILC
//   //:native x.c     библиотека на C, собирается clang и лежит рядом с программой
//   //:dies           падение самой программы ожидаемо; у остальных оно считается ошибкой в программе
//   //:slow           не входит в быструю проверку
#:include Compare.cs

using System.Text.RegularExpressions;

internal sealed record Own(string Name, TestProgram Program, Recipe Recipe, Case[] Cases, string? Native, bool Stressable, bool Dies = false);

internal static class Programs
{
    public static string Folder => Host.At("direct/tests/programs");

    public static Own Load(string name)
    {
        var folder = Path.Combine(Folder, name);
        var sources = Directory.GetFiles(folder, "*.cs").Order(StringComparer.Ordinal).ToArray();
        var directives = sources.SelectMany(File.ReadLines).Where(l => l.StartsWith("//:", StringComparison.Ordinal)).Select(l => l[3..].Split(' ', 2)).Select(p => (Name: p[0], Value: p.Length > 1 ? p[1].Trim() : "")).ToArray();
        string[] All(string key) => [.. directives.Where(d => d.Name == key).Select(d => d.Value)];
        if (directives.FirstOrDefault(d => d.Name is not ("run" or "stdin" or "env" or "ilc" or "native" or "slow" or "nostress" or "dies")) is { Name: not null } unknown)
            throw new Refusal($"{name}: неизвестная строка //:{unknown.Name}");
        var input = Regex.Unescape(string.Join("", All("stdin")));
        var runs = All("run") is { Length: > 0 } given ? given : [""];
        Case[] cases = [.. runs.Select(r => new Case(r, r.Split(' ', StringSplitOptions.RemoveEmptyEntries), input, All("env")))];
        string? native = null;
        if (All("native") is [var c])
        {
            var source = Path.Combine(folder, c);
            native = Store.At($"native/{Store.HashFile(source)[..16]}/{Path.GetFileNameWithoutExtension(c)}.so");
            if (!File.Exists(native))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(native)!);
                Probe.Run("clang", ["-shared", "-fPIC", "-O2", "-o", native + ".new", source]).Require();
                File.Move(native + ".new", native);
            }
        }
        TestProgram program;
        Recipe recipe;
        if (Directory.GetFiles(folder, "*.csproj").Length > 0)
        {
            recipe = Recipe.Load(folder);
            program = new TestProgram(name, "", [], [], All("ilc"));
        }
        else
        {
            recipe = Recipe.Template;
            var built = Compile.CSharp([.. sources, Suite.Support[0]], [], new CSharpOptions("app", true, [], ["runtime-async=on"], Executable: true, Generators: true),
                "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Net.Http; global using System.Text; global using System.Threading; global using System.Threading.Tasks;");
            if (built.Error is not null)
                throw new Refusal($"{name}: {built.Error}");
            program = new TestProgram(name, built.File, [], [], All("ilc"));
        }
        return new Own(name, program, recipe, cases, native, All("nostress").Length == 0, All("dies").Length > 0);
    }

    /// <summary>Программы, прошедшие отбор. Всё, что не компилируется, называется сразу.</summary>
    public static Own[] Load(Func<string, bool, bool> wanted)
    {
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        var loaded = Names.Where(n => wanted(n, !Directory.GetFiles(Path.Combine(Folder, n), "*.cs").SelectMany(File.ReadLines).Contains("//:slow"))).ToArray().AsParallel().AsOrdered().Select(name =>
        {
            try
            {
                return Load(name);
            }
            catch (Refusal refusal)
            {
                errors.Add(refusal.Message);
                return null;
            }
        }).ToArray();
        return errors.IsEmpty ? [.. loaded.OfType<Own>()] : throw new Refusal(string.Join('\n', errors));
    }

    public static string[] Names => [.. Directory.GetDirectories(Folder).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal)];

    /// <summary>Кладёт рядом с исполняемым файлом то, что программа ждёт рядом с собой.</summary>
    public static void Accompany(Own own, string folder)
    {
        if (own.Native is not null)
            File.Copy(own.Native, Path.Combine(folder, Path.GetFileName(own.Native)), overwrite: true);
        if (own.Program.Main.Length > 0)
            return;
        foreach (var file in Directory.GetFiles(own.Recipe.Publish))
            if (Path.GetFileName(file) is var name && !name.EndsWith(".dbg", StringComparison.Ordinal) && name != Path.GetFileName(Directory.GetFiles(own.Recipe.Folder, "*.csproj").Single())[..^".csproj".Length])
                File.Copy(file, Path.Combine(folder, name), overwrite: true);
    }
}
