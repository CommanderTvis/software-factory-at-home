// Память кучи обнуляется заранее отдельным потоком. Куча здесь только растёт, и потоки компиляции подходили к каждой новой странице в 2 МБ
// одновременно: каждый обнулял свою копию, в дело шла одна, на это уходила двенадцатая часть процессорного времени. Теперь впереди выделения
// всегда лежит готовый запас. То же с таблицей карт: барьер записи сначала читает её страницу и только потом пишет, а это два прерывания на страницу
// и остановка всех ядер ради сброса адресов. На содержимое кучи поток не влияет: не успел - страницу, как обычно, обнулит тот, кто пришёл первым.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace ILCompiler
{
    internal static unsafe partial class HeapFeeder
    {
        private const ulong Page = 2 << 20, Region = 4 << 20;
        private const ulong Ahead = 16, Near = 8; // областей
        private const ulong AheadLarge = 16 << 20;
        private const long LookEvery = 16 << 20;
        private const int HugePage = 14, PopulateWrite = 23; // MADV_HUGEPAGE, MADV_POPULATE_WRITE
        private static volatile bool s_stop;

        private struct Large
        {
            public ulong Start, End, Ready;

            /// <summary>Готовит страницы до front + ahead; true, если было что готовить.</summary>
            public bool Feed(ulong front)
            {
                if (Ready >= Math.Min(Start + front + AheadLarge, End))
                    return false;
                ulong size = Math.Min(Region, End - Ready);
                Ready = Populate(Ready, size) ? Ready + size : End;
                return true;
            }
        }

        public static void Stop() => s_stop = true;

        /// <summary>Вызывается сразу после начала работы без сборок, пока поток один.</summary>
        public static void Start(long smallMegabytes, long largeMegabytes)
        {
            // Первый большой объект попадает в начальную область кучи на 32 МБ, остальные за ней в запасённую.
            ulong small = AddressOf(new object()), firstLarge = AddressOf(GC.AllocateUninitializedArray<byte>(100_000));
            var tables = new List<(ulong Start, ulong Size)>();
            Large large = default;
            bool down = false;
            foreach ((ulong start, ulong end) in Writable())
            {
                ulong size = end - start;
                bool heap = small >= start && small < end;
                if (heap)
                    down = (small & ~(Region - 1)) + 2 * Region > end;
                if (heap || size >= (ulong)largeMegabytes << 20)
                    _ = madvise((void*)Up(start), (nuint)(Down(end) - Up(start)), HugePage);
                if (!heap && size >= (ulong)largeMegabytes << 20 && size < ((ulong)largeMegabytes << 20) * 2)
                    large = new Large { Start = Up(start), Ready = Up(start), End = Down(end) };
                // Таблицы среды о куче: одна карта на 2 КБ кучи.
                else if (!heap && size >= 1 << 20 && size < 64 << 20 && !(firstLarge >= start && firstLarge < end))
                    tables.Add((start, size));
            }
            const ulong Initial = 32 << 20;
            _ = madvise((void*)(firstLarge & ~(Initial - 1)), (nuint)Initial, HugePage);
            new Thread(() =>
            {
                foreach ((ulong start, ulong size) in tables)
                    _ = Populate(start, size);
                Run(small, down, large, smallMegabytes << 20);
            }, 256 << 10) { IsBackground = true, Name = "memory" }.Start();
        }

        // Поток заодно следит, не кончается ли память машины: пока сборок нет, остановить рост некому.
        // Среда берёт области малых объектов длинными рядами соседних, то вверх, то вниз, и изредка перескакивает на новое место.
        // Поэтому запас готовится от последней занятой области в ту сторону, куда среда шла до сих пор.
        private static void Run(ulong small, bool down, Large large, long smallBytes)
        {
            const ulong Initial = 32 << 20;
            var ready = new HashSet<ulong>();
            ulong current = small / Region, largeFront = 0;
            long known = 0, looked = 0;
            int collections = GC.CollectionCount(0);
            // Бюджет считался от памяти, свободной в начале, а её берут и соседи. Запас нужен на то, чтобы успеть остановиться и собрать мусор.
            // ILC_DIRECT_RESERVE задаёт его в мегабайтах: с огромным запасом проверка видит, что сборка дойдёт до конца и после отказа от режима.
            long reserve = long.TryParse(Environment.GetEnvironmentVariable("ILC_DIRECT_RESERVE"), out long set) ? set : Math.Clamp(FreeMemory.TotalMegabytes() / 10, 128, 2048);
            while (!s_stop && GC.CollectionCount(0) == collections)
            {
                long total = GC.GetTotalAllocatedBytes();
                if (total - known >= (long)Region)
                {
                    known = total;
                    // Свежий кусок показывает, какая область занята сейчас.
                    ulong now = AddressOf(GC.AllocateUninitializedArray<byte>(8 << 10)) / Region;
                    if (now != current)
                    {
                        if ((now > current ? now - current : current - now) <= Near)
                            down = now < current;
                        current = now;
                    }
                }
                if (total - looked >= LookEvery)
                {
                    looked = total;
                    ulong last = AddressOf(GC.AllocateUninitializedArray<byte>(100_000));
                    if (last >= large.Start && last < large.End)
                        largeFront = last - large.Start;
                    // Когда одна часть бюджета кончается раньше другой, среда при жёстком пределе памяти может не найти места и упасть:
                    // незанятый остаток второй части числится за ней. Поэтому из режима выходим сами и заранее.
                    if (FreeMemory.Megabytes() < reserve || total - (long)largeFront > smallBytes - 3 * LookEvery
                        || large.End != 0 && large.Start + largeFront + Initial > large.End)
                    {
                        CompilerMemory.GiveUp();
                        return;
                    }
                }
                if (!Next() && !large.Feed(largeFront))
                    Thread.Sleep(1);
            }

            bool Next()
            {
                for (ulong i = 0; i <= Ahead; i++)
                {
                    ulong region = down ? current - i : current + i;
                    if (!ready.Add(region))
                        continue;
                    // Чего среда не заняла, то и подготовить нельзя: на этом ряд кончается.
                    if (Populate(region * Region, Region))
                        return true;
                }
                return false;
            }
        }

        private static bool Populate(ulong start, ulong size) => madvise((void*)start, (nuint)size, PopulateWrite) == 0;
        private static ulong Up(ulong address) => (address + Page - 1) & ~(Page - 1);
        private static ulong Down(ulong address) => address & ~(Page - 1);
        private static ulong AddressOf(object value) => (ulong)*(nint*)Unsafe.AsPointer(ref value);

        /// <summary>Безымянные участки памяти процесса, в которые можно писать.</summary>
        private static List<(ulong Start, ulong End)> Writable()
        {
            var result = new List<(ulong, ulong)>();
            foreach (string line in File.ReadLines("/proc/self/maps"))
            {
                int dash = line.IndexOf('-'), space = line.IndexOf(' ');
                if (!line.AsSpan(space + 1).StartsWith("rw-p 00000000 00:00 0") || line.AsSpan(space + 22).Trim().Length != 0)
                    continue;
                result.Add((ulong.Parse(line.AsSpan(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    ulong.Parse(line.AsSpan(dash + 1, space - dash - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            }
            return result;
        }

        [DllImport("libc")]
        private static extern int madvise(void* address, nuint length, int advice);
    }
}
