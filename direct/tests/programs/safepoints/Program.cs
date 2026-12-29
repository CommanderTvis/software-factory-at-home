// Сведения для сборщика мусора в точках остановки. Главная проверка здесь — запись: mise run direct:trace -- --filter safepoints.
// Pick: пустой блок сразу за вызовом начинался на адресе возврата, и там снова называли уже ненужную, устаревшую ссылку.
using System.Runtime.CompilerServices;

class Box { public int Value; }

static class Program
{
    static void Main()
    {
        Box one = Make();
        bool yes = Environment.ProcessorCount > 0, no = Environment.ProcessorCount == 0;
        Console.WriteLine(Pick(one, one, one, one, one, yes, no, 5).Value + Pick(one, one, one, one, one, no, yes, 5).Value + Sink);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Box Make() => new Box { Value = 1 };

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Nop() { }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static Box Pick(Box a, Box b, Box e, Box f, Box g, bool c, bool d, int n)
    {
        for (int i = 0; i < n; i++)
            Sink += i;
        Box x = Make();
        if (c)
        {
            Nop();
            Use(a, b, e, f, g);
            Use(a, b, e, f, g);
            Use(a, b, e, f, g);
        }
        if (x.Value == 2)
            x = Make();
        return x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Use(Box a, Box b, Box e, Box f, Box g) => Sink += a.Value + b.Value + e.Value + f.Value + g.Value;

    static int Sink;
}
