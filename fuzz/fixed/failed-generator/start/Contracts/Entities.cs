namespace Shop.Contracts;

public interface IEntity
{
    int Id { get; }

    string Describe() => "#" + Id;

    double Member14() => default!;
}

public abstract record Entity(int Id) : IEntity
{
    public virtual string Title => "entity";
}

public record Product(int Id, string Name, Money Price) : Entity(Id)
{
    public override string Title => Name;

    public string? Note { get; init; }
}

public sealed record Gift(int Id, string Name, string From) : Product(Id, Name, Money.Zero);

public record struct Line(Product Product, int Count)
{
    public readonly Money Total => Product.Price * Count;
}

public class Order : IEntity
{
    private readonly List<Line> lines = [];

    public required int Id { get; init; }

    public Status Status { get; set; } = Status.Draft;

    public string? Comment { get; set; }

    public IReadOnlyList<Line> Lines => lines;

    public event Action<Order>? Changed;

    public Line this[int index] => lines[index];

    public void Add(Line line)
    {
        lines.Add(line);
        Changed?.Invoke(this);
    }

    protected virtual void OnClosed()
    {
    }

    public void Close()
    {
        Status = Status.Closed;
        OnClosed();
    }
}

public enum Status
{
    Draft,
    Paid,
    Sent,
    Closed,
}
