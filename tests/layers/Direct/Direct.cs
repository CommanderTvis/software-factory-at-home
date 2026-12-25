using Root;
namespace Direct;

public sealed class Derived : Base
{
    public string Name() => Api.Pick(4).PadLeft(9);
}
