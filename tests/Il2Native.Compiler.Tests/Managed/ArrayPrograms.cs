// Tests select each method as the PE entry point in an isolated copy.
public static class ArrayPrograms
{
    public static int NativeRead()
    {
        var data = new int[2];
        data[1] = 57;
        nint index = unchecked((nint)0x100000001L);
        return data[index];
    }

    public static int NativeWrite()
    {
        var data = new int[2];
        nint index = unchecked((nint)0x100000001L);
        data[index] = 65;
        return data[1];
    }

    public static int NativeAllocate()
    {
        nint count = unchecked((nint)0x4000000000000001L);
        var data = new int[count];
        data[0] = 73;
        return data[0];
    }

    public static int Linked()
    {
        int left = Samples.Numeric.Compute(0x12345678, 17);
        left += Samples.Left.Middle.Numeric.Compute(0x1234, 5);
        left -= Samples.Right.Middle.Numeric.Compute(0x5678, 9);
        long right = Samples.Numeric.Compute(-4294967297L, 3);
        return left + (int)right + Samples.Numeric.Compute(123, 9) +
            Samples.Numeric.Echo(17) + (int)Samples.Numeric.Echo(29L);
    }

    public static int LinkedConstraint() => Samples.Numeric.NeedsStruct<int>();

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

    static int Finish(int[] a)
    {
        int result = Touch(a);
        return result + Make();
    }

    static int Relay(int[] a) => Finish(a);

    public static int Transfer() => Relay(new int[5000]);

    static int ContinueWith(int[] a)
    {
        int result = Touch(a);
        var next = new int[3000];
        next[0] = 10;
        return result + next[0];
    }

    public static int CallerAlias()
    {
        var a = new int[3000];
        int value = ContinueWith(a);
        return value + a[0];
    }

    public static int LastUse() => ContinueWith(new int[3000]);

    static int Across(int[] a, int depth)
    {
        if (depth == 0) return Touch(a);
        int before = a[0];
        var child = new int[3000];
        child[0] = depth;
        return before + Across(child, depth - 1);
    }

    public static int RecursiveTransfer() => Across(new int[3000], 20);

    static int Pick(int selector)
    {
        var prior = new int[3000];
        prior[0] = 42;
        var current = new int[3000];
        current[0] = 11;
        switch (selector)
        {
            case 0: return current[0];
            case 1: return 23;
            case 2: return prior[0];
            case 3: return -2;
            case 4: return 0;
            default: return current[0] + 1;
        }
    }

    public static int SwitchBorrow() => Pick(2) + Pick(0) + Pick(9);

    // More than 32 registers force the conservative callee contract.
    static int WideFrame(int[] values, int a, int b, int c, int d, int e, int f, int g,
        int h, int i, int j, int k, int l, int m, int n, int o, int p, int q, int r,
        int s, int t, int u, int v, int w, int x, int y, int z, int aa, int ab, int ac, int ad)
    {
        var scratch = new int[3000];
        scratch[0] = a + ad;
        return values[0] + scratch[0];
    }

    static int Bridge(int[] values) => WideFrame(values,
        1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16,
        17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30);

    public static int WideBorrow()
    {
        var values = new int[3000];
        values[0] = 11;
        return Bridge(values);
    }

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
    static int[] Produce(int size, int seed)
    {
        var a = new int[size];
        a[0] = seed;
        return a;
    }

    static int[] Forward(int depth, int[] a) => depth == 0 ? a : Forward(depth - 1, a);

    public static int Returned()
    {
        var first = Forward(10, Produce(3000, 40));
        var other = Produce(3000, 2);
        return first[0] + other[0];
    }

    static int[] Either(int[] a, int select) => select == 0 ? a : Produce(3000, 2);

    public static int ReturnedAlias()
    {
        var a = Produce(3000, 10);
        var alias = Either(a, 0);
        alias[0] = 40;
        return Either(a, 1)[0] + a[0];
    }

    static int[]? NoValue() => null;
    public static int ReturnedNull() => NoValue()!.Length;

    static int[] Escaping() => new int[1];
    public static int Escape() => Escaping().Length;
}
