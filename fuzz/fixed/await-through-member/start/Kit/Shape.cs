namespace Kit;

public interface IShape
{
    double Area { get; }

    string Name => "shape";

    event Action? Moved;
}

public abstract class Shape : IShape
{
    protected Shape()
    {
    }

    protected internal Shape(int size) => Size = size;

    public int Size { get; protected set; }

    public abstract double Area { get; }

    public event Action? Moved;

    internal static int Created;

    internal int touched;

    protected virtual void Move() => Moved?.Invoke();

    public static bool operator ==(Shape? left, Shape? right) => ReferenceEquals(left, right);

    public static bool operator !=(Shape? left, Shape? right) => !(left == right);

    public override bool Equals(object? other) => ReferenceEquals(this, other);

    public override int GetHashCode() => Size;

    public class Options
    {
        public bool Filled { get; set; }

        public Options? Parent { get; init; }
    }
}

public class Square : Shape
{
    public override double Area => Size * Size;
}

public class Circle : Shape
{
    public Circle(int size)
        : base(size)
    {
        touched = size;
        Created++;
    }

    public override double Area => Size * 3;

    protected override void Move() => base.Move();
}
