using System.Runtime.CompilerServices;
using System.Runtime.Loader;

[assembly: IgnoresAccessChecksTo("Microsoft.CodeAnalysis")]
[assembly: IgnoresAccessChecksTo("Microsoft.CodeAnalysis.CSharp")]

namespace System.Runtime.CompilerServices
{
    /// <summary>Рантайм узнаёт атрибут по имени и открывает сборке internal-члены указанной сборки.</summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
    {
        public string AssemblyName { get; } = assemblyName;
    }
}

namespace MemProfile
{
    internal static class Program
    {
        private const string Usage = """
            memprofile prepare <папка capture> <папка cases> <папка результатов компиляции>
            memprofile compile --roslyn <папка> [--parallel N] [--timeline файл] [--live файл] [--dump фаза,..] [--dump-inside фаза=мс] [--dump-dir папка]
                               [--touch фаза --touch-out файл] [--no-gc МБ] <папка case>...
            memprofile measure --label <имя> --runs <N> --out <файл> --roslyn <папка> (--case <папка> | --server <папка cases> --parallel N [--idle с --idle-log файл])
                               [--env K=V]... [--check <папка> --sums <файл> [--random проект]...]
            memprofile heap <дамп> [--touched файл] [--top N]
            memprofile areas <дамп> [--types файл] | --probe <дамп>
            memprofile methods <pid> <Тип.Метод>...
            memprofile noemit --roslyn <папка>
            memprofile errors --roslyn <папка>
            memprofile chart <файл.svg> (<заголовок> <timeline.tsv> <live.tsv>)...
            memprofile alloc <трасса.nettrace> [--dump дамп] [--top N]
            """;

        private static int Main(string[] args)
        {
            var options = new Options(args.Skip(1));
            switch (args.FirstOrDefault())
            {
                case "prepare": return Cases.Prepare(options.Rest[0], options.Rest[1], options.Rest[2]);
                case "measure": return Measure.Run(options);
                case "heap": return HeapReport.Run(options);
                case "areas": return Areas.Run(options);
                case "methods": return Methods.Run(options);
                case "chart":
                    File.WriteAllText(options.Rest[0], Chart.Draw([.. options.Rest.Skip(1)]));
                    return 0;
                case "alloc": return AllocReport.Run(options);
                case "compile":
                case "noemit":
                case "errors":
                    // Сборки компилятора лежат вне папки инструмента, поэтому варианты Roslyn меняются аргументом.
                    var roslyn = Path.GetFullPath(options.Get("--roslyn")!);
                    AssemblyLoadContext.Default.Resolving += (context, name) =>
                    {
                        var path = Path.Combine(roslyn, name.CultureName ?? "", name.Name + ".dll");
                        return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
                    };
                    return args[0] == "noemit" ? NoEmit.Run(roslyn) : args[0] == "errors" ? ErrorsOnly.Run(roslyn) : CompileHost.Run(options, roslyn);
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
    }

    /// <summary>Разбор аргументов: именованные со значением, флаги без него, остальное по порядку, после <c>--</c> — команда.</summary>
    internal sealed class Options
    {
        private static readonly HashSet<string> Flags = [];
        private readonly List<(string Name, string Value)> _named = [];

        public List<string> Rest { get; } = [];
        public List<string> Command { get; } = [];

        public Options(IEnumerable<string> args)
        {
            using var items = args.GetEnumerator();
            while (items.MoveNext())
            {
                if (items.Current == "--")
                {
                    while (items.MoveNext())
                        Command.Add(items.Current);
                }
                else if (Flags.Contains(items.Current))
                {
                    _named.Add((items.Current, ""));
                }
                else if (items.Current.StartsWith("--", StringComparison.Ordinal))
                {
                    var name = items.Current;
                    _named.Add((name, items.MoveNext() ? items.Current : throw new ArgumentException($"у {name} нет значения")));
                }
                else
                {
                    Rest.Add(items.Current);
                }
            }
        }

        public string? Get(string name) => _named.LastOrDefault(o => o.Name == name).Value;
        public IEnumerable<string> All(string name) => _named.Where(o => o.Name == name).Select(o => o.Value);
        public int Int(string name, int fallback) => Get(name) is { } value ? int.Parse(value) : fallback;
        public bool Has(string name) => Get(name) is not null;
    }
}
