using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MemoryPack;
using Microsoft.Extensions.Logging;
using Riok.Mapperly.Abstractions;

namespace Compat.Analyzers;

[MemoryPackable]
public partial record Order(int Id, string Name, DateTime Created, List<string>? Tags);

public record OrderDto(int Id, string Name);

[Mapper(RequiredMappingStrategy = RequiredMappingStrategy.None)]
public static partial class OrderMapper
{
    public static partial OrderDto ToDto(this Order order);
}

[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(OrderDto[]))]
public partial class OrderJson : JsonSerializerContext;

public partial class OrderModel : ObservableObject
{
    private int unused;
    private int neverAssigned;

    [ObservableProperty]
    private string? title;

    [RelayCommand]
    private async Task SaveAsync(CancellationToken token)
    {
        await Task.Delay(10);
        Title = Digits().Replace(Title ?? "", neverAssigned.ToString());
    }

    [GeneratedRegex(@"\d+(\.\d+)?", RegexOptions.IgnoreCase)]
    private static partial Regex Digits();
}

public static partial class Log
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Order {Id} is late by {Delay}")]
    public static partial void Late(this ILogger logger, int id, TimeSpan delay);
}

public class Sloppy : IDisposable
{
    public static List<int> Values = new List<int>();
    Stream stream = File.OpenRead("x");
    public async void Run() { try { stream.ReadByte(); } catch (Exception) { } }
    public bool Same(string a, string b) { if (a.ToLower() == b.ToLower()) return true; else return false; }
    public int Sum(IEnumerable<int> xs) { var s = 0; foreach (var x in xs) { s = s + x; } return xs.Count() > 0 ? s : 0; }
    public void Dispose() { }
}
