// Память процесса компилятора. Он живёт секунды и почти ничего не освобождает, а сборка мусора забирала четверть его
// процессорного времени: граф весь жив, поэтому каждая сборка обходит его целиком. Здесь сборок просто нет, пока хватает
// выделенного заранее; когда бюджет кончится, среда сама вернётся к обычной сборке.
using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ILCompiler
{
    public static unsafe partial class CompilerMemory
    {
        private const long MaximumMegabytes = 16000, MinimumMegabytes = 256, WorthMegabytes = 1536;
        private const int LargeShare = 6;

        /// <summary>ILC_DIRECT_GC: пусто или 0 - как у обычного ILC, 1 - три четверти свободной памяти, если это не меньше полутора гигабайт, иначе мегабайты.</summary>
        public static void Prepare()
        {
            long megabytes = Environment.GetEnvironmentVariable("ILC_DIRECT_GC") switch
            {
                null or "" or "0" => 0,
                "1" => Math.Min(AvailableMegabytes(), MaximumMegabytes),
                string number => long.Parse(number, CultureInfo.InvariantCulture),
            };
            // Пока бюджет занят, жёсткий предел контейнера почти исчерпан, и после маленького бюджета среде не хватало места на саму сборку мусора.
            // С таким остатком памяти надёжнее обычный режим.
            if (Environment.GetEnvironmentVariable("ILC_DIRECT_GC") == "1" && megabytes < WorthMegabytes)
                return;
            if (megabytes >= MinimumMegabytes && OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("ILC_DIRECT_TEXT") != "0")
                CodePages.Enlarge();
            for (; megabytes >= MinimumMegabytes; megabytes = megabytes * 9 / 10)
            {
                try
                {
                    // Без отдельной доли для больших объектов среда берёт весь бюджет дважды.
                    // Если кончится любая из частей, одна полная сборка на большом графе стоит десяти секунд.
                    if (GC.TryStartNoGCRegion(megabytes << 20, (megabytes / LargeShare) << 20))
                    {
                        PhaseTimes.Count("gc.budget.mb", megabytes);
                        if (OperatingSystem.IsLinux())
                            HeapFeeder.Start(megabytes - megabytes / LargeShare, megabytes / LargeShare);
                        return;
                    }
                }
                catch (ArgumentOutOfRangeException)
                {
                    // Столько среда не даёт: пробуем меньше.
                }
            }
        }

        /// <summary>Постоянный компилятор ответил и ждёт правки: память сборки возвращается системе.</summary>
        public static void Release()
        {
            HeapFeeder.Stop();
            lock (s_ending)
            {
                if (Unlimited)
                    GC.EndNoGCRegion();
            }
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        // Предел среды это память машины или три четверти предела контейнера. Среда берёт на двадцатую часть больше, чем у неё просят,
        // а неудачная попытка оставляет занятым то, что успела взять, и следующая получает уже намного меньше: первая просьба должна проходить.
        private static long AvailableMegabytes()
        {
            long limit = (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20) * 93 / 100;
            return OperatingSystem.IsLinux() ? Math.Min(limit, FreeMemory.Megabytes() / 4 * 3) : limit * 3 / 4;
        }

        private static readonly object s_ending = new();

        /// <summary>Память машины кончается: дальше со сборками, как у обычного ILC. Медленно, зато система не убьёт ни нас, ни соседа.</summary>
        internal static void GiveUp()
        {
            lock (s_ending)
            {
                if (!Unlimited)
                    return;
                GC.EndNoGCRegion();
            }
            PhaseTimes.Count("gc.gave.up");
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        private static bool Unlimited => System.Runtime.GCSettings.LatencyMode == System.Runtime.GCLatencyMode.NoGCRegion;
    }
}
