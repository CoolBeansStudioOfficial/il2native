using System.Text;
using Canopy;

namespace CanopyTests;

/// <summary>
/// Facts that are combined by a value that is not a row, each made by one to three rules over one table, so that a pass makes several of them
/// and they are all finished together. From some thousands of rows on the CPU finds groups without sorting, for one fact after another, so
/// the programs of other random tests, whose tables are small, never come to it.
/// </summary>
public class SeveralSumTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [Trait("Takes", "Long")]
    public void Facts_of_several_rules_are_the_same_on_every_device(int seed)
    {
        var program = Build.Load(Program(new Random(seed)));
        var pipeline = program.GetType("P")!;
        var fill = program.GetType("Host")!.GetMethod("Fill")!;
        foreach (var rows in (int[])[100, 3000, 5000, 70_000])
        {
            var input = fill.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"seed {seed}, {rows} rows, {device.Name}");
                // The solved program, which keeps no table but the outputs.
                Agreement.SameSolved(pipeline, input, expected, device, $"seed {seed}, {rows} rows, {device.Name}");
            }
        }
    }

    /// <summary>
    /// Sums, differences and comparisons of 64 bits of numbers around where a carry or a borrow is.
    /// </summary>
    [Fact]
    public void Numbers_of_64_bits_carry_where_a_thread_does_several_rows()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct U(int Key, long A, long B);
            [Fact(Combine.Sum)] public readonly partial record struct Added(int Key, long Sum);
            [Fact(Combine.Sum)] public readonly partial record struct Taken(int Key, long Sum);
            [Fact(Combine.Max)] public readonly partial record struct Most(int Key, long Value);
            [Fact(Combine.Min)] public readonly partial record struct Least(int Key, long Value);
            [Stage(Reads = [typeof(U)])]
            public static class Rules
            {
                [Rule] static Facts<Added> Plus(Table<U> us) => from u in us.Rows select new Added(u.Key, u.A + u.B);
                [Rule] static Facts<Taken> Minus(Table<U> us) => from u in us.Rows select new Taken(u.Key, u.A - u.B);
                [Rule] static Facts<Most> Larger(Table<U> us) => from u in us.Rows select new Most(u.Key, u.A + 1L);
                [Rule] static Facts<Least> Smaller(Table<U> us) => from u in us.Rows select new Least(u.Key, u.B - 1L);
            }
            [Pipeline(Inputs = [typeof(U)], Stages = [typeof(Rules)], Outputs = [typeof(Added), typeof(Taken), typeof(Most), typeof(Least)])]
            public static partial class P;
            public static class Host
            {
                public static P.Input Fill(int rows)
                {
                    long[] edges = [0, 1, -1, 1L << 31, -(1L << 31), 1L << 32, -(1L << 32), (1L << 32) - 1, -(1L << 32) - 1, long.MaxValue, long.MinValue];
                    var input = new P.Input();
                    for (var i = 0; i < rows; i++) input.U.Add(new(i % 17, edges[i % 11], edges[(i * 3 + i / 11) % 11]));
                    return input;
                }
            }
            """);
        var pipeline = program.GetType("P")!;
        var fill = program.GetType("Host")!.GetMethod("Fill")!;
        foreach (var rows in (int[])[100, 3000, 70_000])
        {
            var input = fill.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            foreach (var device in Devices.For(rows)) Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}");
        }
    }

    /// <summary>
    /// A number is widened and added to in the pass that makes the rows of several facts. The driver of an Intel Arc 140T (32.0.101.8132)
    /// took a wrong carry for one in four of them when it was found by a comparison.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void A_carry_is_right_where_a_pass_widens_and_adds()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct U(int Key, bool Flag);
            [Fact(Combine.Sum)] public readonly partial record struct Twice(int Key, long Sum);
            [Fact(Combine.Sum)] public readonly partial record struct Mixed(int Key, long Sum);
            [Fact(Combine.Sum)] public readonly partial record struct Single(int Key, long Sum);
            [Fact(Combine.Max)] public readonly partial record struct Most(int Key, int Value);
            [Stage(Reads = [typeof(U)])]
            public static class Rules
            {
                [Rule] static Facts<Twice> A(Table<U> us) => from u in us.Rows where u.Flag select new Twice(u.Key, u.Key + 1L);
                [Rule] static Facts<Twice> B(Table<U> us) => from u in us.Rows where u.Flag select new Twice(u.Key, u.Key + 1L);
                [Rule] static Facts<Mixed> C(Table<U> us) => from u in us.Rows select new Mixed(u.Key, u.Key + 1L);
                [Rule] static Facts<Mixed> D(Table<U> us) => from u in us.Rows where u.Flag select new Mixed(u.Key, u.Key + 1L);
                [Rule] static Facts<Single> E(Table<U> us) => from u in us.Rows select new Single(u.Key, u.Key + 1L);
                [Rule] static Facts<Most> F(Table<U> us) => from u in us.Rows select new Most(u.Key, u.Key + 1);
                [Rule] static Facts<Most> G(Table<U> us) => from u in us.Rows where u.Flag select new Most(u.Key, u.Key + 2);
            }
            [Pipeline(Inputs = [typeof(U)], Stages = [typeof(Rules)], Outputs = [typeof(Twice), typeof(Mixed), typeof(Single), typeof(Most)])] public static partial class P;
            public static class Host
            {
                public static P.Input Fill(int rows)
                {
                    var input = new P.Input();
                    for (var i = 0; i < rows; i++) input.U.Add(new(i * 31 % 17 - 8, i % 4 != 1));
                    return input;
                }
            }
            """);
        var pipeline = program.GetType("P")!;
        var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [3000])!;
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        foreach (var device in Devices.For(3000)) Agreement.SameSolved(pipeline, input, expected, device, device.Name);
    }

    static string Program(Random random)
    {
        var (facts, rules, outputs) = (new StringBuilder(), new StringBuilder(), new List<string>());
        T Any<T>(params T[] of) => of[random.Next(of.Length)];
        for (var f = 0; f < 8; f++)
        {
            // The first two are the sums of a rule over all rows and one over some, whatever the rest are.
            var combine = f < 2 ? "Sum" : Any("Sum", "Sum", "Max", "Min", "Count");
            var (key, type) = Any(("u.Key", "int"), ("u.Small", "int"), ("u.Color", "Color"));
            var (value, of) = combine switch
            {
                "Sum" => (Any("u.Key + 1L", "(long)u.Small"), "long"),
                "Count" => ("1L", "long"),
                _ => (Any("u.Key + 1", "u.Small * 2"), "int"),
            };
            facts.AppendLine($"[Fact(Combine.{(combine == "Count" ? "Sum" : combine)})] public readonly partial record struct F{f}({type} Key, {of} Value);");
            outputs.Add($"typeof(F{f})");
            var makers = f < 2 ? 2 : random.Next(1, 4);
            for (var maker = 0; maker < makers; maker++)
            {
                var condition = f < 2 ? (maker == 0 ? "" : " where u.Flag") : Any("", " where u.Flag", " where !u.Flag", " where u.Key > 0");
                rules.AppendLine($"[Rule] static Facts<F{f}> R{f}_{maker}(Table<U> us) => from u in us.Rows{condition} select new F{f}({key}, {value});");
            }
        }

        return $$"""
            public enum Color : byte { Red, Green = 3, Blue }
            [Table] public readonly partial record struct U(int Key, int Small, Color Color, bool Flag);
            {{facts}}
            [Stage(Reads = [typeof(U)])]
            public static class Rules
            {
            {{rules}}
            }

            [Pipeline(Inputs = [typeof(U)], Stages = [typeof(Rules)], Outputs = [{{string.Join(", ", outputs)}}])]
            public static partial class P;

            public static class Host
            {
                public static P.Input Fill(int rows)
                {
                    var input = new P.Input();
                    for (var i = 0; i < rows; i++) input.U.Add(new(i * 31 % 17 - 8, i * 7 % 5, (Color)(i % 2 * 3), i % 4 != 1));
                    return input;
                }
            }
            """;
    }
}
