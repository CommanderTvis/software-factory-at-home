namespace Shop.Contracts;

public readonly struct Money : IEquatable<Money>, IComparable<Money>
{
    public Money(decimal amount, Currency currency = Currency.Euro)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public Currency Currency { get; }

    public static Money Zero => new(0);

    public static Money operator +(Money left, Money right) => new(left.Amount + right.Amount, left.Currency);

    public static Money operator *(Money left, int count) => new(left.Amount * count, left.Currency);

    public static bool operator ==(Money left, Money right) => left.Equals(right);

    public static bool operator !=(Money left, Money right) => !left.Equals(right);

    public static implicit operator Money(int amount) => new(amount);

    public static explicit operator decimal(Money value) => value.Amount;

    public bool Equals(Money other) => Amount == other.Amount && Currency == other.Currency;

    public override bool Equals(object? obj) => obj is Money other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Amount, Currency);

    public int CompareTo(Money other) => Amount.CompareTo(other.Amount);
}

public enum Currency
{
    Euro = 0,
    Dollar = 1,
    Yen = 2,
}
