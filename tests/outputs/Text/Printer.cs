using System.Globalization;
using System.Resources;
using Core;

namespace Text;

public static class Printer
{
    private static readonly ResourceManager Words = new("Text.Words", typeof(Printer).Assembly);

    public static string Name(string culture) => Words.GetString("Shelf", CultureInfo.GetCultureInfo(culture))!;

    public static string Greeting() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "greeting.txt")).Trim();

    public static string Notes()
    {
        using var reader = new StreamReader(typeof(Printer).Assembly.GetManifestResourceStream("notes")!);
        return reader.ReadToEnd().Trim();
    }

    public static string Describe(Shelf shelf)
    {
        var parts = shelf.Books.Select(book => new { book.Title, Size = Rates.Size(book.Pages) });
        return string.Join(", ", parts.Select(part => $"{part.Title} ({part.Size})"));
    }
}
