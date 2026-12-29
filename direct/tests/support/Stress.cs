// Входит в каждую программу проверки. С SFAH_GCSTRESS=файл отдельный поток собирает мусор непрерывно, уплотняя кучу, и в конце пишет в файл, сколько вышло сборок.
using System;
using System.IO;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;

internal static class SfahStress
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Start()
    {
        // Тест, который запускает сам себя с аргументом, запустил бы здесь все тесты заново, и так без конца.
        if (Environment.GetEnvironmentVariable("SFAH_CHILD") is not null)
            Environment.Exit(99);
        Environment.SetEnvironmentVariable("SFAH_CHILD", "1");
        if (Environment.GetEnvironmentVariable("SFAH_GCSTRESS") is not { Length: > 0 } file)
            return;
        // Дочерние процессы программы не должны писать в тот же файл.
        Environment.SetEnvironmentVariable("SFAH_GCSTRESS", null);
        new Thread(() =>
        {
            for (var i = 0; ; i++)
            {
                // Полная сборка с уплотнением двигает все объекты: неверная карта ссылок даёт падение или порчу данных, а не везение.
                if (i % 8 == 0)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                }
                else
                    GC.Collect(i % 2, GCCollectionMode.Forced, blocking: true, compacting: true);
                if (i % 16 == 0)
                {
                    var full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
                    Write(file, full);
                }
                Thread.SpinWait(2000);
            }
        }) { IsBackground = true, Name = "stress" }.Start();
    }

    private static void Write(string file, GCMemoryInfo full)
    {
        try
        {
            // Программа может кончиться посреди записи: счёт появляется под своим именем уже целым.
            File.WriteAllText(file + ".new", $"{GC.CollectionCount(0)} {GC.CollectionCount(1)} {GC.CollectionCount(2)} {(full.Compacted ? 1 : 0)}");
            File.Move(file + ".new", file, overwrite: true);
        }
        catch (Exception)
        {
        }
    }
}
