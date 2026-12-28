using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Micro;

internal sealed class Customer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public double Balance { get; set; }
    public bool Active { get; set; }
    public DateTime Created { get; set; }
    public List<string> Tags { get; set; } = [];
    public Address? Address { get; set; }
}

internal sealed record Address(string City, int House, long? Zip);

[JsonSerializable(typeof(Customer[]))]
internal sealed partial class JsonContext : JsonSerializerContext;

internal static class Json
{
    private static readonly Customer[] s_customers =
    [
        .. Lcg.Words(40).Select((word, i) => new Customer
        {
            Id = i, Name = word, Balance = i * 1.25, Active = i % 2 == 0, Created = new DateTime(2026, 1, 1 + i % 28, 0, 0, 0, DateTimeKind.Utc),
            Tags = [word[..2], "tag \"q\""], Address = i % 3 == 0 ? null : new Address("Утрехт", i, i % 4 == 0 ? null : i * 100000L),
        }),
    ];

    public static readonly Bench[] All =
    [
        new("json", "json_serialize", () => () => Serialize()),
        new("json", "json_deserialize", () => { var data = JsonSerializer.SerializeToUtf8Bytes(s_customers, JsonContext.Default.CustomerArray); return () => Deserialize(data); }),
        new("json", "json_reader", () => { var data = JsonSerializer.SerializeToUtf8Bytes(s_customers, JsonContext.Default.CustomerArray); return () => Read(data); }),
        new("json", "json_writer", () => { var buffer = new ArrayBufferWriter<byte>(1 << 16); return () => Write(buffer); }),
        new("json", "json_document", () => { var data = JsonSerializer.SerializeToUtf8Bytes(s_customers, JsonContext.Default.CustomerArray); return () => Document(data); }),
    ];

    private static long Serialize()
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(s_customers, JsonContext.Default.CustomerArray);
        return data.Length * 1000L + data[data.Length / 2];
    }

    private static long Deserialize(byte[] data)
    {
        long sum = 0;
        foreach (var customer in JsonSerializer.Deserialize(data, JsonContext.Default.CustomerArray)!)
            sum = sum * 3 + customer.Name.Length + (long)customer.Balance + customer.Tags.Count + (customer.Address?.Zip ?? 1) + customer.Created.Day;
        return sum;
    }

    private static long Read(byte[] data)
    {
        long sum = 0;
        var reader = new Utf8JsonReader(data);
        while (reader.Read())
        {
            sum = sum * 3 + (int)reader.TokenType;
            if (reader.TokenType == JsonTokenType.Number)
                sum += (long)reader.GetDouble();
            else if (reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("Name"u8))
                sum += 100;
        }
        return sum;
    }

    private static long Write(ArrayBufferWriter<byte> buffer)
    {
        buffer.ResetWrittenCount();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        for (var i = 0; i < 100; i++)
        {
            writer.WriteStartObject();
            writer.WriteNumber("id"u8, i);
            writer.WriteString("name", "Имя & name");
            writer.WriteNumber("value", i * 0.5);
            writer.WriteBoolean("flag", i % 2 == 0);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.Flush();
        return buffer.WrittenCount;
    }

    private static long Document(byte[] data)
    {
        long sum = 0;
        using var document = JsonDocument.Parse(data);
        foreach (var item in document.RootElement.EnumerateArray())
            sum += item.GetProperty("Id").GetInt32() + item.GetProperty("Name").GetString()!.Length + item.GetProperty("Tags").GetArrayLength();
        return sum;
    }
}
