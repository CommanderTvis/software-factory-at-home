using Shop.Contracts;
using Shop.Core;
using Shop.Data;

namespace Shop.Services;

public sealed class Checkout(IStorage<int, Order> storage, Handler<Order> handler)
{
    public string Pay(int id)
    {
        if (!storage.TryGet(id, out var order))
            return "none";
        var total = order.Total();
        order.Status = order.Status switch
        {
            Status.Draft => Status.Paid,
            Status.Paid => Status.Sent,
            Status.Sent or Status.Closed => Status.Closed,
            _ => throw new InvalidOperationException(),
        };
        return handler.Handle(order) + Pricing.Symbol(total.Currency) + (decimal)total;
    }

    public Order Create(int id, params Product[] products)
    {
        var order = new Order { Id = id };
        foreach (var product in products)
            order.Add(new Line(product, Limits.Clamp(1)));
        storage.Save(order);
        return order;
    }

    public static Checkout Default() => new(new OrderStorage(), new OrderHandler());
}

public static class Report
{
    public static string Build(IEnumerable<IEntity> entities)
    {
        var parts = entities.Select(entity => entity.Describe());
        var weight = Describer.Renamed30(Limits.MaxLines);
        var kind = Describer.Of(Limits.OldLimit);
        return string.Join(Limits.Prefix, parts) + weight + kind.Length;
    }

    public static string Name(Entity entity) => entity switch
    {
        Gift gift => gift.From,
        Product { Note: { } note } => note.Short(),
        Product(_, var name, _) => name,
        _ => entity.Title,
    };

    private static int spare;
}
