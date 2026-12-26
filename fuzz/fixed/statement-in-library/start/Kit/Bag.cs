using System.Collections;
using System.Runtime.CompilerServices;

namespace Kit;

public class Bag : IEnumerable<int>
{
    private readonly List<int> items = [];

    public void Add(int item) => items.Add(item);

    public void Add(string item) => items.Add(item.Length);

    public IEnumerator<int> GetEnumerator() => items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

[CollectionBuilder(typeof(Pack), nameof(Pack.Create))]
public class Pack
{
    public static Pack Create(ReadOnlySpan<int> items) => new();

    public IEnumerator<int> GetEnumerator() => new List<int>().GetEnumerator();
}

public static class Sum
{
    public static int Of(params ReadOnlySpan<int> items) => items.Length;

    public static int Of(string name, params Bag items) => items.Count();

    public static T Make<T>() where T : new() => new();
}
