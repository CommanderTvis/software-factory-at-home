#!/usr/bin/env dotnet
#:property PublishAot=true
// То же кольцо из 128-битных векторов. На 5ab9a34 прямой компилятор ошибается, с 0002 открыто отдаёт метод RyuJIT.
using System;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

string got = Ring.Turn(3, Vector128<long>.Zero);
Console.WriteLine(got == "3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 0 1 2" ? "ВЕРНО" : "НЕВЕРНО: " + got);

static class Ring
{
    private static string Text(Vector128<long> a) => a[0] == -a[1] ? a[0].ToString() : "(" + a[0] + "," + a[1] + ")";

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static string Turn(int count, Vector128<long> s)
    {
        var d = Vector128.Create(1L, -1L);
        Vector128<long> a0 = s, a1 = a0 + d, a2 = a1 + d, a3 = a2 + d, a4 = a3 + d, a5 = a4 + d, a6 = a5 + d, a7 = a6 + d, a8 = a7 + d;
        Vector128<long> a9 = a8 + d, a10 = a9 + d, a11 = a10 + d, a12 = a11 + d, a13 = a12 + d, a14 = a13 + d, a15 = a14 + d, a16 = a15 + d, a17 = a16 + d;
        for (int k = 0; k < count; k++)
        {
            var t = a0;
            a0 = a1; a1 = a2; a2 = a3; a3 = a4; a4 = a5; a5 = a6; a6 = a7; a7 = a8; a8 = a9;
            a9 = a10; a10 = a11; a11 = a12; a12 = a13; a13 = a14; a14 = a15; a15 = a16; a16 = a17; a17 = t;
        }
        return string.Join(' ', Text(a0), Text(a1), Text(a2), Text(a3), Text(a4), Text(a5), Text(a6), Text(a7), Text(a8), Text(a9), Text(a10), Text(a11), Text(a12), Text(a13), Text(a14), Text(a15), Text(a16), Text(a17));
    }
}
