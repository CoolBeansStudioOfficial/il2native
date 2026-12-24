using Canopy;
using Canopy.Examples.Coverage;
using Canopy.Examples.Numbers;
using CoverageRun = Canopy.Examples.Coverage.Everything;

namespace CanopyTests;

/// <summary>Tables that the examples are run on. The tests in a browser make the same ones.</summary>
static class Inputs
{
    public static CoverageRun.Input Forest(int seed, int size)
    {
        var random = new Random(seed);
        var input = new CoverageRun.Input();
        var nodes = input.Node.Reserve(size);
        var names = random.GetItems("aeiouXYZAE"u8, size * 4);
        for (var i = 0; i < size; i++)
        {
            var name = input.Bytes.AddRange(names.AsSpan(i * 4, random.Next(5)));
            input.Node[nodes[i]] = new(
                random.Next(4) == 0 ? null : nodes.At(random.Next(-1, i)), (Kind)random.Next(3), random.Next(-5, 16), name);
        }

        for (var i = 0; i < size * 2; i++)
            input.Edge.Add(new(nodes[random.Next(size)], nodes[random.Next(size)], random.Next(-1, 9)));
        var steps = input.Step.Reserve(size);
        for (var i = 0; i < size; i++)
            input.Step[steps[i]] = new(steps.At(i + random.Next(1, 4)), random.Next(6) == 0);
        return input;
    }

    /// <summary>Random nodes with text, and random edges between them, for <see cref="Flat"/>.</summary>
    public static Flat.Input Rows(int seed, int size)
    {
        var input = new Flat.Input();
        var nodes = input.Node.Reserve(size);
        var letters = input.Bytes.AddRange([.. Enumerable.Range(0, 256).Select(i => (byte)i)]);
        var random = new Random(seed);
        for (var i = 0; i < size; i++)
            input.Node[nodes[i]] = new(
                nodes.At(random.Next(-1, size)), (Kind)random.Next(3), random.Next(-5, 16),
                random.Next(3) > 0 ? input.Bytes.AddRange("canopy"u8[random.Next(6)..]) : letters);
        for (var i = 0; i < size * 2; i++) input.Edge.Add(new(nodes[random.Next(size)], nodes[random.Next(size)], random.Next(-1, 9)));
        return input;
    }

    public static Collapsed.Input Graph(int nodes, IEnumerable<(int From, int To)> links, int seed)
    {
        var input = new Collapsed.Input();
        var rows = input.Node.AddRange([.. Enumerable.Range(0, nodes).Select(i => new Node(null, Kind.Leaf, i, Canopy.Range<byte>.Empty))]);
        var random = new Random(seed);
        input.Link.AddRange([.. links.Select(l => new Link(random.Next(50) == 0 ? null : rows[l.From], rows[l.To], random.Next(50) != 0))]);
        return input;
    }

    public static Nested.Input Shapes(int seed)
    {
        var random = new Random(seed);
        var input = new Nested.Input();
        var count = random.Next(1, 9);
        var shapes = input.Shape.AddRange([.. Enumerable.Range(0, count).Select(_ => new Shape(random.Next(3)))]);
        for (var i = 0; i < 2 * count; i++) input.Use.Add(new(shapes[random.Next(count)], shapes[random.Next(count)]));
        return input;
    }

    static readonly ulong[] Doubles =
    [
        0, 1, 2, 0xFFFFFFFFFFFFF, 0x10000000000000, 0x10000000000001, 0x3FF0000000000000, 0x3FF0000000000001, 0x3FEFFFFFFFFFFFFF, 0x4000000000000000,
        0x4008000000000000, 0x3FE0000000000000, 0x7FEFFFFFFFFFFFFF, 0x7FF0000000000000, 0x7FF8000000000000, 0x7FF0000000000001, 0x7FFC000000001234,
        0x41DFFFFFFFC00000, 0x41E0000000000000, 0x41EFFFFFFFE00000, 0x41F0000000000000, 0x43E0000000000000, 0x43DFFFFFFFFFFFFF, 0x43F0000000000000,
        0x43EFFFFFFFFFFFFF, 0x380FFFFFE0000000, 0x36A0000000000000, 0x3690000000000000, 0x3690000000000001, 0x47EFFFFFE0000000, 0x47EFFFFFF0000000,
        0x47EFFFFFEFFFFFFF, 0x3FF0000010000000, 0x3FF0000030000000, 0x4330000000000000, 0x4340000000000000, 0x0008000000000000, 0x3CA0000000000000,
    ];

    static readonly long[] Longs = [0, 1, -1, 2, 7, 63, 64, 127, 128, 255, 0xFFFF, int.MaxValue, int.MinValue, uint.MaxValue, 0x100000000, 1L << 53, (1L << 53) + 1, (1L << 24) + 1, 0x7FFFFFBFFFFFFFFF, 0x7FFFFFC000000001, long.MaxValue, long.MinValue, long.MinValue + 1];

    static T Near<T>(Random random, T[] edges, Func<T> any) => random.Next(2) == 0 ? edges[random.Next(edges.Length)] : any();

    static double Double(Random random) => random.Next(3) switch
    {
        0 => (random.Next(-2000, 2000) + random.Next(8) * 0.125) * Math.Pow(2, random.Next(-3, 4)),
        1 => BitConverter.UInt64BitsToDouble(Doubles[random.Next(Doubles.Length)] | (ulong)random.Next(2) << 63),
        _ => BitConverter.Int64BitsToDouble(random.NextInt64(long.MinValue, long.MaxValue)),
    };

    static float Float(Random random) => random.Next(3) switch
    {
        0 => (float)Double(random),
        1 => random.Next(-300, 300) * 0.25f,
        _ => BitConverter.Int32BitsToSingle((int)random.NextInt64(int.MinValue, 1L << 31)),
    };

    static long Long(Random random) => Near(random, Longs, () => random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64));

    public static Calculate.Input Pairs(int seed, int size)
    {
        var random = new Random(seed);
        var input = new Calculate.Input();
        for (var i = 0; i < size; i++)
        {
            var (d, f) = (Double(random), Float(random));

            // Values near each other cancel, which is where rounding is hardest.
            var isNear = random.Next(4) == 0;
            input.Pair.Add(new(
                d, isNear ? BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(d) ^ random.Next(8) ^ (long)random.Next(2) << 63) : Double(random),
                f, isNear ? BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(f) ^ random.Next(8) ^ random.Next(2) << 31) : Float(random),
                Long(random), Long(random), (ulong)Long(random), (ulong)Long(random), (int)Long(random), (int)Long(random), (uint)Long(random)));
        }

        return input;
    }
}
