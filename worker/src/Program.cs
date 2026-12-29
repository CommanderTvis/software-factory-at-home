using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Sfah.Worker.Engine;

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

namespace Sfah.Worker
{
    /// <summary>
    /// Воркер Roslyn. Один процесс на версию компилятора:
    /// <c>dotnet sfah-worker-roslyn.dll --roslyn папка --sdk версия --dotnet путь
    /// --pipe имя --cache папка --cores число --parallel число --memory байты</c>. <c>--parallel 0</c>: число компиляций не ограничено.
    /// </summary>
    internal static class Program
    {
        internal static int Main(string[] args)
        {
            string Option(string name)
            {
                var index = Array.IndexOf(args, name);
                return index >= 0 && index + 1 < args.Length ? args[index + 1]
                    : name == "--cores" ? Environment.ProcessorCount.ToString()
                    : throw new ArgumentException($"не задан {name}");
            }

            // Roslyn с патчами лежит рядом с воркером, а сателлитные сборки с переводами берутся из SDK.
            // Обработчик ставится до первого обращения к типам Roslyn.
            var roslyn = Option("--roslyn");
            if (NativeCode.Known is null)
                AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                var path = string.IsNullOrEmpty(name.CultureName)
                    ? Path.Combine(AppContext.BaseDirectory, name.Name + ".dll")
                    : Path.Combine(roslyn, name.CultureName, name.Name + ".dll");
                // Остальное берётся из самого SDK: он на две папки выше Roslyn.
                if (string.IsNullOrEmpty(name.CultureName) && !File.Exists(path))
                    path = Path.GetFullPath(Path.Combine(roslyn, "..", "..", name.Name + ".dll"));
                return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
            };
            return Serve(roslyn, Option);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Serve(string roslyn, Func<string, string> option)
        {
            var host = new CompilerHost(
                roslyn, option("--cache"), option("--dotnet"), option("--sdk"),
                int.Parse(option("--cores")), int.Parse(option("--parallel")), long.Parse(option("--memory")), OperatingSystem.IsWindows() ? "" : Path.GetDirectoryName(option("--pipe")) ?? "");
            var sdk = Path.GetFullPath(Path.Combine(roslyn, "..", ".."));
            var directory = Path.Combine(option("--cache"), "engine", option("--sdk"));
            var hosts = new Hosts(option("--dotnet"), sdk, directory);
            var engine = new BuildEngine(host, hosts, directory, option("--sdk"));
            // Каждый байт — новая доля ядер машины. Канал ввода держит открытым демон. Когда он закрылся, демона нет,
            // и воркер не должен оставаться в памяти.
            new Thread(() =>
            {
                using var input = Console.OpenStandardInput();
                while (input.ReadByte() is >= 0 and var cores)
                    host.SetCores(cores);
                Environment.Exit(0);
            }) { IsBackground = true, Name = "parent" }.Start();
            return new Server(host, engine, new ProjectEvaluator(hosts), hosts, option("--pipe")).Run();
        }
    }
}
