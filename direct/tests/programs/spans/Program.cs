// Span, stackalloc, ref-структуры, указатели, буферы фиксированной длины, явное расположение полей, векторы.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

unsafe
{
    Span<int> stack = stackalloc int[16];
    for (var i = 0; i < stack.Length; i++)
        stack[i] = i * i;
    Console.WriteLine($"{Sum(stack)} {Sum(stack[4..^4])} {stack.IndexOf(49)} {stack.Slice(3, 2).ToArray()[1]} {stack.Contains(50)}");
    stack[8..].Reverse();
    stack[..8].Fill(7);
    stack.Slice(2, 3).Clear();
    Console.WriteLine(string.Join(' ', stack.ToArray()));
    Span<byte> bytes = MemoryMarshal.AsBytes(stack);
    BinaryPrimitives.WriteInt64BigEndian(bytes[1..], 0x0102030405060708);
    Console.WriteLine($"{bytes.Length} {Convert.ToHexString(bytes[..12])} {BinaryPrimitives.ReadUInt16LittleEndian(bytes[3..])} {MemoryMarshal.Read<uint>(bytes[5..]):x}");
    var overlap = new int[10];
    for (var i = 0; i < 10; i++)
        overlap[i] = i;
    overlap.AsSpan(0, 8).CopyTo(overlap.AsSpan(2));
    Console.WriteLine(string.Join(' ', overlap));

    var fixedBuffer = new WithBuffer();
    for (var i = 0; i < 8; i++)
        fixedBuffer.Data[i] = (short)(i - 4);
    fixedBuffer.Tail = 99;
    var copy = fixedBuffer;
    copy.Data[7] = 1000;
    Console.WriteLine($"{fixedBuffer.Data[0]} {fixedBuffer.Data[7]} {copy.Data[7]} {copy.Tail} {sizeof(WithBuffer)}");

    var union = new Union { Double = 1.0 };
    Console.WriteLine($"{union.Long:x} {union.High:x} {union.Low} {sizeof(Union)} {sizeof(Packed)} {Marshal.OffsetOf<Packed>("C")} {sizeof(Sequential)}");
    union.Low = 0xFFFFFFFF;
    Console.WriteLine($"{union.Double:R}");

    fixed (char* text = "pointer")
    {
        var end = text;
        while (*end != 0)
            end++;
        Console.WriteLine($"{end - text} {new string(text, 2, 3)} {*(text + 1)} {text[6]}");
    }
    int value = 5;
    int* pointer = &value;
    int** second = &pointer;
    **second += 10;
    void* raw = pointer;
    *(byte*)raw ^= 0xFF;
    Console.WriteLine($"{value} {(nint)raw == (nint)pointer} {pointer[0]}");
    var memory = (long*)NativeMemory.AllocZeroed(4, sizeof(long));
    memory[3] = long.MinValue;
    Console.WriteLine($"{memory[0] + memory[3]} {((byte*)memory)[31]}");
    NativeMemory.Free(memory);
    delegate*<int, int, int> function = &Add;
    Console.WriteLine($"{function(2, 3)} {Apply(&Twice, 21)}");
}

var parser = new Tokens("alpha=1;beta=22;;gamma");
while (parser.Next(out var token))
    Console.Write($"[{token}] ");
Console.WriteLine();
ref var found = ref Largest([3, 9, 4]);
found++;
Console.WriteLine(found);
var numbers = new[] { 5, 6, 7 };
ref var middle = ref numbers[1];
middle *= 10;
middle = ref numbers[2];
middle = -1;
ref readonly var first = ref MemoryMarshal.GetArrayDataReference(numbers);
Console.WriteLine($"{string.Join(' ', numbers)} {first} {Unsafe.Add(ref Unsafe.AsRef(in first), 1)}");
InlineBuffer inline = default;
for (var i = 0; i < 6; i++)
    inline[i] = $"i{i}";
Console.WriteLine($"{string.Join(',', ((ReadOnlySpan<string>)inline).ToArray())} {inline[^1]} {Unsafe.SizeOf<InlineBuffer>()}");
Memory<byte> region = new byte[100];
region.Span[50] = 42;
var part = region.Slice(50, 10);
Console.WriteLine($"{part.Span[0]} {part.Length} {MemoryMarshal.TryGetArray<byte>(part, out var segment)} {segment.Offset}");
var rented = ArrayPool<int>.Shared.Rent(100);
Console.WriteLine(rented.Length >= 100);
ArrayPool<int>.Shared.Return(rented);
var writer = new ArrayBufferWriter<byte>();
Encoding.UTF8.GetBytes("written", writer);
Console.WriteLine($"{writer.WrittenCount} {"abc"u8.SequenceEqual("abc"u8)} {"a,b,c".AsSpan().Count(',')} {new ReadOnlySequence<byte>(writer.WrittenMemory).Length}");
Span<char> formatted = stackalloc char[40];
12345.678.TryFormat(formatted, out var written, "F1", System.Globalization.CultureInfo.InvariantCulture);
Console.WriteLine($"{formatted[..written]} {((ReadOnlySpan<char>)" 12 ").Trim().Length} {int.Parse("77".AsSpan())} {"MiXeD".AsSpan().Equals("mixed", StringComparison.OrdinalIgnoreCase)}");
foreach (var range in "x-y-z".AsSpan().Split('-'))
    Console.Write($"{range} ");
