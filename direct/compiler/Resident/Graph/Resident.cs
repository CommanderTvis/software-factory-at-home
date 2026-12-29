// Постоянный компилятор: процесс остаётся в памяти и после правки повторяет только изменившееся.
// Здесь журнал: кто читал тело метода и кто писал сообщения. Работает только при Enabled, иначе ничего не меняет.
// Правило для всего компилятора: ответ, выведенный из тела метода, нельзя держать в кеше мимо этого журнала.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace ILCompiler
{
    /// <summary>Обновить нельзя или есть сомнение: нужна обычная полная сборка.</summary>
    public sealed class FullBuildRequiredException(string reason) : Exception(reason);

    public static class Resident
    {
        public static bool Enabled;

        /// <summary>Читатель, который не представился. Правка прочитанного им метода требует полной сборки.</summary>
        public static readonly object Unknown = "анализ всей программы";
        /// <summary>Поиск бесконечно вложенных обобщений: метод без параметров типа на него не влияет.</summary>
        public static readonly object GenericCycles = "поиск обобщений, вложенных без конца";
        /// <summary>Связь лямбд и автоматов состояний с методом пользователя.</summary>
        public static readonly object GeneratedCode = "разбор лямбд и автоматов состояний";
        public static readonly object Preinitialization = "вычисление статических полей при сборке";
        public static readonly object Annotations = "разметка свойств для анализа отражения";

        [ThreadStatic]
        private static object t_reader;
        [ThreadStatic]
        private static List<object> t_reads;

        private static readonly ConcurrentDictionary<object, ConcurrentDictionary<object, bool>> s_readers = new();
        private static readonly ConcurrentDictionary<object, bool> s_loggers = new();
        private static int s_logCount;

        /// <summary>Причина, по которой эту сборку нельзя будет обновить.</summary>
        public static volatile string Unsupported;

        /// <summary>Дальше в этом потоке читает <paramref name="reader"/>. Возвращает прежнего читателя для <see cref="Leave"/>.</summary>
        public static object Enter(object reader)
        {
            object previous = t_reader;
            t_reader = reader;
            return previous;
        }

        public static void Leave(object previous) => t_reader = previous;

        /// <summary>Прочитано тело метода из отслеживаемой сборки.</summary>
        public static void Read(object method)
        {
            t_reads?.Add(method);
            s_readers.GetOrAdd(method, static _ => new(concurrencyLevel: 1, capacity: 3)).TryAdd(t_reader ?? Unknown, true);
        }

        /// <summary>Собирает чтения для кеша: при попадании в него их повторяет <see cref="Repeat"/>.</summary>
        public static List<object> StartReads()
        {
            List<object> outer = t_reads;
            t_reads = new List<object>();
            return outer;
        }

        public static object[] StopReads(List<object> outer)
        {
            object[] reads = t_reads.Count == 0 ? null : t_reads.ToArray();
            t_reads = outer;
            // Внешний кеш зависит и от того, что прочитал внутренний.
            if (reads != null)
                outer?.AddRange(reads);
            return reads;
        }

        public static void Repeat(object[] reads)
        {
            if (reads == null)
                return;
            foreach (object method in reads)
                Read(method);
        }

        public static IEnumerable<object> Readers(object method) => s_readers.TryGetValue(method, out var readers) ? readers.Keys : [];

        /// <summary>Есть сообщение о <paramref name="origin"/>, возможно подавленное.</summary>
        public static void Logged(object origin)
        {
            if (!Enabled)
                return;
            Interlocked.Increment(ref s_logCount);
            s_loggers.TryAdd(t_reader ?? Unknown, true);
            if (origin != null)
                s_loggers.TryAdd(origin, true);
        }

        public static int LogCount => s_logCount;

        /// <summary>Писал ли сообщения этот читатель или было ли сообщение об этом методе.</summary>
        public static bool HasLogged(object readerOrOrigin) => s_loggers.ContainsKey(readerOrOrigin);
    }
}
