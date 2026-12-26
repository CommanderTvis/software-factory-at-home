namespace Core;

public sealed record Book(string Title, int Pages);

public sealed class Shelf
{
    private readonly List<Book> _books = [];

    public IReadOnlyList<Book> Books => _books;

    public Shelf Add(string title, int pages)
    {
        _books.Add(new Book(title, pages));
        return this;
    }

    public int Pages() => _books.Sum(book => book.Pages);

    public IEnumerable<string> Titles()
    {
        foreach (var book in _books)
            yield return book.Title;
    }
}
