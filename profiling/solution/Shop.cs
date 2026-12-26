// nopCommerce: магазин на ASP.NET Core с базой данных. Два рабочих дерева git, правки и командные строки стоковой сборки.
using System.Text;

internal static class Shop
{
    public const string Url = "https://github.com/nopSolutions/nopCommerce";
    public const string Commit = "3df67943621acec9ce23a6067a0e720c698cc566";
    public const string Solution = "src/NopCommerce.sln";

    /// <summary>Все правки в одном файле, он выбран до первого запуска: от Nop.Services зависят сайт и все плагины.</summary>
    public const string File = "src/Libraries/Nop.Services/Catalog/ProductService.cs";

    private const string Delete = "    public virtual async Task DeleteProductAsync(Product product)\n    {\n";
    private const string Update = "    public virtual async Task UpdateProductAsync(Product product)\n    {\n";
    private const string UpdateMany = "    public virtual async Task UpdateProductsAsync(IList<Product> products)\n    {\n";

    /// <summary>Чем второе дерево отличается от первого.</summary>
    public static readonly Edit Difference = new(File, Delete, Delete + "        ArgumentNullException.ThrowIfNull(product);\n");

    /// <summary>Правка перед повторной командой: первого агента и второго.</summary>
    public static readonly Edit[] Again =
        [new(File, Update, Update + "        ArgumentNullException.ThrowIfNull(product);\n"), new(File, UpdateMany, UpdateMany + "        ArgumentNullException.ThrowIfNull(products);\n")];

    public static readonly string Base = Path.Combine(Toolchain.Work, "solution/nopcommerce");
    public static readonly string[] Trees = [Path.Combine(Base, "first"), Path.Combine(Base, "second")];
    public static readonly string Cases = Path.Combine(Base, "cases");
    private static readonly string s_generated = Path.Combine(Base, "generated");

    public static int Projects() => Directory.GetDirectories(Path.Combine(Cases, "first")).Length;

    public static int Files() => Directory.GetDirectories(Path.Combine(Cases, "first")).Sum(c => System.IO.File.ReadLines(Path.Combine(c, "args.rsp")).SelectMany(Split).Count(IsSource));

    private static bool IsSource(string argument) => argument.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && (argument[0] != '/' || System.IO.File.Exists(argument));

    public static void Prepare()
    {
        Shell.Delete(Base);
        Toolchain.Checkout(Trees[0], Url, Commit);
        Shell.Run("git", ["-C", Trees[0], "worktree", "add", "-q", "--detach", Trees[1]]);
        Clean();
        // Стоковая сборка с перехватом: из неё берутся проекты, их порядок и файлы, которые создаёт MSBuild.
        var capture = Path.Combine(Base, "capture");
        Toolchain.BuildAndCapture(capture, Path.GetDirectoryName(Path.Combine(Trees[0], Solution))!, Path.GetFileName(Solution), Path.Combine(Base, "build.log"), "-c", "Debug");
        var number = 0;
        // Проект начинает компиляцию, когда готовы все, от кого он зависит, поэтому порядок запусков годится для повтора.
        foreach (var folder in Directory.GetDirectories(capture).OrderBy(f => System.IO.File.GetLastWriteTimeUtc(Path.Combine(f, "cwd"))))
        {
            var cwd = System.IO.File.ReadAllText(Path.Combine(folder, "cwd")).Trim();
            var arguments = System.IO.File.ReadAllText(Path.Combine(folder, "args.rsp"));
            foreach (var argument in arguments.Split('\n').SelectMany(Split))
                Keep(cwd, argument);
            var name = $"{number++:00}-{Path.GetFileName(cwd)}";
            foreach (var tree in Trees)
            {
                var target = Path.Combine(Cases, Path.GetFileName(tree), name);
                Directory.CreateDirectory(target);
                System.IO.File.WriteAllText(Path.Combine(target, "cwd"), cwd.Replace(Trees[0], tree));
                System.IO.File.WriteAllText(Path.Combine(target, "args.rsp"), arguments.Replace(Trees[0], tree).Replace("/noconfig", "").Replace("/refint/", "/ref/"));
            }
        }
        Console.WriteLine($"nopCommerce: проектов {Projects()}, файлов {Files()}, {Base}");
    }

