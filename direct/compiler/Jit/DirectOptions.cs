// Настройки генератора из окружения. Нужны разработке и сверке с RyuJIT.
//   SFAH_DIRECT_JIT=1          собирать методы нашим генератором, остальные отдавать RyuJIT
//   SFAH_DIRECT_NOFALLBACK=1   неподдержанный метод — ошибка сборки
//   SFAH_DIRECT_ONLY=текст     только методы, в имени которых есть текст; «xxxxxxxx-yyyyyyyy» — диапазон хешей имён
//                              «@async» — только методы с соглашением async, «@sync» — только остальные
//   SFAH_DIRECT_LOG=файл       строка на метод: ours или причина отказа
//   SFAH_DIRECT_CHECK=1        проверять распределение регистров каждого метода
//   SFAH_DIRECT_MOVES=1        перекладывать инструкции в новый массив на каждой новой: программа обязана выйти той же байт в байт (в 20 раз медленнее)
//   SFAH_DIRECT_STRICT=1       внутренняя ошибка роняет сборку
//   SFAH_DIRECT_DUMP=текст     напечатать представление методов с этим текстом в имени
//   SFAH_DIRECT_TRACE=папка    записать весь путь метода через генератор, файл JSON на метод; методы выбирает SFAH_DIRECT_DUMP, без него — все
//   SFAH_DIRECT_STAGES=1       печатать и после каждого шага оптимизатора
using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

using ILCompiler;
using Internal.TypeSystem;

namespace Sfah.Direct
{
    internal static class DirectOptions
    {
        public static readonly bool Enabled = Environment.GetEnvironmentVariable("SFAH_DIRECT_JIT") is "1";
        public static readonly bool NoFallback = Environment.GetEnvironmentVariable("SFAH_DIRECT_NOFALLBACK") is "1";
        public static readonly bool NoInline = Environment.GetEnvironmentVariable("SFAH_DIRECT_NOINLINE") is "1";
        /// <summary>Внутренняя ошибка роняет сборку, а не отдаёт метод RyuJIT.</summary>
        public static readonly bool Strict = Environment.GetEnvironmentVariable("SFAH_DIRECT_STRICT") is "1";
        public static readonly bool Stages = Environment.GetEnvironmentVariable("SFAH_DIRECT_STAGES") is "1";
        public static readonly bool Check = Environment.GetEnvironmentVariable("SFAH_DIRECT_CHECK") is "1";
        /// <summary>Папка для записей; null — их нет.</summary>
        public static readonly string Trace = Environment.GetEnvironmentVariable("SFAH_DIRECT_TRACE") is { Length: > 0 } folder ? Path.GetFullPath(folder) : null;
        private static readonly string[] s_dump = Environment.GetEnvironmentVariable("SFAH_DIRECT_DUMP") is { Length: > 0 } texts ? texts.Split(';', StringSplitOptions.RemoveEmptyEntries) : null;
        private static readonly string s_only = Environment.GetEnvironmentVariable("SFAH_DIRECT_ONLY");
        private static readonly uint s_lo, s_hi;
        private static readonly bool s_range;
        private static readonly StreamWriter s_log = Environment.GetEnvironmentVariable("SFAH_DIRECT_LOG") is { Length: > 0 } file ? new StreamWriter(file) { AutoFlush = true } : null;
        private static readonly Lock s_lock = new();

        public static int Ours, Refused;

        static DirectOptions()
        {
            if (s_only != null && Regex.Match(s_only, "^([0-9a-f]{8})-([0-9a-f]{8})$") is { Success: true } range)
            {
                s_range = true;
                s_lo = uint.Parse(range.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                s_hi = uint.Parse(range.Groups[2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            }
        }

        /// <summary>FNV-1a от имени метода: одинаков во всех запусках, по нему сверка делит методы пополам.</summary>
        public static uint HashOf(string name)
        {
            uint hash = 2166136261;
            foreach (char c in name)
                hash = (hash ^ c) * 16777619;
            // Старшие биты FNV у похожих имён почти одинаковы, а делим мы по ним.
            hash ^= hash >> 15;
            hash *= 0x2c1b3c6d;
            return hash ^ (hash >> 12);
        }

        public static bool Selects(MethodDesc method)
        {
            if (s_only == null)
                return true;
            // Только методы с соглашением async или только остальные.
            if (s_only is "@async" or "@sync")
                return method.IsAsyncCall() == (s_only == "@async");
            string name = method.ToString();
            if (!s_range)
                return name.Contains(s_only, StringComparison.Ordinal);
            uint hash = HashOf(name);
            return hash >= s_lo && hash <= s_hi;
        }

        /// <summary>Печатать ли метод: тексты перечислены через «;».</summary>
        public static bool Dumps(MethodDesc method) => s_dump != null && Array.Exists(s_dump, method.ToString().Contains);

        public static bool Traces(MethodDesc method) => Trace != null && (s_dump == null || Dumps(method));

        public static void Log(MethodDesc method, string refusal)
        {
            Interlocked.Increment(ref refusal == null ? ref Ours : ref Refused);
            if (s_log == null)
                return;
            string name = method.ToString();
            lock (s_lock)
                s_log.WriteLine($"{HashOf(name):x8}\t{(refusal == null ? "ours" : "fallback")}\t{refusal}\t{name}");
        }
    }
}
