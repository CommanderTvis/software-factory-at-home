// Короткие аргументы: старшие биты регистра и места на стеке вызывающий не обещает, расширяет вызываемый. Вызовы идут через указатель с целым типом,
// поэтому мусор в старших битах настоящий. Каждый метод есть под восемью метками: в смешанной проверке одни соберёт наш генератор, другие RyuJIT.
//:native small.c
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

int[] values = [0, 1, -1, 127, 128, 255, 256, 257, 0x7FFF, 0x8000, 0xFFFF, 0x10000, 0x12345678, -0x12345679, int.MinValue, int.MaxValue];
foreach (int value in values)
{
    Calls<M0, M1>.Bool(value);
    Calls<M1, M4>.Bool(value);
    Calls<M2, M7>.Bool(value);
    Calls<M3, M2>.Bool(value);
    Calls<M4, M5>.Bool(value);
    Calls<M5, M0>.Bool(value);
    Calls<M6, M3>.Bool(value);
    Calls<M7, M6>.Bool(value);
    Native.Bool(value);
    Calls<M0, M1>.Sbyte(value);
    Calls<M1, M4>.Sbyte(value);
    Calls<M2, M7>.Sbyte(value);
    Calls<M3, M2>.Sbyte(value);
    Calls<M4, M5>.Sbyte(value);
    Calls<M5, M0>.Sbyte(value);
    Calls<M6, M3>.Sbyte(value);
    Calls<M7, M6>.Sbyte(value);
    Native.Sbyte(value);
    Calls<M0, M1>.Byte(value);
    Calls<M1, M4>.Byte(value);
    Calls<M2, M7>.Byte(value);
    Calls<M3, M2>.Byte(value);
    Calls<M4, M5>.Byte(value);
    Calls<M5, M0>.Byte(value);
    Calls<M6, M3>.Byte(value);
    Calls<M7, M6>.Byte(value);
    Native.Byte(value);
    Calls<M0, M1>.Short(value);
    Calls<M1, M4>.Short(value);
    Calls<M2, M7>.Short(value);
    Calls<M3, M2>.Short(value);
    Calls<M4, M5>.Short(value);
    Calls<M5, M0>.Short(value);
    Calls<M6, M3>.Short(value);
    Calls<M7, M6>.Short(value);
    Native.Short(value);
    Calls<M0, M1>.Ushort(value);
    Calls<M1, M4>.Ushort(value);
    Calls<M2, M7>.Ushort(value);
    Calls<M3, M2>.Ushort(value);
    Calls<M4, M5>.Ushort(value);
    Calls<M5, M0>.Ushort(value);
    Calls<M6, M3>.Ushort(value);
    Calls<M7, M6>.Ushort(value);
    Native.Ushort(value);
    Calls<M0, M1>.Char(value);
    Calls<M1, M4>.Char(value);
    Calls<M2, M7>.Char(value);
    Calls<M3, M2>.Char(value);
    Calls<M4, M5>.Char(value);
    Calls<M5, M0>.Char(value);
    Calls<M6, M3>.Char(value);
    Calls<M7, M6>.Char(value);
    Native.Char(value);
}

internal struct M0;
internal struct M1;
internal struct M2;
internal struct M3;
internal struct M4;
internal struct M5;
internal struct M6;
internal struct M7;

