//:native native.c
// P/Invoke: структуры в регистрах и на стеке, строки, массивы, обратные вызовы, errno, дескрипторы, ошибки поиска.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
Console.WriteLine($"{Native.mix_ints(-1, 200, -300, 60000, -5, 4000000000, -7, 8, 9, -10)} {Native.mix_floats(1.5f, 2, 3, 4, 5.25, 6, 7, 8, 9, 10, 11, 12)}");
Console.WriteLine($"{Native.s1(new() { A = 127 }).A} {Native.s3(new() { A = 1, B = 2, C = 3 }, 5)} {Native.s8(new() { A = 21, B = 4 })} {Native.s16(1, new() { A = 1L << 40, B = 5 }, 2)}");
var other = new S24 { A = 1, B = 2, C = 3 };
Console.WriteLine($"{Native.s24(new() { A = 10, B = 20, C = 30 }, ref other)} {other.A}");
Console.WriteLine($"{Native.f2(new() { A = 1, B = 2 }, 3)} {Native.f3(new() { A = 1, B = 2, C = 3 })} {Native.df(new() { A = 3, B = 5 })} {Native.d3(new() { A = 1, B = 2, C = 3 }, 0.5)}");
Console.WriteLine($"{Native.if_(new() { A = 1, B = 2 })} {Native.fid(new() { A = 1, B = 2, C = 3 })} {Native.dl(new() { A = 1.5, B = 2 })} {Native.nested(new() { A = new() { A = 1, B = 2, C = 3 }, B = new() { A = 4, B = 5 } })}");
unsafe
{
    int seven = 7;
    Console.WriteLine($"{Native.pd(new() { P = &seven, D = 0.5 }).D}");
    Console.WriteLine(Native.spill(new() { A = 1 }, new() { A = 2 }, new() { A = 3 }, new() { B = 4 }, new() { A = 5, B = 6 }, new() { B = 7 }, new() { C = 8 }, new() { A = 9, B = 10 }, 11));
    Console.WriteLine(Native.call_back(&Callback, 5));
    var library = NativeLibrary.Load("native", typeof(Native).Assembly, null);
    var variadic = (delegate* unmanaged[Cdecl]<int, int, int, int, int>)NativeLibrary.GetExport(library, "variadic");
    Console.WriteLine($"{variadic(3, 10, 20, 30)} {NativeLibrary.TryGetExport(library, "nothing", out _)}");
}
Managed closure = (int a, S24 b, FID c, double d, string e) =>
{
    GC.Collect();
    Console.Write($"{a}{b}{c}{d}{e} ");
    return new DL { A = a + other.A, B = b.C };
};
Console.WriteLine(Native.CallBack(closure, 3));
GC.KeepAlive(closure);
Console.WriteLine($"{Native.fails(2)} {Marshal.GetLastPInvokeError()} {Marshal.GetLastPInvokeErrorMessage()} {new System.ComponentModel.Win32Exception(13).Message}");
Console.WriteLine($"{Native.text_length("ascii")} {Native.text_length("ёж")} {Native.text_length(null)} {Native.wide_length("ёж")}");
var builder = new byte[32];
Native.fill(builder, builder.Length);
var text = Native.make_text();
Console.WriteLine($"{Encoding.UTF8.GetString(builder).TrimEnd('\0')} {Marshal.PtrToStringUTF8(text)}");
Marshal.FreeHGlobal(text);
int[] numbers = [1, 2, 3];
Native.bump_array(numbers, 3);
Console.WriteLine($"{Native.sum_array(numbers, 3)} {Native.Negate(true)} {Native.Negate(false)} {Native.getpid() == Environment.ProcessId}");
foreach (var action in new Action[] { () => Native.missing(), () => Native.nowhere() })
    try
    {
        action();
    }
    catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
    {
        Console.WriteLine(e.GetType().Name);
    }
Console.WriteLine($"{Marshal.SizeOf<FID>()} {Marshal.SizeOf<Nested>()} {Marshal.OffsetOf<Nested>("B")} {Unsafe.SizeOf<S3>()}");
var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<S24>());
Marshal.StructureToPtr(other, pointer, false);
Console.WriteLine($"{Marshal.PtrToStructure<S24>(pointer)} {Marshal.ReadInt64(pointer, 8)}");
Marshal.FreeHGlobal(pointer);
Native.qsort(numbers, 3, 4, (in int a, in int b) => b.CompareTo(a));
Console.WriteLine(string.Join(' ', numbers));

[UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
static unsafe DL Callback(int a, S24 b, FID c, double d, byte* e)
{
    GC.Collect();
    Console.Write($"{a}{b}{c}{d}{Marshal.PtrToStringUTF8((nint)e)} ");
    return new DL { A = a + d, B = b.B };
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate DL Managed(int a, S24 b, FID c, double d, [MarshalAs(UnmanagedType.LPUTF8Str)] string e);
[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
internal delegate int Comparison(in int a, in int b);

internal record struct S1 { public sbyte A; }
internal record struct S3 { public sbyte A, B, C; }
internal record struct S8 { public int A; public sbyte B; }
internal record struct S16 { public long A; public int B; }
internal record struct S24 { public long A, B, C; }
internal record struct F2 { public float A, B; }
internal record struct F3 { public float A, B, C; }
internal record struct DF { public double A; public float B; }
internal record struct D3 { public double A, B, C; }
internal record struct IF { public int A; public float B; }
internal record struct FID { public float A; public int B; public double C; }
internal record struct DL { public double A; public long B; }
internal unsafe struct PD { public void* P; public double D; }
internal record struct Nested { public S3 A; public F2 B; }

internal static partial class Native
{
    [DllImport("native")] public static extern long mix_ints(sbyte a, byte b, short c, ushort d, int e, uint f, long g, ulong h, int i, sbyte j);
    [DllImport("native")] public static extern double mix_floats(float a, double b, int c, float d, double e, float f, double g, float h, double i, float j, double k, int l);
    [DllImport("native")] public static extern S1 s1(S1 x);
    [DllImport("native")] public static extern S3 s3(S3 x, int y);
    [DllImport("native")] public static extern S8 s8(S8 x);
    [DllImport("native")] public static extern S16 s16(int a, S16 x, int b);
    [DllImport("native")] public static extern S24 s24(S24 x, ref S24 y);
    [DllImport("native")] public static extern F2 f2(F2 x, float y);
    [DllImport("native")] public static extern F3 f3(F3 x);
    [DllImport("native")] public static extern DF df(DF x);
    [DllImport("native")] public static extern D3 d3(D3 x, double y);
    [DllImport("native")] public static extern IF if_(IF x);
    [DllImport("native")] public static extern FID fid(FID x);
    [DllImport("native")] public static extern DL dl(DL x);
    [DllImport("native")] public static extern PD pd(PD x);
    [DllImport("native")] public static extern Nested nested(Nested x);
    [DllImport("native")] public static extern double spill(S16 a, S16 b, S16 c, S16 d, DL e, F2 f, D3 g, IF h, int i);
    [DllImport("native")] public static extern unsafe double call_back(delegate* unmanaged[Cdecl]<int, S24, FID, double, byte*, DL> f, int n);
    [DllImport("native", EntryPoint = "call_back")] public static extern double CallBack(Managed f, int n);
    [LibraryImport("native", SetLastError = true)] public static partial int fails(int code);
    [LibraryImport("native", StringMarshalling = StringMarshalling.Utf8)] public static partial int text_length(string? s);
    [LibraryImport("native", StringMarshalling = StringMarshalling.Utf16)] public static partial int wide_length(string s);
    [LibraryImport("native")] public static partial void fill([Out] byte[] buffer, int size);
    [LibraryImport("native")] public static partial nint make_text();
    [DllImport("native")] public static extern int sum_array(int[] items, int n);
    [DllImport("native")] public static extern void bump_array([In, Out] int[] items, int n);
    [LibraryImport("native", EntryPoint = "negate")] [return: MarshalAs(UnmanagedType.I1)] public static partial bool Negate([MarshalAs(UnmanagedType.I1)] bool b);
    [DllImport("libc")] public static extern int getpid();
    [DllImport("libc")] public static extern void qsort([In, Out] int[] items, nint count, nint size, Comparison compare);
    [DllImport("native")] public static extern void missing();
    [DllImport("nowhere-to-be-found")] public static extern void nowhere();
}
