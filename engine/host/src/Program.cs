using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;

[assembly: IgnoresAccessChecksTo("Microsoft.Build")]
[assembly: IgnoresAccessChecksTo("Microsoft.Build.Framework")]

namespace System.Runtime.CompilerServices
{
    /// <summary>Рантайм узнаёт атрибут по имени и открывает сборке internal-члены указанной сборки.</summary>
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    internal sealed class IgnoresAccessChecksToAttribute(string assemblyName) : Attribute
    {
        public string AssemblyName { get; } = assemblyName;
    }
}

namespace Sfah.Engine
{
    /// <summary>
    /// Процесс, в котором выполняются цели и задачи: <c>dotnet sfah-engine.dll --sdk папка</c>. Окружение у него то же, что у запроса.
    /// Команды приходят строками JSON, ответ пишется в файл из запроса, а в поток вывода идёт отметка о готовности:
    /// в сам поток могут писать и задачи.
    /// </summary>
    internal static class Program
    {
        public const string DoneMark = "\u0001sfah-done ";

        private static bool _isBusy;

        private static readonly StreamWriter s_output = new(Console.OpenStandardOutput()) { AutoFlush = true };

        /// <summary>Ответ записан.</summary>
        public static void Finish(string answer) => s_output.WriteLine(DoneMark + answer);

        internal static int Main(string[] args)
        {
            var sdk = Path.TrimEndingDirectorySeparator(args[Array.IndexOf(args, "--sdk") + 1]) + Path.DirectorySeparatorChar;
            AssemblyLoadContext.Default.Resolving += (context, name) =>
            {
                var path = string.IsNullOrEmpty(name.CultureName) ? Path.Combine(sdk, name.Name + ".dll") : Path.Combine(sdk, name.CultureName, name.Name + ".dll");
                return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
            };
            // То же задаёт dotnet, когда запускает MSBuild.
            // Проектам эта переменная видна как свойство. До SDK 11 dotnet передавал путь с чертой на конце.
            Environment.SetEnvironmentVariable("MSBuildExtensionsPath", Version(sdk) >= 11 ? Path.TrimEndingDirectorySeparator(sdk) : sdk);
            Environment.SetEnvironmentVariable("MSBuildSDKsPath", sdk + "Sdks");
            Environment.SetEnvironmentVariable("DOTNET_HOST_PATH", Path.GetFullPath(Path.Combine(sdk, "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")));
            // Процессы для задач MSBuild ищет среди всех запущенных. Процесс убитого соседа ещё отвечает, но уже завершается, и задача бы сорвалась.
            Environment.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
            return Serve(sdk);
        }

        /// <summary>Первое число версии SDK.</summary>
        public static int Version(string sdk) => int.TryParse(Path.GetFileName(Path.TrimEndingDirectorySeparator(sdk)).Split('.')[0], out var major) ? major : 0;

        /// <summary>MSBuild ищет себя один раз и запоминает. Проектам переменная видна как свойство, а у dotnet build её нет.</summary>
        internal static void FindItself(string sdk)
        {
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", Path.Combine(sdk, "MSBuild.dll"));
            _ = Microsoft.Build.Shared.BuildEnvironmentHelper.Instance;
            Environment.SetEnvironmentVariable("MSBUILD_EXE_PATH", null);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Serve(string sdk)
        {
            FindItself(sdk);
            Console.SetOut(TextWriter.Null);
            using var host = new TargetHost(sdk);
            using var orders = new BlockingCollection<string>();
            new Thread(() =>
            {
                using var input = new StreamReader(Console.OpenStandardInput());
                while (input.ReadLine() is { } line)
                    orders.Add(line);
                // Воркера больше нет. Начатая сборка писала бы в те же папки, что и сборка следующего воркера.
                // Узлы с задачами закончат сами: их канал закроется. Завершить всё дерево процессов сразу .NET изнутри него не даёт.
                if (Volatile.Read(ref _isBusy))
                    Process.GetCurrentProcess().Kill();
                orders.CompleteAdding();
            }) { IsBackground = true, Name = "parent" }.Start();
            for (var isCompact = true; ;)
            {
                // После сборки процесс ждёт следующую, иногда долго. Память от разобранных проектов ему больше не нужна.
                if (!orders.TryTake(out var line, isCompact ? Timeout.Infinite : 1500))
                {
                    if (orders.IsCompleted)
                        break;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                    isCompact = true;
                    continue;
                }
                isCompact = false;
                Volatile.Write(ref _isBusy, true);
                var order = JsonSerializer.Deserialize(line, HostJson.Default.HostOrder)!;
                NativeCode.Begin(order.Answer);
                HostAnswer answer;
                try
                {
                    answer = order.Op switch
                    {
                        "build" => host.Build(order),
                        "evaluate" => host.Evaluate(order),
                        _ => throw new InvalidOperationException($"неизвестная операция {order.Op}"),
                    };
                }
                catch (Exception e)
                {
                    answer = new HostAnswer { Error = e.ToString() };
                }
                answer = NativeCode.Check(answer);
                using (var file = File.Create(order.Answer))
                    JsonSerializer.Serialize(file, answer, HostJson.Default.HostAnswer);
                Volatile.Write(ref _isBusy, false);
                Finish(order.Answer);
            }
            return 0;
        }
    }
}
