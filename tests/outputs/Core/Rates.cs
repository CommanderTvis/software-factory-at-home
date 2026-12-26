namespace Core;

public static class Rates
{
    public const int PerPage = 3;

    public static async Task<int> CostAsync(Shelf shelf)
    {
        await Task.Yield();
        return shelf.Pages() * PerPage;
    }

    public static string Size(int pages) => pages switch
    {
        < 100 => "small",
        < 500 => "medium",
        _ => "large",
    };
}
