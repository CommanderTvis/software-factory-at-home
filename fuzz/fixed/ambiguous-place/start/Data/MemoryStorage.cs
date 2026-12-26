using System.Diagnostics.CodeAnalysis;
using Shop.Contracts;

namespace Shop.Data;

/// <summary>Хранилище в памяти, см. <see cref="IStorage{TKey, TItem}"/> и <see cref="Order"/>.</summary>
public partial class MemoryStorage<TItem> : IStorage<int, TItem>
    where TItem : class, IEntity
{
    private readonly Dictionary<int, TItem> items = [];

    public int Count => items.Count;

    public TItem? Find(int key) => items.GetValueOrDefault(key);

    /// <summary>Возвращает запись по ключу.</summary>
    /// <param name="key">Ключ.</param>
    /// <param name="item">Запись.</param>
    public bool TryGet(int key, [NotNullWhen(true)] out TItem? item) => items.TryGetValue(key, out item);

    public void Save(TItem item)
    {
        items[item.Id] = item;
        OrderStorage.Written++;
        OnSaved(item);
    }

    partial void OnSaved(TItem item);
}
