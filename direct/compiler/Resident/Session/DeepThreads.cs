using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace ILCompiler
{
    /// <summary>Потоки с таким же стеком, как у разметки графа: разбор и компиляция метода бывают глубоко рекурсивны.</summary>
    internal static class DeepThreads
    {
        public static Task Start(Action action)
        {
            var done = new TaskCompletionSource();
            new Thread(() =>
            {
                try
                {
                    action();
                    done.SetResult();
                }
                catch (Exception exception)
                {
                    done.SetException(exception);
                }
            }, 16 << 20) { IsBackground = true, Name = "resident" }.Start();
            return done.Task;
        }

        public static void Run(int parallelism, int count, Action<int> action)
        {
            int next = -1;
            ExceptionDispatchInfo failure = null;
            var workers = new List<Task>();
            for (int i = 0; i < Math.Min(parallelism, count); i++)
            {
                workers.Add(Start(() =>
                {
                    int item;
                    while ((item = Interlocked.Increment(ref next)) < count && Volatile.Read(ref failure) == null)
                    {
                        try
                        {
                            action(item);
                        }
                        catch (Exception exception)
                        {
                            Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(exception), null);
                        }
                    }
                }));
            }
            Task.WaitAll(workers);
            failure?.Throw();
        }
    }
}
