using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using ILCompiler.DependencyAnalysis;
using ILCompiler.DependencyAnalysisFramework;
using ILCompiler.ObjectWriter;

using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace ILCompiler.DirectLink
{
    /// <summary>
    /// Точка входа: вместо объектного файла ILC пишет готовую программу. Включается переменной SFAH_DIRECT_LINK с путём к файлу,
    /// где по строке на аргумент записано то, что штатная сборка передаёт clang.
    ///   SFAH_DIRECT_LINK_CACHE  папка разобранных библиотек, off отключает; по умолчанию ~/.cache/sfah/direct-link
    ///   SFAH_DIRECT_SYMBOLS=1   таблица имён функций для perf и gdb
    ///   SFAH_DIRECT_TIMES=1     время этапов
    ///   SFAH_DIRECT_THREADS     число потоков
    /// </summary>
    public static class DirectLink
    {
        private const int KeptImages = 32;

        /// <summary>В постоянно живущем процессе собственная часть не читается второй раз даже из кеша.</summary>
        private static readonly ConcurrentDictionary<string, NativeImage> s_images = new(StringComparer.Ordinal);

        private static readonly string s_file = Environment.GetEnvironmentVariable("SFAH_DIRECT_LINK");
        private static Task<(LinkArguments Arguments, FastHash Fingerprint)> s_arguments;
        private static Task<LinkArguments> s_parsed;
        private static IEnumerable<string> s_exports;

        public static bool Enabled => !string.IsNullOrEmpty(s_file);

        /// <summary>Разбирает аргументы до компиляции: отказ из-за непонятного ключа не должен ждать её конца.</summary>
        /// <param name="roots">Корни, чьи методы UnmanagedCallersOnly видны снаружи программы; null, если экспорт не включён.</param>
        public static void Prepare(string exportsFile, string[] exports, IEnumerable<ICompilationRootProvider> roots)
        {
            if (!Enabled)
                return;
            // Перечисляется после компиляции: часть корней появляется только тогда.
            s_exports = roots == null ? exports : exports.Concat(roots.OfType<UnmanagedEntryPointsRootProvider>().Where(root => !root.Hidden)
                .SelectMany(root => root.ExportedMethods).Select(method => method.GetUnmanagedCallersOnlyExportName().ToString()));
            // Здесь только ждём разбора: сам он идёт с начала работы компилятора.
            (s_parsed ??= Task.Run(() => new LinkArguments(File.ReadAllLines(s_file), exportsFile))).GetAwaiter().GetResult();
        }

        /// <summary>Начинает читать библиотеки, пока компилятор разбирает IL.</summary>
        public static void Start(string exportsFile)
        {
            if (!Enabled)
                return;
            s_parsed = Task.Run(() => new LinkArguments(File.ReadAllLines(s_file), exportsFile));
            Task<LinkArguments> parsed = s_parsed;
            s_arguments = Task.Run(async () =>
            {
                LinkArguments arguments = await parsed;
                return (arguments, arguments.Fingerprint());
            });
        }

        /// <summary>Разметка окончена, порядок узлов ещё строится: одинаковые тела, метаданные и порядок таблиц от него не зависят.</summary>
        public static void Begin(NodeFactory factory)
        {
            if (Enabled && ParallelGraph.Enabled && !Resident.Enabled)
                ManagedPart.Begin(factory);
        }

        /// <summary>false, если компоновка нам не поручена и нужен обычный объектный файл.</summary>
        public static bool TryEmit(string path, IReadOnlyCollection<DependencyNode> nodes, NodeFactory factory, ObjectWritingOptions options, IObjectDumper dumper, Logger logger)
        {
            if (!Enabled)
                return false;
            if (s_arguments == null)
                throw new LinkRefusal("аргументы компоновщика не разобраны");
            if (factory.Target.Architecture != TargetArchitecture.X64 || factory.Target.OperatingSystem != TargetOS.Linux)
                throw new LinkRefusal($"поддержан только linux-x64, а не {factory.Target.OperatingSystem}-{factory.Target.Architecture}");
            if (!factory.CompilationModuleGroup.IsSingleFileCompilation)
                throw new LinkRefusal("сборка из нескольких объектных файлов не поддержана");
            if (options.HasFlag(ObjectWritingOptions.ControlFlowGuard))
                throw new LinkRefusal("Control Flow Guard не поддержан");
            if (options.HasFlag(ObjectWritingOptions.GenerateDebugInfo))
                logger.LogMessage("Отладочные сведения DWARF не записываются: для имён функций есть SFAH_DIRECT_SYMBOLS=1");

            var timer = new LinkTimer();
            int parallelism = int.TryParse(Environment.GetEnvironmentVariable("SFAH_DIRECT_THREADS"), out int threads) && threads > 0 ? threads : Environment.ProcessorCount;
            var managed = new ManagedPart(nodes, factory, parallelism, dumper, timer);
            (LinkArguments arguments, FastHash fingerprint) = s_arguments.GetAwaiter().GetResult();
            string[] exports = [.. s_exports.Distinct().Order(StringComparer.Ordinal)], defined = managed.Defined, wanted = managed.Wanted;
            timer.Mark("отбор узлов");
            Task<NativeImage> loading = Task.Run(() => Native(arguments, fingerprint, wanted, defined, exports, managed.ThreadSize, managed.ThreadAlignment));
            try
            {
                managed.Build(dumper);
            }
            catch
            {
                // Отказ собственной части понятнее, если отказали обе.
                loading.Wait();
                throw;
            }
            NativeImage native = loading.GetAwaiter().GetResult();
            if (!managed.Wanted.SequenceEqual(wanted))
                native = Native(arguments, fingerprint, managed.Wanted, defined, exports, managed.ThreadSize, managed.ThreadAlignment);
            managed.SetNative(native);
            timer.Mark("собственная часть");
            try
            {
                ProgramWriter.Write(path, native, managed, parallelism, Environment.GetEnvironmentVariable("SFAH_DIRECT_SYMBOLS") == "1", timer);
            }
            catch
            {
                // Недописанная программа не должна попасть кому-то в руки.
                File.Delete(path);
                throw;
            }
            if (Environment.GetEnvironmentVariable("SFAH_DIRECT_TIMES") == "1")
                Console.Error.WriteLine($"прямая компоновка: {timer}");
            return true;
        }

        private static NativeImage Native(LinkArguments arguments, FastHash fingerprint, string[] wanted, string[] defined, string[] exports, int threadSize, int threadAlignment)
        {
            FastHash hash = FastHash.Create();
            hash.Add(fingerprint);
            hash.Add(NativeImage.FormatVersion);
            foreach (string[] names in new[] { wanted, defined, exports })
            {
                hash.Add((ulong)names.Length);
                foreach (string name in names)
                    hash.Add(name);
            }
            hash.Add((ulong)threadSize);
            hash.Add((ulong)threadAlignment);
            string key = hash.ToString();
            if (s_images.TryGetValue(key, out NativeImage image))
                return image;

            string directory = Environment.GetEnvironmentVariable("SFAH_DIRECT_LINK_CACHE");
            if (string.IsNullOrEmpty(directory))
            {
                string root = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
                directory = Path.Combine(string.IsNullOrEmpty(root) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache") : root, "sfah/direct-link");
            }
            string path = directory == "off" ? null : Path.Combine(directory, key);
            if (path != null)
                image = Load(path);
            if (image == null)
            {
                image = NativeLinker.Link(arguments, wanted, defined, exports, threadSize, threadAlignment);
                if (path != null)
                    Save(directory, path, image);
            }
            s_images[key] = image;
            return image;
        }

        private static NativeImage Load(string path)
        {
            try
            {
                byte[] data = File.ReadAllBytes(path);
                NativeImage image = NativeImage.Deserialize(data);
                if (image != null)
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                return image;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Кеш необязателен: если записать его нельзя, следующая сборка разберёт библиотеки заново.</summary>
        private static void Save(string directory, string path, NativeImage image)
        {
            try
            {
                Directory.CreateDirectory(directory);
                string temporary = $"{path}.{Environment.ProcessId}.tmp";
                File.WriteAllBytes(temporary, image.Serialize());
                File.Move(temporary, path, overwrite: true);
                foreach (FileInfo old in new DirectoryInfo(directory).GetFiles().OrderByDescending(file => file.LastWriteTimeUtc).Skip(KeptImages))
                    old.Delete();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
