namespace Kit;

/// <summary>Перечисляется без интерфейсов: компилятор ищет члены по именам.</summary>
public class Sequence
{
    private readonly int[] items = [1, 2, 3];

    public Cursor GetEnumerator() => new(items);

    public int Length => items.Length;

    public int this[int index] => items[index];

    public Sequence Slice(int start, int length) => this;

    public void Deconstruct(out int first, out int last) => (first, last) = (items[0], items[^1]);

    public ref int GetPinnableReference() => ref items[0];
}

public class Cursor(int[] items)
{
    private int at = -1;

    public int Current => items[at];

    public bool MoveNext() => ++at < items.Length;
}
