using System.Runtime.CompilerServices;

namespace Kit;

[InterpolatedStringHandler]
public class Text(int literal, int formatted)
{
    public int Size => literal + formatted;

    public void AppendLiteral(string value) => Console.Write(value);

    public void AppendFormatted(double value) => Console.Write(value);

    public void AppendFormatted(object? value, string? format = null) => Console.Write(value + format);
}

public static class Log
{
    public static void Write(Text text) => Console.Write(text.Size);

    public static void Write(string text, [CallerMemberName] string from = "", [CallerArgumentExpression(nameof(text))] string what = "") => Console.Write(text + from + what);
}
