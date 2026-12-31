using Canopy;
using Canopy.Examples.Numbers;

namespace CanopyTests;

/// <summary>Every operation on numbers gives .NET's bits on every device.</summary>
public class NumberTests
{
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
        var input = Inputs.Pairs(seed, Size);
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
    /// <summary>C# lets a function change what it was given, which a kernel may have only as something that it cannot.</summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void A_function_may_change_its_parameters()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(int X, long Y);
            [Fact(Combine.Only)] public readonly partial record struct Changed(Ref<N> N, int V, long W);
            static class Rules
            {
                static int Change(int x, long y)
                {
                    if (x > 2) x = x * 3 + 1;
                    for (var i = 0; i < 5; i++)
                    {
                        x += i;
                        y += x;
                        if ((x & 1) == 0) y = y ^ 85;
                    }

                    return x + (int)y;
                }

                static long Turned(long y, int x)
                {
                    if (y > 1000000) x = 0;
                    for (var i = 0; i < 3; i++) { y = y * 7 + x; x -= 1; }
                    return y + x;
                }

                [Rule] static Facts<Changed> Both(Table<N> ns) => from n in ns.Rows select new Changed(n, Change(n.X, n.Y), Turned(n.Y, n.X));
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Changed)])] public static partial class P;
            public static class Fill
            {
                public static void Tables(P.Input input, int size)
                {
                    for (var i = 0; i < size; i++) input.N.Add(new(i % 11 - 4, i * 1000000007L - 17));
                }
            }
            """);
        var pipeline = program.GetType("P")!;
        foreach (var size in new[] { 1, 700 })
        {
            var input = Activator.CreateInstance(pipeline.GetNestedType("Input")!)!;
            program.GetType("Fill")!.GetMethod("Tables")!.Invoke(null, [input, size]);
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            Agreement.Check(pipeline, expected, size);
            foreach (var device in Devices.For(size))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"size {size}, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"size {size}, {device.Name}");
            }
        }
    }

    /// <summary>
    /// A kernel on CUDA that would be very long calls its long functions, and does not have them written at every place. One of them that calls
    /// another gives it parameters of its own.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void A_long_function_may_call_another()
    {
        var steps = string.Concat(Enumerable.Range(1, 400).Select(i => $"x = (x ^ (x << {i % 7 + 1})) + y * {i}; "));
        var program = Build.Load($$"""
            [Table] public readonly partial record struct N(int X, int Y);
            [Fact(Combine.Only)] public readonly partial record struct Made(Ref<N> N, int V);
            static class Rules
            {
                static int Inner(int x, int y) { {{steps}}return x; }
                static int Outer(int x, int y) { {{steps}}return x + {{string.Join(" + ", Enumerable.Range(0, 6).Select(i => $"Inner(x + {i}, y)"))}}; }
                [Rule] static Facts<Made> Both(Table<N> ns) => from n in ns.Rows select new Made(n, {{string.Join(" + ", Enumerable.Range(0, 40).Select(i => $"Outer(n.X + {i}, n.Y ^ {i})"))}});
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Made)])] public static partial class P;
            public static class Fill
            {
                public static void Tables(P.Input input, int size)
                {
                    for (var i = 0; i < size; i++) input.N.Add(new(i * 7 - 100, i % 13));
                }
            }
            """);
        var pipeline = program.GetType("P")!;
        var input = Activator.CreateInstance(pipeline.GetNestedType("Input")!)!;
        program.GetType("Fill")!.GetMethod("Tables")!.Invoke(null, [input, 100]);
        // Both are called, and one by the other.
        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        Assert.Contains(
            new[] { pipeline }.Concat(pipeline.GetNestedTypes(flags)).SelectMany(t => t.GetFields(flags)).Where(f => f.FieldType.Name == "ParallelProgram")
                .SelectMany(f => (IReadOnlyList<string>)f.GetValue(null)!.GetType().GetProperty("Cuda")!.GetValue(f.GetValue(null))!),
            text => System.Text.RegularExpressions.Regex.Count(text, "\\.func ") == 2);
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        foreach (var device in Devices.For(100)) Agreement.SameSolved(pipeline, input, expected, device, device.Name);
    }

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

    /// <summary>A row loop that writes into many more columns than a core has ways in its cache is slow, so the CPU has one for each ten or so.</summary>
    [Fact]
    public void Rules_that_write_many_columns_go_along_the_rows_in_several_loops()
    {
        static int Loops(int facts)
        {
            var (compiled, errors) = Build.Compile($$"""
                [Table] public readonly partial record struct N(int A, int B, int C, int D);
                {{string.Concat(Enumerable.Range(0, facts).Select(i => $"[Fact(Combine.Only)] public readonly partial record struct F{i}(Ref<N> N, int A, int B, int C, int D);\n"))}}
                static class Rules
                {
                    {{string.Concat(Enumerable.Range(0, facts).Select(i => $"[Rule] static Facts<F{i}> R{i}(Table<N> ns) => from n in ns.Rows select new F{i}(n, n.A + {i}, n.B, n.C, n.D);\n"))}}
                }
                [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class S;
                [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [{{string.Join(", ", Enumerable.Range(0, facts).Select(i => $"typeof(F{i})"))}}])] public static partial class Wide;
                """);
            Assert.Empty(errors);
            return compiled.SyntaxTrees.Sum(t => t.ToString().Split("Canopy.Parallel.Along(").Length - 1);
        }

        // Two facts have few columns together, and twelve have sixty.
        Assert.True(Loops(12) >= Loops(2) + 3, $"{Loops(2)} and {Loops(12)}");
    }
}
