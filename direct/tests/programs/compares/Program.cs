// Каждое целое сравнение с каждой границей: значение из массива, поля, по ссылке и из регистра, ответом и переходом. Ожидаемое считается сравнением decimal.
using System.Runtime.CompilerServices;

foreach (sbyte value in new sbyte[] { (-128), (-127), (-1), (0), (1), (2), (126), (127) })
    Sbytes.All(value);
foreach (byte value in new byte[] { (0), (1), (2), (126), (127), (128), (129), (254), (255) })
    Bytes.All(value);
foreach (short value in new short[] { (-32768), (-129), (-128), (-1), (0), (1), (127), (128), (255), (256), (32767) })
    Shorts.All(value);
foreach (ushort value in new ushort[] { (0), (1), (127), (128), (255), (256), (32767), (32768), (65535) })
    Ushorts.All(value);
foreach (char value in new char[] { (char)0, (char)1, (char)65, (char)127, (char)128, (char)255, (char)256, (char)32767, (char)32768, (char)65535 })
    Chars.All(value);
foreach (int value in new int[] { int.MinValue, (-65536), (-129), (-128), (-1), (0), (1), (127), (128), (255), (256), (32768), (65536), (2147483647) })
    Ints.All(value);
foreach (uint value in new uint[] { 0u, 1u, 127u, 128u, 255u, 256u, 65535u, 2147483647u, 2147483648u, 4294967295u })
    Uints.All(value);
foreach (long value in new long[] { long.MinValue, (-4294967296L), (-2147483649L), (-2147483648L), (-129L), (-128L), (-1L), (0L), (1L), (127L), (128L), (255L), (2147483647L), (2147483648L), (4294967295L), (4294967296L), (9223372036854775807L) })
    Longs.All(value);
foreach (ulong value in new ulong[] { 0ul, 1ul, 127ul, 128ul, 255ul, 2147483647ul, 2147483648ul, 4294967295ul, 4294967296ul, 9223372036854775807ul, 9223372036854775808ul, 18446744073709551615ul })
    Ulongs.All(value);
Console.WriteLine($"{Check.Count} сравнений, неверных {Check.Wrong}");

internal static class Check
{
    public static int Count, Wrong;

    /// <summary>Биты — ответы шести сравнений: меньше, не больше, больше, не меньше, равно, не равно.</summary>
    public static void Same(string what, int got, decimal left, decimal right)
    {
        int want = (left < right ? 1 : 0) | (left <= right ? 2 : 0) | (left > right ? 4 : 0) | (left >= right ? 8 : 0) | (left == right ? 16 : 0) | (left != right ? 32 : 0);
        Count++;
        if (got == want)
            return;
        Wrong++;
        Console.WriteLine($"{what} {left} и {right}: {got:x} вместо {want:x}");
    }
}

internal sealed class Sbytes
{
    private sbyte _field;

