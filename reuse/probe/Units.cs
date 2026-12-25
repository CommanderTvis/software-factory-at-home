namespace Probe;

public readonly struct Meters(double value) : IEquatable<Meters>
{
    public double Value => value;
    public static Meters operator +(Meters a, Meters b) => new(a.Value + b.Value);
    public static implicit operator Meters(double value) => new(value);
    public static explicit operator double(Meters m) => m.Value;
    public static bool operator ==(Meters a, Meters b) => a.Equals(b);
    public static bool operator !=(Meters a, Meters b) => !(a == b);
    public bool Equals(Meters other) => other.Value == Value;
    public override bool Equals(object? obj) => obj is Meters m && Equals(m);
    public override int GetHashCode() => Value.GetHashCode();
}

public struct Point { public int X; public int Y; private object? _tag; public readonly int Sum => X + Y; public void Touch() => _tag = null; }
