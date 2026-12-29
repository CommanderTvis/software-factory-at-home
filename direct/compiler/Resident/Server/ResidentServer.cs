// SFAH_DIRECT_RESIDENT=1: первая сборка идёт в отдельном процессе, который остаётся в памяти и при следующем запуске с теми же
// аргументами обновляет только изменившееся. Сам запуск это клиент: передаёт запрос и печатает ответ.
//   SFAH_DIRECT_RESIDENT_LOG   файл, куда каждый запуск дописывает строку: update и миллисекунды или full и причина
//   SFAH_DIRECT_RESIDENT_IDLE  через сколько минут без запросов процесс завершается, по умолчанию 15
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

using ILCompiler.DependencyAnalysisFramework;

namespace ILCompiler
{
    internal static partial class ResidentServer
    {
        private const string Variable = "SFAH_DIRECT_RESIDENT", LogVariable = "SFAH_DIRECT_RESIDENT_LOG", IdleVariable = "SFAH_DIRECT_RESIDENT_IDLE";
        private const string ServerPrefix = "server:";
        // Код ответа «нужна полная сборка».
        private const int FullRequired = int.MinValue;

        /// <summary>Сборка, готовая к обновлению. Нет её — процесс завершается сразу после ответа.</summary>
        public static ResidentSession Session;
        /// <summary>Что мешает обновлять эту сборку.</summary>
        public static string Obstacle;

        public static int Run(string[] args, Func<int> build)
        {
            string mode = Environment.GetEnvironmentVariable(Variable);
            if (string.IsNullOrEmpty(mode) || mode == "0" || !OperatingSystem.IsLinux())
                return build();
            if (Missing() is string missing)
            {
                Say($"процесс не останется в памяти: {missing}");
                return build();
            }
            if (mode.StartsWith(ServerPrefix, StringComparison.Ordinal))
                return Serve(mode.Substring(ServerPrefix.Length), args, build);
            try
            {
                if (Request(args) is int code)
                    return code;
            }
            catch (Exception e) when (e is IOException or SocketException or UnauthorizedAccessException or InvalidOperationException)
            {
                Explain("нет связи с постоянным процессом: " + e.Message);
            }
            return build();
        }

        /// <summary>Обновление рассчитано на все три наши части сразу; отладочные журналы пишет только полная сборка.</summary>
        private static string Missing()
        {
            static string Get(string name) => Environment.GetEnvironmentVariable(name);
            if (!DirectLink.DirectLink.Enabled)
                return "не задан SFAH_DIRECT_LINK";
            if (!ParallelGraph.Enabled)
                return "не задан ILC_DIRECT_GRAPH";
            if (Get("SFAH_DIRECT_JIT") != "1")
                return "не задан SFAH_DIRECT_JIT";
            foreach (string name in new[] { "SFAH_DIRECT_ONLY", "SFAH_DIRECT_LOG", "SFAH_DIRECT_TRACE", "SFAH_DIRECT_DUMP", "ILC_NODES" })
            {
                if (!string.IsNullOrEmpty(Get(name)))
                    return "задан " + name;
            }
            return null;
        }

        private static void Say(string text) => Console.Out.WriteLine("прямой компилятор: " + text);

        private static void Explain(string reason)
        {
            Log("full", reason);
            Say("полная сборка, потому что " + reason.ReplaceLineEndings(" "));
        }

        // Клиент.

        private static int? Request(string[] args)
        {
            string path = SocketPath(args);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using Socket connection = (attempt == 0 ? TryConnect(path) : null) ?? Start(path, args);
                if (connection == null)
                    return null;
                using var stream = new NetworkStream(connection);
                using var reader = new BinaryReader(stream);
                using var writer = new BinaryWriter(stream);
                writer.Write(Identity(args));
                writer.Flush();
                int code;
                string outcome, output, errors;
                try
                {
                    code = reader.ReadInt32();
                    outcome = reader.ReadString();
                    output = reader.ReadString();
                    errors = reader.ReadString();
                }
                catch (IOException)
                {
                    Explain("постоянный процесс завершился");
                    return null;
                }
                if (code == FullRequired)
                {
                    Explain(outcome);
                    continue;
                }
                if (outcome.Length > 0)
                    Log("update", outcome);
                Console.Out.Write(output);
                Console.Error.Write(errors);
                return code;
            }
            return null;
        }