internal static unsafe class Calls<TFrom, TTo>
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Bool(int value)
    {
        // Прямой вызов: сузить обязан тот, кто пишет, здесь это делает сам C#.
        var one = (delegate*<int, int>)(delegate*<bool, int>)&Take<TTo>.Bool;
        var many = (delegate*<int, int, int, int, int, int, int, int, double, int, long>)(delegate*<bool, bool, bool, bool, bool, bool, bool, bool, double, bool, long>)&Take<TTo>.BoolMany;
        var back = (delegate*<int, bool>)(delegate*<bool, bool>)&Take<TTo>.BoolBack;
        Console.WriteLine($"bool {value:x} {one(value)} {many(value, value, value, value, value, value, value + 1, value - 1, 0.5, value)} {back(value)} {Take<TTo>.Bool(value != 0)} {Take<TTo>.BoolStored(one, value)}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Sbyte(int value)
    {
        // Прямой вызов: сузить обязан тот, кто пишет, здесь это делает сам C#.
        var one = (delegate*<int, int>)(delegate*<sbyte, int>)&Take<TTo>.Sbyte;
        var many = (delegate*<int, int, int, int, int, int, int, int, double, int, long>)(delegate*<sbyte, sbyte, sbyte, sbyte, sbyte, sbyte, sbyte, sbyte, double, sbyte, long>)&Take<TTo>.SbyteMany;
        var back = (delegate*<int, sbyte>)(delegate*<sbyte, sbyte>)&Take<TTo>.SbyteBack;
        Console.WriteLine($"sbyte {value:x} {one(value)} {many(value, value, value, value, value, value, value + 1, value - 1, 0.5, value)} {back(value)} {Take<TTo>.Sbyte(unchecked((sbyte)value))} {Take<TTo>.SbyteStored(one, value)}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Byte(int value)
    {
        // Прямой вызов: сузить обязан тот, кто пишет, здесь это делает сам C#.
        var one = (delegate*<int, int>)(delegate*<byte, int>)&Take<TTo>.Byte;
        var many = (delegate*<int, int, int, int, int, int, int, int, double, int, long>)(delegate*<byte, byte, byte, byte, byte, byte, byte, byte, double, byte, long>)&Take<TTo>.ByteMany;
        var back = (delegate*<int, byte>)(delegate*<byte, byte>)&Take<TTo>.ByteBack;
        Console.WriteLine($"byte {value:x} {one(value)} {many(value, value, value, value, value, value, value + 1, value - 1, 0.5, value)} {back(value)} {Take<TTo>.Byte(unchecked((byte)value))} {Take<TTo>.ByteStored(one, value)}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Short(int value)
    {
        // Прямой вызов: сузить обязан тот, кто пишет, здесь это делает сам C#.
        var one = (delegate*<int, int>)(delegate*<short, int>)&Take<TTo>.Short;
        var many = (delegate*<int, int, int, int, int, int, int, int, double, int, long>)(delegate*<short, short, short, short, short, short, short, short, double, short, long>)&Take<TTo>.ShortMany;
        var back = (delegate*<int, short>)(delegate*<short, short>)&Take<TTo>.ShortBack;
        Console.WriteLine($"short {value:x} {one(value)} {many(value, value, value, value, value, value, value + 1, value - 1, 0.5, value)} {back(value)} {Take<TTo>.Short(unchecked((short)value))} {Take<TTo>.ShortStored(one, value)}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Ushort(int value)
    {
        // Прямой вызов: сузить обязан тот, кто пишет, здесь это делает сам C#.
        var one = (delegate*<int, int>)(delegate*<ushort, int>)&Take<TTo>.Ushort;
        var many = (delegate*<int, int, int, int, int, int, int, int, double, int, long>)(delegate*<ushort, ushort, ushort, ushort, ushort, ushort, ushort, ushort, double, ushort, long>)&Take<TTo>.UshortMany;
        var back = (delegate*<int, ushort>)(delegate*<ushort, ushort>)&Take<TTo>.UshortBack;
        Console.WriteLine($"ushort {value:x} {one(value)} {many(value, value, value, value, value, value, value + 1, value - 1, 0.5, value)} {back(value)} {Take<TTo>.Ushort(unchecked((ushort)value))} {Take<TTo>.UshortStored(one, value)}");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Char(int value)
    {
        // Прямой вызов: сузить обязан тот, кто пишет, здесь это делает сам C#.
        var one = (delegate*<int, int>)(delegate*<char, int>)&Take<TTo>.Char;
        var many = (delegate*<int, int, int, int, int, int, int, int, double, int, long>)(delegate*<char, char, char, char, char, char, char, char, double, char, long>)&Take<TTo>.CharMany;
        var back = (delegate*<int, char>)(delegate*<char, char>)&Take<TTo>.CharBack;
        Console.WriteLine($"char {value:x} {one(value)} {many(value, value, value, value, value, value, value + 1, value - 1, 0.5, value)} {back(value)} {Take<TTo>.Char(unchecked((char)value))} {Take<TTo>.CharStored(one, value)}");
    }
}

internal static unsafe class Take<T>
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Bool(bool x) => (x ? 1 : 0) * 3 + (typeof(T) == typeof(M0) ? 0 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long BoolMany(bool a, bool b, bool c, bool d, bool e, bool f, bool g, bool h, double z, bool i) =>
        (a ? 1 : 0) * 1L + (b ? 1 : 0) * 2L + (c ? 1 : 0) * 3L + (d ? 1 : 0) * 4L + (e ? 1 : 0) * 5L + (f ? 1 : 0) * 6L + (g ? 1 : 0) * 7L + (h ? 1 : 0) * 8L + (i ? 1 : 0) * 9L + (long)(z * 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool BoolBack(bool x) => x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int BoolStored(delegate*<int, int> next, int value)
    {
        // Аргумент с адресом и с присваиванием живёт в кадре.
        bool x = value > 5;
        ref bool at = ref x;
        at = !at;
        return next(value) + (x ? 1 : 0);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Sbyte(sbyte x) => (int)x * 3 + (typeof(T) == typeof(M0) ? 0 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long SbyteMany(sbyte a, sbyte b, sbyte c, sbyte d, sbyte e, sbyte f, sbyte g, sbyte h, double z, sbyte i) =>
        (int)a * 1L + (int)b * 2L + (int)c * 3L + (int)d * 4L + (int)e * 5L + (int)f * 6L + (int)g * 7L + (int)h * 8L + (int)i * 9L + (long)(z * 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static sbyte SbyteBack(sbyte x) => x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int SbyteStored(delegate*<int, int> next, int value)
    {
        // Аргумент с адресом и с присваиванием живёт в кадре.
        sbyte x = unchecked((sbyte)(value * 7));
        ref sbyte at = ref x;
        at = unchecked((sbyte)(at + 1));
        return next(value) + (int)x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Byte(byte x) => (int)x * 3 + (typeof(T) == typeof(M0) ? 0 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long ByteMany(byte a, byte b, byte c, byte d, byte e, byte f, byte g, byte h, double z, byte i) =>
        (int)a * 1L + (int)b * 2L + (int)c * 3L + (int)d * 4L + (int)e * 5L + (int)f * 6L + (int)g * 7L + (int)h * 8L + (int)i * 9L + (long)(z * 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static byte ByteBack(byte x) => x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ByteStored(delegate*<int, int> next, int value)
    {
        // Аргумент с адресом и с присваиванием живёт в кадре.
        byte x = unchecked((byte)(value * 7));
        ref byte at = ref x;
        at = unchecked((byte)(at + 1));
        return next(value) + (int)x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Short(short x) => (int)x * 3 + (typeof(T) == typeof(M0) ? 0 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long ShortMany(short a, short b, short c, short d, short e, short f, short g, short h, double z, short i) =>
        (int)a * 1L + (int)b * 2L + (int)c * 3L + (int)d * 4L + (int)e * 5L + (int)f * 6L + (int)g * 7L + (int)h * 8L + (int)i * 9L + (long)(z * 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static short ShortBack(short x) => x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int ShortStored(delegate*<int, int> next, int value)
    {
        // Аргумент с адресом и с присваиванием живёт в кадре.
        short x = unchecked((short)(value * 7));
        ref short at = ref x;
        at = unchecked((short)(at + 1));
        return next(value) + (int)x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ushort(ushort x) => (int)x * 3 + (typeof(T) == typeof(M0) ? 0 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long UshortMany(ushort a, ushort b, ushort c, ushort d, ushort e, ushort f, ushort g, ushort h, double z, ushort i) =>
        (int)a * 1L + (int)b * 2L + (int)c * 3L + (int)d * 4L + (int)e * 5L + (int)f * 6L + (int)g * 7L + (int)h * 8L + (int)i * 9L + (long)(z * 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static ushort UshortBack(ushort x) => x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int UshortStored(delegate*<int, int> next, int value)
    {
        // Аргумент с адресом и с присваиванием живёт в кадре.
        ushort x = unchecked((ushort)(value * 7));
        ref ushort at = ref x;
        at = unchecked((ushort)(at + 1));
        return next(value) + (int)x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Char(char x) => (int)x * 3 + (typeof(T) == typeof(M0) ? 0 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long CharMany(char a, char b, char c, char d, char e, char f, char g, char h, double z, char i) =>
        (int)a * 1L + (int)b * 2L + (int)c * 3L + (int)d * 4L + (int)e * 5L + (int)f * 6L + (int)g * 7L + (int)h * 8L + (int)i * 9L + (long)(z * 2);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static char CharBack(char x) => x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int CharStored(delegate*<int, int> next, int value)
    {
        // Аргумент с адресом и с присваиванием живёт в кадре.
        char x = unchecked((char)(value * 7));
        ref char at = ref x;
        at = unchecked((char)(at + 1));
        return next(value) + (int)x;
    }
}

/// <summary>Из неуправляемого кода и в него.</summary>
internal static unsafe partial class Native
{
    public static void Bool(int value) => Console.WriteLine($"native bool {value:x} {call_bool(&FromBool, value)} {take_bool(unchecked((byte)value))} {give_bool(value)}");

    [UnmanagedCallersOnly]
    private static int FromBool(byte x) => x * 5 + 1;

    [DllImport("small")]
    private static extern int call_bool(delegate* unmanaged<byte, int> to, int value);

    [DllImport("small")]
    private static extern int take_bool(byte x);

    [DllImport("small")]
    private static extern byte give_bool(int value);

    public static void Sbyte(int value) => Console.WriteLine($"native sbyte {value:x} {call_sbyte(&FromSbyte, value)} {take_sbyte(unchecked((sbyte)value))} {give_sbyte(value)}");

    [UnmanagedCallersOnly]
    private static int FromSbyte(sbyte x) => x * 5 + 1;

    [DllImport("small")]
    private static extern int call_sbyte(delegate* unmanaged<sbyte, int> to, int value);

    [DllImport("small")]
    private static extern int take_sbyte(sbyte x);

    [DllImport("small")]
    private static extern sbyte give_sbyte(int value);

    public static void Byte(int value) => Console.WriteLine($"native byte {value:x} {call_byte(&FromByte, value)} {take_byte(unchecked((byte)value))} {give_byte(value)}");

    [UnmanagedCallersOnly]
    private static int FromByte(byte x) => x * 5 + 1;

    [DllImport("small")]
    private static extern int call_byte(delegate* unmanaged<byte, int> to, int value);

    [DllImport("small")]
    private static extern int take_byte(byte x);

    [DllImport("small")]
    private static extern byte give_byte(int value);

    public static void Short(int value) => Console.WriteLine($"native short {value:x} {call_short(&FromShort, value)} {take_short(unchecked((short)value))} {give_short(value)}");

    [UnmanagedCallersOnly]
    private static int FromShort(short x) => x * 5 + 1;

    [DllImport("small")]
    private static extern int call_short(delegate* unmanaged<short, int> to, int value);

    [DllImport("small")]
    private static extern int take_short(short x);

    [DllImport("small")]
    private static extern short give_short(int value);

    public static void Ushort(int value) => Console.WriteLine($"native ushort {value:x} {call_ushort(&FromUshort, value)} {take_ushort(unchecked((ushort)value))} {give_ushort(value)}");

    [UnmanagedCallersOnly]
    private static int FromUshort(ushort x) => x * 5 + 1;

    [DllImport("small")]
    private static extern int call_ushort(delegate* unmanaged<ushort, int> to, int value);

    [DllImport("small")]
    private static extern int take_ushort(ushort x);

    [DllImport("small")]
    private static extern ushort give_ushort(int value);

    public static void Char(int value) => Console.WriteLine($"native char {value:x} {call_char(&FromChar, value)} {take_char(unchecked((ushort)value))} {give_char(value)}");

    [UnmanagedCallersOnly]
    private static int FromChar(ushort x) => x * 5 + 1;

    [DllImport("small")]
    private static extern int call_char(delegate* unmanaged<ushort, int> to, int value);

    [DllImport("small")]
    private static extern int take_char(ushort x);

    [DllImport("small")]
    private static extern ushort give_char(int value);
}
