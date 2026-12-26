using Shop.Contracts;

namespace Shop.Data;

public partial class MemoryStorage<TItem>
{
    private int saved;

    public int Saved => saved;

    public IEnumerable<TItem> All() => items.Values.OrderBy(item => item.Id);

    public async Task<IReadOnlyList<string>> DescribeAsync(int limit = Limits.MaxLines)
    {



        await Task.Yield();
        var result = new List<string>();
        foreach (var item in All().Take(limit))
            result.Add(item.Describe());
        return result;
    }

    partial void OnSaved(TItem item) => saved++;
}

/// <summary>Заказы. Лимит задаёт <see cref="Limits.MaxLines"/>, раньше задавал <see cref="Limits.Old"/>.</summary>
public sealed class OrderStorage : MemoryStorage<Order>
{
    public IEnumerable<Order> WithStatus(Status status) => All().Where(order => order.Status == status);

    // Записывает его только MemoryStorage.cs.
    internal static int Written;

    private int spare;
}
