// Память кучи обнуляется заранее отдельным потоком. Куча здесь только растёт, и потоки компиляции подходили к каждой новой странице в 2 МБ
// одновременно: каждый обнулял свою копию, в дело шла одна, на это уходила двенадцатая часть процессорного времени. Теперь впереди выделения
// всегда лежит готовый запас (области по 4 МБ среда берёт от конца кучи к началу). То же с таблицей карт: барьер записи сначала читает её страницу и только потом пишет, а это два прерывания на страницу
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
        private const ulong Page = 2 << 20, Chunk = 4 << 20; // Chunk равен области кучи.
        private const ulong AheadSmall = 64 << 20, AheadLarge = 16 << 20;
        private const int Protection = 14, PopulateWrite = 23; // MADV_HUGEPAGE, MADV_POPULATE_WRITE
        private static volatile bool s_stop;

        /// <summary>Участок памяти, который среда занимает подряд: большие объекты вверх, малые вниз.</summary>
        private struct Range
        {
            public ulong Start, End;
            /// <summary>Сколько байтов от начала движения уже готово.</summary>
            public ulong Ready;
            public bool Down;

            /// <summary>Готовит страницы до front + ahead; true, если было что готовить.</summary>
            public bool Feed(ulong front, ulong ahead)
            {
                ulong size = End - Start;
                if (Ready >= Math.Min(front + ahead, size))
                    return false;
                ulong chunk = Math.Min(Chunk, size - Ready);
                ulong at = Down ? End - Ready - chunk : Start + Ready;
                Ready = madvise((void*)at, (nuint)chunk, PopulateWrite) == 0 ? Ready + chunk : size;
                return true;
            }
        }

        public static void Stop() => s_stop = true;

        /// <summary>Вызывается сразу после начала работы без сборок, пока поток один.</summary>
        public static void Start(long largeMegabytes)
        {
            // Первый большой объект попадает в начальную область кучи на 32 МБ, остальные за ней в запасённую.
            ulong small = AddressOf(new object()), firstLarge = AddressOf(GC.AllocateUninitializedArray<byte>(100_000));
            List<(ulong Start, ulong End)> writable = Writable();
            Range heap = default, large = default;
            foreach ((ulong start, ulong end) in writable)
            {
                ulong size = end - start;
                if (small >= start && small < end)
                    heap = new Range { Start = Up(start), End = end & ~(Chunk - 1), Down = true };
                else if (size >= (ulong)largeMegabytes << 20)
                    large = new Range { Start = Up(start), End = Down(end) };
                // Таблицы среды о куче: одна карта на 2 КБ кучи.
                else if (size >= 1 << 20 && size < 64 << 20 && !(firstLarge >= start && firstLarge < end))
                    _ = madvise((void*)start, (nuint)size, PopulateWrite);
            }
            if (heap.End <= heap.Start)
                return;
            _ = madvise((void*)heap.Start, (nuint)(heap.End - heap.Start), Protection);
            if (large.End != 0)
                _ = madvise((void*)large.Start, (nuint)(large.End - large.Start), Protection);
            const ulong Initial = 32 << 20;
            _ = madvise((void*)(firstLarge & ~(Initial - 1)), (nuint)Initial, Protection);
            new Thread(() => Run(heap, large), 256 << 10) { IsBackground = true, Name = "memory" }.Start();
        }

        private static void Run(Range heap, Range large)
        {
            const long Step = 4 << 20;
            long known = 0;
            ulong front = 0, largeFront = 0;
            int collections = GC.CollectionCount(0);
            while (!s_stop && GC.CollectionCount(0) == collections)
            {
                long total = GC.GetTotalAllocatedBytes();
                if (total - known >= Step)
                {
                    known = total;
                    // Свежий кусок показывает, докуда дошло выделение малых объектов; остальное в общей сумме это большие.
                    ulong now = AddressOf(GC.AllocateUninitializedArray<byte>(8 << 10));
                    if (now < heap.Start || now >= heap.End)
                        return;
                    // Область в 4 МБ заполняется вверх, а сами области среда берёт сверху вниз.
                    ulong region = now & ~(Chunk - 1);
                    // Кусок мог достаться из остатка старой области в начале кучи: столько ещё не выделено, и мерой он быть не может.
                    if (heap.End - region > (ulong)total + 2 * Chunk)
                        continue;
                    front = heap.End - region;
                    ulong others = (ulong)Math.Max(0, total - (long)(heap.End - region - Chunk + (now - region)));
                    const ulong Initial = 32 << 20;
                    largeFront = others > Initial ? others - Initial : 0;
                }
                if (!heap.Feed(front, AheadSmall) && !large.Feed(largeFront, AheadLarge))
                    Thread.Sleep(1);
            }
        }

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
