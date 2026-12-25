using System.Runtime.CompilerServices;

namespace Probe;

[InterpolatedStringHandler]
public ref struct LogHandler(int literalLength, int formattedCount)
{
    public int Size = literalLength + formattedCount;
    public void AppendLiteral(string text) => Size += text.Length;
    public void AppendFormatted<T>(T value) { }
}

public static class Log
{
    public static void Write(LogHandler handler) => Console.WriteLine(handler.Size);
    public static void Write(string text, [CallerMemberName] string? caller = null) => Console.WriteLine(text + caller);
}