    /// <summary>Откладывает файл, которого нет в git: его создал MSBuild. Сборки других проектов не нужны, их создаст сам повтор.</summary>
    private static void Keep(string cwd, string argument)
    {
        // /option:путь, /analyzerconfig:путь, /resource:путь,имя или просто путь.
        var value = argument.StartsWith('/') && argument.IndexOf(':') is > 0 and var colon ? argument[(colon + 1)..] : argument;
        if (new[] { "/out:", "/refout:", "/pdb:", "/doc:", "/reference:", "/r:" }.Any(o => argument.StartsWith(o, StringComparison.OrdinalIgnoreCase)))
            return;
        // У /resource после запятой идёт имя ресурса, но запятая бывает и в самом имени файла.
        var file = Path.GetFullPath(Path.Combine(cwd, value.Trim('"')));
        if (!System.IO.File.Exists(file))
            file = Path.GetFullPath(Path.Combine(cwd, value.Split(',')[0].Trim('"')));
        if (!file.StartsWith(Trees[0] + "/", StringComparison.Ordinal) || !file.Contains("/obj/") || !System.IO.File.Exists(file))
            return;
        var kept = Path.Combine(s_generated, Path.GetRelativePath(Trees[0], file));
        Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
        System.IO.File.Copy(file, kept, overwrite: true);
    }

    /// <summary>Аргументы строки разделены пробелами, кавычки защищают пробелы в путях.</summary>
    private static IEnumerable<string> Split(string line)
    {
        var current = new StringBuilder();
        var quoted = false;
        foreach (var c in line.TrimStart('\uFEFF').TrimEnd('\r'))
        {
            if (c == '"')
                quoted = !quoted;
            else if (c == ' ' && !quoted)
            {
                if (current.Length > 0)
                    yield return current.ToString();
                current.Clear();
            }
            else
                current.Append(c);
        }
        if (current.Length > 0)
            yield return current.ToString();
    }

    /// <summary>Оба дерева как после git clone и dotnet restore: без bin и obj, пакеты уже восстановлены. Второе отличается одной строкой.</summary>
    public static void Clean()
    {
        foreach (var tree in Trees)
        {
            Shell.Run("git", ["-C", tree, "checkout", "-q", "--", "."]);
            Shell.Run("git", ["-C", tree, "clean", "-xdffq"]);
            Shell.Output("dotnet", ["restore", Solution], tree, [("MSBUILDDISABLENODEREUSE", "1")]);
        }
        Apply(Difference, Trees[1]);
        // Воркер не запоминает хеш файла, записанного только что.
        Thread.Sleep(1200);
    }

    /// <summary>Файлы, которые MSBuild кладёт в obj. Скрипту «только ошибки» взять их неоткуда, поэтому он получает их готовыми.</summary>
    public static void AddGenerated()
    {
        foreach (var tree in Trees)
        {
            foreach (var file in Directory.EnumerateFiles(s_generated, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(tree, Path.GetRelativePath(s_generated, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (file.EndsWith(".editorconfig", StringComparison.Ordinal) || file.EndsWith(".cs", StringComparison.Ordinal))
                    Subject.Write(target, Subject.Read(file).Replace(Trees[0] + "/", tree + "/"));
                else
                    System.IO.File.Copy(file, target, overwrite: true);
            }
        }
    }

    public static void Apply(Edit edit, string tree)
    {
        var file = Path.Combine(tree, edit.File);
        var text = Subject.Read(file);
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var before = edit.Before.Replace("\n", newline);
        if (text.IndexOf(before, StringComparison.Ordinal) is var at && at < 0)
            throw new Refusal($"{edit.File}: место правки не найдено");
        Subject.Write(file, text[..at] + edit.After.Replace("\n", newline) + text[(at + before.Length)..]);
    }
}
