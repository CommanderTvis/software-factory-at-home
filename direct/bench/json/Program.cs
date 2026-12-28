// Сервер с телом запроса в JSON: разбор, проверка, расчёт и ответ. Нагрузку даёт direct/bench/load.
using System.Text.Json.Serialization;

var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, OrderJson.Default));
builder.Services.AddSingleton<Prices>();
var app = builder.Build();

app.MapGet("/text", () => "ok");
app.MapPost("/orders", IResult (Order order, Prices prices) =>
{
    if (order.Lines.Count == 0 || string.IsNullOrWhiteSpace(order.Customer))
        return Results.BadRequest();
    var lines = order.Lines.Select(line => new PricedLine(line.Sku, line.Quantity, prices.Of(line.Sku) * line.Quantity)).OrderByDescending(line => line.Total).ToArray();
    var total = lines.Sum(line => line.Total);
    return Results.Ok(new Receipt(order.Id, order.Customer.ToUpperInvariant(), lines, total, Math.Round(total * 0.21m, 2), order.Notes?.Split(' ').Length ?? 0));
});

app.Run();

internal sealed class Prices
{
    private readonly Dictionary<string, decimal> _prices = Enumerable.Range(0, 200).ToDictionary(i => $"sku-{i}", i => 1.25m * i + 0.99m);

    public decimal Of(string sku) => _prices.GetValueOrDefault(sku, 1);
}

internal sealed record OrderLine(string Sku, int Quantity);

internal sealed record Order(int Id, string Customer, List<OrderLine> Lines, string? Notes);

internal sealed record PricedLine(string Sku, int Quantity, decimal Total);

internal sealed record Receipt(int Id, string Customer, PricedLine[] Lines, decimal Total, decimal Tax, int NoteWords);

[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(Receipt))]
internal sealed partial class OrderJson : JsonSerializerContext;