Console.WriteLine();

Console.WriteLine("-- vectors");
var a4 = Vector128.Create(1, -2, 3, -4);
var b4 = Vector128.Create(10, 20, 30, 40);
Console.WriteLine($"{a4 + b4} {a4 * b4} {Vector128.Sum(a4)} {Vector128.Abs(a4)} {Vector128.Max(a4, b4)} {Vector128.LessThan(a4, Vector128<int>.Zero)} {Vector128.Shuffle(a4, Vector128.Create(3, 2, 1, 0))} {Vector128.EqualsAny(a4, b4)}");
var a8 = Vector256.Create(1.5f, 2.5f, -3.5f, 4, 5, 6, 7, 8);
Console.WriteLine($"{a8 * 2f} {Vector256.Sum(a8).ToString(System.Globalization.CultureInfo.InvariantCulture)} {Vector256.ExtractMostSignificantBits(a8)} {Vector256.ConvertToInt32(a8)} {Vector256.Sqrt(Vector256.Create(16.0)).GetElement(2)}");
var a16 = Vector512.Create((byte)200);
Console.WriteLine($"{a16 + a16} {Vector512.Sum(Vector512<long>.One)} {Vector512.Narrow(Vector512.Create((ushort)300), Vector512.Create((ushort)1))[0]}");
var wide = new Vector<int>(3);
Console.WriteLine($"{Vector.Dot(wide, wide) == 9 * Vector<int>.Count} {new Vector3(1, 2, 3) * 2} {Vector3.Cross(new Vector3(1, 0, 0), new Vector3(0, 1, 0))} {Matrix4x4.Identity.GetDeterminant()} {Vector4.Dot(new Vector4(1, 2, 3, 4), Vector4.One)} {Quaternion.CreateFromYawPitchRoll(0, 0, 0)}");
Vector128<byte> bytes16 = Vector128.Create("0123456789abcdef"u8);
Console.WriteLine($"{(bytes16 & Vector128.Create((byte)0x0F))} {~bytes16 ^ bytes16} {bytes16.AsUInt64()} {bytes16 >> 1} {Vector128.Widen(bytes16).Lower}");
Console.WriteLine($"{PassVectors(a4, 1, a8, 2.5, new Vector2(3, 4)).ToString(System.Globalization.CultureInfo.InvariantCulture)}");
Console.WriteLine($"{BitOperations.PopCount(0xFF00FFu)} {BitOperations.LeadingZeroCount(1UL)} {BitOperations.TrailingZeroCount(8)} {BitOperations.RotateLeft(0x80000001u, 1)} {BitOperations.Log2(1000)} {BitOperations.IsPow2(64)} {BitOperations.RoundUpToPowerOf2(65u)} {uint.LeadingZeroCount(0)} {BinaryPrimitives.ReverseEndianness(0x01020304)}");

[MethodImpl(MethodImplOptions.NoInlining)]
static float PassVectors(Vector128<int> a, int x, Vector256<float> b, double y, Vector2 c) => Vector128.Sum(a) + x + Vector256.Sum(b) + (float)y + c.X * c.Y;

[MethodImpl(MethodImplOptions.NoInlining)]
static int Sum(ReadOnlySpan<int> items)
{
    var sum = 0;
    foreach (var item in items)
        sum += item;
    return sum;
}

static ref int Largest(int[] items)
{
    ref var best = ref items[0];
    foreach (ref var item in items.AsSpan())
        if (item > best)
            best = ref item;
    return ref best;
}

static int Add(int a, int b) => a + b;
static long Twice(long a) => a * 2;
static unsafe long Apply(delegate*<long, long> f, long x) => f(x);

internal unsafe struct WithBuffer
{
    public byte Head;
    public fixed short Data[8];
    public int Tail;
}

[StructLayout(LayoutKind.Explicit)]
internal struct Union
{
    [FieldOffset(0)] public double Double;
    [FieldOffset(0)] public long Long;
    [FieldOffset(0)] public uint Low;
    [FieldOffset(4)] public uint High;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct Packed
{
    public byte A;
    public long B;
    public short C;
}

internal struct Sequential
{
    public byte A;
    public long B;
    public short C;
}

[InlineArray(6)]
internal struct InlineBuffer
{
    private string _first;
}

internal ref struct Tokens(ReadOnlySpan<char> text)
{
    private ReadOnlySpan<char> _rest = text;
    private bool _done;

    public bool Next(out ReadOnlySpan<char> token)
    {
        token = default;
        if (_done)
            return false;
        var at = _rest.IndexOf(';');
        if (at < 0)
        {
            token = _rest;
            _done = true;
        }
        else
        {
            token = _rest[..at];
            _rest = _rest[(at + 1)..];
        }
        return true;
    }
}
