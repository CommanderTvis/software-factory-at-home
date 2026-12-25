namespace Probe;

public class GenericUser
{
    public string Use()
    {
        IFactory<Shape> factory = new CircleFactory();
        var made = factory.Create();
        var box = new Box<string>("a").Map(text => new { Text = text, made.Name });
        return box.Value.Text + box.Value.Name;
    }

    public delegate int Handler(Shape shape, int count = Base);

    public int Run(Handler handler) => handler(new Circle(1));
    public int Start() => Run((shape, count) => shape.Count() + count);
}
