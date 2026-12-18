// Tests select each method as the PE entry point in an isolated copy.
public static class ArrayPrograms
{
    static int Use(int[] old, int[] current)
    {
        current[1] = old[0] + 2;
        old[0] = -7;
        return current[1];
    }

    public static int Alias()
    {
        var first = new int[1];
        first[0] = 40;
        int[] saved = first;
        first = new int[2];
        return Use(saved, first) + saved[0] + first[1];
    }

    static int Nest(int depth, int[] parent)
    {
        var child = new int[depth + 1];
        child[depth] = parent[0] + depth;
        int sum = depth == 0 ? 0 : Nest(depth - 1, child);
        return sum + child[depth] + parent[0];
    }

    public static int Recursive()
    {
        var seed = new int[1];
        seed[0] = 9;
        return Nest(24, seed);
    }

    public static int Empty() => Radix.Run(0, 5);
    public static int Singleton() => Radix.Run(1, -11);
    public static int Large() => Radix.Run(1500, int.MaxValue);

    static int Read(int[] values, int index)
    {
        var copy = new int[64];
        copy[0] = values[index];
        return copy[0];
    }

    public static int Below() => Read(new int[1], -1);
    public static int Above() => Read(new int[1], 1);
    public static int Missing() => Read(null!, 0);
    public static int EmptyWrite()
    {
        var a = new int[0];
        a[0] = 42;
        return a.Length;
    }

    static int Allocate(int length) => new int[length].Length;
    public static int Negative() => Allocate(-1);
    public static int Exhaust() => Allocate(8192);

    public static int LoopAllocation()
    {
        int sum = 0;
        for (int i = 0; i < 200; i++)
        {
            var a = new int[i + 1];
            a[i] = i;
            sum += a.Length + a[i] + a[0];
        }
        return sum;
    }

    static int Touch(int[] a)
    {
        a[0] = 21;
        return a[0];
    }

    static int Make() => Touch(new int[5000]);
    public static int Direct() => Touch(new int[5000]) + Touch(new int[5000]);
    public static int Wrapped() => Make() + Make();

    public static int Gaps()
    {
        var x = new int[2000];
        var y = new int[3000];
        x[0] = 7;
        y[0] = x[0];
        var z = new int[2000];
        z[0] = 35;
        return y[0] + z[0];
    }

    public static int StackRoots() => Use(new int[1], new int[2]);

    public static int LoopAlias()
    {
        int[]? prior = null;
        int sum = 0;
        for (int i = 0; i < 200; i++)
        {
            var a = new int[4000];
            a[0] = i;
            if (prior != null) sum += prior[0];
            prior = a;
        }
        return sum;
    }

    public static int OtherType() => new byte[4].Length;
    static int[] Escaping() => new int[1];
    public static int Escape() => Escaping().Length;
}
