using Canopy;
using Canopy.Compiler.Rules;

namespace CanopyTests;

/// <summary>
/// Bounds that the compiler's repeats stop at without saying so. What goes over one would be lost, so none of the compiler's tables
/// may hold more, and a program that goes over one that programs can reach is either translated right or refused.
/// </summary>
public class SizeBoundTests
{
    [Fact]
    public void No_passage_has_more_lines_than_are_read()
    {
        foreach (var passage in Enum.GetValues<Passage>()) Assert.True(Equating.LengthOf(passage) <= Equating.Most + 1, $"{passage}");
    }

    [Fact]
    public void No_part_has_more_lines_than_are_read()
    {
        foreach (var shape in Enum.GetValues<PartShape>()) Assert.True(Rewording.LengthOf(shape) <= Rewording.Most + 1, $"{shape}");
    }

    /// <summary>The commands for a node have places for drives below 64. Reads that are equal are one, so a rule that reads a fact 66 times has few.</summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void A_rule_that_reads_a_growing_fact_very_often()
    {
        const int reads = 66;
        var joins = string.Concat(Enumerable.Range(1, reads - 1).Select(i => $" join a{i} in all on a{i - 1}.To equals a{i}.From"));
        var source = $$"""
            [Table] public readonly partial record struct Edge(int From, int To);
            [Fact(Combine.Any)] public readonly partial record struct Reached(int From, int To);
            [Repeat(BoundedBy = "pairs of nodes")]
            public static class Reaching
            {
                [Rule] static Facts<Reached> Direct(Table<Edge> edges) => from edge in edges.Rows select new Reached(edge.From, edge.To);
                [Rule] static Facts<Reached> Far(Table<Reached> all) => from a0 in all{{joins}} select new Reached(a0.From, a{{reads - 1}}.To);
            }
            [Stage(Reads = [typeof(Edge)], Rules = [typeof(Reaching)])] public static class S;
            [Pipeline(Inputs = [typeof(Edge)], Stages = [typeof(S)], Outputs = [typeof(Reached)])] public static partial class P;
            public static class Fill
            {
                public static P.Input Of()
                {
                    var input = new P.Input();
                    input.Edge.Add(new(0, 0));
                    input.Edge.Add(new(0, 1));
                    input.Edge.Add(new(2, 3));
                    return input;
                }
            }
            """;
        var assembly = Build.Load(source);
        var (pipeline, input) = (assembly.GetType("P")!, assembly.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [])!);
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        foreach (var device in Devices.Parallel) Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), device.Name);
    }
}
