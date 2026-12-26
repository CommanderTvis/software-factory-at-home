
namespace Shop.Contracts;

public readonly partial struct Money
{
    public override int GetHashCode() => HashCode.Combine(Amount, Currency);
}
