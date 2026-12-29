// Код самого компилятора на страницах по 2 МБ. Горячего кода у него несколько мегабайт без явных вершин, и процессор всё время ищет адреса его
// страниц по 4 КБ, а в виртуальной машине такой поиск вдвое дороже. Содержимое и адреса кода остаются прежними, меняется только то, на чём он лежит.
using System;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ILCompiler
{
    internal static unsafe partial class CodePages
    {
        private const ulong Page = 2 << 20;

        /// <summary>Вызывается, пока поток один: на время замены по этим адресам никто не работает, кроме вызова ядра.</summary>
        public static void Enlarge()
        {
            // Под JIT код живёт в другом месте, и переносить нечего.
            if (RuntimeFeature.IsDynamicCodeCompiled)
                return;
            ulong inside = (ulong)(delegate*<void>)&Enlarge;
            foreach (string line in File.ReadLines("/proc/self/maps"))
            {
                int dash = line.IndexOf('-'), space = line.IndexOf(' ');
                ulong start = ulong.Parse(line.AsSpan(0, dash), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                ulong end = ulong.Parse(line.AsSpan(dash + 1, space - dash - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                if (inside < start || inside >= end || !line.AsSpan(space + 1).StartsWith("r-xp"))
                    continue;
                start = (start + Page - 1) & ~(Page - 1);
                end &= ~(Page - 1);
                if (start < end)
                    Move(start, end - start);
                return;
            }
        }

        private static void Move(ulong start, ulong size)
        {
            const int Private = 2, Anonymous = 0x20, ReadWrite = 3, ReadExecute = 5, MayMove = 1, Fixed = 2, HugePage = 14;
            byte* place = (byte*)mmap(null, (nuint)(size + Page), ReadWrite, Private | Anonymous, -1, 0);
            if (place == (byte*)-1)
                return;
            byte* copy = (byte*)(((ulong)place + Page - 1) & ~(Page - 1));
            bool ready = madvise(copy, (nuint)size, HugePage) == 0;
            if (ready)
            {
                Buffer.MemoryCopy((void*)start, copy, size, size);
                ready = mprotect(copy, (nuint)size, ReadExecute) == 0 && mremap(copy, (nuint)size, (nuint)size, MayMove | Fixed, (void*)start) == (void*)start;
            }
            // Остаются края, которые понадобились для выравнивания; при неудаче и вся копия.
            if (copy > place)
                _ = munmap(place, (nuint)(copy - place));
            if (!ready)
                _ = munmap(copy, (nuint)size);
            _ = munmap(copy + size, (nuint)(place + Page - copy));
        }

        [DllImport("libc")]
        private static extern void* mmap(void* address, nuint length, int protection, int flags, int file, nint offset);
        [DllImport("libc")]
        private static extern void* mremap(void* old, nuint oldSize, nuint newSize, int flags, void* address);
        [DllImport("libc")]
        private static extern int munmap(void* address, nuint length);
        [DllImport("libc")]
        private static extern int mprotect(void* address, nuint length, int protection);
        [DllImport("libc")]
        private static extern int madvise(void* address, nuint length, int advice);
    }
}
