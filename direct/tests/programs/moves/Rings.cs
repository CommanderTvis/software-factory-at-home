// Перестановки на обратном ребре цикла: колец больше, чем регистров, с константами вперемешку. Порождённый код, меняются только места значений.
using System.Runtime.CompilerServices;

public static class Rings
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles2(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles3(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles8(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles14(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles15(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles16(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles17(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles24(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double a17 = seed + 17.5;
        double a18 = seed + 18.5;
        double a19 = seed + 19.5;
        double a20 = seed + 20.5;
        double a21 = seed + 21.5;
        double a22 = seed + 22.5;
        double a23 = seed + 23.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = a20;
            a20 = a21;
            a21 = a22;
            a22 = a23;
            a23 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + a17 * 18.5 + a18 * 19.5 + a19 * 20.5 + a20 * 21.5 + a21 * 22.5 + a22 * 23.5 + a23 * 24.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double Doubles33(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double a17 = seed + 17.5;
        double a18 = seed + 18.5;
        double a19 = seed + 19.5;
        double a20 = seed + 20.5;
        double a21 = seed + 21.5;
        double a22 = seed + 22.5;
        double a23 = seed + 23.5;
        double a24 = seed + 24.5;
        double a25 = seed + 25.5;
        double a26 = seed + 26.5;
        double a27 = seed + 27.5;
        double a28 = seed + 28.5;
        double a29 = seed + 29.5;
        double a30 = seed + 30.5;
        double a31 = seed + 31.5;
        double a32 = seed + 32.5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = a20;
            a20 = a21;
            a21 = a22;
            a22 = a23;
            a23 = a24;
            a24 = a25;
            a25 = a26;
            a26 = a27;
            a27 = a28;
            a28 = a29;
            a29 = a30;
            a30 = a31;
            a31 = a32;
            a32 = first;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + a17 * 18.5 + a18 * 19.5 + a19 * 20.5 + a20 * 21.5 + a21 * 22.5 + a22 * 23.5 + a23 * 24.5 + a24 * 25.5 + a25 * 26.5 + a26 * 27.5 + a27 * 28.5 + a28 * 29.5 + a29 * 30.5 + a30 * 31.5 + a31 * 32.5 + a32 * 33.5;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Floats3(float seed, int count)
    {
        float a0 = seed + 0.25f;
        float a1 = seed + 1.25f;
        float a2 = seed + 2.25f;
        float total = seed;
        for (int i = 0; i < count; i++)
        {
            float first = a0;
            a0 = a1;
            a1 = a2;
            a2 = first;
            total = total * 3.25f + a0;
        }
        return total + a0 * 1.25f + a1 * 2.25f + a2 * 3.25f;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Floats15(float seed, int count)
    {
        float a0 = seed + 0.25f;
        float a1 = seed + 1.25f;
        float a2 = seed + 2.25f;
        float a3 = seed + 3.25f;
        float a4 = seed + 4.25f;
        float a5 = seed + 5.25f;
        float a6 = seed + 6.25f;
        float a7 = seed + 7.25f;
        float a8 = seed + 8.25f;
        float a9 = seed + 9.25f;
        float a10 = seed + 10.25f;
        float a11 = seed + 11.25f;
        float a12 = seed + 12.25f;
        float a13 = seed + 13.25f;
        float a14 = seed + 14.25f;
        float total = seed;
        for (int i = 0; i < count; i++)
        {
            float first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = first;
            total = total * 3.25f + a0;
        }
        return total + a0 * 1.25f + a1 * 2.25f + a2 * 3.25f + a3 * 4.25f + a4 * 5.25f + a5 * 6.25f + a6 * 7.25f + a7 * 8.25f + a8 * 9.25f + a9 * 10.25f + a10 * 11.25f + a11 * 12.25f + a12 * 13.25f + a13 * 14.25f + a14 * 15.25f;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Floats16(float seed, int count)
    {
        float a0 = seed + 0.25f;
        float a1 = seed + 1.25f;
        float a2 = seed + 2.25f;
        float a3 = seed + 3.25f;
        float a4 = seed + 4.25f;
        float a5 = seed + 5.25f;
        float a6 = seed + 6.25f;
        float a7 = seed + 7.25f;
        float a8 = seed + 8.25f;
        float a9 = seed + 9.25f;
        float a10 = seed + 10.25f;
        float a11 = seed + 11.25f;
        float a12 = seed + 12.25f;
        float a13 = seed + 13.25f;
        float a14 = seed + 14.25f;
        float a15 = seed + 15.25f;
        float total = seed;
        for (int i = 0; i < count; i++)
        {
            float first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = first;
            total = total * 3.25f + a0;
        }
        return total + a0 * 1.25f + a1 * 2.25f + a2 * 3.25f + a3 * 4.25f + a4 * 5.25f + a5 * 6.25f + a6 * 7.25f + a7 * 8.25f + a8 * 9.25f + a9 * 10.25f + a10 * 11.25f + a11 * 12.25f + a12 * 13.25f + a13 * 14.25f + a14 * 15.25f + a15 * 16.25f;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Floats17(float seed, int count)
    {
        float a0 = seed + 0.25f;
        float a1 = seed + 1.25f;
        float a2 = seed + 2.25f;
        float a3 = seed + 3.25f;
        float a4 = seed + 4.25f;
        float a5 = seed + 5.25f;
        float a6 = seed + 6.25f;
        float a7 = seed + 7.25f;
        float a8 = seed + 8.25f;
        float a9 = seed + 9.25f;
        float a10 = seed + 10.25f;
        float a11 = seed + 11.25f;
        float a12 = seed + 12.25f;
        float a13 = seed + 13.25f;
        float a14 = seed + 14.25f;
        float a15 = seed + 15.25f;
        float a16 = seed + 16.25f;
        float total = seed;
        for (int i = 0; i < count; i++)
        {
            float first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = first;
            total = total * 3.25f + a0;
        }
        return total + a0 * 1.25f + a1 * 2.25f + a2 * 3.25f + a3 * 4.25f + a4 * 5.25f + a5 * 6.25f + a6 * 7.25f + a7 * 8.25f + a8 * 9.25f + a9 * 10.25f + a10 * 11.25f + a11 * 12.25f + a12 * 13.25f + a13 * 14.25f + a14 * 15.25f + a15 * 16.25f + a16 * 17.25f;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static float Floats24(float seed, int count)
    {
        float a0 = seed + 0.25f;
        float a1 = seed + 1.25f;
        float a2 = seed + 2.25f;
        float a3 = seed + 3.25f;
        float a4 = seed + 4.25f;
        float a5 = seed + 5.25f;
        float a6 = seed + 6.25f;
        float a7 = seed + 7.25f;
        float a8 = seed + 8.25f;
        float a9 = seed + 9.25f;
        float a10 = seed + 10.25f;
        float a11 = seed + 11.25f;
        float a12 = seed + 12.25f;
        float a13 = seed + 13.25f;
        float a14 = seed + 14.25f;
        float a15 = seed + 15.25f;
        float a16 = seed + 16.25f;
        float a17 = seed + 17.25f;
        float a18 = seed + 18.25f;
        float a19 = seed + 19.25f;
        float a20 = seed + 20.25f;
        float a21 = seed + 21.25f;
        float a22 = seed + 22.25f;
        float a23 = seed + 23.25f;
        float total = seed;
        for (int i = 0; i < count; i++)
        {
            float first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = a20;
            a20 = a21;
            a21 = a22;
            a22 = a23;
            a23 = first;
            total = total * 3.25f + a0;
        }
        return total + a0 * 1.25f + a1 * 2.25f + a2 * 3.25f + a3 * 4.25f + a4 * 5.25f + a5 * 6.25f + a6 * 7.25f + a7 * 8.25f + a8 * 9.25f + a9 * 10.25f + a10 * 11.25f + a11 * 12.25f + a12 * 13.25f + a13 * 14.25f + a14 * 15.25f + a15 * 16.25f + a16 * 17.25f + a17 * 18.25f + a18 * 19.25f + a19 * 20.25f + a20 * 21.25f + a21 * 22.25f + a22 * 23.25f + a23 * 24.25f;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints2(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints3(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints8(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints12(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints13(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int a12 = seed + 12;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12 + a12 * 13;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints14(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int a12 = seed + 12;
        int a13 = seed + 13;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12 + a12 * 13 + a13 * 14;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints15(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int a12 = seed + 12;
        int a13 = seed + 13;
        int a14 = seed + 14;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12 + a12 * 13 + a13 * 14 + a14 * 15;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints16(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int a12 = seed + 12;
        int a13 = seed + 13;
        int a14 = seed + 14;
        int a15 = seed + 15;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12 + a12 * 13 + a13 * 14 + a14 * 15 + a15 * 16;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints17(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int a12 = seed + 12;
        int a13 = seed + 13;
        int a14 = seed + 14;
        int a15 = seed + 15;
        int a16 = seed + 16;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12 + a12 * 13 + a13 * 14 + a14 * 15 + a15 * 16 + a16 * 17;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Ints24(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int a12 = seed + 12;
        int a13 = seed + 13;
        int a14 = seed + 14;
        int a15 = seed + 15;
        int a16 = seed + 16;
        int a17 = seed + 17;
        int a18 = seed + 18;
        int a19 = seed + 19;
        int a20 = seed + 20;
        int a21 = seed + 21;
        int a22 = seed + 22;
        int a23 = seed + 23;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = a20;
            a20 = a21;
            a21 = a22;
            a22 = a23;
            a23 = first;
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12 + a12 * 13 + a13 * 14 + a14 * 15 + a15 * 16 + a16 * 17 + a17 * 18 + a18 * 19 + a19 * 20 + a20 * 21 + a21 * 22 + a22 * 23 + a23 * 24;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Longs3(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = first;
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Longs13(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long a12 = seed + 12L;
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = first;
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + a12 * 13L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Longs14(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long a12 = seed + 12L;
        long a13 = seed + 13L;
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = first;
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + a12 * 13L + a13 * 14L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Longs15(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long a12 = seed + 12L;
        long a13 = seed + 13L;
        long a14 = seed + 14L;
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = first;
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + a12 * 13L + a13 * 14L + a14 * 15L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Longs16(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long a12 = seed + 12L;
        long a13 = seed + 13L;
        long a14 = seed + 14L;
        long a15 = seed + 15L;
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = first;
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + a12 * 13L + a13 * 14L + a14 * 15L + a15 * 16L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long Longs24(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long a12 = seed + 12L;
        long a13 = seed + 13L;
        long a14 = seed + 14L;
        long a15 = seed + 15L;
        long a16 = seed + 16L;
        long a17 = seed + 17L;
        long a18 = seed + 18L;
        long a19 = seed + 19L;
        long a20 = seed + 20L;
        long a21 = seed + 21L;
        long a22 = seed + 22L;
        long a23 = seed + 23L;
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = a20;
            a20 = a21;
            a21 = a22;
            a22 = a23;
            a23 = first;
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + a12 * 13L + a13 * 14L + a14 * 15L + a15 * 16L + a16 * 17L + a17 * 18L + a18 * 19L + a19 * 20L + a20 * 21L + a21 * 22L + a22 * 23L + a23 * 24L;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesMixed4(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = head;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesMixed16(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        long l4 = count * 1000003L + 4;
        long l5 = count * 1000003L + 5;
        long l6 = count * 1000003L + 6;
        long l7 = count * 1000003L + 7;
        long l8 = count * 1000003L + 8;
        long l9 = count * 1000003L + 9;
        long l10 = count * 1000003L + 10;
        long l11 = count * 1000003L + 11;
        long l12 = count * 1000003L + 12;
        long l13 = count * 1000003L + 13;
        long l14 = count * 1000003L + 14;
        long l15 = count * 1000003L + 15;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = l4;
            l4 = l5;
            l5 = l6;
            l6 = l7;
            l7 = l8;
            l8 = l9;
            l9 = l10;
            l10 = l11;
            l11 = l12;
            l12 = l13;
            l13 = l14;
            l14 = l15;
            l15 = head;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4 ^ l4 * 5 ^ l5 * 6 ^ l6 * 7 ^ l7 * 8 ^ l8 * 9 ^ l9 * 10 ^ l10 * 11 ^ l11 * 12 ^ l12 * 13 ^ l13 * 14 ^ l14 * 15 ^ l15 * 16) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesMixed20(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double a17 = seed + 17.5;
        double a18 = seed + 18.5;
        double a19 = seed + 19.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        long l4 = count * 1000003L + 4;
        long l5 = count * 1000003L + 5;
        long l6 = count * 1000003L + 6;
        long l7 = count * 1000003L + 7;
        long l8 = count * 1000003L + 8;
        long l9 = count * 1000003L + 9;
        long l10 = count * 1000003L + 10;
        long l11 = count * 1000003L + 11;
        long l12 = count * 1000003L + 12;
        long l13 = count * 1000003L + 13;
        long l14 = count * 1000003L + 14;
        long l15 = count * 1000003L + 15;
        long l16 = count * 1000003L + 16;
        long l17 = count * 1000003L + 17;
        long l18 = count * 1000003L + 18;
        long l19 = count * 1000003L + 19;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = l4;
            l4 = l5;
            l5 = l6;
            l6 = l7;
            l7 = l8;
            l8 = l9;
            l9 = l10;
            l10 = l11;
            l11 = l12;
            l12 = l13;
            l13 = l14;
            l14 = l15;
            l15 = l16;
            l16 = l17;
            l17 = l18;
            l18 = l19;
            l19 = head;
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + a17 * 18.5 + a18 * 19.5 + a19 * 20.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4 ^ l4 * 5 ^ l5 * 6 ^ l6 * 7 ^ l7 * 8 ^ l8 * 9 ^ l9 * 10 ^ l10 * 11 ^ l11 * 12 ^ l12 * 13 ^ l13 * 14 ^ l14 * 15 ^ l15 * 16 ^ l16 * 17 ^ l17 * 18 ^ l18 * 19 ^ l19 * 20) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesConst4(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double c0 = 50.5;
        double c1 = 51.5;
        double c2 = 52.5;
        double c3 = 53.5;
        long k0 = 1, k1 = 2; 
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = first;
            double t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0.5; c1 = 777.5; c2 = 123456789.5; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + c0 * 3.5 + c1 * 5.5 + c2 * 7.5 + c3 + (double)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesConst14(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double c0 = 50.5;
        double c1 = 51.5;
        double c2 = 52.5;
        double c3 = 53.5;
        long k0 = 1, k1 = 2; 
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = first;
            double t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0.5; c1 = 777.5; c2 = 123456789.5; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + c0 * 3.5 + c1 * 5.5 + c2 * 7.5 + c3 + (double)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesConst17(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double c0 = 50.5;
        double c1 = 51.5;
        double c2 = 52.5;
        double c3 = 53.5;
        long k0 = 1, k1 = 2; 
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = first;
            double t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0.5; c1 = 777.5; c2 = 123456789.5; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + c0 * 3.5 + c1 * 5.5 + c2 * 7.5 + c3 + (double)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesConst20(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double a17 = seed + 17.5;
        double a18 = seed + 18.5;
        double a19 = seed + 19.5;
        double c0 = 50.5;
        double c1 = 51.5;
        double c2 = 52.5;
        double c3 = 53.5;
        long k0 = 1, k1 = 2; 
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = first;
            double t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0.5; c1 = 777.5; c2 = 123456789.5; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + a17 * 18.5 + a18 * 19.5 + a19 * 20.5 + c0 * 3.5 + c1 * 5.5 + c2 * 7.5 + c3 + (double)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long LongsConst4(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long c0 = 50L;
        long c1 = 51L;
        long c2 = 52L;
        long c3 = 53L;
        long k0 = 1, k1 = 2; 
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = first;
            long t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0L; c1 = 777L; c2 = 123456789L; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + c0 * 3L + c1 * 5L + c2 * 7L + c3 + (long)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long LongsConst12(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long c0 = 50L;
        long c1 = 51L;
        long c2 = 52L;
        long c3 = 53L;
        long k0 = 1, k1 = 2; 
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = first;
            long t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0L; c1 = 777L; c2 = 123456789L; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + c0 * 3L + c1 * 5L + c2 * 7L + c3 + (long)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long LongsConst15(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long a12 = seed + 12L;
        long a13 = seed + 13L;
        long a14 = seed + 14L;
        long c0 = 50L;
        long c1 = 51L;
        long c2 = 52L;
        long c3 = 53L;
        long k0 = 1, k1 = 2; 
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = first;
            long t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0L; c1 = 777L; c2 = 123456789L; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + a12 * 13L + a13 * 14L + a14 * 15L + c0 * 3L + c1 * 5L + c2 * 7L + c3 + (long)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static long LongsConst20(long seed, int count)
    {
        long a0 = seed + 0L;
        long a1 = seed + 1L;
        long a2 = seed + 2L;
        long a3 = seed + 3L;
        long a4 = seed + 4L;
        long a5 = seed + 5L;
        long a6 = seed + 6L;
        long a7 = seed + 7L;
        long a8 = seed + 8L;
        long a9 = seed + 9L;
        long a10 = seed + 10L;
        long a11 = seed + 11L;
        long a12 = seed + 12L;
        long a13 = seed + 13L;
        long a14 = seed + 14L;
        long a15 = seed + 15L;
        long a16 = seed + 16L;
        long a17 = seed + 17L;
        long a18 = seed + 18L;
        long a19 = seed + 19L;
        long c0 = 50L;
        long c1 = 51L;
        long c2 = 52L;
        long c3 = 53L;
        long k0 = 1, k1 = 2; 
        long total = seed;
        for (int i = 0; i < count; i++)
        {
            long first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = first;
            long t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0L; c1 = 777L; c2 = 123456789L; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3L + a0;
        }
        return total + a0 * 1L + a1 * 2L + a2 * 3L + a3 * 4L + a4 * 5L + a5 * 6L + a6 * 7L + a7 * 8L + a8 * 9L + a9 * 10L + a10 * 11L + a11 * 12L + a12 * 13L + a13 * 14L + a14 * 15L + a15 * 16L + a16 * 17L + a17 * 18L + a18 * 19L + a19 * 20L + c0 * 3L + c1 * 5L + c2 * 7L + c3 + (long)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesAll17(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        long l4 = count * 1000003L + 4;
        long l5 = count * 1000003L + 5;
        long l6 = count * 1000003L + 6;
        long l7 = count * 1000003L + 7;
        long l8 = count * 1000003L + 8;
        long l9 = count * 1000003L + 9;
        long l10 = count * 1000003L + 10;
        long l11 = count * 1000003L + 11;
        long l12 = count * 1000003L + 12;
        long l13 = count * 1000003L + 13;
        long l14 = count * 1000003L + 14;
        long l15 = count * 1000003L + 15;
        long l16 = count * 1000003L + 16;
        double c0 = 50.5;
        double c1 = 51.5;
        double c2 = 52.5;
        double c3 = 53.5;
        long k0 = 1, k1 = 2; 
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = l4;
            l4 = l5;
            l5 = l6;
            l6 = l7;
            l7 = l8;
            l8 = l9;
            l9 = l10;
            l10 = l11;
            l11 = l12;
            l12 = l13;
            l13 = l14;
            l14 = l15;
            l15 = l16;
            l16 = head;
            double t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0.5; c1 = 777.5; c2 = 123456789.5; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4 ^ l4 * 5 ^ l5 * 6 ^ l6 * 7 ^ l7 * 8 ^ l8 * 9 ^ l9 * 10 ^ l10 * 11 ^ l11 * 12 ^ l12 * 13 ^ l13 * 14 ^ l14 * 15 ^ l15 * 16 ^ l16 * 17) % 1000) + c0 * 3.5 + c1 * 5.5 + c2 * 7.5 + c3 + (double)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesAll20(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double a17 = seed + 17.5;
        double a18 = seed + 18.5;
        double a19 = seed + 19.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        long l4 = count * 1000003L + 4;
        long l5 = count * 1000003L + 5;
        long l6 = count * 1000003L + 6;
        long l7 = count * 1000003L + 7;
        long l8 = count * 1000003L + 8;
        long l9 = count * 1000003L + 9;
        long l10 = count * 1000003L + 10;
        long l11 = count * 1000003L + 11;
        long l12 = count * 1000003L + 12;
        long l13 = count * 1000003L + 13;
        long l14 = count * 1000003L + 14;
        long l15 = count * 1000003L + 15;
        long l16 = count * 1000003L + 16;
        long l17 = count * 1000003L + 17;
        long l18 = count * 1000003L + 18;
        long l19 = count * 1000003L + 19;
        double c0 = 50.5;
        double c1 = 51.5;
        double c2 = 52.5;
        double c3 = 53.5;
        long k0 = 1, k1 = 2; 
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = l4;
            l4 = l5;
            l5 = l6;
            l6 = l7;
            l7 = l8;
            l8 = l9;
            l9 = l10;
            l10 = l11;
            l11 = l12;
            l12 = l13;
            l13 = l14;
            l14 = l15;
            l15 = l16;
            l16 = l17;
            l17 = l18;
            l18 = l19;
            l19 = head;
            double t = c0; c0 = c1; c1 = c2; c2 = c3; c3 = t;
            if (i == 3) { c0 = 0.5; c1 = 777.5; c2 = 123456789.5; k0 = 0x123456789ABCDEF; k1 = -1; }
            else { long s = k0; k0 = k1; k1 = s; }
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + a17 * 18.5 + a18 * 19.5 + a19 * 20.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4 ^ l4 * 5 ^ l5 * 6 ^ l6 * 7 ^ l7 * 8 ^ l8 * 9 ^ l9 * 10 ^ l10 * 11 ^ l11 * 12 ^ l12 * 13 ^ l13 * 14 ^ l14 * 15 ^ l15 * 16 ^ l16 * 17 ^ l17 * 18 ^ l18 * 19 ^ l19 * 20) % 1000) + c0 * 3.5 + c1 * 5.5 + c2 * 7.5 + c3 + (double)((k0 ^ (k1 * 3)) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesCall4(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        long l4 = count * 1000003L + 4;
        long l5 = count * 1000003L + 5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = l4;
            l4 = l5;
            l5 = head;
            if ((i & 3) == 1) Program.Touch(i);
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4 ^ l4 * 5 ^ l5 * 6) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesCall16(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        long l4 = count * 1000003L + 4;
        long l5 = count * 1000003L + 5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = l4;
            l4 = l5;
            l5 = head;
            if ((i & 3) == 1) Program.Touch(i);
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4 ^ l4 * 5 ^ l5 * 6) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static double DoublesCall20(double seed, int count)
    {
        double a0 = seed + 0.5;
        double a1 = seed + 1.5;
        double a2 = seed + 2.5;
        double a3 = seed + 3.5;
        double a4 = seed + 4.5;
        double a5 = seed + 5.5;
        double a6 = seed + 6.5;
        double a7 = seed + 7.5;
        double a8 = seed + 8.5;
        double a9 = seed + 9.5;
        double a10 = seed + 10.5;
        double a11 = seed + 11.5;
        double a12 = seed + 12.5;
        double a13 = seed + 13.5;
        double a14 = seed + 14.5;
        double a15 = seed + 15.5;
        double a16 = seed + 16.5;
        double a17 = seed + 17.5;
        double a18 = seed + 18.5;
        double a19 = seed + 19.5;
        long l0 = count * 1000003L + 0;
        long l1 = count * 1000003L + 1;
        long l2 = count * 1000003L + 2;
        long l3 = count * 1000003L + 3;
        long l4 = count * 1000003L + 4;
        long l5 = count * 1000003L + 5;
        double total = seed;
        for (int i = 0; i < count; i++)
        {
            double first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = a14;
            a14 = a15;
            a15 = a16;
            a16 = a17;
            a17 = a18;
            a18 = a19;
            a19 = first;
            long head = l0;
            l0 = l1;
            l1 = l2;
            l2 = l3;
            l3 = l4;
            l4 = l5;
            l5 = head;
            if ((i & 3) == 1) Program.Touch(i);
            total = total * 3.5 + a0;
        }
        return total + a0 * 1.5 + a1 * 2.5 + a2 * 3.5 + a3 * 4.5 + a4 * 5.5 + a5 * 6.5 + a6 * 7.5 + a7 * 8.5 + a8 * 9.5 + a9 * 10.5 + a10 * 11.5 + a11 * 12.5 + a12 * 13.5 + a13 * 14.5 + a14 * 15.5 + a15 * 16.5 + a16 * 17.5 + a17 * 18.5 + a18 * 19.5 + a19 * 20.5 + (double)((l0 * 1 ^ l1 * 2 ^ l2 * 3 ^ l3 * 4 ^ l4 * 5 ^ l5 * 6) % 1000);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int IntsCall4(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = first;
            if ((i & 3) == 1) Program.Touch(i);
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int IntsCall14(int seed, int count)
    {
        int a0 = seed + 0;
        int a1 = seed + 1;
        int a2 = seed + 2;
        int a3 = seed + 3;
        int a4 = seed + 4;
        int a5 = seed + 5;
        int a6 = seed + 6;
        int a7 = seed + 7;
        int a8 = seed + 8;
        int a9 = seed + 9;
        int a10 = seed + 10;
        int a11 = seed + 11;
        int a12 = seed + 12;
        int a13 = seed + 13;
        int total = seed;
        for (int i = 0; i < count; i++)
        {
            int first = a0;
            a0 = a1;
            a1 = a2;
            a2 = a3;
            a3 = a4;
            a4 = a5;
            a5 = a6;
            a6 = a7;
            a7 = a8;
            a8 = a9;
            a9 = a10;
            a10 = a11;
            a11 = a12;
            a12 = a13;
            a13 = first;
            if ((i & 3) == 1) Program.Touch(i);
            total = total * 3 + a0;
        }
        return total + a0 * 1 + a1 * 2 + a2 * 3 + a3 * 4 + a4 * 5 + a5 * 6 + a6 * 7 + a7 * 8 + a8 * 9 + a9 * 10 + a10 * 11 + a11 * 12 + a12 * 13 + a13 * 14;
    }
}
