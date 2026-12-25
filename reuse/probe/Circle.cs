namespace Probe;

public sealed record Circle(double Radius) : Shape("circle")
{
    public override double Area => Radius * Radius * 3;
}

public record Rect(double W, double H) : Shape("rect")
{
    public override double Area => W * H;
    public override string Describe() => base.Describe() + W;
}

public record Cube(double W) : Rect(W, W) { public double Depth { get; init; } = W; }
