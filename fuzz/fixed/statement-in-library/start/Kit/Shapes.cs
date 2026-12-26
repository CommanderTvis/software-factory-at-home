using Kit;

namespace Kit.Inside;

public class Oval : Shape
{
    public override double Area => Size;
}

public class Shapes
{
    private int count;

    public event Action? Used;

    public string Show(Shape shape)
    {
        var options = new Shape.Options { Filled = true, Parent = new() { Filled = false } };
        IShape any = shape;
        any.Moved += () => count++;
        Func<Shape, double> area = s => s.Area;
        return any.Name + area(shape) + options.Filled + (shape == new Circle(1)) + new Oval().Size;
    }

    public static string Kind(Shape shape) => shape switch
    {
        Circle { Size: 0 } => nameof(Circle.Size),
        Square square => square.Area.ToString(),
        _ => shape.ToString() ?? "",
    };
}
