//:run unhandled
//:run nested
//:run overflow
//:run overflow-thread
//:run nullref
//:run thread
//:run pool
//:run task
//:run failfast
//:run exit
//:run exitcode
//:run returncode
//:run finalizer
//:run handler
//:run divide
//:run static
//:run av
//:run abort
//:nostress
//:dies
// Чем кончается программа, которая не обработала ошибку: код, stderr и что успело напечататься.
using System.Runtime.CompilerServices;

internal static class Crash
{
    private static int s_zero;

    private static int Main(string[] args)
    {
        Console.WriteLine("start " + args[0]);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Console.WriteLine("process exit");
        switch (args[0])
        {
            case "unhandled":
                try
                {
                    Throw("plain");
                }
                finally
                {
                    Console.WriteLine("finally");
                }
                break;
            case "nested":
                try
                {
                    Throw("inner");
                }
                catch (Exception e)
                {
                    throw new AggregateException("outer", e, new IOException("other"));
                }
                break;
            case "overflow":
                Console.WriteLine(Recurse(1));
                break;
            case "overflow-thread":
                var deep = new Thread(() => Console.WriteLine(Recurse(1)), 512 * 1024);
                deep.Start();
                deep.Join();
                break;
            case "nullref":
                string? nothing = args.Length > 5 ? "" : null;
                Console.WriteLine(nothing!.Length);
                break;
            case "thread":
                var thread = new Thread(() => Throw("on a thread"));
                thread.Start();
                thread.Join();
                Thread.Sleep(5000);
                break;
            case "pool":
                ThreadPool.QueueUserWorkItem(_ => Throw("in the pool"));
                Thread.Sleep(5000);
                break;
            case "task":
                // Забытая задача программу не роняет.
                _ = Task.Run(() => Throw("in a task"));
                Thread.Sleep(50);
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Console.WriteLine("alive");
                break;
            case "failfast":
                Environment.FailFast("no way on", new InvalidOperationException("reason"));
                break;
            case "exit":
                try
                {
                    Environment.Exit(17);
                }
                finally
                {
                    Console.WriteLine("never");
                }
                break;
            case "exitcode":
                Environment.ExitCode = 23;
                Main2();
                break;
            case "returncode":
                return 300;
            case "finalizer":
                Leak();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(5000);
                break;
            case "handler":
                AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.WriteLine($"handler {e.IsTerminating} {((Exception)e.ExceptionObject).Message}");
                Throw("seen");
                break;
            case "divide":
                Console.WriteLine(5 / s_zero);
                break;
            case "static":
                Console.WriteLine(Broken.Value);
                break;
            case "av":
                unsafe
                {
                    Console.WriteLine(*(int*)0x7000_0000_0000);
                }
                break;
            case "abort":
                System.Runtime.InteropServices.NativeLibrary.TryLoad("libc.so.6", out var libc);
                unsafe
                {
                    ((delegate* unmanaged<void>)System.Runtime.InteropServices.NativeLibrary.GetExport(libc, "abort"))();
                }
                break;
        }
        Console.WriteLine("end");
        return Environment.ExitCode;
    }

    private static void Main2() => Console.WriteLine("exit code set");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw(string message) => throw new InvalidOperationException(message);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int n) => n == 0 ? 0 : Recurse(n + 1) + 1;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Leak() => _ = new Bomb();

    private sealed class Bomb
    {
        ~Bomb() => Throw("in a finalizer");
    }

    private static class Broken
    {
        public static readonly int Value = Fail();
        private static int Fail() => throw new FormatException("in a static constructor");
    }
}
