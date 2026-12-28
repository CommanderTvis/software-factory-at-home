using System.Runtime.InteropServices;

namespace Shared;

/// <summary>
/// Частота ядра в этот момент. На общей машине она гуляет на десятки процентов, поэтому время каждой выборки переводится в такты:
/// рядом с ней на том же ядре выполняется цепочка умножений с известной ценой. Её машинный код записан здесь и от компилятора не зависит.
/// </summary>
internal static unsafe partial class Clock
{
    private const int Rounds = 4000;
    private const double Cycles = Rounds * 24;

    private static readonly delegate* unmanaged<long, long> s_chain = Load();

    private static delegate* unmanaged<long, long> Load()
    {
        ReadOnlySpan<byte> code =
        [
            0x48, 0x89, 0xF8, // mov rax, rdi
            // Восемь imul rax, rax: каждая ждёт прежнюю и занимает три такта.
            0x48, 0x0F, 0xAF, 0xC0, 0x48, 0x0F, 0xAF, 0xC0, 0x48, 0x0F, 0xAF, 0xC0, 0x48, 0x0F, 0xAF, 0xC0,
            0x48, 0x0F, 0xAF, 0xC0, 0x48, 0x0F, 0xAF, 0xC0, 0x48, 0x0F, 0xAF, 0xC0, 0x48, 0x0F, 0xAF, 0xC0,
            0x48, 0xFF, 0xCF, // dec rdi
            0x75, 0xDB,       // jnz к первому imul
            0xC3,
        ];
        const int ReadWriteExecute = 7, PrivateAnonymous = 0x22;
        var memory = mmap(0, 4096, ReadWriteExecute, PrivateAnonymous, -1, 0);
        if (memory == -1)
            throw new InvalidOperationException("нет памяти под эталонный цикл");
        code.CopyTo(new Span<byte>((void*)memory, 4096));
        return (delegate* unmanaged<long, long>)memory;
    }

    /// <summary>Длина такта в наносекундах.</summary>
    public static double Tick()
    {
        // Меньшее из трёх: прерывание посреди цепочки удлинило бы такт.
        var best = double.MaxValue;
        for (var i = 0; i < 3; i++)
        {
            var start = Read(ThreadCpuTime);
            s_chain(Rounds);
            best = Math.Min(best, Read(ThreadCpuTime) - start);
        }
        return best / Cycles;
    }

    /// <summary>Процессорное время процесса в наносекундах.</summary>
    public static double Cpu() => Read(ProcessCpuTime);

    private const int ProcessCpuTime = 2, ThreadCpuTime = 3;

    private static double Read(int clock)
    {
        if (clock_gettime(clock, out var time) != 0)
            throw new InvalidOperationException("нет часов процессорного времени");
        return time.Seconds * 1e9 + time.Nanoseconds;
    }

    private struct TimeSpec
    {
        public long Seconds, Nanoseconds;
    }

    [LibraryImport("libc")]
    private static partial int clock_gettime(int clock, out TimeSpec time);

    [LibraryImport("libc")]
    private static partial nint mmap(nint address, nint length, int protection, int flags, int file, nint offset);
}
