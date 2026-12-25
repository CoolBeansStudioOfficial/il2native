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
