namespace Lib;

public static class Value
{
    public static int Number => 1001;

    public static string Text()
    {
        using var reader = new StreamReader(typeof(Value).Assembly.GetManifestResourceStream("text")!);
        return reader.ReadToEnd().Trim();
    }
}
