namespace Probe;

internal class Users
{
    private readonly List<Shape> _shapes = [new Circle(1), new Rect(2, 3), Shape.Unit];

    public string All()
    {
        var text = "";
        foreach (var shape in _shapes)
        {
            text += shape.Shout() + shape.Count() + shape.Doubled;
            text += shape switch { Circle { Radius: > 2 } c => c.Name, Rect(var w, _) => w.ToString(), _ => "?" };
        }
        return text + (_shapes[0] with { Name = "x" }) + Square(Limits.Top);
    }

    public int Rate(Level level) => level switch { Level.Low => 1, Level.Mid => 2, Level.High => 3, _ => 0 };

    public Pair Pair() => (Twice, Same("a"));
}
