using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
// 1. Отражение в своём коде: видит и анализатор.
Console.WriteLine(Type.GetType(args[0])!.GetMethod("X"));
var g = typeof(List<>).MakeGenericType(Type.GetType(args[0])!);
// 2. Библиотека, не готовая к AOT.
Console.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(new { A = 1 }));
// 3. Обобщённая рекурсия.
Console.WriteLine(Recursion.Depth(5, 0));
// 4. Прямой вызов нативной библиотеки, которой нет.
if (args.Length > 5) Native.absent();
// 5. dynamic.
dynamic d = args; Console.WriteLine(d.Length);
// 6. COM.
if (args.Length > 7) { Marshal.GetIUnknownForObject(new object()); ComUse.Run(); }
static class Recursion { public static int Depth<T>(int n, T value) => n == 0 ? 0 : 1 + Depth(n - 1, (value, value)); }
static class Native { [DllImport("absent_native")] public static extern void absent(); }
[ComImport, Guid("00000000-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IThing { void M(); }
static class ComUse { [DllImport("absent2")] static extern void Take(IThing t); public static void Run() => Take(null!); }
