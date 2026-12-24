using Canopy;
using Canopy.Examples.Numbers;

namespace CanopyTests;

/// <summary>Every operation on numbers gives .NET's bits on every device.</summary>
public class NumberTests
{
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

    static Calculate.Input Pairs(int seed, int size)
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

    static IEnumerable<string> Bits(double value) => [$"{BitConverter.DoubleToUInt64Bits(value):X16}"];

    static IEnumerable<string> Bits(object row) => row.GetType().GetProperties().Where(p => p.Name != "Pair").SelectMany(p => p.GetValue(row) switch
    {
        double d => Bits(d).Select(b => $"{p.Name}={b}"),
        float f => [$"{p.Name}={BitConverter.SingleToUInt32Bits(f):X8}"],
        ValueType v and not (bool or int or uint or long or ulong or short or byte) => Bits(v),
        var v => [$"{p.Name}={v}"],
    });

    static List<string> Lines<T>(IReadOnlyList<T> rows) => [.. rows.Select(r => string.Join(" ", Bits(r!)))];

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Every_device_gives_the_same_bits(int seed)
    {
        const int Size = 6000;
        var input = Pairs(seed, Size);
        var pairs = Calculate.Run(input, Device.Scalar, new() { Capture = true }).Table<Pair>();
        var expected = Calculate.Run(input, Device.Scalar).Output!;
        foreach (var device in Devices.Parallel)
        {
            var result = Calculate.Run(input, device);
            Assert.True(result.Status == RunStatus.Done, $"{device.Name}: {result.Status} {result.Problem}");
            var actual = result.Output!;
            Same(expected.Doubles, actual.Doubles);
            Same(expected.Floats, actual.Floats);
            Same(expected.Compared, actual.Compared);
            Same(expected.Converted, actual.Converted);
            Same(expected.Longs, actual.Longs);
            Same(expected.Ints, actual.Ints);
            Assert.True(expected.Numbers.Span.SequenceEqual(actual.Numbers.Span), $"{device.Name}: bytes differ");

            void Same<T>(IReadOnlyList<T> a, IReadOnlyList<T> b)
            {
                Assert.Equal(Size, b.Count);
                var (first, second) = (Lines(a), Lines(b));
                for (var i = 0; i < Size; i++)
                    if (first[i] != second[i])
                        Assert.Fail($"{device.Name}, {typeof(T).Name} of {string.Join(" ", Bits(pairs[i]))}\nexpected {first[i]}\nactual   {second[i]}");
            }
        }
    }

    /// <summary>
    /// Products of numbers of which some bits are known. NVIDIA's driver took the lowest bits for zeros if both numbers had bits that are
    /// certainly ones.
    /// </summary>
    [Fact]
    public void Products_of_numbers_with_known_bits_agree()
    {
        string[] conditions =
        [
            "((x | int.MaxValue) * (x | int.MaxValue) & 1) == 1", "((x | 1) * (x | 1) & 1) == 1", "((x | 1) * (x | 3) & 1) != 0", "((x | 3) * (x | 5) & 3) == 1",
            "((x | 0xFFFF) * (x | 0xFFFF) & 1) == 1", "(((uint)x | 7u) * ((uint)x | 7u) & 7u) == 1u", "((x | 1) * (x | 1) * (x | 1) & 1) == 1", "((x | 1) * (x | 1)) % 2 != 0",
            "((x | 9) * 3 & 1) == 1", "((x & 6) * (x & 6) & 3) == 0", "((x & ~3 | 1) * (x & ~3 | 2) & 3) == 2", "((x + 1) * (x | 1) & 1) == 1", "((x << 1 | 1) * (x << 2 | 1) & 1) == 1",
            "((y | 1) * (y | 1) & 1) == 1", "((y | long.MaxValue) * (y | 5) & 1) == 1", "((x | 1) * (x | 1) >> 1 & 1) == 0", "Math.Max(x | 1, 1) * (x | 1) % 2 != 0",
        ];
        var names = Enumerable.Range(0, conditions.Length).ToList();
        var program = Build.Load($$"""
            using Canopy;
            using System;
            using System.Linq;
            [Table] public readonly partial record struct N(int X, long Y);
            {{string.Join("\n", names.Select(i => $"[Fact(Combine.Any)] public readonly partial record struct F{i}(Ref<N> N);"))}}
            [Stage(Reads = [typeof(N)])]
            public static class S
            {
                {{string.Join("\n", names.Select(i => $"[Rule] static Facts<F{i}> R{i}(Table<N> ns) => from n in ns.Rows let x = n.X let y = n.Y where {conditions[i]} select new F{i}(n);"))}}
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [{{string.Join(", ", names.Select(i => $"typeof(F{i})"))}}])] public static partial class P;
            public static class Host
            {
                public static object Fill()
                {
                    var input = new P.Input();
                    foreach (var x in (int[])[0, 1, 2, 3, -1, -2, 7, 12345678, -98765, int.MaxValue, int.MinValue]) input.N.Add(new(x, x * 5_000_000_019L));
                    return input;
                }
            }
            """);
        var (type, input) = (program.GetType("P")!, program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, null)!);
        var expected = Agreement.Run(type, input, Device.Scalar);
        foreach (var device in Devices.For(20))
        {
            Agreement.Same(type, expected, Agreement.Run(type, input, device), device.Name);
            Agreement.SameSolved(type, input, expected, device, device.Name);
        }
    }
}
