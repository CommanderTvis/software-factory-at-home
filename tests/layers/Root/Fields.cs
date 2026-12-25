namespace Root;

public sealed class Counter
{
    private int total;
    private int idle = 1;

    public int Next() => ++total;
    public int Idle() => idle;
}

internal sealed class Slot
{
    internal int value;
}
