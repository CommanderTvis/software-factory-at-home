namespace Probe;

public class Road
{
    // Типы Meters и Point здесь нигде не названы: зависимость идёт через члены.
    public double Total()
    {
        var length = Source.Length();
        var sum = length + length;
        var mixed = sum + 2.5;
        return (double)mixed;
    }

    public int Corner()
    {
        var p = Source.Corner();
        p.X = 1;
        p.Touch();
        return p.Sum + p.Y;
    }

    public string Walk()
    {
        var text = "";
        foreach (var step in Source.Steps())
            text += step.Describe();
        var (a, b) = Source.Halves();
        text += a + b;
        using var guard = Source.Guard();
        return text;
    }

    public async System.Threading.Tasks.Task<int> Wait() => await Source.Later();
}
