using System.Diagnostics.CodeAnalysis;

namespace Shop.Contracts;

public interface IStorage<TKey, TItem>
    where TKey : notnull
    where TItem : class, IEntity
{
    int Count { get; }

    TItem? Find(TKey key);

    bool TryGet(TKey key, [NotNullWhen(true)] out TItem? item);

    void Save(TItem item);

    IEnumerable<TItem> All();
}

public interface ISource<out T>
{
    T Next();
}

public interface ISink<in T>
{
    void Put(T item);
}

public abstract class Handler<T>
{
    public abstract string Handle(T item);

    public virtual int Priority => 0;

    protected static string Mark(string text)
    {
        Describer.Calls++;
        return "[" + text + "]";
    }

    private int unused;

    public static bool operator true(Handler<T> value) => true; public static bool operator false(Handler<T> value) => false;
}

public delegate TResult Converter<in TValue, out TResult>(TValue value);
