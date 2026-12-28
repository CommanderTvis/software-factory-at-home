// System.Text.Json с генерацией кода: чтение, запись, свои преобразователи, наследование, ошибки, JsonNode и Utf8JsonReader.
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

var order = new Order(7, "Ünï \"q\" </x>", [new("pen", 2, 1.50m), new("ink", 1, 12.345m)], new Dictionary<string, int?> { ["a"] = 1, ["b"] = null }, OrderState.Shipped, new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc), null)
{
    Tags = { "x", "y" },
    Total = 15.345,
    Payload = [1, 2, 3, 250],
};
var json = JsonSerializer.Serialize(order, Context.Default.Order);
Console.WriteLine(json);
var back = JsonSerializer.Deserialize(json, Context.Default.Order)!;
Console.WriteLine($"{back.Id} {back.Name} {back.Lines.Count} {back.Lines[1]} {back.Notes["b"] is null} {back.State} {back.When:O} {back.Tags.Count} {back.Payload!.Length} {JsonSerializer.Serialize(back, Context.Default.Order) == json}");

Shape[] shapes = [new Circle(2.5), new Rectangle(3, 4), new Circle(-0.0)];
var many = JsonSerializer.Serialize(shapes, Context.Default.ShapeArray);
Console.WriteLine(many);
foreach (var shape in JsonSerializer.Deserialize(many, Context.Default.ShapeArray)!)
    Console.Write($"{shape} {shape.Area():F3}; ");
Console.WriteLine();

var pretty = new Context(new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, Converters = { new TemperatureConverter() } });
Console.WriteLine(JsonSerializer.Serialize(new Reading(new Temperature(21.5), "käse", null, new Reading(new Temperature(-3), "x", 5, null)), pretty.Reading));
Console.WriteLine(JsonSerializer.Deserialize("""{"value":"36.6C","PLACE":"y","count":"17"} """, new Context(new JsonSerializerOptions { PropertyNameCaseInsensitive = true, NumberHandling = JsonNumberHandling.AllowReadingFromString, Converters = { new TemperatureConverter() } }).Reading));

foreach (var broken in new[] { "{", "{\"Id\":\"x\"}", "[1,2", "{\"Id\":1,}", "nul", "{\"Id\":99999999999}", "{\"State\":\"Nope\"}" })
    try
    {
        JsonSerializer.Deserialize(broken, Context.Default.Order);
        Console.WriteLine("read");
    }
    catch (JsonException error)
    {
        Console.WriteLine($"{error.Path} {error.LineNumber} {error.BytePositionInLine} {error.Message}");
    }

var node = JsonNode.Parse("""{"a":[1,2.5,"three",null,{"b":true}],"c":1e3}""")!;
node["a"]!.AsArray().Add(JsonValue.Create(4));
node["d"] = new JsonObject { ["e"] = "f" };
((JsonObject)node).Remove("c");
Console.WriteLine($"{node.ToJsonString()} {node["a"]![1]!.GetValue<double>()} {node["a"]![4]!["b"]} {JsonNode.DeepEquals(node, node.DeepClone())}");

using var document = JsonDocument.Parse(json);
foreach (var property in document.RootElement.EnumerateObject())
    Console.Write($"{property.Name}:{property.Value.ValueKind} ");
Console.WriteLine();

var reader = new Utf8JsonReader("""{ "x": [1, -2.5e2, "\u0041\n"], /* c */ "y": false }"""u8, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
while (reader.Read())
    Console.Write($"{reader.TokenType}{(reader.TokenType == JsonTokenType.String ? "=" + reader.GetString()!.Length : reader.TokenType == JsonTokenType.Number ? "=" + reader.GetDouble() : "")}@{reader.TokenStartIndex} ");
Console.WriteLine();

using var stream = new MemoryStream();
await JsonSerializer.SerializeAsync(stream, Enumerable.Range(0, 5000).Select(i => new Line($"item {i}", i, i / 7m)).ToList(), Context.Default.ListLine);
stream.Position = 0;
var total = 0m;
await foreach (var line in JsonSerializer.DeserializeAsyncEnumerable(stream, Context.Default.Line))
    total += line!.Price * line.Count;
Console.WriteLine($"{stream.Length} {total}");

internal enum OrderState { New, Paid, Shipped }

internal sealed record Line(string Title, int Count, decimal Price);

internal sealed record Order(int Id, string Name, List<Line> Lines, Dictionary<string, int?> Notes, [property: JsonConverter(typeof(JsonStringEnumConverter<OrderState>))] OrderState State, DateTime When, string? Missing)
{
    public List<string> Tags { get; init; } = [];
    [JsonPropertyName("sum")]
    public double Total { get; init; }
    [JsonIgnore]
    public string Secret => "hidden";
    public byte[]? Payload { get; init; }
}

[JsonDerivedType(typeof(Circle), "circle")]
[JsonDerivedType(typeof(Rectangle), "box")]
internal abstract record Shape
{
    public abstract double Area();
}

internal sealed record Circle(double Radius) : Shape
{
    public override double Area() => Math.PI * Radius * Radius;
}

internal sealed record Rectangle(double Width, double Height) : Shape
{
    public override double Area() => Width * Height;
}

internal readonly record struct Temperature(double Degrees);

internal sealed record Reading(Temperature Value, string Place, int? Count, Reading? Next);

internal sealed class TemperatureConverter : JsonConverter<Temperature>
{
    public override Temperature Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => new(double.Parse(reader.GetString()!.TrimEnd('C'), System.Globalization.CultureInfo.InvariantCulture));
    public override void Write(Utf8JsonWriter writer, Temperature value, JsonSerializerOptions options) => writer.WriteStringValue(FormattableString.Invariant($"{value.Degrees}C"));
}

[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(Shape[]))]
[JsonSerializable(typeof(Reading))]
[JsonSerializable(typeof(List<Line>))]
internal sealed partial class Context : JsonSerializerContext;
