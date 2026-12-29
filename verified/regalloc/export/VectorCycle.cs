#!/usr/bin/env dotnet
#:property PublishAot=true
// Ошибка прямого компилятора на 5ab9a34: печатает «ВЕРНО», собранная RyuJIT, и «НЕВЕРНО», собранная direct/.
// Дробных переменных в кольце больше, чем регистров xmm, поэтому две соседние лежат в кадре. Emitter.Shuffle держит
// разорванное кольцо в xmm15, а MoveLoc через тот же xmm15 пересылает из кадра в кадр и затирает его.
using System;
using System.Runtime.CompilerServices;

string got = Ring.Turn(3, 0);
Console.WriteLine(got == "3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 0 1 2" ? "ВЕРНО" : "НЕВЕРНО: " + got);

static class Ring
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Turn(int count, double s)
    {
        double a0 = s, a1 = s + 1, a2 = s + 2, a3 = s + 3, a4 = s + 4, a5 = s + 5, a6 = s + 6, a7 = s + 7, a8 = s + 8;
        double a9 = s + 9, a10 = s + 10, a11 = s + 11, a12 = s + 12, a13 = s + 13, a14 = s + 14, a15 = s + 15, a16 = s + 16, a17 = s + 17;
        for (int k = 0; k < count; k++)
        {
            double t = a0;
            a0 = a1; a1 = a2; a2 = a3; a3 = a4; a4 = a5; a5 = a6; a6 = a7; a7 = a8; a8 = a9;
            a9 = a10; a10 = a11; a11 = a12; a12 = a13; a13 = a14; a14 = a15; a15 = a16; a16 = a17; a17 = t;
        }
        return $"{a0} {a1} {a2} {a3} {a4} {a5} {a6} {a7} {a8} {a9} {a10} {a11} {a12} {a13} {a14} {a15} {a16} {a17}";
    }
}
