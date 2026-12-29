// Доказанная проверка распределения регистров (verified/regalloc) после каждой сборки метода. Включение: Exporter.cs.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Sfah.Direct
{
    internal sealed unsafe class Prover
    {
        /// <summary>Причина отказа одна на все методы, чтобы журнал их сосчитал. Подробность идёт в stderr.</summary>
        public const string Refusal = "распределение регистров отвергнуто доказанной проверкой";

        private readonly delegate* unmanaged<byte*, nuint, byte*, nuint, nuint> _check;

        private Prover(IntPtr check) => _check = (delegate* unmanaged<byte*, nuint, byte*, nuint, nuint>)check;

        /// <summary>Без библиотеки сборка кончается здесь же: просили проверять, значит непроверенного быть не должно.</summary>
        public static Prover Load(string library)
        {
            if (library == "1")
                library = Path.Combine(AppContext.BaseDirectory, "libverified_regalloc.so");
            try
            {
                return new Prover(NativeLibrary.GetExport(NativeLibrary.Load(library), "sfah_regalloc_check"));
            }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                // Исключение из потока сборки ILC показал бы стеком и кодом сигнала.
                Console.Error.WriteLine($"SFAH_DIRECT_PROVE: доказанная проверка не загрузилась, сборка остановлена: {library}: {e.Message.Split('\n')[0]}");
                Environment.Exit(1);
                throw;
            }
        }

        public void Check(string name, string record)
        {
            byte[] text = Encoding.UTF8.GetBytes(record);
            byte[] reason = new byte[1000];
            nuint answer;
            fixed (byte* t = text, r = reason)
                answer = _check(t, (nuint)text.Length, r, (nuint)reason.Length);
            if (answer == 0)
                return;
            Console.Error.WriteLine($"{Refusal}: {name}: {Encoding.UTF8.GetString(reason, 0, (int)Math.Min(answer, (nuint)reason.Length))}");
            throw new NotSupportedYet(Refusal);
        }
    }
}
