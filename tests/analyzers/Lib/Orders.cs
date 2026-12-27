namespace Lib;

public class Orders
{
    private int _count;

    public int Add(int value)
    {
        _count += value;
        return Store.Save(_count);
    }

    public string Name() => "orders";
}
