namespace Probe;

/// <summary>Фигура, см. <see cref="Circle.Radius"/> и <see cref="IArea"/>.</summary>
public abstract record Shape(string Name) : IArea
{
    public abstract double Area { get; }
    public virtual string Describe() => $"{Name}: {Area}";
}

public interface IArea
{
    double Area { get; }
    string Label => "area";
}