        private static Socket Start(string path, string[] args)
        {
            var info = new ProcessStartInfo(Environment.ProcessPath) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in args)
                info.ArgumentList.Add(arg);
            info.Environment[Variable] = ServerPrefix + path;
            using Process server = Process.Start(info);
            for (var wait = Stopwatch.StartNew(); wait.Elapsed < TimeSpan.FromSeconds(20) && !server.HasExited; Thread.Sleep(5))
            {
                if (TryConnect(path) is Socket started)
                    return started;
            }
            return null;
        }

        private static Socket TryConnect(string path)
        {
            if (!File.Exists(path))
                return null;
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Connect(new UnixDomainSocketEndPoint(path));
                return socket;
            }
            catch (SocketException)
            {
                socket.Dispose();
                return null;
            }
        }

        // Папка доступна только владельцу: сервер исполняет запросы с его правами.
        private static string SocketPath(string[] args)
        {
            const UnixFileMode Mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            string directory = Path.Combine(Path.GetTempPath(), "sfah-direct-" + Environment.UserName);
            Directory.CreateDirectory(directory, Mine);
            if (File.GetUnixFileMode(directory) != Mine)
                throw new UnauthorizedAccessException($"папка {directory} открыта другим пользователям");
            return Path.Combine(directory, Hash(Environment.CurrentDirectory + "\n" + string.Join('\n', args)).Substring(0, 24));
        }

        private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        private static IEnumerable<string> Expand(string[] args) => args.SelectMany(a => a.StartsWith('@') && File.Exists(a.Substring(1)) ? File.ReadAllLines(a.Substring(1)) : [a]);

        /// <summary>Всё, от чего зависит результат, кроме отслеживаемых сборок: аргументы, компилятор, окружение, остальные файлы.</summary>
        private static string Identity(string[] args)
        {
            var text = new StringBuilder();
            text.AppendLine(Environment.CurrentDirectory);
            foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().OrderBy(v => (string)v.Key, StringComparer.Ordinal))
            {
                var name = (string)variable.Key;
                if (name is not (Variable or LogVariable or IdleVariable or "ILC_PHASES" or "SFAH_DIRECT_TIMES")
                    && (name.StartsWith("DOTNET_", StringComparison.Ordinal) || name.StartsWith("COMPlus_", StringComparison.Ordinal) || name.StartsWith("ILC_", StringComparison.Ordinal) || name.StartsWith("SFAH_DIRECT_", StringComparison.Ordinal)))
                    text.AppendLine($"{name}={variable.Value}");
            }
            foreach (string file in Directory.GetFiles(AppContext.BaseDirectory).Order(StringComparer.Ordinal))
                AppendStamp(text, file);
            string[] arguments = [.. Expand(args)];
            foreach (string argument in arguments)
            {
                text.AppendLine(argument);
                // Это пишет сам компилятор.
                if (argument.StartsWith("-o:", StringComparison.Ordinal) || argument.StartsWith("--out:", StringComparison.Ordinal) || argument.StartsWith("--exportsfile:", StringComparison.Ordinal))
                    continue;
                string path = argument.StartsWith('-') ? argument.Substring(argument.IndexOf(':') + 1) : argument;
                if (path.Contains('*'))
                {
                    string directory = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (Directory.Exists(directory))
                    {
                        foreach (string file in Directory.GetFiles(directory, Path.GetFileName(path)).Order(StringComparer.Ordinal))
                            AppendInput(text, file);
                    }
                }
                else
                {
                    AppendInput(text, path);
                }
            }
            string link = Environment.GetEnvironmentVariable("SFAH_DIRECT_LINK");
            AppendStamp(text, link);
            if (File.Exists(link))
            {
                foreach (string line in File.ReadAllLines(link))
                    AppendStamp(text, line.Trim('"'));
            }
            return Hash(text.ToString());
        }

        /// <summary>Сборки не из пакетов сервер сравнивает сам, здесь важно только, что файл есть.</summary>
        private static void AppendInput(StringBuilder text, string path)
        {
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                if (ResidentFiles.IsTracked(path))
                {
                    text.AppendLine($"{path} {File.Exists(path)}");
                    return;
                }
                AppendStamp(text, Path.ChangeExtension(path, ".pdb"));
            }
            AppendStamp(text, path);
        }

        private static void AppendStamp(StringBuilder text, string path)
        {
            if (path.Length == 0 || path.StartsWith('-') || !File.Exists(path))
                return;
            ResidentFiles.Stamp stamp = ResidentFiles.StampOf(path);
            text.AppendLine($"{path} {stamp.Written.Ticks} {stamp.Size}");
        }

        private static void Log(string outcome, string details)
        {
            string path = Environment.GetEnvironmentVariable(LogVariable);
            if (path != null)
                File.AppendAllText(path, $"{outcome}\t{details.ReplaceLineEndings(" ")}\n");
        }

        // Сервер.

        private static int Serve(string path, string[] args, Func<int> build)
        {
            _ = setsid();
            Resident.Enabled = true;
            string identity = Identity(args);
            TimeSpan idle = TimeSpan.FromMinutes(double.TryParse(Environment.GetEnvironmentVariable(IdleVariable), System.Globalization.CultureInfo.InvariantCulture, out double minutes) ? minutes : 15);

            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            File.Delete(path);
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen();

            // Ответ полной сборки: предупреждения повторяются и после обновлений, их набор там обязан быть тем же.
            string output = null, errors = null;
            while (true)
            {
                if (!listener.Poll(idle, SelectMode.SelectRead))
                {
                    File.Delete(path);
                    return 0;
                }
                using Socket connection = listener.Accept();
                using var stream = new NetworkStream(connection);
                using var reader = new BinaryReader(stream);
                using var writer = new BinaryWriter(stream);
                string requested;
                try
                {
                    requested = reader.ReadString();
                }
                catch (IOException)
                {
                    // Клиента прервали до запроса.
                    continue;
                }

                int code;
                string outcome = "";
                bool first = output == null;
                if (requested != identity)
                {
                    code = FullRequired;
                    outcome = "изменились аргументы, компилятор, окружение или файлы, кроме сборок проекта";
                }
                else if (first)
                {
                    var outputText = new StringWriter();
                    var errorText = new StringWriter();
                    Console.SetOut(outputText);
                    Console.SetError(errorText);
                    code = build();
                    if (Obstacle != null)
                        Say($"процесс не останется в памяти: {Obstacle}");
                    output = outputText.ToString();
                    errors = errorText.ToString();
                }
                else
                {
                    code = Update(out outcome);
                }

                bool stop = code != 0 || Session == null;
                // Место освобождается до ответа: клиент сразу запустит на нём новый сервер.
                if (stop)
                    File.Delete(path);
                try
                {
                    writer.Write(code);
                    writer.Write(outcome);
                    writer.Write(code == FullRequired ? "" : output);
                    writer.Write(code == FullRequired ? "" : errors);
                    writer.Flush();
                }
                catch (IOException)
                {
                    // Клиента прервали, но программа записана и обновлять её можно дальше.
                }
                connection.Dispose();
                if (stop)
                {
                    // Обычный выход ждёт потоки и освобождает гигабайты по частям, а новый процесс уже собирает.
                    _exit(0);
                }
                if (first)
                    Session.Prepare();
                CompilerMemory.Release();
            }
        }

        private static int Update(out string outcome)
        {
            long start = Stopwatch.GetTimestamp();
            PhaseTimes.Reset();
            try
            {
                Session.Update();
            }
            catch (Exception e)
            {
                // Любая ошибка здесь это повод собрать начисто, а не ошибка сборки.
                while (e is AggregateException { InnerException: Exception inner })
                    e = inner;
                outcome = e is FullBuildRequiredException ? e.Message : e.ToString();
                return FullRequired;
            }
            PhaseTimes.Write();
            outcome = $"{(int)Stopwatch.GetElapsedTime(start).TotalMilliseconds} {Session.Compiled}";
            return 0;
        }

        [LibraryImport("libc")]
        private static partial int setsid();

        [LibraryImport("libc")]
        private static partial void _exit(int code);
    }
}