    public static void All(sbyte value)
    {
        var array = new sbyte[] { default, value };
        var box = new Sbytes { _field = value };
        sbyte local = value;
        Check.Same("sbyte массив", Array0(array, 1), value, -128m);
        Check.Same("sbyte поле", Field0(box), value, -128m);
        Check.Same("sbyte ссылка", ByRef0(ref local), value, -128m);
        Check.Same("sbyte регистр", Reg0(value), value, -128m);
        Check.Same("sbyte массив", Array1(array, 1), value, -127m);
        Check.Same("sbyte поле", Field1(box), value, -127m);
        Check.Same("sbyte ссылка", ByRef1(ref local), value, -127m);
        Check.Same("sbyte регистр", Reg1(value), value, -127m);
        Check.Same("sbyte массив", Array2(array, 1), value, -1m);
        Check.Same("sbyte поле", Field2(box), value, -1m);
        Check.Same("sbyte ссылка", ByRef2(ref local), value, -1m);
        Check.Same("sbyte регистр", Reg2(value), value, -1m);
        Check.Same("sbyte массив", Array3(array, 1), value, 0m);
        Check.Same("sbyte поле", Field3(box), value, 0m);
        Check.Same("sbyte ссылка", ByRef3(ref local), value, 0m);
        Check.Same("sbyte регистр", Reg3(value), value, 0m);
        Check.Same("sbyte массив", Array4(array, 1), value, 1m);
        Check.Same("sbyte поле", Field4(box), value, 1m);
        Check.Same("sbyte ссылка", ByRef4(ref local), value, 1m);
        Check.Same("sbyte регистр", Reg4(value), value, 1m);
        Check.Same("sbyte массив", Array5(array, 1), value, 2m);
        Check.Same("sbyte поле", Field5(box), value, 2m);
        Check.Same("sbyte ссылка", ByRef5(ref local), value, 2m);
        Check.Same("sbyte регистр", Reg5(value), value, 2m);
        Check.Same("sbyte массив", Array6(array, 1), value, 126m);
        Check.Same("sbyte поле", Field6(box), value, 126m);
        Check.Same("sbyte ссылка", ByRef6(ref local), value, 126m);
        Check.Same("sbyte регистр", Reg6(value), value, 126m);
        Check.Same("sbyte массив", Array7(array, 1), value, 127m);
        Check.Same("sbyte поле", Field7(box), value, 127m);
        Check.Same("sbyte ссылка", ByRef7(ref local), value, 127m);
        Check.Same("sbyte регистр", Reg7(value), value, 127m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (-128))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-128))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-128))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-128))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-128))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Sbytes box) => (box._field < (-128) ? 1 : 0) | (box._field <= (-128) ? 2 : 0) | (box._field > (-128) ? 4 : 0) | (box._field >= (-128) ? 8 : 0) | (box._field == (-128) ? 16 : 0) | (box._field != (-128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref sbyte at)
    {
        int got = 0;
        if (at < (-128))
            got |= 1;
        Skip(ref got);
        if (at <= (-128))
            got |= 2;
        Skip(ref got);
        if (at > (-128))
            got |= 4;
        Skip(ref got);
        if (at >= (-128))
            got |= 8;
        Skip(ref got);
        if (at == (-128))
            got |= 16;
        Skip(ref got);
        if (at != (-128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(sbyte value) => (value < (-128) ? 1 : 0) | (value <= (-128) ? 2 : 0) | (value > (-128) ? 4 : 0) | (value >= (-128) ? 8 : 0) | (value == (-128) ? 16 : 0) | (value != (-128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (-127))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-127))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-127))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-127))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-127))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Sbytes box) => (box._field < (-127) ? 1 : 0) | (box._field <= (-127) ? 2 : 0) | (box._field > (-127) ? 4 : 0) | (box._field >= (-127) ? 8 : 0) | (box._field == (-127) ? 16 : 0) | (box._field != (-127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref sbyte at)
    {
        int got = 0;
        if (at < (-127))
            got |= 1;
        Skip(ref got);
        if (at <= (-127))
            got |= 2;
        Skip(ref got);
        if (at > (-127))
            got |= 4;
        Skip(ref got);
        if (at >= (-127))
            got |= 8;
        Skip(ref got);
        if (at == (-127))
            got |= 16;
        Skip(ref got);
        if (at != (-127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(sbyte value) => (value < (-127) ? 1 : 0) | (value <= (-127) ? 2 : 0) | (value > (-127) ? 4 : 0) | (value >= (-127) ? 8 : 0) | (value == (-127) ? 16 : 0) | (value != (-127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (-1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Sbytes box) => (box._field < (-1) ? 1 : 0) | (box._field <= (-1) ? 2 : 0) | (box._field > (-1) ? 4 : 0) | (box._field >= (-1) ? 8 : 0) | (box._field == (-1) ? 16 : 0) | (box._field != (-1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref sbyte at)
    {
        int got = 0;
        if (at < (-1))
            got |= 1;
        Skip(ref got);
        if (at <= (-1))
            got |= 2;
        Skip(ref got);
        if (at > (-1))
            got |= 4;
        Skip(ref got);
        if (at >= (-1))
            got |= 8;
        Skip(ref got);
        if (at == (-1))
            got |= 16;
        Skip(ref got);
        if (at != (-1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(sbyte value) => (value < (-1) ? 1 : 0) | (value <= (-1) ? 2 : 0) | (value > (-1) ? 4 : 0) | (value >= (-1) ? 8 : 0) | (value == (-1) ? 16 : 0) | (value != (-1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (0))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (0))
            got |= 2;
        Skip(ref got);
        if (a[i] > (0))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (0))
            got |= 8;
        Skip(ref got);
        if (a[i] == (0))
            got |= 16;
        Skip(ref got);
        if (a[i] != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Sbytes box) => (box._field < (0) ? 1 : 0) | (box._field <= (0) ? 2 : 0) | (box._field > (0) ? 4 : 0) | (box._field >= (0) ? 8 : 0) | (box._field == (0) ? 16 : 0) | (box._field != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref sbyte at)
    {
        int got = 0;
        if (at < (0))
            got |= 1;
        Skip(ref got);
        if (at <= (0))
            got |= 2;
        Skip(ref got);
        if (at > (0))
            got |= 4;
        Skip(ref got);
        if (at >= (0))
            got |= 8;
        Skip(ref got);
        if (at == (0))
            got |= 16;
        Skip(ref got);
        if (at != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(sbyte value) => (value < (0) ? 1 : 0) | (value <= (0) ? 2 : 0) | (value > (0) ? 4 : 0) | (value >= (0) ? 8 : 0) | (value == (0) ? 16 : 0) | (value != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Sbytes box) => (box._field < (1) ? 1 : 0) | (box._field <= (1) ? 2 : 0) | (box._field > (1) ? 4 : 0) | (box._field >= (1) ? 8 : 0) | (box._field == (1) ? 16 : 0) | (box._field != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref sbyte at)
    {
        int got = 0;
        if (at < (1))
            got |= 1;
        Skip(ref got);
        if (at <= (1))
            got |= 2;
        Skip(ref got);
        if (at > (1))
            got |= 4;
        Skip(ref got);
        if (at >= (1))
            got |= 8;
        Skip(ref got);
        if (at == (1))
            got |= 16;
        Skip(ref got);
        if (at != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(sbyte value) => (value < (1) ? 1 : 0) | (value <= (1) ? 2 : 0) | (value > (1) ? 4 : 0) | (value >= (1) ? 8 : 0) | (value == (1) ? 16 : 0) | (value != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (2))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (2))
            got |= 2;
        Skip(ref got);
        if (a[i] > (2))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (2))
            got |= 8;
        Skip(ref got);
        if (a[i] == (2))
            got |= 16;
        Skip(ref got);
        if (a[i] != (2))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Sbytes box) => (box._field < (2) ? 1 : 0) | (box._field <= (2) ? 2 : 0) | (box._field > (2) ? 4 : 0) | (box._field >= (2) ? 8 : 0) | (box._field == (2) ? 16 : 0) | (box._field != (2) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref sbyte at)
    {
        int got = 0;
        if (at < (2))
            got |= 1;
        Skip(ref got);
        if (at <= (2))
            got |= 2;
        Skip(ref got);
        if (at > (2))
            got |= 4;
        Skip(ref got);
        if (at >= (2))
            got |= 8;
        Skip(ref got);
        if (at == (2))
            got |= 16;
        Skip(ref got);
        if (at != (2))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(sbyte value) => (value < (2) ? 1 : 0) | (value <= (2) ? 2 : 0) | (value > (2) ? 4 : 0) | (value >= (2) ? 8 : 0) | (value == (2) ? 16 : 0) | (value != (2) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (126))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (126))
            got |= 2;
        Skip(ref got);
        if (a[i] > (126))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (126))
            got |= 8;
        Skip(ref got);
        if (a[i] == (126))
            got |= 16;
        Skip(ref got);
        if (a[i] != (126))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Sbytes box) => (box._field < (126) ? 1 : 0) | (box._field <= (126) ? 2 : 0) | (box._field > (126) ? 4 : 0) | (box._field >= (126) ? 8 : 0) | (box._field == (126) ? 16 : 0) | (box._field != (126) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref sbyte at)
    {
        int got = 0;
        if (at < (126))
            got |= 1;
        Skip(ref got);
        if (at <= (126))
            got |= 2;
        Skip(ref got);
        if (at > (126))
            got |= 4;
        Skip(ref got);
        if (at >= (126))
            got |= 8;
        Skip(ref got);
        if (at == (126))
            got |= 16;
        Skip(ref got);
        if (at != (126))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(sbyte value) => (value < (126) ? 1 : 0) | (value <= (126) ? 2 : 0) | (value > (126) ? 4 : 0) | (value >= (126) ? 8 : 0) | (value == (126) ? 16 : 0) | (value != (126) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(sbyte[] a, int i)
    {
        int got = 0;
        if (a[i] < (127))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (127))
            got |= 2;
        Skip(ref got);
        if (a[i] > (127))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (127))
            got |= 8;
        Skip(ref got);
        if (a[i] == (127))
            got |= 16;
        Skip(ref got);
        if (a[i] != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Sbytes box) => (box._field < (127) ? 1 : 0) | (box._field <= (127) ? 2 : 0) | (box._field > (127) ? 4 : 0) | (box._field >= (127) ? 8 : 0) | (box._field == (127) ? 16 : 0) | (box._field != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref sbyte at)
    {
        int got = 0;
        if (at < (127))
            got |= 1;
        Skip(ref got);
        if (at <= (127))
            got |= 2;
        Skip(ref got);
        if (at > (127))
            got |= 4;
        Skip(ref got);
        if (at >= (127))
            got |= 8;
        Skip(ref got);
        if (at == (127))
            got |= 16;
        Skip(ref got);
        if (at != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(sbyte value) => (value < (127) ? 1 : 0) | (value <= (127) ? 2 : 0) | (value > (127) ? 4 : 0) | (value >= (127) ? 8 : 0) | (value == (127) ? 16 : 0) | (value != (127) ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Bytes
{
    private byte _field;

    public static void All(byte value)
    {
        var array = new byte[] { default, value };
        var box = new Bytes { _field = value };
        byte local = value;
        Check.Same("byte массив", Array0(array, 1), value, 0m);
        Check.Same("byte поле", Field0(box), value, 0m);
        Check.Same("byte ссылка", ByRef0(ref local), value, 0m);
        Check.Same("byte регистр", Reg0(value), value, 0m);
        Check.Same("byte массив", Array1(array, 1), value, 1m);
        Check.Same("byte поле", Field1(box), value, 1m);
        Check.Same("byte ссылка", ByRef1(ref local), value, 1m);
        Check.Same("byte регистр", Reg1(value), value, 1m);
        Check.Same("byte массив", Array2(array, 1), value, 2m);
        Check.Same("byte поле", Field2(box), value, 2m);
        Check.Same("byte ссылка", ByRef2(ref local), value, 2m);
        Check.Same("byte регистр", Reg2(value), value, 2m);
        Check.Same("byte массив", Array3(array, 1), value, 126m);
        Check.Same("byte поле", Field3(box), value, 126m);
        Check.Same("byte ссылка", ByRef3(ref local), value, 126m);
        Check.Same("byte регистр", Reg3(value), value, 126m);
        Check.Same("byte массив", Array4(array, 1), value, 127m);
        Check.Same("byte поле", Field4(box), value, 127m);
        Check.Same("byte ссылка", ByRef4(ref local), value, 127m);
        Check.Same("byte регистр", Reg4(value), value, 127m);
        Check.Same("byte массив", Array5(array, 1), value, 128m);
        Check.Same("byte поле", Field5(box), value, 128m);
        Check.Same("byte ссылка", ByRef5(ref local), value, 128m);
        Check.Same("byte регистр", Reg5(value), value, 128m);
        Check.Same("byte массив", Array6(array, 1), value, 129m);
        Check.Same("byte поле", Field6(box), value, 129m);
        Check.Same("byte ссылка", ByRef6(ref local), value, 129m);
        Check.Same("byte регистр", Reg6(value), value, 129m);
        Check.Same("byte массив", Array7(array, 1), value, 254m);
        Check.Same("byte поле", Field7(box), value, 254m);
        Check.Same("byte ссылка", ByRef7(ref local), value, 254m);
        Check.Same("byte регистр", Reg7(value), value, 254m);
        Check.Same("byte массив", Array8(array, 1), value, 255m);
        Check.Same("byte поле", Field8(box), value, 255m);
        Check.Same("byte ссылка", ByRef8(ref local), value, 255m);
        Check.Same("byte регистр", Reg8(value), value, 255m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (0))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (0))
            got |= 2;
        Skip(ref got);
        if (a[i] > (0))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (0))
            got |= 8;
        Skip(ref got);
        if (a[i] == (0))
            got |= 16;
        Skip(ref got);
        if (a[i] != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Bytes box) => (box._field < (0) ? 1 : 0) | (box._field <= (0) ? 2 : 0) | (box._field > (0) ? 4 : 0) | (box._field >= (0) ? 8 : 0) | (box._field == (0) ? 16 : 0) | (box._field != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref byte at)
    {
        int got = 0;
        if (at < (0))
            got |= 1;
        Skip(ref got);
        if (at <= (0))
            got |= 2;
        Skip(ref got);
        if (at > (0))
            got |= 4;
        Skip(ref got);
        if (at >= (0))
            got |= 8;
        Skip(ref got);
        if (at == (0))
            got |= 16;
        Skip(ref got);
        if (at != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(byte value) => (value < (0) ? 1 : 0) | (value <= (0) ? 2 : 0) | (value > (0) ? 4 : 0) | (value >= (0) ? 8 : 0) | (value == (0) ? 16 : 0) | (value != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Bytes box) => (box._field < (1) ? 1 : 0) | (box._field <= (1) ? 2 : 0) | (box._field > (1) ? 4 : 0) | (box._field >= (1) ? 8 : 0) | (box._field == (1) ? 16 : 0) | (box._field != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref byte at)
    {
        int got = 0;
        if (at < (1))
            got |= 1;
        Skip(ref got);
        if (at <= (1))
            got |= 2;
        Skip(ref got);
        if (at > (1))
            got |= 4;
        Skip(ref got);
        if (at >= (1))
            got |= 8;
        Skip(ref got);
        if (at == (1))
            got |= 16;
        Skip(ref got);
        if (at != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(byte value) => (value < (1) ? 1 : 0) | (value <= (1) ? 2 : 0) | (value > (1) ? 4 : 0) | (value >= (1) ? 8 : 0) | (value == (1) ? 16 : 0) | (value != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (2))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (2))
            got |= 2;
        Skip(ref got);
        if (a[i] > (2))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (2))
            got |= 8;
        Skip(ref got);
        if (a[i] == (2))
            got |= 16;
        Skip(ref got);
        if (a[i] != (2))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Bytes box) => (box._field < (2) ? 1 : 0) | (box._field <= (2) ? 2 : 0) | (box._field > (2) ? 4 : 0) | (box._field >= (2) ? 8 : 0) | (box._field == (2) ? 16 : 0) | (box._field != (2) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref byte at)
    {
        int got = 0;
        if (at < (2))
            got |= 1;
        Skip(ref got);
        if (at <= (2))
            got |= 2;
        Skip(ref got);
        if (at > (2))
            got |= 4;
        Skip(ref got);
        if (at >= (2))
            got |= 8;
        Skip(ref got);
        if (at == (2))
            got |= 16;
        Skip(ref got);
        if (at != (2))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(byte value) => (value < (2) ? 1 : 0) | (value <= (2) ? 2 : 0) | (value > (2) ? 4 : 0) | (value >= (2) ? 8 : 0) | (value == (2) ? 16 : 0) | (value != (2) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (126))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (126))
            got |= 2;
        Skip(ref got);
        if (a[i] > (126))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (126))
            got |= 8;
        Skip(ref got);
        if (a[i] == (126))
            got |= 16;
        Skip(ref got);
        if (a[i] != (126))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Bytes box) => (box._field < (126) ? 1 : 0) | (box._field <= (126) ? 2 : 0) | (box._field > (126) ? 4 : 0) | (box._field >= (126) ? 8 : 0) | (box._field == (126) ? 16 : 0) | (box._field != (126) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref byte at)
    {
        int got = 0;
        if (at < (126))
            got |= 1;
        Skip(ref got);
        if (at <= (126))
            got |= 2;
        Skip(ref got);
        if (at > (126))
            got |= 4;
        Skip(ref got);
        if (at >= (126))
            got |= 8;
        Skip(ref got);
        if (at == (126))
            got |= 16;
        Skip(ref got);
        if (at != (126))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(byte value) => (value < (126) ? 1 : 0) | (value <= (126) ? 2 : 0) | (value > (126) ? 4 : 0) | (value >= (126) ? 8 : 0) | (value == (126) ? 16 : 0) | (value != (126) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (127))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (127))
            got |= 2;
        Skip(ref got);
        if (a[i] > (127))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (127))
            got |= 8;
        Skip(ref got);
        if (a[i] == (127))
            got |= 16;
        Skip(ref got);
        if (a[i] != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Bytes box) => (box._field < (127) ? 1 : 0) | (box._field <= (127) ? 2 : 0) | (box._field > (127) ? 4 : 0) | (box._field >= (127) ? 8 : 0) | (box._field == (127) ? 16 : 0) | (box._field != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref byte at)
    {
        int got = 0;
        if (at < (127))
            got |= 1;
        Skip(ref got);
        if (at <= (127))
            got |= 2;
        Skip(ref got);
        if (at > (127))
            got |= 4;
        Skip(ref got);
        if (at >= (127))
            got |= 8;
        Skip(ref got);
        if (at == (127))
            got |= 16;
        Skip(ref got);
        if (at != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(byte value) => (value < (127) ? 1 : 0) | (value <= (127) ? 2 : 0) | (value > (127) ? 4 : 0) | (value >= (127) ? 8 : 0) | (value == (127) ? 16 : 0) | (value != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (128))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (128))
            got |= 2;
        Skip(ref got);
        if (a[i] > (128))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (128))
            got |= 8;
        Skip(ref got);
        if (a[i] == (128))
            got |= 16;
        Skip(ref got);
        if (a[i] != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Bytes box) => (box._field < (128) ? 1 : 0) | (box._field <= (128) ? 2 : 0) | (box._field > (128) ? 4 : 0) | (box._field >= (128) ? 8 : 0) | (box._field == (128) ? 16 : 0) | (box._field != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref byte at)
    {
        int got = 0;
        if (at < (128))
            got |= 1;
        Skip(ref got);
        if (at <= (128))
            got |= 2;
        Skip(ref got);
        if (at > (128))
            got |= 4;
        Skip(ref got);
        if (at >= (128))
            got |= 8;
        Skip(ref got);
        if (at == (128))
            got |= 16;
        Skip(ref got);
        if (at != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(byte value) => (value < (128) ? 1 : 0) | (value <= (128) ? 2 : 0) | (value > (128) ? 4 : 0) | (value >= (128) ? 8 : 0) | (value == (128) ? 16 : 0) | (value != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (129))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (129))
            got |= 2;
        Skip(ref got);
        if (a[i] > (129))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (129))
            got |= 8;
        Skip(ref got);
        if (a[i] == (129))
            got |= 16;
        Skip(ref got);
        if (a[i] != (129))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Bytes box) => (box._field < (129) ? 1 : 0) | (box._field <= (129) ? 2 : 0) | (box._field > (129) ? 4 : 0) | (box._field >= (129) ? 8 : 0) | (box._field == (129) ? 16 : 0) | (box._field != (129) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref byte at)
    {
        int got = 0;
        if (at < (129))
            got |= 1;
        Skip(ref got);
        if (at <= (129))
            got |= 2;
        Skip(ref got);
        if (at > (129))
            got |= 4;
        Skip(ref got);
        if (at >= (129))
            got |= 8;
        Skip(ref got);
        if (at == (129))
            got |= 16;
        Skip(ref got);
        if (at != (129))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(byte value) => (value < (129) ? 1 : 0) | (value <= (129) ? 2 : 0) | (value > (129) ? 4 : 0) | (value >= (129) ? 8 : 0) | (value == (129) ? 16 : 0) | (value != (129) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (254))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (254))
            got |= 2;
        Skip(ref got);
        if (a[i] > (254))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (254))
            got |= 8;
        Skip(ref got);
        if (a[i] == (254))
            got |= 16;
        Skip(ref got);
        if (a[i] != (254))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Bytes box) => (box._field < (254) ? 1 : 0) | (box._field <= (254) ? 2 : 0) | (box._field > (254) ? 4 : 0) | (box._field >= (254) ? 8 : 0) | (box._field == (254) ? 16 : 0) | (box._field != (254) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref byte at)
    {
        int got = 0;
        if (at < (254))
            got |= 1;
        Skip(ref got);
        if (at <= (254))
            got |= 2;
        Skip(ref got);
        if (at > (254))
            got |= 4;
        Skip(ref got);
        if (at >= (254))
            got |= 8;
        Skip(ref got);
        if (at == (254))
            got |= 16;
        Skip(ref got);
        if (at != (254))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(byte value) => (value < (254) ? 1 : 0) | (value <= (254) ? 2 : 0) | (value > (254) ? 4 : 0) | (value >= (254) ? 8 : 0) | (value == (254) ? 16 : 0) | (value != (254) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(byte[] a, int i)
    {
        int got = 0;
        if (a[i] < (255))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (255))
            got |= 2;
        Skip(ref got);
        if (a[i] > (255))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (255))
            got |= 8;
        Skip(ref got);
        if (a[i] == (255))
            got |= 16;
        Skip(ref got);
        if (a[i] != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Bytes box) => (box._field < (255) ? 1 : 0) | (box._field <= (255) ? 2 : 0) | (box._field > (255) ? 4 : 0) | (box._field >= (255) ? 8 : 0) | (box._field == (255) ? 16 : 0) | (box._field != (255) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref byte at)
    {
        int got = 0;
        if (at < (255))
            got |= 1;
        Skip(ref got);
        if (at <= (255))
            got |= 2;
        Skip(ref got);
        if (at > (255))
            got |= 4;
        Skip(ref got);
        if (at >= (255))
            got |= 8;
        Skip(ref got);
        if (at == (255))
            got |= 16;
        Skip(ref got);
        if (at != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(byte value) => (value < (255) ? 1 : 0) | (value <= (255) ? 2 : 0) | (value > (255) ? 4 : 0) | (value >= (255) ? 8 : 0) | (value == (255) ? 16 : 0) | (value != (255) ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Shorts
{
    private short _field;

    public static void All(short value)
    {
        var array = new short[] { default, value };
        var box = new Shorts { _field = value };
        short local = value;
        Check.Same("short массив", Array0(array, 1), value, -32768m);
        Check.Same("short поле", Field0(box), value, -32768m);
        Check.Same("short ссылка", ByRef0(ref local), value, -32768m);
        Check.Same("short регистр", Reg0(value), value, -32768m);
        Check.Same("short массив", Array1(array, 1), value, -129m);
        Check.Same("short поле", Field1(box), value, -129m);
        Check.Same("short ссылка", ByRef1(ref local), value, -129m);
        Check.Same("short регистр", Reg1(value), value, -129m);
        Check.Same("short массив", Array2(array, 1), value, -128m);
        Check.Same("short поле", Field2(box), value, -128m);
        Check.Same("short ссылка", ByRef2(ref local), value, -128m);
        Check.Same("short регистр", Reg2(value), value, -128m);
        Check.Same("short массив", Array3(array, 1), value, -1m);
        Check.Same("short поле", Field3(box), value, -1m);
        Check.Same("short ссылка", ByRef3(ref local), value, -1m);
        Check.Same("short регистр", Reg3(value), value, -1m);
        Check.Same("short массив", Array4(array, 1), value, 0m);
        Check.Same("short поле", Field4(box), value, 0m);
        Check.Same("short ссылка", ByRef4(ref local), value, 0m);
        Check.Same("short регистр", Reg4(value), value, 0m);
        Check.Same("short массив", Array5(array, 1), value, 1m);
        Check.Same("short поле", Field5(box), value, 1m);
        Check.Same("short ссылка", ByRef5(ref local), value, 1m);
        Check.Same("short регистр", Reg5(value), value, 1m);
        Check.Same("short массив", Array6(array, 1), value, 127m);
        Check.Same("short поле", Field6(box), value, 127m);
        Check.Same("short ссылка", ByRef6(ref local), value, 127m);
        Check.Same("short регистр", Reg6(value), value, 127m);
        Check.Same("short массив", Array7(array, 1), value, 128m);
        Check.Same("short поле", Field7(box), value, 128m);
        Check.Same("short ссылка", ByRef7(ref local), value, 128m);
        Check.Same("short регистр", Reg7(value), value, 128m);
        Check.Same("short массив", Array8(array, 1), value, 255m);
        Check.Same("short поле", Field8(box), value, 255m);
        Check.Same("short ссылка", ByRef8(ref local), value, 255m);
        Check.Same("short регистр", Reg8(value), value, 255m);
        Check.Same("short массив", Array9(array, 1), value, 256m);
        Check.Same("short поле", Field9(box), value, 256m);
        Check.Same("short ссылка", ByRef9(ref local), value, 256m);
        Check.Same("short регистр", Reg9(value), value, 256m);
        Check.Same("short массив", Array10(array, 1), value, 32767m);
        Check.Same("short поле", Field10(box), value, 32767m);
        Check.Same("short ссылка", ByRef10(ref local), value, 32767m);
        Check.Same("short регистр", Reg10(value), value, 32767m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (-32768))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-32768))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-32768))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-32768))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-32768))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-32768))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Shorts box) => (box._field < (-32768) ? 1 : 0) | (box._field <= (-32768) ? 2 : 0) | (box._field > (-32768) ? 4 : 0) | (box._field >= (-32768) ? 8 : 0) | (box._field == (-32768) ? 16 : 0) | (box._field != (-32768) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref short at)
    {
        int got = 0;
        if (at < (-32768))
            got |= 1;
        Skip(ref got);
        if (at <= (-32768))
            got |= 2;
        Skip(ref got);
        if (at > (-32768))
            got |= 4;
        Skip(ref got);
        if (at >= (-32768))
            got |= 8;
        Skip(ref got);
        if (at == (-32768))
            got |= 16;
        Skip(ref got);
        if (at != (-32768))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(short value) => (value < (-32768) ? 1 : 0) | (value <= (-32768) ? 2 : 0) | (value > (-32768) ? 4 : 0) | (value >= (-32768) ? 8 : 0) | (value == (-32768) ? 16 : 0) | (value != (-32768) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (-129))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-129))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-129))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-129))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-129))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-129))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Shorts box) => (box._field < (-129) ? 1 : 0) | (box._field <= (-129) ? 2 : 0) | (box._field > (-129) ? 4 : 0) | (box._field >= (-129) ? 8 : 0) | (box._field == (-129) ? 16 : 0) | (box._field != (-129) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref short at)
    {
        int got = 0;
        if (at < (-129))
            got |= 1;
        Skip(ref got);
        if (at <= (-129))
            got |= 2;
        Skip(ref got);
        if (at > (-129))
            got |= 4;
        Skip(ref got);
        if (at >= (-129))
            got |= 8;
        Skip(ref got);
        if (at == (-129))
            got |= 16;
        Skip(ref got);
        if (at != (-129))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(short value) => (value < (-129) ? 1 : 0) | (value <= (-129) ? 2 : 0) | (value > (-129) ? 4 : 0) | (value >= (-129) ? 8 : 0) | (value == (-129) ? 16 : 0) | (value != (-129) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (-128))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-128))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-128))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-128))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-128))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Shorts box) => (box._field < (-128) ? 1 : 0) | (box._field <= (-128) ? 2 : 0) | (box._field > (-128) ? 4 : 0) | (box._field >= (-128) ? 8 : 0) | (box._field == (-128) ? 16 : 0) | (box._field != (-128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref short at)
    {
        int got = 0;
        if (at < (-128))
            got |= 1;
        Skip(ref got);
        if (at <= (-128))
            got |= 2;
        Skip(ref got);
        if (at > (-128))
            got |= 4;
        Skip(ref got);
        if (at >= (-128))
            got |= 8;
        Skip(ref got);
        if (at == (-128))
            got |= 16;
        Skip(ref got);
        if (at != (-128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(short value) => (value < (-128) ? 1 : 0) | (value <= (-128) ? 2 : 0) | (value > (-128) ? 4 : 0) | (value >= (-128) ? 8 : 0) | (value == (-128) ? 16 : 0) | (value != (-128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (-1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Shorts box) => (box._field < (-1) ? 1 : 0) | (box._field <= (-1) ? 2 : 0) | (box._field > (-1) ? 4 : 0) | (box._field >= (-1) ? 8 : 0) | (box._field == (-1) ? 16 : 0) | (box._field != (-1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref short at)
    {
        int got = 0;
        if (at < (-1))
            got |= 1;
        Skip(ref got);
        if (at <= (-1))
            got |= 2;
        Skip(ref got);
        if (at > (-1))
            got |= 4;
        Skip(ref got);
        if (at >= (-1))
            got |= 8;
        Skip(ref got);
        if (at == (-1))
            got |= 16;
        Skip(ref got);
        if (at != (-1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(short value) => (value < (-1) ? 1 : 0) | (value <= (-1) ? 2 : 0) | (value > (-1) ? 4 : 0) | (value >= (-1) ? 8 : 0) | (value == (-1) ? 16 : 0) | (value != (-1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (0))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (0))
            got |= 2;
        Skip(ref got);
        if (a[i] > (0))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (0))
            got |= 8;
        Skip(ref got);
        if (a[i] == (0))
            got |= 16;
        Skip(ref got);
        if (a[i] != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Shorts box) => (box._field < (0) ? 1 : 0) | (box._field <= (0) ? 2 : 0) | (box._field > (0) ? 4 : 0) | (box._field >= (0) ? 8 : 0) | (box._field == (0) ? 16 : 0) | (box._field != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref short at)
    {
        int got = 0;
        if (at < (0))
            got |= 1;
        Skip(ref got);
        if (at <= (0))
            got |= 2;
        Skip(ref got);
        if (at > (0))
            got |= 4;
        Skip(ref got);
        if (at >= (0))
            got |= 8;
        Skip(ref got);
        if (at == (0))
            got |= 16;
        Skip(ref got);
        if (at != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(short value) => (value < (0) ? 1 : 0) | (value <= (0) ? 2 : 0) | (value > (0) ? 4 : 0) | (value >= (0) ? 8 : 0) | (value == (0) ? 16 : 0) | (value != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Shorts box) => (box._field < (1) ? 1 : 0) | (box._field <= (1) ? 2 : 0) | (box._field > (1) ? 4 : 0) | (box._field >= (1) ? 8 : 0) | (box._field == (1) ? 16 : 0) | (box._field != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref short at)
    {
        int got = 0;
        if (at < (1))
            got |= 1;
        Skip(ref got);
        if (at <= (1))
            got |= 2;
        Skip(ref got);
        if (at > (1))
            got |= 4;
        Skip(ref got);
        if (at >= (1))
            got |= 8;
        Skip(ref got);
        if (at == (1))
            got |= 16;
        Skip(ref got);
        if (at != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(short value) => (value < (1) ? 1 : 0) | (value <= (1) ? 2 : 0) | (value > (1) ? 4 : 0) | (value >= (1) ? 8 : 0) | (value == (1) ? 16 : 0) | (value != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (127))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (127))
            got |= 2;
        Skip(ref got);
        if (a[i] > (127))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (127))
            got |= 8;
        Skip(ref got);
        if (a[i] == (127))
            got |= 16;
        Skip(ref got);
        if (a[i] != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Shorts box) => (box._field < (127) ? 1 : 0) | (box._field <= (127) ? 2 : 0) | (box._field > (127) ? 4 : 0) | (box._field >= (127) ? 8 : 0) | (box._field == (127) ? 16 : 0) | (box._field != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref short at)
    {
        int got = 0;
        if (at < (127))
            got |= 1;
        Skip(ref got);
        if (at <= (127))
            got |= 2;
        Skip(ref got);
        if (at > (127))
            got |= 4;
        Skip(ref got);
        if (at >= (127))
            got |= 8;
        Skip(ref got);
        if (at == (127))
            got |= 16;
        Skip(ref got);
        if (at != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(short value) => (value < (127) ? 1 : 0) | (value <= (127) ? 2 : 0) | (value > (127) ? 4 : 0) | (value >= (127) ? 8 : 0) | (value == (127) ? 16 : 0) | (value != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (128))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (128))
            got |= 2;
        Skip(ref got);
        if (a[i] > (128))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (128))
            got |= 8;
        Skip(ref got);
        if (a[i] == (128))
            got |= 16;
        Skip(ref got);
        if (a[i] != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Shorts box) => (box._field < (128) ? 1 : 0) | (box._field <= (128) ? 2 : 0) | (box._field > (128) ? 4 : 0) | (box._field >= (128) ? 8 : 0) | (box._field == (128) ? 16 : 0) | (box._field != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref short at)
    {
        int got = 0;
        if (at < (128))
            got |= 1;
        Skip(ref got);
        if (at <= (128))
            got |= 2;
        Skip(ref got);
        if (at > (128))
            got |= 4;
        Skip(ref got);
        if (at >= (128))
            got |= 8;
        Skip(ref got);
        if (at == (128))
            got |= 16;
        Skip(ref got);
        if (at != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(short value) => (value < (128) ? 1 : 0) | (value <= (128) ? 2 : 0) | (value > (128) ? 4 : 0) | (value >= (128) ? 8 : 0) | (value == (128) ? 16 : 0) | (value != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (255))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (255))
            got |= 2;
        Skip(ref got);
        if (a[i] > (255))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (255))
            got |= 8;
        Skip(ref got);
        if (a[i] == (255))
            got |= 16;
        Skip(ref got);
        if (a[i] != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Shorts box) => (box._field < (255) ? 1 : 0) | (box._field <= (255) ? 2 : 0) | (box._field > (255) ? 4 : 0) | (box._field >= (255) ? 8 : 0) | (box._field == (255) ? 16 : 0) | (box._field != (255) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref short at)
    {
        int got = 0;
        if (at < (255))
            got |= 1;
        Skip(ref got);
        if (at <= (255))
            got |= 2;
        Skip(ref got);
        if (at > (255))
            got |= 4;
        Skip(ref got);
        if (at >= (255))
            got |= 8;
        Skip(ref got);
        if (at == (255))
            got |= 16;
        Skip(ref got);
        if (at != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(short value) => (value < (255) ? 1 : 0) | (value <= (255) ? 2 : 0) | (value > (255) ? 4 : 0) | (value >= (255) ? 8 : 0) | (value == (255) ? 16 : 0) | (value != (255) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array9(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (256))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (256))
            got |= 2;
        Skip(ref got);
        if (a[i] > (256))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (256))
            got |= 8;
        Skip(ref got);
        if (a[i] == (256))
            got |= 16;
        Skip(ref got);
        if (a[i] != (256))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field9(Shorts box) => (box._field < (256) ? 1 : 0) | (box._field <= (256) ? 2 : 0) | (box._field > (256) ? 4 : 0) | (box._field >= (256) ? 8 : 0) | (box._field == (256) ? 16 : 0) | (box._field != (256) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef9(ref short at)
    {
        int got = 0;
        if (at < (256))
            got |= 1;
        Skip(ref got);
        if (at <= (256))
            got |= 2;
        Skip(ref got);
        if (at > (256))
            got |= 4;
        Skip(ref got);
        if (at >= (256))
            got |= 8;
        Skip(ref got);
        if (at == (256))
            got |= 16;
        Skip(ref got);
        if (at != (256))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg9(short value) => (value < (256) ? 1 : 0) | (value <= (256) ? 2 : 0) | (value > (256) ? 4 : 0) | (value >= (256) ? 8 : 0) | (value == (256) ? 16 : 0) | (value != (256) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array10(short[] a, int i)
    {
        int got = 0;
        if (a[i] < (32767))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (32767))
            got |= 2;
        Skip(ref got);
        if (a[i] > (32767))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (32767))
            got |= 8;
        Skip(ref got);
        if (a[i] == (32767))
            got |= 16;
        Skip(ref got);
        if (a[i] != (32767))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field10(Shorts box) => (box._field < (32767) ? 1 : 0) | (box._field <= (32767) ? 2 : 0) | (box._field > (32767) ? 4 : 0) | (box._field >= (32767) ? 8 : 0) | (box._field == (32767) ? 16 : 0) | (box._field != (32767) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef10(ref short at)
    {
        int got = 0;
        if (at < (32767))
            got |= 1;
        Skip(ref got);
        if (at <= (32767))
            got |= 2;
        Skip(ref got);
        if (at > (32767))
            got |= 4;
        Skip(ref got);
        if (at >= (32767))
            got |= 8;
        Skip(ref got);
        if (at == (32767))
            got |= 16;
        Skip(ref got);
        if (at != (32767))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg10(short value) => (value < (32767) ? 1 : 0) | (value <= (32767) ? 2 : 0) | (value > (32767) ? 4 : 0) | (value >= (32767) ? 8 : 0) | (value == (32767) ? 16 : 0) | (value != (32767) ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Ushorts
{
    private ushort _field;

    public static void All(ushort value)
    {
        var array = new ushort[] { default, value };
        var box = new Ushorts { _field = value };
        ushort local = value;
        Check.Same("ushort массив", Array0(array, 1), value, 0m);
        Check.Same("ushort поле", Field0(box), value, 0m);
        Check.Same("ushort ссылка", ByRef0(ref local), value, 0m);
        Check.Same("ushort регистр", Reg0(value), value, 0m);
        Check.Same("ushort массив", Array1(array, 1), value, 1m);
        Check.Same("ushort поле", Field1(box), value, 1m);
        Check.Same("ushort ссылка", ByRef1(ref local), value, 1m);
        Check.Same("ushort регистр", Reg1(value), value, 1m);
        Check.Same("ushort массив", Array2(array, 1), value, 127m);
        Check.Same("ushort поле", Field2(box), value, 127m);
        Check.Same("ushort ссылка", ByRef2(ref local), value, 127m);
        Check.Same("ushort регистр", Reg2(value), value, 127m);
        Check.Same("ushort массив", Array3(array, 1), value, 128m);
        Check.Same("ushort поле", Field3(box), value, 128m);
        Check.Same("ushort ссылка", ByRef3(ref local), value, 128m);
        Check.Same("ushort регистр", Reg3(value), value, 128m);
        Check.Same("ushort массив", Array4(array, 1), value, 255m);
        Check.Same("ushort поле", Field4(box), value, 255m);
        Check.Same("ushort ссылка", ByRef4(ref local), value, 255m);
        Check.Same("ushort регистр", Reg4(value), value, 255m);
        Check.Same("ushort массив", Array5(array, 1), value, 256m);
        Check.Same("ushort поле", Field5(box), value, 256m);
        Check.Same("ushort ссылка", ByRef5(ref local), value, 256m);
        Check.Same("ushort регистр", Reg5(value), value, 256m);
        Check.Same("ushort массив", Array6(array, 1), value, 32767m);
        Check.Same("ushort поле", Field6(box), value, 32767m);
        Check.Same("ushort ссылка", ByRef6(ref local), value, 32767m);
        Check.Same("ushort регистр", Reg6(value), value, 32767m);
        Check.Same("ushort массив", Array7(array, 1), value, 32768m);
        Check.Same("ushort поле", Field7(box), value, 32768m);
        Check.Same("ushort ссылка", ByRef7(ref local), value, 32768m);
        Check.Same("ushort регистр", Reg7(value), value, 32768m);
        Check.Same("ushort массив", Array8(array, 1), value, 65535m);
        Check.Same("ushort поле", Field8(box), value, 65535m);
        Check.Same("ushort ссылка", ByRef8(ref local), value, 65535m);
        Check.Same("ushort регистр", Reg8(value), value, 65535m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (0))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (0))
            got |= 2;
        Skip(ref got);
        if (a[i] > (0))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (0))
            got |= 8;
        Skip(ref got);
        if (a[i] == (0))
            got |= 16;
        Skip(ref got);
        if (a[i] != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Ushorts box) => (box._field < (0) ? 1 : 0) | (box._field <= (0) ? 2 : 0) | (box._field > (0) ? 4 : 0) | (box._field >= (0) ? 8 : 0) | (box._field == (0) ? 16 : 0) | (box._field != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref ushort at)
    {
        int got = 0;
        if (at < (0))
            got |= 1;
        Skip(ref got);
        if (at <= (0))
            got |= 2;
        Skip(ref got);
        if (at > (0))
            got |= 4;
        Skip(ref got);
        if (at >= (0))
            got |= 8;
        Skip(ref got);
        if (at == (0))
            got |= 16;
        Skip(ref got);
        if (at != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(ushort value) => (value < (0) ? 1 : 0) | (value <= (0) ? 2 : 0) | (value > (0) ? 4 : 0) | (value >= (0) ? 8 : 0) | (value == (0) ? 16 : 0) | (value != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Ushorts box) => (box._field < (1) ? 1 : 0) | (box._field <= (1) ? 2 : 0) | (box._field > (1) ? 4 : 0) | (box._field >= (1) ? 8 : 0) | (box._field == (1) ? 16 : 0) | (box._field != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref ushort at)
    {
        int got = 0;
        if (at < (1))
            got |= 1;
        Skip(ref got);
        if (at <= (1))
            got |= 2;
        Skip(ref got);
        if (at > (1))
            got |= 4;
        Skip(ref got);
        if (at >= (1))
            got |= 8;
        Skip(ref got);
        if (at == (1))
            got |= 16;
        Skip(ref got);
        if (at != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(ushort value) => (value < (1) ? 1 : 0) | (value <= (1) ? 2 : 0) | (value > (1) ? 4 : 0) | (value >= (1) ? 8 : 0) | (value == (1) ? 16 : 0) | (value != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (127))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (127))
            got |= 2;
        Skip(ref got);
        if (a[i] > (127))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (127))
            got |= 8;
        Skip(ref got);
        if (a[i] == (127))
            got |= 16;
        Skip(ref got);
        if (a[i] != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Ushorts box) => (box._field < (127) ? 1 : 0) | (box._field <= (127) ? 2 : 0) | (box._field > (127) ? 4 : 0) | (box._field >= (127) ? 8 : 0) | (box._field == (127) ? 16 : 0) | (box._field != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref ushort at)
    {
        int got = 0;
        if (at < (127))
            got |= 1;
        Skip(ref got);
        if (at <= (127))
            got |= 2;
        Skip(ref got);
        if (at > (127))
            got |= 4;
        Skip(ref got);
        if (at >= (127))
            got |= 8;
        Skip(ref got);
        if (at == (127))
            got |= 16;
        Skip(ref got);
        if (at != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(ushort value) => (value < (127) ? 1 : 0) | (value <= (127) ? 2 : 0) | (value > (127) ? 4 : 0) | (value >= (127) ? 8 : 0) | (value == (127) ? 16 : 0) | (value != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (128))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (128))
            got |= 2;
        Skip(ref got);
        if (a[i] > (128))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (128))
            got |= 8;
        Skip(ref got);
        if (a[i] == (128))
            got |= 16;
        Skip(ref got);
        if (a[i] != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Ushorts box) => (box._field < (128) ? 1 : 0) | (box._field <= (128) ? 2 : 0) | (box._field > (128) ? 4 : 0) | (box._field >= (128) ? 8 : 0) | (box._field == (128) ? 16 : 0) | (box._field != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref ushort at)
    {
        int got = 0;
        if (at < (128))
            got |= 1;
        Skip(ref got);
        if (at <= (128))
            got |= 2;
        Skip(ref got);
        if (at > (128))
            got |= 4;
        Skip(ref got);
        if (at >= (128))
            got |= 8;
        Skip(ref got);
        if (at == (128))
            got |= 16;
        Skip(ref got);
        if (at != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(ushort value) => (value < (128) ? 1 : 0) | (value <= (128) ? 2 : 0) | (value > (128) ? 4 : 0) | (value >= (128) ? 8 : 0) | (value == (128) ? 16 : 0) | (value != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (255))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (255))
            got |= 2;
        Skip(ref got);
        if (a[i] > (255))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (255))
            got |= 8;
        Skip(ref got);
        if (a[i] == (255))
            got |= 16;
        Skip(ref got);
        if (a[i] != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Ushorts box) => (box._field < (255) ? 1 : 0) | (box._field <= (255) ? 2 : 0) | (box._field > (255) ? 4 : 0) | (box._field >= (255) ? 8 : 0) | (box._field == (255) ? 16 : 0) | (box._field != (255) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref ushort at)
    {
        int got = 0;
        if (at < (255))
            got |= 1;
        Skip(ref got);
        if (at <= (255))
            got |= 2;
        Skip(ref got);
        if (at > (255))
            got |= 4;
        Skip(ref got);
        if (at >= (255))
            got |= 8;
        Skip(ref got);
        if (at == (255))
            got |= 16;
        Skip(ref got);
        if (at != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(ushort value) => (value < (255) ? 1 : 0) | (value <= (255) ? 2 : 0) | (value > (255) ? 4 : 0) | (value >= (255) ? 8 : 0) | (value == (255) ? 16 : 0) | (value != (255) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (256))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (256))
            got |= 2;
        Skip(ref got);
        if (a[i] > (256))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (256))
            got |= 8;
        Skip(ref got);
        if (a[i] == (256))
            got |= 16;
        Skip(ref got);
        if (a[i] != (256))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Ushorts box) => (box._field < (256) ? 1 : 0) | (box._field <= (256) ? 2 : 0) | (box._field > (256) ? 4 : 0) | (box._field >= (256) ? 8 : 0) | (box._field == (256) ? 16 : 0) | (box._field != (256) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref ushort at)
    {
        int got = 0;
        if (at < (256))
            got |= 1;
        Skip(ref got);
        if (at <= (256))
            got |= 2;
        Skip(ref got);
        if (at > (256))
            got |= 4;
        Skip(ref got);
        if (at >= (256))
            got |= 8;
        Skip(ref got);
        if (at == (256))
            got |= 16;
        Skip(ref got);
        if (at != (256))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(ushort value) => (value < (256) ? 1 : 0) | (value <= (256) ? 2 : 0) | (value > (256) ? 4 : 0) | (value >= (256) ? 8 : 0) | (value == (256) ? 16 : 0) | (value != (256) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (32767))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (32767))
            got |= 2;
        Skip(ref got);
        if (a[i] > (32767))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (32767))
            got |= 8;
        Skip(ref got);
        if (a[i] == (32767))
            got |= 16;
        Skip(ref got);
        if (a[i] != (32767))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Ushorts box) => (box._field < (32767) ? 1 : 0) | (box._field <= (32767) ? 2 : 0) | (box._field > (32767) ? 4 : 0) | (box._field >= (32767) ? 8 : 0) | (box._field == (32767) ? 16 : 0) | (box._field != (32767) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref ushort at)
    {
        int got = 0;
        if (at < (32767))
            got |= 1;
        Skip(ref got);
        if (at <= (32767))
            got |= 2;
        Skip(ref got);
        if (at > (32767))
            got |= 4;
        Skip(ref got);
        if (at >= (32767))
            got |= 8;
        Skip(ref got);
        if (at == (32767))
            got |= 16;
        Skip(ref got);
        if (at != (32767))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(ushort value) => (value < (32767) ? 1 : 0) | (value <= (32767) ? 2 : 0) | (value > (32767) ? 4 : 0) | (value >= (32767) ? 8 : 0) | (value == (32767) ? 16 : 0) | (value != (32767) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (32768))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (32768))
            got |= 2;
        Skip(ref got);
        if (a[i] > (32768))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (32768))
            got |= 8;
        Skip(ref got);
        if (a[i] == (32768))
            got |= 16;
        Skip(ref got);
        if (a[i] != (32768))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Ushorts box) => (box._field < (32768) ? 1 : 0) | (box._field <= (32768) ? 2 : 0) | (box._field > (32768) ? 4 : 0) | (box._field >= (32768) ? 8 : 0) | (box._field == (32768) ? 16 : 0) | (box._field != (32768) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref ushort at)
    {
        int got = 0;
        if (at < (32768))
            got |= 1;
        Skip(ref got);
        if (at <= (32768))
            got |= 2;
        Skip(ref got);
        if (at > (32768))
            got |= 4;
        Skip(ref got);
        if (at >= (32768))
            got |= 8;
        Skip(ref got);
        if (at == (32768))
            got |= 16;
        Skip(ref got);
        if (at != (32768))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(ushort value) => (value < (32768) ? 1 : 0) | (value <= (32768) ? 2 : 0) | (value > (32768) ? 4 : 0) | (value >= (32768) ? 8 : 0) | (value == (32768) ? 16 : 0) | (value != (32768) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(ushort[] a, int i)
    {
        int got = 0;
        if (a[i] < (65535))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (65535))
            got |= 2;
        Skip(ref got);
        if (a[i] > (65535))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (65535))
            got |= 8;
        Skip(ref got);
        if (a[i] == (65535))
            got |= 16;
        Skip(ref got);
        if (a[i] != (65535))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Ushorts box) => (box._field < (65535) ? 1 : 0) | (box._field <= (65535) ? 2 : 0) | (box._field > (65535) ? 4 : 0) | (box._field >= (65535) ? 8 : 0) | (box._field == (65535) ? 16 : 0) | (box._field != (65535) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref ushort at)
    {
        int got = 0;
        if (at < (65535))
            got |= 1;
        Skip(ref got);
        if (at <= (65535))
            got |= 2;
        Skip(ref got);
        if (at > (65535))
            got |= 4;
        Skip(ref got);
        if (at >= (65535))
            got |= 8;
        Skip(ref got);
        if (at == (65535))
            got |= 16;
        Skip(ref got);
        if (at != (65535))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(ushort value) => (value < (65535) ? 1 : 0) | (value <= (65535) ? 2 : 0) | (value > (65535) ? 4 : 0) | (value >= (65535) ? 8 : 0) | (value == (65535) ? 16 : 0) | (value != (65535) ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Chars
{
    private char _field;

    public static void All(char value)
    {
        var array = new char[] { default, value };
        var box = new Chars { _field = value };
        char local = value;
        Check.Same("char массив", Array0(array, 1), value, 0m);
        Check.Same("char поле", Field0(box), value, 0m);
        Check.Same("char ссылка", ByRef0(ref local), value, 0m);
        Check.Same("char регистр", Reg0(value), value, 0m);
        Check.Same("char массив", Array1(array, 1), value, 1m);
        Check.Same("char поле", Field1(box), value, 1m);
        Check.Same("char ссылка", ByRef1(ref local), value, 1m);
        Check.Same("char регистр", Reg1(value), value, 1m);
        Check.Same("char массив", Array2(array, 1), value, 65m);
        Check.Same("char поле", Field2(box), value, 65m);
        Check.Same("char ссылка", ByRef2(ref local), value, 65m);
        Check.Same("char регистр", Reg2(value), value, 65m);
        Check.Same("char массив", Array3(array, 1), value, 127m);
        Check.Same("char поле", Field3(box), value, 127m);
        Check.Same("char ссылка", ByRef3(ref local), value, 127m);
        Check.Same("char регистр", Reg3(value), value, 127m);
        Check.Same("char массив", Array4(array, 1), value, 128m);
        Check.Same("char поле", Field4(box), value, 128m);
        Check.Same("char ссылка", ByRef4(ref local), value, 128m);
        Check.Same("char регистр", Reg4(value), value, 128m);
        Check.Same("char массив", Array5(array, 1), value, 255m);
        Check.Same("char поле", Field5(box), value, 255m);
        Check.Same("char ссылка", ByRef5(ref local), value, 255m);
        Check.Same("char регистр", Reg5(value), value, 255m);
        Check.Same("char массив", Array6(array, 1), value, 256m);
        Check.Same("char поле", Field6(box), value, 256m);
        Check.Same("char ссылка", ByRef6(ref local), value, 256m);
        Check.Same("char регистр", Reg6(value), value, 256m);
        Check.Same("char массив", Array7(array, 1), value, 32767m);
        Check.Same("char поле", Field7(box), value, 32767m);
        Check.Same("char ссылка", ByRef7(ref local), value, 32767m);
        Check.Same("char регистр", Reg7(value), value, 32767m);
        Check.Same("char массив", Array8(array, 1), value, 32768m);
        Check.Same("char поле", Field8(box), value, 32768m);
        Check.Same("char ссылка", ByRef8(ref local), value, 32768m);
        Check.Same("char регистр", Reg8(value), value, 32768m);
        Check.Same("char массив", Array9(array, 1), value, 65535m);
        Check.Same("char поле", Field9(box), value, 65535m);
        Check.Same("char ссылка", ByRef9(ref local), value, 65535m);
        Check.Same("char регистр", Reg9(value), value, 65535m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)0)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)0)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)0)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)0)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)0)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)0)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Chars box) => (box._field < (char)0 ? 1 : 0) | (box._field <= (char)0 ? 2 : 0) | (box._field > (char)0 ? 4 : 0) | (box._field >= (char)0 ? 8 : 0) | (box._field == (char)0 ? 16 : 0) | (box._field != (char)0 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref char at)
    {
        int got = 0;
        if (at < (char)0)
            got |= 1;
        Skip(ref got);
        if (at <= (char)0)
            got |= 2;
        Skip(ref got);
        if (at > (char)0)
            got |= 4;
        Skip(ref got);
        if (at >= (char)0)
            got |= 8;
        Skip(ref got);
        if (at == (char)0)
            got |= 16;
        Skip(ref got);
        if (at != (char)0)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(char value) => (value < (char)0 ? 1 : 0) | (value <= (char)0 ? 2 : 0) | (value > (char)0 ? 4 : 0) | (value >= (char)0 ? 8 : 0) | (value == (char)0 ? 16 : 0) | (value != (char)0 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)1)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)1)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)1)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)1)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)1)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)1)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Chars box) => (box._field < (char)1 ? 1 : 0) | (box._field <= (char)1 ? 2 : 0) | (box._field > (char)1 ? 4 : 0) | (box._field >= (char)1 ? 8 : 0) | (box._field == (char)1 ? 16 : 0) | (box._field != (char)1 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref char at)
    {
        int got = 0;
        if (at < (char)1)
            got |= 1;
        Skip(ref got);
        if (at <= (char)1)
            got |= 2;
        Skip(ref got);
        if (at > (char)1)
            got |= 4;
        Skip(ref got);
        if (at >= (char)1)
            got |= 8;
        Skip(ref got);
        if (at == (char)1)
            got |= 16;
        Skip(ref got);
        if (at != (char)1)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(char value) => (value < (char)1 ? 1 : 0) | (value <= (char)1 ? 2 : 0) | (value > (char)1 ? 4 : 0) | (value >= (char)1 ? 8 : 0) | (value == (char)1 ? 16 : 0) | (value != (char)1 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)65)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)65)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)65)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)65)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)65)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)65)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Chars box) => (box._field < (char)65 ? 1 : 0) | (box._field <= (char)65 ? 2 : 0) | (box._field > (char)65 ? 4 : 0) | (box._field >= (char)65 ? 8 : 0) | (box._field == (char)65 ? 16 : 0) | (box._field != (char)65 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref char at)
    {
        int got = 0;
        if (at < (char)65)
            got |= 1;
        Skip(ref got);
        if (at <= (char)65)
            got |= 2;
        Skip(ref got);
        if (at > (char)65)
            got |= 4;
        Skip(ref got);
        if (at >= (char)65)
            got |= 8;
        Skip(ref got);
        if (at == (char)65)
            got |= 16;
        Skip(ref got);
        if (at != (char)65)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(char value) => (value < (char)65 ? 1 : 0) | (value <= (char)65 ? 2 : 0) | (value > (char)65 ? 4 : 0) | (value >= (char)65 ? 8 : 0) | (value == (char)65 ? 16 : 0) | (value != (char)65 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)127)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)127)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)127)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)127)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)127)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)127)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Chars box) => (box._field < (char)127 ? 1 : 0) | (box._field <= (char)127 ? 2 : 0) | (box._field > (char)127 ? 4 : 0) | (box._field >= (char)127 ? 8 : 0) | (box._field == (char)127 ? 16 : 0) | (box._field != (char)127 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref char at)
    {
        int got = 0;
        if (at < (char)127)
            got |= 1;
        Skip(ref got);
        if (at <= (char)127)
            got |= 2;
        Skip(ref got);
        if (at > (char)127)
            got |= 4;
        Skip(ref got);
        if (at >= (char)127)
            got |= 8;
        Skip(ref got);
        if (at == (char)127)
            got |= 16;
        Skip(ref got);
        if (at != (char)127)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(char value) => (value < (char)127 ? 1 : 0) | (value <= (char)127 ? 2 : 0) | (value > (char)127 ? 4 : 0) | (value >= (char)127 ? 8 : 0) | (value == (char)127 ? 16 : 0) | (value != (char)127 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)128)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)128)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)128)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)128)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)128)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)128)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Chars box) => (box._field < (char)128 ? 1 : 0) | (box._field <= (char)128 ? 2 : 0) | (box._field > (char)128 ? 4 : 0) | (box._field >= (char)128 ? 8 : 0) | (box._field == (char)128 ? 16 : 0) | (box._field != (char)128 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref char at)
    {
        int got = 0;
        if (at < (char)128)
            got |= 1;
        Skip(ref got);
        if (at <= (char)128)
            got |= 2;
        Skip(ref got);
        if (at > (char)128)
            got |= 4;
        Skip(ref got);
        if (at >= (char)128)
            got |= 8;
        Skip(ref got);
        if (at == (char)128)
            got |= 16;
        Skip(ref got);
        if (at != (char)128)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(char value) => (value < (char)128 ? 1 : 0) | (value <= (char)128 ? 2 : 0) | (value > (char)128 ? 4 : 0) | (value >= (char)128 ? 8 : 0) | (value == (char)128 ? 16 : 0) | (value != (char)128 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)255)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)255)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)255)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)255)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)255)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)255)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Chars box) => (box._field < (char)255 ? 1 : 0) | (box._field <= (char)255 ? 2 : 0) | (box._field > (char)255 ? 4 : 0) | (box._field >= (char)255 ? 8 : 0) | (box._field == (char)255 ? 16 : 0) | (box._field != (char)255 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref char at)
    {
        int got = 0;
        if (at < (char)255)
            got |= 1;
        Skip(ref got);
        if (at <= (char)255)
            got |= 2;
        Skip(ref got);
        if (at > (char)255)
            got |= 4;
        Skip(ref got);
        if (at >= (char)255)
            got |= 8;
        Skip(ref got);
        if (at == (char)255)
            got |= 16;
        Skip(ref got);
        if (at != (char)255)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(char value) => (value < (char)255 ? 1 : 0) | (value <= (char)255 ? 2 : 0) | (value > (char)255 ? 4 : 0) | (value >= (char)255 ? 8 : 0) | (value == (char)255 ? 16 : 0) | (value != (char)255 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)256)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)256)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)256)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)256)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)256)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)256)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Chars box) => (box._field < (char)256 ? 1 : 0) | (box._field <= (char)256 ? 2 : 0) | (box._field > (char)256 ? 4 : 0) | (box._field >= (char)256 ? 8 : 0) | (box._field == (char)256 ? 16 : 0) | (box._field != (char)256 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref char at)
    {
        int got = 0;
        if (at < (char)256)
            got |= 1;
        Skip(ref got);
        if (at <= (char)256)
            got |= 2;
        Skip(ref got);
        if (at > (char)256)
            got |= 4;
        Skip(ref got);
        if (at >= (char)256)
            got |= 8;
        Skip(ref got);
        if (at == (char)256)
            got |= 16;
        Skip(ref got);
        if (at != (char)256)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(char value) => (value < (char)256 ? 1 : 0) | (value <= (char)256 ? 2 : 0) | (value > (char)256 ? 4 : 0) | (value >= (char)256 ? 8 : 0) | (value == (char)256 ? 16 : 0) | (value != (char)256 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)32767)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)32767)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)32767)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)32767)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)32767)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)32767)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Chars box) => (box._field < (char)32767 ? 1 : 0) | (box._field <= (char)32767 ? 2 : 0) | (box._field > (char)32767 ? 4 : 0) | (box._field >= (char)32767 ? 8 : 0) | (box._field == (char)32767 ? 16 : 0) | (box._field != (char)32767 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref char at)
    {
        int got = 0;
        if (at < (char)32767)
            got |= 1;
        Skip(ref got);
        if (at <= (char)32767)
            got |= 2;
        Skip(ref got);
        if (at > (char)32767)
            got |= 4;
        Skip(ref got);
        if (at >= (char)32767)
            got |= 8;
        Skip(ref got);
        if (at == (char)32767)
            got |= 16;
        Skip(ref got);
        if (at != (char)32767)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(char value) => (value < (char)32767 ? 1 : 0) | (value <= (char)32767 ? 2 : 0) | (value > (char)32767 ? 4 : 0) | (value >= (char)32767 ? 8 : 0) | (value == (char)32767 ? 16 : 0) | (value != (char)32767 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)32768)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)32768)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)32768)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)32768)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)32768)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)32768)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Chars box) => (box._field < (char)32768 ? 1 : 0) | (box._field <= (char)32768 ? 2 : 0) | (box._field > (char)32768 ? 4 : 0) | (box._field >= (char)32768 ? 8 : 0) | (box._field == (char)32768 ? 16 : 0) | (box._field != (char)32768 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref char at)
    {
        int got = 0;
        if (at < (char)32768)
            got |= 1;
        Skip(ref got);
        if (at <= (char)32768)
            got |= 2;
        Skip(ref got);
        if (at > (char)32768)
            got |= 4;
        Skip(ref got);
        if (at >= (char)32768)
            got |= 8;
        Skip(ref got);
        if (at == (char)32768)
            got |= 16;
        Skip(ref got);
        if (at != (char)32768)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(char value) => (value < (char)32768 ? 1 : 0) | (value <= (char)32768 ? 2 : 0) | (value > (char)32768 ? 4 : 0) | (value >= (char)32768 ? 8 : 0) | (value == (char)32768 ? 16 : 0) | (value != (char)32768 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array9(char[] a, int i)
    {
        int got = 0;
        if (a[i] < (char)65535)
            got |= 1;
        Skip(ref got);
        if (a[i] <= (char)65535)
            got |= 2;
        Skip(ref got);
        if (a[i] > (char)65535)
            got |= 4;
        Skip(ref got);
        if (a[i] >= (char)65535)
            got |= 8;
        Skip(ref got);
        if (a[i] == (char)65535)
            got |= 16;
        Skip(ref got);
        if (a[i] != (char)65535)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field9(Chars box) => (box._field < (char)65535 ? 1 : 0) | (box._field <= (char)65535 ? 2 : 0) | (box._field > (char)65535 ? 4 : 0) | (box._field >= (char)65535 ? 8 : 0) | (box._field == (char)65535 ? 16 : 0) | (box._field != (char)65535 ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef9(ref char at)
    {
        int got = 0;
        if (at < (char)65535)
            got |= 1;
        Skip(ref got);
        if (at <= (char)65535)
            got |= 2;
        Skip(ref got);
        if (at > (char)65535)
            got |= 4;
        Skip(ref got);
        if (at >= (char)65535)
            got |= 8;
        Skip(ref got);
        if (at == (char)65535)
            got |= 16;
        Skip(ref got);
        if (at != (char)65535)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg9(char value) => (value < (char)65535 ? 1 : 0) | (value <= (char)65535 ? 2 : 0) | (value > (char)65535 ? 4 : 0) | (value >= (char)65535 ? 8 : 0) | (value == (char)65535 ? 16 : 0) | (value != (char)65535 ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Ints
{
    private int _field;

    public static void All(int value)
    {
        var array = new int[] { default, value };
        var box = new Ints { _field = value };
        int local = value;
        Check.Same("int массив", Array0(array, 1), value, -2147483648m);
        Check.Same("int поле", Field0(box), value, -2147483648m);
        Check.Same("int ссылка", ByRef0(ref local), value, -2147483648m);
        Check.Same("int регистр", Reg0(value), value, -2147483648m);
        Check.Same("int массив", Array1(array, 1), value, -65536m);
        Check.Same("int поле", Field1(box), value, -65536m);
        Check.Same("int ссылка", ByRef1(ref local), value, -65536m);
        Check.Same("int регистр", Reg1(value), value, -65536m);
        Check.Same("int массив", Array2(array, 1), value, -129m);
        Check.Same("int поле", Field2(box), value, -129m);
        Check.Same("int ссылка", ByRef2(ref local), value, -129m);
        Check.Same("int регистр", Reg2(value), value, -129m);
        Check.Same("int массив", Array3(array, 1), value, -128m);
        Check.Same("int поле", Field3(box), value, -128m);
        Check.Same("int ссылка", ByRef3(ref local), value, -128m);
        Check.Same("int регистр", Reg3(value), value, -128m);
        Check.Same("int массив", Array4(array, 1), value, -1m);
        Check.Same("int поле", Field4(box), value, -1m);
        Check.Same("int ссылка", ByRef4(ref local), value, -1m);
        Check.Same("int регистр", Reg4(value), value, -1m);
        Check.Same("int массив", Array5(array, 1), value, 0m);
        Check.Same("int поле", Field5(box), value, 0m);
        Check.Same("int ссылка", ByRef5(ref local), value, 0m);
        Check.Same("int регистр", Reg5(value), value, 0m);
        Check.Same("int массив", Array6(array, 1), value, 1m);
        Check.Same("int поле", Field6(box), value, 1m);
        Check.Same("int ссылка", ByRef6(ref local), value, 1m);
        Check.Same("int регистр", Reg6(value), value, 1m);
        Check.Same("int массив", Array7(array, 1), value, 127m);
        Check.Same("int поле", Field7(box), value, 127m);
        Check.Same("int ссылка", ByRef7(ref local), value, 127m);
        Check.Same("int регистр", Reg7(value), value, 127m);
        Check.Same("int массив", Array8(array, 1), value, 128m);
        Check.Same("int поле", Field8(box), value, 128m);
        Check.Same("int ссылка", ByRef8(ref local), value, 128m);
        Check.Same("int регистр", Reg8(value), value, 128m);
        Check.Same("int массив", Array9(array, 1), value, 255m);
        Check.Same("int поле", Field9(box), value, 255m);
        Check.Same("int ссылка", ByRef9(ref local), value, 255m);
        Check.Same("int регистр", Reg9(value), value, 255m);
        Check.Same("int массив", Array10(array, 1), value, 256m);
        Check.Same("int поле", Field10(box), value, 256m);
        Check.Same("int ссылка", ByRef10(ref local), value, 256m);
        Check.Same("int регистр", Reg10(value), value, 256m);
        Check.Same("int массив", Array11(array, 1), value, 32768m);
        Check.Same("int поле", Field11(box), value, 32768m);
        Check.Same("int ссылка", ByRef11(ref local), value, 32768m);
        Check.Same("int регистр", Reg11(value), value, 32768m);
        Check.Same("int массив", Array12(array, 1), value, 65536m);
        Check.Same("int поле", Field12(box), value, 65536m);
        Check.Same("int ссылка", ByRef12(ref local), value, 65536m);
        Check.Same("int регистр", Reg12(value), value, 65536m);
        Check.Same("int массив", Array13(array, 1), value, 2147483647m);
        Check.Same("int поле", Field13(box), value, 2147483647m);
        Check.Same("int ссылка", ByRef13(ref local), value, 2147483647m);
        Check.Same("int регистр", Reg13(value), value, 2147483647m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(int[] a, int i)
    {
        int got = 0;
        if (a[i] < int.MinValue)
            got |= 1;
        Skip(ref got);
        if (a[i] <= int.MinValue)
            got |= 2;
        Skip(ref got);
        if (a[i] > int.MinValue)
            got |= 4;
        Skip(ref got);
        if (a[i] >= int.MinValue)
            got |= 8;
        Skip(ref got);
        if (a[i] == int.MinValue)
            got |= 16;
        Skip(ref got);
        if (a[i] != int.MinValue)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Ints box) => (box._field < int.MinValue ? 1 : 0) | (box._field <= int.MinValue ? 2 : 0) | (box._field > int.MinValue ? 4 : 0) | (box._field >= int.MinValue ? 8 : 0) | (box._field == int.MinValue ? 16 : 0) | (box._field != int.MinValue ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref int at)
    {
        int got = 0;
        if (at < int.MinValue)
            got |= 1;
        Skip(ref got);
        if (at <= int.MinValue)
            got |= 2;
        Skip(ref got);
        if (at > int.MinValue)
            got |= 4;
        Skip(ref got);
        if (at >= int.MinValue)
            got |= 8;
        Skip(ref got);
        if (at == int.MinValue)
            got |= 16;
        Skip(ref got);
        if (at != int.MinValue)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(int value) => (value < int.MinValue ? 1 : 0) | (value <= int.MinValue ? 2 : 0) | (value > int.MinValue ? 4 : 0) | (value >= int.MinValue ? 8 : 0) | (value == int.MinValue ? 16 : 0) | (value != int.MinValue ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (-65536))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-65536))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-65536))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-65536))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-65536))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-65536))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Ints box) => (box._field < (-65536) ? 1 : 0) | (box._field <= (-65536) ? 2 : 0) | (box._field > (-65536) ? 4 : 0) | (box._field >= (-65536) ? 8 : 0) | (box._field == (-65536) ? 16 : 0) | (box._field != (-65536) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref int at)
    {
        int got = 0;
        if (at < (-65536))
            got |= 1;
        Skip(ref got);
        if (at <= (-65536))
            got |= 2;
        Skip(ref got);
        if (at > (-65536))
            got |= 4;
        Skip(ref got);
        if (at >= (-65536))
            got |= 8;
        Skip(ref got);
        if (at == (-65536))
            got |= 16;
        Skip(ref got);
        if (at != (-65536))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(int value) => (value < (-65536) ? 1 : 0) | (value <= (-65536) ? 2 : 0) | (value > (-65536) ? 4 : 0) | (value >= (-65536) ? 8 : 0) | (value == (-65536) ? 16 : 0) | (value != (-65536) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (-129))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-129))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-129))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-129))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-129))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-129))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Ints box) => (box._field < (-129) ? 1 : 0) | (box._field <= (-129) ? 2 : 0) | (box._field > (-129) ? 4 : 0) | (box._field >= (-129) ? 8 : 0) | (box._field == (-129) ? 16 : 0) | (box._field != (-129) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref int at)
    {
        int got = 0;
        if (at < (-129))
            got |= 1;
        Skip(ref got);
        if (at <= (-129))
            got |= 2;
        Skip(ref got);
        if (at > (-129))
            got |= 4;
        Skip(ref got);
        if (at >= (-129))
            got |= 8;
        Skip(ref got);
        if (at == (-129))
            got |= 16;
        Skip(ref got);
        if (at != (-129))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(int value) => (value < (-129) ? 1 : 0) | (value <= (-129) ? 2 : 0) | (value > (-129) ? 4 : 0) | (value >= (-129) ? 8 : 0) | (value == (-129) ? 16 : 0) | (value != (-129) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (-128))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-128))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-128))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-128))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-128))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Ints box) => (box._field < (-128) ? 1 : 0) | (box._field <= (-128) ? 2 : 0) | (box._field > (-128) ? 4 : 0) | (box._field >= (-128) ? 8 : 0) | (box._field == (-128) ? 16 : 0) | (box._field != (-128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref int at)
    {
        int got = 0;
        if (at < (-128))
            got |= 1;
        Skip(ref got);
        if (at <= (-128))
            got |= 2;
        Skip(ref got);
        if (at > (-128))
            got |= 4;
        Skip(ref got);
        if (at >= (-128))
            got |= 8;
        Skip(ref got);
        if (at == (-128))
            got |= 16;
        Skip(ref got);
        if (at != (-128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(int value) => (value < (-128) ? 1 : 0) | (value <= (-128) ? 2 : 0) | (value > (-128) ? 4 : 0) | (value >= (-128) ? 8 : 0) | (value == (-128) ? 16 : 0) | (value != (-128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (-1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Ints box) => (box._field < (-1) ? 1 : 0) | (box._field <= (-1) ? 2 : 0) | (box._field > (-1) ? 4 : 0) | (box._field >= (-1) ? 8 : 0) | (box._field == (-1) ? 16 : 0) | (box._field != (-1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref int at)
    {
        int got = 0;
        if (at < (-1))
            got |= 1;
        Skip(ref got);
        if (at <= (-1))
            got |= 2;
        Skip(ref got);
        if (at > (-1))
            got |= 4;
        Skip(ref got);
        if (at >= (-1))
            got |= 8;
        Skip(ref got);
        if (at == (-1))
            got |= 16;
        Skip(ref got);
        if (at != (-1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(int value) => (value < (-1) ? 1 : 0) | (value <= (-1) ? 2 : 0) | (value > (-1) ? 4 : 0) | (value >= (-1) ? 8 : 0) | (value == (-1) ? 16 : 0) | (value != (-1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (0))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (0))
            got |= 2;
        Skip(ref got);
        if (a[i] > (0))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (0))
            got |= 8;
        Skip(ref got);
        if (a[i] == (0))
            got |= 16;
        Skip(ref got);
        if (a[i] != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Ints box) => (box._field < (0) ? 1 : 0) | (box._field <= (0) ? 2 : 0) | (box._field > (0) ? 4 : 0) | (box._field >= (0) ? 8 : 0) | (box._field == (0) ? 16 : 0) | (box._field != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref int at)
    {
        int got = 0;
        if (at < (0))
            got |= 1;
        Skip(ref got);
        if (at <= (0))
            got |= 2;
        Skip(ref got);
        if (at > (0))
            got |= 4;
        Skip(ref got);
        if (at >= (0))
            got |= 8;
        Skip(ref got);
        if (at == (0))
            got |= 16;
        Skip(ref got);
        if (at != (0))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(int value) => (value < (0) ? 1 : 0) | (value <= (0) ? 2 : 0) | (value > (0) ? 4 : 0) | (value >= (0) ? 8 : 0) | (value == (0) ? 16 : 0) | (value != (0) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (1))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (1))
            got |= 2;
        Skip(ref got);
        if (a[i] > (1))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (1))
            got |= 8;
        Skip(ref got);
        if (a[i] == (1))
            got |= 16;
        Skip(ref got);
        if (a[i] != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Ints box) => (box._field < (1) ? 1 : 0) | (box._field <= (1) ? 2 : 0) | (box._field > (1) ? 4 : 0) | (box._field >= (1) ? 8 : 0) | (box._field == (1) ? 16 : 0) | (box._field != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref int at)
    {
        int got = 0;
        if (at < (1))
            got |= 1;
        Skip(ref got);
        if (at <= (1))
            got |= 2;
        Skip(ref got);
        if (at > (1))
            got |= 4;
        Skip(ref got);
        if (at >= (1))
            got |= 8;
        Skip(ref got);
        if (at == (1))
            got |= 16;
        Skip(ref got);
        if (at != (1))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(int value) => (value < (1) ? 1 : 0) | (value <= (1) ? 2 : 0) | (value > (1) ? 4 : 0) | (value >= (1) ? 8 : 0) | (value == (1) ? 16 : 0) | (value != (1) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (127))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (127))
            got |= 2;
        Skip(ref got);
        if (a[i] > (127))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (127))
            got |= 8;
        Skip(ref got);
        if (a[i] == (127))
            got |= 16;
        Skip(ref got);
        if (a[i] != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Ints box) => (box._field < (127) ? 1 : 0) | (box._field <= (127) ? 2 : 0) | (box._field > (127) ? 4 : 0) | (box._field >= (127) ? 8 : 0) | (box._field == (127) ? 16 : 0) | (box._field != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref int at)
    {
        int got = 0;
        if (at < (127))
            got |= 1;
        Skip(ref got);
        if (at <= (127))
            got |= 2;
        Skip(ref got);
        if (at > (127))
            got |= 4;
        Skip(ref got);
        if (at >= (127))
            got |= 8;
        Skip(ref got);
        if (at == (127))
            got |= 16;
        Skip(ref got);
        if (at != (127))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(int value) => (value < (127) ? 1 : 0) | (value <= (127) ? 2 : 0) | (value > (127) ? 4 : 0) | (value >= (127) ? 8 : 0) | (value == (127) ? 16 : 0) | (value != (127) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (128))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (128))
            got |= 2;
        Skip(ref got);
        if (a[i] > (128))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (128))
            got |= 8;
        Skip(ref got);
        if (a[i] == (128))
            got |= 16;
        Skip(ref got);
        if (a[i] != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Ints box) => (box._field < (128) ? 1 : 0) | (box._field <= (128) ? 2 : 0) | (box._field > (128) ? 4 : 0) | (box._field >= (128) ? 8 : 0) | (box._field == (128) ? 16 : 0) | (box._field != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref int at)
    {
        int got = 0;
        if (at < (128))
            got |= 1;
        Skip(ref got);
        if (at <= (128))
            got |= 2;
        Skip(ref got);
        if (at > (128))
            got |= 4;
        Skip(ref got);
        if (at >= (128))
            got |= 8;
        Skip(ref got);
        if (at == (128))
            got |= 16;
        Skip(ref got);
        if (at != (128))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(int value) => (value < (128) ? 1 : 0) | (value <= (128) ? 2 : 0) | (value > (128) ? 4 : 0) | (value >= (128) ? 8 : 0) | (value == (128) ? 16 : 0) | (value != (128) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array9(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (255))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (255))
            got |= 2;
        Skip(ref got);
        if (a[i] > (255))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (255))
            got |= 8;
        Skip(ref got);
        if (a[i] == (255))
            got |= 16;
        Skip(ref got);
        if (a[i] != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field9(Ints box) => (box._field < (255) ? 1 : 0) | (box._field <= (255) ? 2 : 0) | (box._field > (255) ? 4 : 0) | (box._field >= (255) ? 8 : 0) | (box._field == (255) ? 16 : 0) | (box._field != (255) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef9(ref int at)
    {
        int got = 0;
        if (at < (255))
            got |= 1;
        Skip(ref got);
        if (at <= (255))
            got |= 2;
        Skip(ref got);
        if (at > (255))
            got |= 4;
        Skip(ref got);
        if (at >= (255))
            got |= 8;
        Skip(ref got);
        if (at == (255))
            got |= 16;
        Skip(ref got);
        if (at != (255))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg9(int value) => (value < (255) ? 1 : 0) | (value <= (255) ? 2 : 0) | (value > (255) ? 4 : 0) | (value >= (255) ? 8 : 0) | (value == (255) ? 16 : 0) | (value != (255) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array10(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (256))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (256))
            got |= 2;
        Skip(ref got);
        if (a[i] > (256))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (256))
            got |= 8;
        Skip(ref got);
        if (a[i] == (256))
            got |= 16;
        Skip(ref got);
        if (a[i] != (256))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field10(Ints box) => (box._field < (256) ? 1 : 0) | (box._field <= (256) ? 2 : 0) | (box._field > (256) ? 4 : 0) | (box._field >= (256) ? 8 : 0) | (box._field == (256) ? 16 : 0) | (box._field != (256) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef10(ref int at)
    {
        int got = 0;
        if (at < (256))
            got |= 1;
        Skip(ref got);
        if (at <= (256))
            got |= 2;
        Skip(ref got);
        if (at > (256))
            got |= 4;
        Skip(ref got);
        if (at >= (256))
            got |= 8;
        Skip(ref got);
        if (at == (256))
            got |= 16;
        Skip(ref got);
        if (at != (256))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg10(int value) => (value < (256) ? 1 : 0) | (value <= (256) ? 2 : 0) | (value > (256) ? 4 : 0) | (value >= (256) ? 8 : 0) | (value == (256) ? 16 : 0) | (value != (256) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array11(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (32768))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (32768))
            got |= 2;
        Skip(ref got);
        if (a[i] > (32768))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (32768))
            got |= 8;
        Skip(ref got);
        if (a[i] == (32768))
            got |= 16;
        Skip(ref got);
        if (a[i] != (32768))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field11(Ints box) => (box._field < (32768) ? 1 : 0) | (box._field <= (32768) ? 2 : 0) | (box._field > (32768) ? 4 : 0) | (box._field >= (32768) ? 8 : 0) | (box._field == (32768) ? 16 : 0) | (box._field != (32768) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef11(ref int at)
    {
        int got = 0;
        if (at < (32768))
            got |= 1;
        Skip(ref got);
        if (at <= (32768))
            got |= 2;
        Skip(ref got);
        if (at > (32768))
            got |= 4;
        Skip(ref got);
        if (at >= (32768))
            got |= 8;
        Skip(ref got);
        if (at == (32768))
            got |= 16;
        Skip(ref got);
        if (at != (32768))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg11(int value) => (value < (32768) ? 1 : 0) | (value <= (32768) ? 2 : 0) | (value > (32768) ? 4 : 0) | (value >= (32768) ? 8 : 0) | (value == (32768) ? 16 : 0) | (value != (32768) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array12(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (65536))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (65536))
            got |= 2;
        Skip(ref got);
        if (a[i] > (65536))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (65536))
            got |= 8;
        Skip(ref got);
        if (a[i] == (65536))
            got |= 16;
        Skip(ref got);
        if (a[i] != (65536))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field12(Ints box) => (box._field < (65536) ? 1 : 0) | (box._field <= (65536) ? 2 : 0) | (box._field > (65536) ? 4 : 0) | (box._field >= (65536) ? 8 : 0) | (box._field == (65536) ? 16 : 0) | (box._field != (65536) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef12(ref int at)
    {
        int got = 0;
        if (at < (65536))
            got |= 1;
        Skip(ref got);
        if (at <= (65536))
            got |= 2;
        Skip(ref got);
        if (at > (65536))
            got |= 4;
        Skip(ref got);
        if (at >= (65536))
            got |= 8;
        Skip(ref got);
        if (at == (65536))
            got |= 16;
        Skip(ref got);
        if (at != (65536))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg12(int value) => (value < (65536) ? 1 : 0) | (value <= (65536) ? 2 : 0) | (value > (65536) ? 4 : 0) | (value >= (65536) ? 8 : 0) | (value == (65536) ? 16 : 0) | (value != (65536) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array13(int[] a, int i)
    {
        int got = 0;
        if (a[i] < (2147483647))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (2147483647))
            got |= 2;
        Skip(ref got);
        if (a[i] > (2147483647))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (2147483647))
            got |= 8;
        Skip(ref got);
        if (a[i] == (2147483647))
            got |= 16;
        Skip(ref got);
        if (a[i] != (2147483647))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field13(Ints box) => (box._field < (2147483647) ? 1 : 0) | (box._field <= (2147483647) ? 2 : 0) | (box._field > (2147483647) ? 4 : 0) | (box._field >= (2147483647) ? 8 : 0) | (box._field == (2147483647) ? 16 : 0) | (box._field != (2147483647) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef13(ref int at)
    {
        int got = 0;
        if (at < (2147483647))
            got |= 1;
        Skip(ref got);
        if (at <= (2147483647))
            got |= 2;
        Skip(ref got);
        if (at > (2147483647))
            got |= 4;
        Skip(ref got);
        if (at >= (2147483647))
            got |= 8;
        Skip(ref got);
        if (at == (2147483647))
            got |= 16;
        Skip(ref got);
        if (at != (2147483647))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg13(int value) => (value < (2147483647) ? 1 : 0) | (value <= (2147483647) ? 2 : 0) | (value > (2147483647) ? 4 : 0) | (value >= (2147483647) ? 8 : 0) | (value == (2147483647) ? 16 : 0) | (value != (2147483647) ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Uints
{
    private uint _field;

    public static void All(uint value)
    {
        var array = new uint[] { default, value };
        var box = new Uints { _field = value };
        uint local = value;
        Check.Same("uint массив", Array0(array, 1), value, 0m);
        Check.Same("uint поле", Field0(box), value, 0m);
        Check.Same("uint ссылка", ByRef0(ref local), value, 0m);
        Check.Same("uint регистр", Reg0(value), value, 0m);
        Check.Same("uint массив", Array1(array, 1), value, 1m);
        Check.Same("uint поле", Field1(box), value, 1m);
        Check.Same("uint ссылка", ByRef1(ref local), value, 1m);
        Check.Same("uint регистр", Reg1(value), value, 1m);
        Check.Same("uint массив", Array2(array, 1), value, 127m);
        Check.Same("uint поле", Field2(box), value, 127m);
        Check.Same("uint ссылка", ByRef2(ref local), value, 127m);
        Check.Same("uint регистр", Reg2(value), value, 127m);
        Check.Same("uint массив", Array3(array, 1), value, 128m);
        Check.Same("uint поле", Field3(box), value, 128m);
        Check.Same("uint ссылка", ByRef3(ref local), value, 128m);
        Check.Same("uint регистр", Reg3(value), value, 128m);
        Check.Same("uint массив", Array4(array, 1), value, 255m);
        Check.Same("uint поле", Field4(box), value, 255m);
        Check.Same("uint ссылка", ByRef4(ref local), value, 255m);
        Check.Same("uint регистр", Reg4(value), value, 255m);
        Check.Same("uint массив", Array5(array, 1), value, 256m);
        Check.Same("uint поле", Field5(box), value, 256m);
        Check.Same("uint ссылка", ByRef5(ref local), value, 256m);
        Check.Same("uint регистр", Reg5(value), value, 256m);
        Check.Same("uint массив", Array6(array, 1), value, 65535m);
        Check.Same("uint поле", Field6(box), value, 65535m);
        Check.Same("uint ссылка", ByRef6(ref local), value, 65535m);
        Check.Same("uint регистр", Reg6(value), value, 65535m);
        Check.Same("uint массив", Array7(array, 1), value, 2147483647m);
        Check.Same("uint поле", Field7(box), value, 2147483647m);
        Check.Same("uint ссылка", ByRef7(ref local), value, 2147483647m);
        Check.Same("uint регистр", Reg7(value), value, 2147483647m);
        Check.Same("uint массив", Array8(array, 1), value, 2147483648m);
        Check.Same("uint поле", Field8(box), value, 2147483648m);
        Check.Same("uint ссылка", ByRef8(ref local), value, 2147483648m);
        Check.Same("uint регистр", Reg8(value), value, 2147483648m);
        Check.Same("uint массив", Array9(array, 1), value, 4294967295m);
        Check.Same("uint поле", Field9(box), value, 4294967295m);
        Check.Same("uint ссылка", ByRef9(ref local), value, 4294967295m);
        Check.Same("uint регистр", Reg9(value), value, 4294967295m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 0u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 0u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 0u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 0u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 0u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 0u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Uints box) => (box._field < 0u ? 1 : 0) | (box._field <= 0u ? 2 : 0) | (box._field > 0u ? 4 : 0) | (box._field >= 0u ? 8 : 0) | (box._field == 0u ? 16 : 0) | (box._field != 0u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref uint at)
    {
        int got = 0;
        if (at < 0u)
            got |= 1;
        Skip(ref got);
        if (at <= 0u)
            got |= 2;
        Skip(ref got);
        if (at > 0u)
            got |= 4;
        Skip(ref got);
        if (at >= 0u)
            got |= 8;
        Skip(ref got);
        if (at == 0u)
            got |= 16;
        Skip(ref got);
        if (at != 0u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(uint value) => (value < 0u ? 1 : 0) | (value <= 0u ? 2 : 0) | (value > 0u ? 4 : 0) | (value >= 0u ? 8 : 0) | (value == 0u ? 16 : 0) | (value != 0u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 1u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 1u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 1u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 1u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 1u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 1u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Uints box) => (box._field < 1u ? 1 : 0) | (box._field <= 1u ? 2 : 0) | (box._field > 1u ? 4 : 0) | (box._field >= 1u ? 8 : 0) | (box._field == 1u ? 16 : 0) | (box._field != 1u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref uint at)
    {
        int got = 0;
        if (at < 1u)
            got |= 1;
        Skip(ref got);
        if (at <= 1u)
            got |= 2;
        Skip(ref got);
        if (at > 1u)
            got |= 4;
        Skip(ref got);
        if (at >= 1u)
            got |= 8;
        Skip(ref got);
        if (at == 1u)
            got |= 16;
        Skip(ref got);
        if (at != 1u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(uint value) => (value < 1u ? 1 : 0) | (value <= 1u ? 2 : 0) | (value > 1u ? 4 : 0) | (value >= 1u ? 8 : 0) | (value == 1u ? 16 : 0) | (value != 1u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 127u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 127u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 127u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 127u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 127u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 127u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Uints box) => (box._field < 127u ? 1 : 0) | (box._field <= 127u ? 2 : 0) | (box._field > 127u ? 4 : 0) | (box._field >= 127u ? 8 : 0) | (box._field == 127u ? 16 : 0) | (box._field != 127u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref uint at)
    {
        int got = 0;
        if (at < 127u)
            got |= 1;
        Skip(ref got);
        if (at <= 127u)
            got |= 2;
        Skip(ref got);
        if (at > 127u)
            got |= 4;
        Skip(ref got);
        if (at >= 127u)
            got |= 8;
        Skip(ref got);
        if (at == 127u)
            got |= 16;
        Skip(ref got);
        if (at != 127u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(uint value) => (value < 127u ? 1 : 0) | (value <= 127u ? 2 : 0) | (value > 127u ? 4 : 0) | (value >= 127u ? 8 : 0) | (value == 127u ? 16 : 0) | (value != 127u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 128u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 128u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 128u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 128u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 128u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 128u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Uints box) => (box._field < 128u ? 1 : 0) | (box._field <= 128u ? 2 : 0) | (box._field > 128u ? 4 : 0) | (box._field >= 128u ? 8 : 0) | (box._field == 128u ? 16 : 0) | (box._field != 128u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref uint at)
    {
        int got = 0;
        if (at < 128u)
            got |= 1;
        Skip(ref got);
        if (at <= 128u)
            got |= 2;
        Skip(ref got);
        if (at > 128u)
            got |= 4;
        Skip(ref got);
        if (at >= 128u)
            got |= 8;
        Skip(ref got);
        if (at == 128u)
            got |= 16;
        Skip(ref got);
        if (at != 128u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(uint value) => (value < 128u ? 1 : 0) | (value <= 128u ? 2 : 0) | (value > 128u ? 4 : 0) | (value >= 128u ? 8 : 0) | (value == 128u ? 16 : 0) | (value != 128u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 255u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 255u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 255u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 255u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 255u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 255u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Uints box) => (box._field < 255u ? 1 : 0) | (box._field <= 255u ? 2 : 0) | (box._field > 255u ? 4 : 0) | (box._field >= 255u ? 8 : 0) | (box._field == 255u ? 16 : 0) | (box._field != 255u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref uint at)
    {
        int got = 0;
        if (at < 255u)
            got |= 1;
        Skip(ref got);
        if (at <= 255u)
            got |= 2;
        Skip(ref got);
        if (at > 255u)
            got |= 4;
        Skip(ref got);
        if (at >= 255u)
            got |= 8;
        Skip(ref got);
        if (at == 255u)
            got |= 16;
        Skip(ref got);
        if (at != 255u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(uint value) => (value < 255u ? 1 : 0) | (value <= 255u ? 2 : 0) | (value > 255u ? 4 : 0) | (value >= 255u ? 8 : 0) | (value == 255u ? 16 : 0) | (value != 255u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 256u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 256u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 256u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 256u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 256u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 256u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Uints box) => (box._field < 256u ? 1 : 0) | (box._field <= 256u ? 2 : 0) | (box._field > 256u ? 4 : 0) | (box._field >= 256u ? 8 : 0) | (box._field == 256u ? 16 : 0) | (box._field != 256u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref uint at)
    {
        int got = 0;
        if (at < 256u)
            got |= 1;
        Skip(ref got);
        if (at <= 256u)
            got |= 2;
        Skip(ref got);
        if (at > 256u)
            got |= 4;
        Skip(ref got);
        if (at >= 256u)
            got |= 8;
        Skip(ref got);
        if (at == 256u)
            got |= 16;
        Skip(ref got);
        if (at != 256u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(uint value) => (value < 256u ? 1 : 0) | (value <= 256u ? 2 : 0) | (value > 256u ? 4 : 0) | (value >= 256u ? 8 : 0) | (value == 256u ? 16 : 0) | (value != 256u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 65535u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 65535u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 65535u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 65535u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 65535u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 65535u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Uints box) => (box._field < 65535u ? 1 : 0) | (box._field <= 65535u ? 2 : 0) | (box._field > 65535u ? 4 : 0) | (box._field >= 65535u ? 8 : 0) | (box._field == 65535u ? 16 : 0) | (box._field != 65535u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref uint at)
    {
        int got = 0;
        if (at < 65535u)
            got |= 1;
        Skip(ref got);
        if (at <= 65535u)
            got |= 2;
        Skip(ref got);
        if (at > 65535u)
            got |= 4;
        Skip(ref got);
        if (at >= 65535u)
            got |= 8;
        Skip(ref got);
        if (at == 65535u)
            got |= 16;
        Skip(ref got);
        if (at != 65535u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(uint value) => (value < 65535u ? 1 : 0) | (value <= 65535u ? 2 : 0) | (value > 65535u ? 4 : 0) | (value >= 65535u ? 8 : 0) | (value == 65535u ? 16 : 0) | (value != 65535u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 2147483647u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 2147483647u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 2147483647u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 2147483647u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 2147483647u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 2147483647u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Uints box) => (box._field < 2147483647u ? 1 : 0) | (box._field <= 2147483647u ? 2 : 0) | (box._field > 2147483647u ? 4 : 0) | (box._field >= 2147483647u ? 8 : 0) | (box._field == 2147483647u ? 16 : 0) | (box._field != 2147483647u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref uint at)
    {
        int got = 0;
        if (at < 2147483647u)
            got |= 1;
        Skip(ref got);
        if (at <= 2147483647u)
            got |= 2;
        Skip(ref got);
        if (at > 2147483647u)
            got |= 4;
        Skip(ref got);
        if (at >= 2147483647u)
            got |= 8;
        Skip(ref got);
        if (at == 2147483647u)
            got |= 16;
        Skip(ref got);
        if (at != 2147483647u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(uint value) => (value < 2147483647u ? 1 : 0) | (value <= 2147483647u ? 2 : 0) | (value > 2147483647u ? 4 : 0) | (value >= 2147483647u ? 8 : 0) | (value == 2147483647u ? 16 : 0) | (value != 2147483647u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 2147483648u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 2147483648u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 2147483648u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 2147483648u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 2147483648u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 2147483648u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Uints box) => (box._field < 2147483648u ? 1 : 0) | (box._field <= 2147483648u ? 2 : 0) | (box._field > 2147483648u ? 4 : 0) | (box._field >= 2147483648u ? 8 : 0) | (box._field == 2147483648u ? 16 : 0) | (box._field != 2147483648u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref uint at)
    {
        int got = 0;
        if (at < 2147483648u)
            got |= 1;
        Skip(ref got);
        if (at <= 2147483648u)
            got |= 2;
        Skip(ref got);
        if (at > 2147483648u)
            got |= 4;
        Skip(ref got);
        if (at >= 2147483648u)
            got |= 8;
        Skip(ref got);
        if (at == 2147483648u)
            got |= 16;
        Skip(ref got);
        if (at != 2147483648u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(uint value) => (value < 2147483648u ? 1 : 0) | (value <= 2147483648u ? 2 : 0) | (value > 2147483648u ? 4 : 0) | (value >= 2147483648u ? 8 : 0) | (value == 2147483648u ? 16 : 0) | (value != 2147483648u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array9(uint[] a, int i)
    {
        int got = 0;
        if (a[i] < 4294967295u)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 4294967295u)
            got |= 2;
        Skip(ref got);
        if (a[i] > 4294967295u)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 4294967295u)
            got |= 8;
        Skip(ref got);
        if (a[i] == 4294967295u)
            got |= 16;
        Skip(ref got);
        if (a[i] != 4294967295u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field9(Uints box) => (box._field < 4294967295u ? 1 : 0) | (box._field <= 4294967295u ? 2 : 0) | (box._field > 4294967295u ? 4 : 0) | (box._field >= 4294967295u ? 8 : 0) | (box._field == 4294967295u ? 16 : 0) | (box._field != 4294967295u ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef9(ref uint at)
    {
        int got = 0;
        if (at < 4294967295u)
            got |= 1;
        Skip(ref got);
        if (at <= 4294967295u)
            got |= 2;
        Skip(ref got);
        if (at > 4294967295u)
            got |= 4;
        Skip(ref got);
        if (at >= 4294967295u)
            got |= 8;
        Skip(ref got);
        if (at == 4294967295u)
            got |= 16;
        Skip(ref got);
        if (at != 4294967295u)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg9(uint value) => (value < 4294967295u ? 1 : 0) | (value <= 4294967295u ? 2 : 0) | (value > 4294967295u ? 4 : 0) | (value >= 4294967295u ? 8 : 0) | (value == 4294967295u ? 16 : 0) | (value != 4294967295u ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Longs
{
    private long _field;

    public static void All(long value)
    {
        var array = new long[] { default, value };
        var box = new Longs { _field = value };
        long local = value;
        Check.Same("long массив", Array0(array, 1), value, -9223372036854775808m);
        Check.Same("long поле", Field0(box), value, -9223372036854775808m);
        Check.Same("long ссылка", ByRef0(ref local), value, -9223372036854775808m);
        Check.Same("long регистр", Reg0(value), value, -9223372036854775808m);
        Check.Same("long массив", Array1(array, 1), value, -4294967296m);
        Check.Same("long поле", Field1(box), value, -4294967296m);
        Check.Same("long ссылка", ByRef1(ref local), value, -4294967296m);
        Check.Same("long регистр", Reg1(value), value, -4294967296m);
        Check.Same("long массив", Array2(array, 1), value, -2147483649m);
        Check.Same("long поле", Field2(box), value, -2147483649m);
        Check.Same("long ссылка", ByRef2(ref local), value, -2147483649m);
        Check.Same("long регистр", Reg2(value), value, -2147483649m);
        Check.Same("long массив", Array3(array, 1), value, -2147483648m);
        Check.Same("long поле", Field3(box), value, -2147483648m);
        Check.Same("long ссылка", ByRef3(ref local), value, -2147483648m);
        Check.Same("long регистр", Reg3(value), value, -2147483648m);
        Check.Same("long массив", Array4(array, 1), value, -129m);
        Check.Same("long поле", Field4(box), value, -129m);
        Check.Same("long ссылка", ByRef4(ref local), value, -129m);
        Check.Same("long регистр", Reg4(value), value, -129m);
        Check.Same("long массив", Array5(array, 1), value, -128m);
        Check.Same("long поле", Field5(box), value, -128m);
        Check.Same("long ссылка", ByRef5(ref local), value, -128m);
        Check.Same("long регистр", Reg5(value), value, -128m);
        Check.Same("long массив", Array6(array, 1), value, -1m);
        Check.Same("long поле", Field6(box), value, -1m);
        Check.Same("long ссылка", ByRef6(ref local), value, -1m);
        Check.Same("long регистр", Reg6(value), value, -1m);
        Check.Same("long массив", Array7(array, 1), value, 0m);
        Check.Same("long поле", Field7(box), value, 0m);
        Check.Same("long ссылка", ByRef7(ref local), value, 0m);
        Check.Same("long регистр", Reg7(value), value, 0m);
        Check.Same("long массив", Array8(array, 1), value, 1m);
        Check.Same("long поле", Field8(box), value, 1m);
        Check.Same("long ссылка", ByRef8(ref local), value, 1m);
        Check.Same("long регистр", Reg8(value), value, 1m);
        Check.Same("long массив", Array9(array, 1), value, 127m);
        Check.Same("long поле", Field9(box), value, 127m);
        Check.Same("long ссылка", ByRef9(ref local), value, 127m);
        Check.Same("long регистр", Reg9(value), value, 127m);
        Check.Same("long массив", Array10(array, 1), value, 128m);
        Check.Same("long поле", Field10(box), value, 128m);
        Check.Same("long ссылка", ByRef10(ref local), value, 128m);
        Check.Same("long регистр", Reg10(value), value, 128m);
        Check.Same("long массив", Array11(array, 1), value, 255m);
        Check.Same("long поле", Field11(box), value, 255m);
        Check.Same("long ссылка", ByRef11(ref local), value, 255m);
        Check.Same("long регистр", Reg11(value), value, 255m);
        Check.Same("long массив", Array12(array, 1), value, 2147483647m);
        Check.Same("long поле", Field12(box), value, 2147483647m);
        Check.Same("long ссылка", ByRef12(ref local), value, 2147483647m);
        Check.Same("long регистр", Reg12(value), value, 2147483647m);
        Check.Same("long массив", Array13(array, 1), value, 2147483648m);
        Check.Same("long поле", Field13(box), value, 2147483648m);
        Check.Same("long ссылка", ByRef13(ref local), value, 2147483648m);
        Check.Same("long регистр", Reg13(value), value, 2147483648m);
        Check.Same("long массив", Array14(array, 1), value, 4294967295m);
        Check.Same("long поле", Field14(box), value, 4294967295m);
        Check.Same("long ссылка", ByRef14(ref local), value, 4294967295m);
        Check.Same("long регистр", Reg14(value), value, 4294967295m);
        Check.Same("long массив", Array15(array, 1), value, 4294967296m);
        Check.Same("long поле", Field15(box), value, 4294967296m);
        Check.Same("long ссылка", ByRef15(ref local), value, 4294967296m);
        Check.Same("long регистр", Reg15(value), value, 4294967296m);
        Check.Same("long массив", Array16(array, 1), value, 9223372036854775807m);
        Check.Same("long поле", Field16(box), value, 9223372036854775807m);
        Check.Same("long ссылка", ByRef16(ref local), value, 9223372036854775807m);
        Check.Same("long регистр", Reg16(value), value, 9223372036854775807m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(long[] a, int i)
    {
        int got = 0;
        if (a[i] < long.MinValue)
            got |= 1;
        Skip(ref got);
        if (a[i] <= long.MinValue)
            got |= 2;
        Skip(ref got);
        if (a[i] > long.MinValue)
            got |= 4;
        Skip(ref got);
        if (a[i] >= long.MinValue)
            got |= 8;
        Skip(ref got);
        if (a[i] == long.MinValue)
            got |= 16;
        Skip(ref got);
        if (a[i] != long.MinValue)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Longs box) => (box._field < long.MinValue ? 1 : 0) | (box._field <= long.MinValue ? 2 : 0) | (box._field > long.MinValue ? 4 : 0) | (box._field >= long.MinValue ? 8 : 0) | (box._field == long.MinValue ? 16 : 0) | (box._field != long.MinValue ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref long at)
    {
        int got = 0;
        if (at < long.MinValue)
            got |= 1;
        Skip(ref got);
        if (at <= long.MinValue)
            got |= 2;
        Skip(ref got);
        if (at > long.MinValue)
            got |= 4;
        Skip(ref got);
        if (at >= long.MinValue)
            got |= 8;
        Skip(ref got);
        if (at == long.MinValue)
            got |= 16;
        Skip(ref got);
        if (at != long.MinValue)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(long value) => (value < long.MinValue ? 1 : 0) | (value <= long.MinValue ? 2 : 0) | (value > long.MinValue ? 4 : 0) | (value >= long.MinValue ? 8 : 0) | (value == long.MinValue ? 16 : 0) | (value != long.MinValue ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (-4294967296L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-4294967296L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-4294967296L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-4294967296L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-4294967296L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-4294967296L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Longs box) => (box._field < (-4294967296L) ? 1 : 0) | (box._field <= (-4294967296L) ? 2 : 0) | (box._field > (-4294967296L) ? 4 : 0) | (box._field >= (-4294967296L) ? 8 : 0) | (box._field == (-4294967296L) ? 16 : 0) | (box._field != (-4294967296L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref long at)
    {
        int got = 0;
        if (at < (-4294967296L))
            got |= 1;
        Skip(ref got);
        if (at <= (-4294967296L))
            got |= 2;
        Skip(ref got);
        if (at > (-4294967296L))
            got |= 4;
        Skip(ref got);
        if (at >= (-4294967296L))
            got |= 8;
        Skip(ref got);
        if (at == (-4294967296L))
            got |= 16;
        Skip(ref got);
        if (at != (-4294967296L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(long value) => (value < (-4294967296L) ? 1 : 0) | (value <= (-4294967296L) ? 2 : 0) | (value > (-4294967296L) ? 4 : 0) | (value >= (-4294967296L) ? 8 : 0) | (value == (-4294967296L) ? 16 : 0) | (value != (-4294967296L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (-2147483649L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-2147483649L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-2147483649L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-2147483649L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-2147483649L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-2147483649L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Longs box) => (box._field < (-2147483649L) ? 1 : 0) | (box._field <= (-2147483649L) ? 2 : 0) | (box._field > (-2147483649L) ? 4 : 0) | (box._field >= (-2147483649L) ? 8 : 0) | (box._field == (-2147483649L) ? 16 : 0) | (box._field != (-2147483649L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref long at)
    {
        int got = 0;
        if (at < (-2147483649L))
            got |= 1;
        Skip(ref got);
        if (at <= (-2147483649L))
            got |= 2;
        Skip(ref got);
        if (at > (-2147483649L))
            got |= 4;
        Skip(ref got);
        if (at >= (-2147483649L))
            got |= 8;
        Skip(ref got);
        if (at == (-2147483649L))
            got |= 16;
        Skip(ref got);
        if (at != (-2147483649L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(long value) => (value < (-2147483649L) ? 1 : 0) | (value <= (-2147483649L) ? 2 : 0) | (value > (-2147483649L) ? 4 : 0) | (value >= (-2147483649L) ? 8 : 0) | (value == (-2147483649L) ? 16 : 0) | (value != (-2147483649L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (-2147483648L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-2147483648L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-2147483648L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-2147483648L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-2147483648L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-2147483648L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Longs box) => (box._field < (-2147483648L) ? 1 : 0) | (box._field <= (-2147483648L) ? 2 : 0) | (box._field > (-2147483648L) ? 4 : 0) | (box._field >= (-2147483648L) ? 8 : 0) | (box._field == (-2147483648L) ? 16 : 0) | (box._field != (-2147483648L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref long at)
    {
        int got = 0;
        if (at < (-2147483648L))
            got |= 1;
        Skip(ref got);
        if (at <= (-2147483648L))
            got |= 2;
        Skip(ref got);
        if (at > (-2147483648L))
            got |= 4;
        Skip(ref got);
        if (at >= (-2147483648L))
            got |= 8;
        Skip(ref got);
        if (at == (-2147483648L))
            got |= 16;
        Skip(ref got);
        if (at != (-2147483648L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(long value) => (value < (-2147483648L) ? 1 : 0) | (value <= (-2147483648L) ? 2 : 0) | (value > (-2147483648L) ? 4 : 0) | (value >= (-2147483648L) ? 8 : 0) | (value == (-2147483648L) ? 16 : 0) | (value != (-2147483648L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (-129L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-129L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-129L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-129L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-129L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-129L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Longs box) => (box._field < (-129L) ? 1 : 0) | (box._field <= (-129L) ? 2 : 0) | (box._field > (-129L) ? 4 : 0) | (box._field >= (-129L) ? 8 : 0) | (box._field == (-129L) ? 16 : 0) | (box._field != (-129L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref long at)
    {
        int got = 0;
        if (at < (-129L))
            got |= 1;
        Skip(ref got);
        if (at <= (-129L))
            got |= 2;
        Skip(ref got);
        if (at > (-129L))
            got |= 4;
        Skip(ref got);
        if (at >= (-129L))
            got |= 8;
        Skip(ref got);
        if (at == (-129L))
            got |= 16;
        Skip(ref got);
        if (at != (-129L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(long value) => (value < (-129L) ? 1 : 0) | (value <= (-129L) ? 2 : 0) | (value > (-129L) ? 4 : 0) | (value >= (-129L) ? 8 : 0) | (value == (-129L) ? 16 : 0) | (value != (-129L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (-128L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-128L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-128L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-128L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-128L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-128L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Longs box) => (box._field < (-128L) ? 1 : 0) | (box._field <= (-128L) ? 2 : 0) | (box._field > (-128L) ? 4 : 0) | (box._field >= (-128L) ? 8 : 0) | (box._field == (-128L) ? 16 : 0) | (box._field != (-128L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref long at)
    {
        int got = 0;
        if (at < (-128L))
            got |= 1;
        Skip(ref got);
        if (at <= (-128L))
            got |= 2;
        Skip(ref got);
        if (at > (-128L))
            got |= 4;
        Skip(ref got);
        if (at >= (-128L))
            got |= 8;
        Skip(ref got);
        if (at == (-128L))
            got |= 16;
        Skip(ref got);
        if (at != (-128L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(long value) => (value < (-128L) ? 1 : 0) | (value <= (-128L) ? 2 : 0) | (value > (-128L) ? 4 : 0) | (value >= (-128L) ? 8 : 0) | (value == (-128L) ? 16 : 0) | (value != (-128L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (-1L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (-1L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (-1L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (-1L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (-1L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (-1L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Longs box) => (box._field < (-1L) ? 1 : 0) | (box._field <= (-1L) ? 2 : 0) | (box._field > (-1L) ? 4 : 0) | (box._field >= (-1L) ? 8 : 0) | (box._field == (-1L) ? 16 : 0) | (box._field != (-1L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref long at)
    {
        int got = 0;
        if (at < (-1L))
            got |= 1;
        Skip(ref got);
        if (at <= (-1L))
            got |= 2;
        Skip(ref got);
        if (at > (-1L))
            got |= 4;
        Skip(ref got);
        if (at >= (-1L))
            got |= 8;
        Skip(ref got);
        if (at == (-1L))
            got |= 16;
        Skip(ref got);
        if (at != (-1L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(long value) => (value < (-1L) ? 1 : 0) | (value <= (-1L) ? 2 : 0) | (value > (-1L) ? 4 : 0) | (value >= (-1L) ? 8 : 0) | (value == (-1L) ? 16 : 0) | (value != (-1L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (0L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (0L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (0L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (0L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (0L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (0L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Longs box) => (box._field < (0L) ? 1 : 0) | (box._field <= (0L) ? 2 : 0) | (box._field > (0L) ? 4 : 0) | (box._field >= (0L) ? 8 : 0) | (box._field == (0L) ? 16 : 0) | (box._field != (0L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref long at)
    {
        int got = 0;
        if (at < (0L))
            got |= 1;
        Skip(ref got);
        if (at <= (0L))
            got |= 2;
        Skip(ref got);
        if (at > (0L))
            got |= 4;
        Skip(ref got);
        if (at >= (0L))
            got |= 8;
        Skip(ref got);
        if (at == (0L))
            got |= 16;
        Skip(ref got);
        if (at != (0L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(long value) => (value < (0L) ? 1 : 0) | (value <= (0L) ? 2 : 0) | (value > (0L) ? 4 : 0) | (value >= (0L) ? 8 : 0) | (value == (0L) ? 16 : 0) | (value != (0L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (1L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (1L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (1L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (1L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (1L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (1L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Longs box) => (box._field < (1L) ? 1 : 0) | (box._field <= (1L) ? 2 : 0) | (box._field > (1L) ? 4 : 0) | (box._field >= (1L) ? 8 : 0) | (box._field == (1L) ? 16 : 0) | (box._field != (1L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref long at)
    {
        int got = 0;
        if (at < (1L))
            got |= 1;
        Skip(ref got);
        if (at <= (1L))
            got |= 2;
        Skip(ref got);
        if (at > (1L))
            got |= 4;
        Skip(ref got);
        if (at >= (1L))
            got |= 8;
        Skip(ref got);
        if (at == (1L))
            got |= 16;
        Skip(ref got);
        if (at != (1L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(long value) => (value < (1L) ? 1 : 0) | (value <= (1L) ? 2 : 0) | (value > (1L) ? 4 : 0) | (value >= (1L) ? 8 : 0) | (value == (1L) ? 16 : 0) | (value != (1L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array9(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (127L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (127L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (127L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (127L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (127L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (127L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field9(Longs box) => (box._field < (127L) ? 1 : 0) | (box._field <= (127L) ? 2 : 0) | (box._field > (127L) ? 4 : 0) | (box._field >= (127L) ? 8 : 0) | (box._field == (127L) ? 16 : 0) | (box._field != (127L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef9(ref long at)
    {
        int got = 0;
        if (at < (127L))
            got |= 1;
        Skip(ref got);
        if (at <= (127L))
            got |= 2;
        Skip(ref got);
        if (at > (127L))
            got |= 4;
        Skip(ref got);
        if (at >= (127L))
            got |= 8;
        Skip(ref got);
        if (at == (127L))
            got |= 16;
        Skip(ref got);
        if (at != (127L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg9(long value) => (value < (127L) ? 1 : 0) | (value <= (127L) ? 2 : 0) | (value > (127L) ? 4 : 0) | (value >= (127L) ? 8 : 0) | (value == (127L) ? 16 : 0) | (value != (127L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array10(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (128L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (128L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (128L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (128L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (128L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (128L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field10(Longs box) => (box._field < (128L) ? 1 : 0) | (box._field <= (128L) ? 2 : 0) | (box._field > (128L) ? 4 : 0) | (box._field >= (128L) ? 8 : 0) | (box._field == (128L) ? 16 : 0) | (box._field != (128L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef10(ref long at)
    {
        int got = 0;
        if (at < (128L))
            got |= 1;
        Skip(ref got);
        if (at <= (128L))
            got |= 2;
        Skip(ref got);
        if (at > (128L))
            got |= 4;
        Skip(ref got);
        if (at >= (128L))
            got |= 8;
        Skip(ref got);
        if (at == (128L))
            got |= 16;
        Skip(ref got);
        if (at != (128L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg10(long value) => (value < (128L) ? 1 : 0) | (value <= (128L) ? 2 : 0) | (value > (128L) ? 4 : 0) | (value >= (128L) ? 8 : 0) | (value == (128L) ? 16 : 0) | (value != (128L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array11(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (255L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (255L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (255L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (255L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (255L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (255L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field11(Longs box) => (box._field < (255L) ? 1 : 0) | (box._field <= (255L) ? 2 : 0) | (box._field > (255L) ? 4 : 0) | (box._field >= (255L) ? 8 : 0) | (box._field == (255L) ? 16 : 0) | (box._field != (255L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef11(ref long at)
    {
        int got = 0;
        if (at < (255L))
            got |= 1;
        Skip(ref got);
        if (at <= (255L))
            got |= 2;
        Skip(ref got);
        if (at > (255L))
            got |= 4;
        Skip(ref got);
        if (at >= (255L))
            got |= 8;
        Skip(ref got);
        if (at == (255L))
            got |= 16;
        Skip(ref got);
        if (at != (255L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg11(long value) => (value < (255L) ? 1 : 0) | (value <= (255L) ? 2 : 0) | (value > (255L) ? 4 : 0) | (value >= (255L) ? 8 : 0) | (value == (255L) ? 16 : 0) | (value != (255L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array12(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (2147483647L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (2147483647L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (2147483647L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (2147483647L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (2147483647L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (2147483647L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field12(Longs box) => (box._field < (2147483647L) ? 1 : 0) | (box._field <= (2147483647L) ? 2 : 0) | (box._field > (2147483647L) ? 4 : 0) | (box._field >= (2147483647L) ? 8 : 0) | (box._field == (2147483647L) ? 16 : 0) | (box._field != (2147483647L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef12(ref long at)
    {
        int got = 0;
        if (at < (2147483647L))
            got |= 1;
        Skip(ref got);
        if (at <= (2147483647L))
            got |= 2;
        Skip(ref got);
        if (at > (2147483647L))
            got |= 4;
        Skip(ref got);
        if (at >= (2147483647L))
            got |= 8;
        Skip(ref got);
        if (at == (2147483647L))
            got |= 16;
        Skip(ref got);
        if (at != (2147483647L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg12(long value) => (value < (2147483647L) ? 1 : 0) | (value <= (2147483647L) ? 2 : 0) | (value > (2147483647L) ? 4 : 0) | (value >= (2147483647L) ? 8 : 0) | (value == (2147483647L) ? 16 : 0) | (value != (2147483647L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array13(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (2147483648L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (2147483648L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (2147483648L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (2147483648L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (2147483648L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (2147483648L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field13(Longs box) => (box._field < (2147483648L) ? 1 : 0) | (box._field <= (2147483648L) ? 2 : 0) | (box._field > (2147483648L) ? 4 : 0) | (box._field >= (2147483648L) ? 8 : 0) | (box._field == (2147483648L) ? 16 : 0) | (box._field != (2147483648L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef13(ref long at)
    {
        int got = 0;
        if (at < (2147483648L))
            got |= 1;
        Skip(ref got);
        if (at <= (2147483648L))
            got |= 2;
        Skip(ref got);
        if (at > (2147483648L))
            got |= 4;
        Skip(ref got);
        if (at >= (2147483648L))
            got |= 8;
        Skip(ref got);
        if (at == (2147483648L))
            got |= 16;
        Skip(ref got);
        if (at != (2147483648L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg13(long value) => (value < (2147483648L) ? 1 : 0) | (value <= (2147483648L) ? 2 : 0) | (value > (2147483648L) ? 4 : 0) | (value >= (2147483648L) ? 8 : 0) | (value == (2147483648L) ? 16 : 0) | (value != (2147483648L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array14(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (4294967295L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (4294967295L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (4294967295L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (4294967295L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (4294967295L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (4294967295L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field14(Longs box) => (box._field < (4294967295L) ? 1 : 0) | (box._field <= (4294967295L) ? 2 : 0) | (box._field > (4294967295L) ? 4 : 0) | (box._field >= (4294967295L) ? 8 : 0) | (box._field == (4294967295L) ? 16 : 0) | (box._field != (4294967295L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef14(ref long at)
    {
        int got = 0;
        if (at < (4294967295L))
            got |= 1;
        Skip(ref got);
        if (at <= (4294967295L))
            got |= 2;
        Skip(ref got);
        if (at > (4294967295L))
            got |= 4;
        Skip(ref got);
        if (at >= (4294967295L))
            got |= 8;
        Skip(ref got);
        if (at == (4294967295L))
            got |= 16;
        Skip(ref got);
        if (at != (4294967295L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg14(long value) => (value < (4294967295L) ? 1 : 0) | (value <= (4294967295L) ? 2 : 0) | (value > (4294967295L) ? 4 : 0) | (value >= (4294967295L) ? 8 : 0) | (value == (4294967295L) ? 16 : 0) | (value != (4294967295L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array15(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (4294967296L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (4294967296L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (4294967296L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (4294967296L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (4294967296L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (4294967296L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field15(Longs box) => (box._field < (4294967296L) ? 1 : 0) | (box._field <= (4294967296L) ? 2 : 0) | (box._field > (4294967296L) ? 4 : 0) | (box._field >= (4294967296L) ? 8 : 0) | (box._field == (4294967296L) ? 16 : 0) | (box._field != (4294967296L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef15(ref long at)
    {
        int got = 0;
        if (at < (4294967296L))
            got |= 1;
        Skip(ref got);
        if (at <= (4294967296L))
            got |= 2;
        Skip(ref got);
        if (at > (4294967296L))
            got |= 4;
        Skip(ref got);
        if (at >= (4294967296L))
            got |= 8;
        Skip(ref got);
        if (at == (4294967296L))
            got |= 16;
        Skip(ref got);
        if (at != (4294967296L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg15(long value) => (value < (4294967296L) ? 1 : 0) | (value <= (4294967296L) ? 2 : 0) | (value > (4294967296L) ? 4 : 0) | (value >= (4294967296L) ? 8 : 0) | (value == (4294967296L) ? 16 : 0) | (value != (4294967296L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array16(long[] a, int i)
    {
        int got = 0;
        if (a[i] < (9223372036854775807L))
            got |= 1;
        Skip(ref got);
        if (a[i] <= (9223372036854775807L))
            got |= 2;
        Skip(ref got);
        if (a[i] > (9223372036854775807L))
            got |= 4;
        Skip(ref got);
        if (a[i] >= (9223372036854775807L))
            got |= 8;
        Skip(ref got);
        if (a[i] == (9223372036854775807L))
            got |= 16;
        Skip(ref got);
        if (a[i] != (9223372036854775807L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field16(Longs box) => (box._field < (9223372036854775807L) ? 1 : 0) | (box._field <= (9223372036854775807L) ? 2 : 0) | (box._field > (9223372036854775807L) ? 4 : 0) | (box._field >= (9223372036854775807L) ? 8 : 0) | (box._field == (9223372036854775807L) ? 16 : 0) | (box._field != (9223372036854775807L) ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef16(ref long at)
    {
        int got = 0;
        if (at < (9223372036854775807L))
            got |= 1;
        Skip(ref got);
        if (at <= (9223372036854775807L))
            got |= 2;
        Skip(ref got);
        if (at > (9223372036854775807L))
            got |= 4;
        Skip(ref got);
        if (at >= (9223372036854775807L))
            got |= 8;
        Skip(ref got);
        if (at == (9223372036854775807L))
            got |= 16;
        Skip(ref got);
        if (at != (9223372036854775807L))
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg16(long value) => (value < (9223372036854775807L) ? 1 : 0) | (value <= (9223372036854775807L) ? 2 : 0) | (value > (9223372036854775807L) ? 4 : 0) | (value >= (9223372036854775807L) ? 8 : 0) | (value == (9223372036854775807L) ? 16 : 0) | (value != (9223372036854775807L) ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}

internal sealed class Ulongs
{
    private ulong _field;

    public static void All(ulong value)
    {
        var array = new ulong[] { default, value };
        var box = new Ulongs { _field = value };
        ulong local = value;
        Check.Same("ulong массив", Array0(array, 1), value, 0m);
        Check.Same("ulong поле", Field0(box), value, 0m);
        Check.Same("ulong ссылка", ByRef0(ref local), value, 0m);
        Check.Same("ulong регистр", Reg0(value), value, 0m);
        Check.Same("ulong массив", Array1(array, 1), value, 1m);
        Check.Same("ulong поле", Field1(box), value, 1m);
        Check.Same("ulong ссылка", ByRef1(ref local), value, 1m);
        Check.Same("ulong регистр", Reg1(value), value, 1m);
        Check.Same("ulong массив", Array2(array, 1), value, 127m);
        Check.Same("ulong поле", Field2(box), value, 127m);
        Check.Same("ulong ссылка", ByRef2(ref local), value, 127m);
        Check.Same("ulong регистр", Reg2(value), value, 127m);
        Check.Same("ulong массив", Array3(array, 1), value, 128m);
        Check.Same("ulong поле", Field3(box), value, 128m);
        Check.Same("ulong ссылка", ByRef3(ref local), value, 128m);
        Check.Same("ulong регистр", Reg3(value), value, 128m);
        Check.Same("ulong массив", Array4(array, 1), value, 255m);
        Check.Same("ulong поле", Field4(box), value, 255m);
        Check.Same("ulong ссылка", ByRef4(ref local), value, 255m);
        Check.Same("ulong регистр", Reg4(value), value, 255m);
        Check.Same("ulong массив", Array5(array, 1), value, 2147483647m);
        Check.Same("ulong поле", Field5(box), value, 2147483647m);
        Check.Same("ulong ссылка", ByRef5(ref local), value, 2147483647m);
        Check.Same("ulong регистр", Reg5(value), value, 2147483647m);
        Check.Same("ulong массив", Array6(array, 1), value, 2147483648m);
        Check.Same("ulong поле", Field6(box), value, 2147483648m);
        Check.Same("ulong ссылка", ByRef6(ref local), value, 2147483648m);
        Check.Same("ulong регистр", Reg6(value), value, 2147483648m);
        Check.Same("ulong массив", Array7(array, 1), value, 4294967295m);
        Check.Same("ulong поле", Field7(box), value, 4294967295m);
        Check.Same("ulong ссылка", ByRef7(ref local), value, 4294967295m);
        Check.Same("ulong регистр", Reg7(value), value, 4294967295m);
        Check.Same("ulong массив", Array8(array, 1), value, 4294967296m);
        Check.Same("ulong поле", Field8(box), value, 4294967296m);
        Check.Same("ulong ссылка", ByRef8(ref local), value, 4294967296m);
        Check.Same("ulong регистр", Reg8(value), value, 4294967296m);
        Check.Same("ulong массив", Array9(array, 1), value, 9223372036854775807m);
        Check.Same("ulong поле", Field9(box), value, 9223372036854775807m);
        Check.Same("ulong ссылка", ByRef9(ref local), value, 9223372036854775807m);
        Check.Same("ulong регистр", Reg9(value), value, 9223372036854775807m);
        Check.Same("ulong массив", Array10(array, 1), value, 9223372036854775808m);
        Check.Same("ulong поле", Field10(box), value, 9223372036854775808m);
        Check.Same("ulong ссылка", ByRef10(ref local), value, 9223372036854775808m);
        Check.Same("ulong регистр", Reg10(value), value, 9223372036854775808m);
        Check.Same("ulong массив", Array11(array, 1), value, 18446744073709551615m);
        Check.Same("ulong поле", Field11(box), value, 18446744073709551615m);
        Check.Same("ulong ссылка", ByRef11(ref local), value, 18446744073709551615m);
        Check.Same("ulong регистр", Reg11(value), value, 18446744073709551615m);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array0(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 0ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 0ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 0ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 0ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 0ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 0ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field0(Ulongs box) => (box._field < 0ul ? 1 : 0) | (box._field <= 0ul ? 2 : 0) | (box._field > 0ul ? 4 : 0) | (box._field >= 0ul ? 8 : 0) | (box._field == 0ul ? 16 : 0) | (box._field != 0ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef0(ref ulong at)
    {
        int got = 0;
        if (at < 0ul)
            got |= 1;
        Skip(ref got);
        if (at <= 0ul)
            got |= 2;
        Skip(ref got);
        if (at > 0ul)
            got |= 4;
        Skip(ref got);
        if (at >= 0ul)
            got |= 8;
        Skip(ref got);
        if (at == 0ul)
            got |= 16;
        Skip(ref got);
        if (at != 0ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg0(ulong value) => (value < 0ul ? 1 : 0) | (value <= 0ul ? 2 : 0) | (value > 0ul ? 4 : 0) | (value >= 0ul ? 8 : 0) | (value == 0ul ? 16 : 0) | (value != 0ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array1(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 1ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 1ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 1ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 1ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 1ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 1ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field1(Ulongs box) => (box._field < 1ul ? 1 : 0) | (box._field <= 1ul ? 2 : 0) | (box._field > 1ul ? 4 : 0) | (box._field >= 1ul ? 8 : 0) | (box._field == 1ul ? 16 : 0) | (box._field != 1ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef1(ref ulong at)
    {
        int got = 0;
        if (at < 1ul)
            got |= 1;
        Skip(ref got);
        if (at <= 1ul)
            got |= 2;
        Skip(ref got);
        if (at > 1ul)
            got |= 4;
        Skip(ref got);
        if (at >= 1ul)
            got |= 8;
        Skip(ref got);
        if (at == 1ul)
            got |= 16;
        Skip(ref got);
        if (at != 1ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg1(ulong value) => (value < 1ul ? 1 : 0) | (value <= 1ul ? 2 : 0) | (value > 1ul ? 4 : 0) | (value >= 1ul ? 8 : 0) | (value == 1ul ? 16 : 0) | (value != 1ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array2(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 127ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 127ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 127ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 127ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 127ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 127ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field2(Ulongs box) => (box._field < 127ul ? 1 : 0) | (box._field <= 127ul ? 2 : 0) | (box._field > 127ul ? 4 : 0) | (box._field >= 127ul ? 8 : 0) | (box._field == 127ul ? 16 : 0) | (box._field != 127ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef2(ref ulong at)
    {
        int got = 0;
        if (at < 127ul)
            got |= 1;
        Skip(ref got);
        if (at <= 127ul)
            got |= 2;
        Skip(ref got);
        if (at > 127ul)
            got |= 4;
        Skip(ref got);
        if (at >= 127ul)
            got |= 8;
        Skip(ref got);
        if (at == 127ul)
            got |= 16;
        Skip(ref got);
        if (at != 127ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg2(ulong value) => (value < 127ul ? 1 : 0) | (value <= 127ul ? 2 : 0) | (value > 127ul ? 4 : 0) | (value >= 127ul ? 8 : 0) | (value == 127ul ? 16 : 0) | (value != 127ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array3(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 128ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 128ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 128ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 128ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 128ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 128ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field3(Ulongs box) => (box._field < 128ul ? 1 : 0) | (box._field <= 128ul ? 2 : 0) | (box._field > 128ul ? 4 : 0) | (box._field >= 128ul ? 8 : 0) | (box._field == 128ul ? 16 : 0) | (box._field != 128ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef3(ref ulong at)
    {
        int got = 0;
        if (at < 128ul)
            got |= 1;
        Skip(ref got);
        if (at <= 128ul)
            got |= 2;
        Skip(ref got);
        if (at > 128ul)
            got |= 4;
        Skip(ref got);
        if (at >= 128ul)
            got |= 8;
        Skip(ref got);
        if (at == 128ul)
            got |= 16;
        Skip(ref got);
        if (at != 128ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg3(ulong value) => (value < 128ul ? 1 : 0) | (value <= 128ul ? 2 : 0) | (value > 128ul ? 4 : 0) | (value >= 128ul ? 8 : 0) | (value == 128ul ? 16 : 0) | (value != 128ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array4(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 255ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 255ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 255ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 255ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 255ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 255ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field4(Ulongs box) => (box._field < 255ul ? 1 : 0) | (box._field <= 255ul ? 2 : 0) | (box._field > 255ul ? 4 : 0) | (box._field >= 255ul ? 8 : 0) | (box._field == 255ul ? 16 : 0) | (box._field != 255ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef4(ref ulong at)
    {
        int got = 0;
        if (at < 255ul)
            got |= 1;
        Skip(ref got);
        if (at <= 255ul)
            got |= 2;
        Skip(ref got);
        if (at > 255ul)
            got |= 4;
        Skip(ref got);
        if (at >= 255ul)
            got |= 8;
        Skip(ref got);
        if (at == 255ul)
            got |= 16;
        Skip(ref got);
        if (at != 255ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg4(ulong value) => (value < 255ul ? 1 : 0) | (value <= 255ul ? 2 : 0) | (value > 255ul ? 4 : 0) | (value >= 255ul ? 8 : 0) | (value == 255ul ? 16 : 0) | (value != 255ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array5(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 2147483647ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 2147483647ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 2147483647ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 2147483647ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 2147483647ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 2147483647ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field5(Ulongs box) => (box._field < 2147483647ul ? 1 : 0) | (box._field <= 2147483647ul ? 2 : 0) | (box._field > 2147483647ul ? 4 : 0) | (box._field >= 2147483647ul ? 8 : 0) | (box._field == 2147483647ul ? 16 : 0) | (box._field != 2147483647ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef5(ref ulong at)
    {
        int got = 0;
        if (at < 2147483647ul)
            got |= 1;
        Skip(ref got);
        if (at <= 2147483647ul)
            got |= 2;
        Skip(ref got);
        if (at > 2147483647ul)
            got |= 4;
        Skip(ref got);
        if (at >= 2147483647ul)
            got |= 8;
        Skip(ref got);
        if (at == 2147483647ul)
            got |= 16;
        Skip(ref got);
        if (at != 2147483647ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg5(ulong value) => (value < 2147483647ul ? 1 : 0) | (value <= 2147483647ul ? 2 : 0) | (value > 2147483647ul ? 4 : 0) | (value >= 2147483647ul ? 8 : 0) | (value == 2147483647ul ? 16 : 0) | (value != 2147483647ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array6(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 2147483648ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 2147483648ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 2147483648ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 2147483648ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 2147483648ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 2147483648ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field6(Ulongs box) => (box._field < 2147483648ul ? 1 : 0) | (box._field <= 2147483648ul ? 2 : 0) | (box._field > 2147483648ul ? 4 : 0) | (box._field >= 2147483648ul ? 8 : 0) | (box._field == 2147483648ul ? 16 : 0) | (box._field != 2147483648ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef6(ref ulong at)
    {
        int got = 0;
        if (at < 2147483648ul)
            got |= 1;
        Skip(ref got);
        if (at <= 2147483648ul)
            got |= 2;
        Skip(ref got);
        if (at > 2147483648ul)
            got |= 4;
        Skip(ref got);
        if (at >= 2147483648ul)
            got |= 8;
        Skip(ref got);
        if (at == 2147483648ul)
            got |= 16;
        Skip(ref got);
        if (at != 2147483648ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg6(ulong value) => (value < 2147483648ul ? 1 : 0) | (value <= 2147483648ul ? 2 : 0) | (value > 2147483648ul ? 4 : 0) | (value >= 2147483648ul ? 8 : 0) | (value == 2147483648ul ? 16 : 0) | (value != 2147483648ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array7(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 4294967295ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 4294967295ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 4294967295ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 4294967295ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 4294967295ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 4294967295ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field7(Ulongs box) => (box._field < 4294967295ul ? 1 : 0) | (box._field <= 4294967295ul ? 2 : 0) | (box._field > 4294967295ul ? 4 : 0) | (box._field >= 4294967295ul ? 8 : 0) | (box._field == 4294967295ul ? 16 : 0) | (box._field != 4294967295ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef7(ref ulong at)
    {
        int got = 0;
        if (at < 4294967295ul)
            got |= 1;
        Skip(ref got);
        if (at <= 4294967295ul)
            got |= 2;
        Skip(ref got);
        if (at > 4294967295ul)
            got |= 4;
        Skip(ref got);
        if (at >= 4294967295ul)
            got |= 8;
        Skip(ref got);
        if (at == 4294967295ul)
            got |= 16;
        Skip(ref got);
        if (at != 4294967295ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg7(ulong value) => (value < 4294967295ul ? 1 : 0) | (value <= 4294967295ul ? 2 : 0) | (value > 4294967295ul ? 4 : 0) | (value >= 4294967295ul ? 8 : 0) | (value == 4294967295ul ? 16 : 0) | (value != 4294967295ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array8(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 4294967296ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 4294967296ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 4294967296ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 4294967296ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 4294967296ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 4294967296ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field8(Ulongs box) => (box._field < 4294967296ul ? 1 : 0) | (box._field <= 4294967296ul ? 2 : 0) | (box._field > 4294967296ul ? 4 : 0) | (box._field >= 4294967296ul ? 8 : 0) | (box._field == 4294967296ul ? 16 : 0) | (box._field != 4294967296ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef8(ref ulong at)
    {
        int got = 0;
        if (at < 4294967296ul)
            got |= 1;
        Skip(ref got);
        if (at <= 4294967296ul)
            got |= 2;
        Skip(ref got);
        if (at > 4294967296ul)
            got |= 4;
        Skip(ref got);
        if (at >= 4294967296ul)
            got |= 8;
        Skip(ref got);
        if (at == 4294967296ul)
            got |= 16;
        Skip(ref got);
        if (at != 4294967296ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg8(ulong value) => (value < 4294967296ul ? 1 : 0) | (value <= 4294967296ul ? 2 : 0) | (value > 4294967296ul ? 4 : 0) | (value >= 4294967296ul ? 8 : 0) | (value == 4294967296ul ? 16 : 0) | (value != 4294967296ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array9(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 9223372036854775807ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 9223372036854775807ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 9223372036854775807ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 9223372036854775807ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 9223372036854775807ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 9223372036854775807ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field9(Ulongs box) => (box._field < 9223372036854775807ul ? 1 : 0) | (box._field <= 9223372036854775807ul ? 2 : 0) | (box._field > 9223372036854775807ul ? 4 : 0) | (box._field >= 9223372036854775807ul ? 8 : 0) | (box._field == 9223372036854775807ul ? 16 : 0) | (box._field != 9223372036854775807ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef9(ref ulong at)
    {
        int got = 0;
        if (at < 9223372036854775807ul)
            got |= 1;
        Skip(ref got);
        if (at <= 9223372036854775807ul)
            got |= 2;
        Skip(ref got);
        if (at > 9223372036854775807ul)
            got |= 4;
        Skip(ref got);
        if (at >= 9223372036854775807ul)
            got |= 8;
        Skip(ref got);
        if (at == 9223372036854775807ul)
            got |= 16;
        Skip(ref got);
        if (at != 9223372036854775807ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg9(ulong value) => (value < 9223372036854775807ul ? 1 : 0) | (value <= 9223372036854775807ul ? 2 : 0) | (value > 9223372036854775807ul ? 4 : 0) | (value >= 9223372036854775807ul ? 8 : 0) | (value == 9223372036854775807ul ? 16 : 0) | (value != 9223372036854775807ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array10(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 9223372036854775808ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 9223372036854775808ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 9223372036854775808ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 9223372036854775808ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 9223372036854775808ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 9223372036854775808ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field10(Ulongs box) => (box._field < 9223372036854775808ul ? 1 : 0) | (box._field <= 9223372036854775808ul ? 2 : 0) | (box._field > 9223372036854775808ul ? 4 : 0) | (box._field >= 9223372036854775808ul ? 8 : 0) | (box._field == 9223372036854775808ul ? 16 : 0) | (box._field != 9223372036854775808ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef10(ref ulong at)
    {
        int got = 0;
        if (at < 9223372036854775808ul)
            got |= 1;
        Skip(ref got);
        if (at <= 9223372036854775808ul)
            got |= 2;
        Skip(ref got);
        if (at > 9223372036854775808ul)
            got |= 4;
        Skip(ref got);
        if (at >= 9223372036854775808ul)
            got |= 8;
        Skip(ref got);
        if (at == 9223372036854775808ul)
            got |= 16;
        Skip(ref got);
        if (at != 9223372036854775808ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg10(ulong value) => (value < 9223372036854775808ul ? 1 : 0) | (value <= 9223372036854775808ul ? 2 : 0) | (value > 9223372036854775808ul ? 4 : 0) | (value >= 9223372036854775808ul ? 8 : 0) | (value == 9223372036854775808ul ? 16 : 0) | (value != 9223372036854775808ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Array11(ulong[] a, int i)
    {
        int got = 0;
        if (a[i] < 18446744073709551615ul)
            got |= 1;
        Skip(ref got);
        if (a[i] <= 18446744073709551615ul)
            got |= 2;
        Skip(ref got);
        if (a[i] > 18446744073709551615ul)
            got |= 4;
        Skip(ref got);
        if (a[i] >= 18446744073709551615ul)
            got |= 8;
        Skip(ref got);
        if (a[i] == 18446744073709551615ul)
            got |= 16;
        Skip(ref got);
        if (a[i] != 18446744073709551615ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Field11(Ulongs box) => (box._field < 18446744073709551615ul ? 1 : 0) | (box._field <= 18446744073709551615ul ? 2 : 0) | (box._field > 18446744073709551615ul ? 4 : 0) | (box._field >= 18446744073709551615ul ? 8 : 0) | (box._field == 18446744073709551615ul ? 16 : 0) | (box._field != 18446744073709551615ul ? 32 : 0);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ByRef11(ref ulong at)
    {
        int got = 0;
        if (at < 18446744073709551615ul)
            got |= 1;
        Skip(ref got);
        if (at <= 18446744073709551615ul)
            got |= 2;
        Skip(ref got);
        if (at > 18446744073709551615ul)
            got |= 4;
        Skip(ref got);
        if (at >= 18446744073709551615ul)
            got |= 8;
        Skip(ref got);
        if (at == 18446744073709551615ul)
            got |= 16;
        Skip(ref got);
        if (at != 18446744073709551615ul)
            got |= 32;
        Skip(ref got);
        return got;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Reg11(ulong value) => (value < 18446744073709551615ul ? 1 : 0) | (value <= 18446744073709551615ul ? 2 : 0) | (value > 18446744073709551615ul ? 4 : 0) | (value >= 18446744073709551615ul ? 8 : 0) | (value == 18446744073709551615ul ? 16 : 0) | (value != 18446744073709551615ul ? 32 : 0);

    // Запись между сравнениями: каждое читает память заново.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Skip(ref int got) => got |= 0;
}
