using Canopy;
using Canopy.Examples.Coverage;

namespace CanopyTests;

/// <summary>Rows that refer to rows the same repeat makes.</summary>
public class NestingTests
{
    static Nested.Input Shapes(int seed)
    {
        var random = new Random(seed);
        var input = new Nested.Input();
        var count = random.Next(1, 9);
        var shapes = input.Shape.AddRange([.. Enumerable.Range(0, count).Select(_ => new Shape(random.Next(3)))]);
        for (var i = 0; i < 2 * count; i++) input.Use.Add(new(shapes[random.Next(count)], shapes[random.Next(count)]));
        return input;
    }

    [Fact]
    public void Nested_rows_mean_the_same_in_the_plan()
    {
        var (deepest, most) = (0, 0);
        for (var seed = 0; seed < 50; seed++)
        {
            var result = Agreement.Run(typeof(Nested), Shapes(seed), Device.Scalar);
            Agreement.Check(typeof(Nested), result, seed);
            foreach (var device in Devices.For(seed)) Agreement.Same(typeof(Nested), result, Agreement.Run(typeof(Nested), Shapes(seed), device), $"seed {seed}, {device.Name}");
            var output = ((RunResult<Nested.Output>)result).Output!;
            deepest = Math.Max(deepest, output.Depth.Select(d => d.Nesting).DefaultIfEmpty().Max());
            most = Math.Max(most, output.Instance.Count);
        }

        Assert.True(deepest >= 3 && most > 20, $"{deepest} deep, {most} instances");
    }

    [Fact]
    public void Why_a_nested_row_holds()
    {
        var input = new Nested.Input();
        var shapes = input.Shape.AddRange(new Shape(1), new Shape(0));
        input.Use.Add(new(shapes[1], shapes[0]));
        var result = Nested.Run(input, Device.Scalar, new() { Why = true });
        var outer = result.Output!.Instance.Single(i => i.First is not null);
        Assert.Contains("WithOne", result.Why(outer)!.Rule);
    }

    /// <summary>Rows are put in order once their repeat has ended. A row function that rules of the repeat use too then finds them where they are.</summary>
    [Fact]
    public void A_row_function_reads_a_fact_while_it_grows_and_after()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(int Value);
            [Fact(Combine.Any, Nesting = 3)] public readonly partial record struct Box(int X, Ref<Box>? In);
            [Fact(Combine.Any)] public readonly partial record struct Seen(int X);
            [Fact(Combine.Any)] public readonly partial record struct Last(int X, int Inner);
            [Repeat(BoundedBy = "depth")] static class Boxing
            {
                internal static int? InnerOf(Ref<Box> box) => box.In is { } inner ? inner.X : null;
                [Rule] static Facts<Box> First(Table<N> ns) => from n in ns select new Box(n.Value, null);
                [Rule] static Facts<Box> Next(Table<Box> boxes) => from box in boxes.Rows where box.Nesting < 3 select new Box((box.X * 7 + 3) % 50, box);
                [Rule] static Facts<Seen> See(Table<Box> boxes) => from box in boxes.Rows from x in InnerOf(box) select new Seen(x);
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Boxing)])]
            public static class S
            {
                [Rule] static Facts<Last> Lasts(Table<Box> boxes) => from box in boxes.Rows from x in Boxing.InnerOf(box) select new Last(box.X, x);
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Seen), typeof(Last)])] public static partial class P;
            public static class Host
            {
                public static string Run(Device device)
                {
                    var input = new P.Input();
                    foreach (var value in (int[])[41, 7, 30, 12, 3, 25]) input.N.Add(new(value));
                    var result = P.Run(input, device);
                    return $"{result.Status} {result.Problem} {string.Join(" ", result.Output!.Seen)} {string.Join(" ", result.Output.Last)}";
                }
            }
            """);
        string Run(Device device) => (string)program.GetType("Host")!.GetMethod("Run")!.Invoke(null, [device])!;
        var expected = Run(Device.Scalar);
        Assert.All(Devices.For(100), device => Assert.Equal(expected, Run(device)));
    }

    [Fact]
    public void A_row_nested_deeper_than_its_fact_states_is_a_defect()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(int Deepest);
            [Fact(Combine.Any, Nesting = 3)] public readonly partial record struct Box(int X, Ref<Box>? In);
            [Repeat(BoundedBy = "depth")] static class Boxing
            {
                [Rule] static Facts<Box> First(Table<N> ns) => from n in ns select new Box(n.Deepest, null);
                [Rule] static Facts<Box> Next(Table<Box> boxes) => from box in boxes.Rows where box.Nesting < box.X select new Box(box.X, box);
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Boxing)])] public static class S;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Box)])] public static partial class P;
            public static class Host
            {
                public static string Run(int deepest, Device device)
                {
                    var input = new P.Input();
                    input.N.Add(new(deepest));
                    var result = P.Run(input, device);
                    return $"{result.Status} {result.Output?.Box.Count} {result.Problem}";
                }
            }
            """);
        foreach (var device in Devices.Parallel.Prepend(Device.Scalar))
        {
            string Run(int deepest) => (string)program.GetType("Host")!.GetMethod("Run")!.Invoke(null, [deepest, device])!;
            Assert.Equal("Done 4 ", Run(3));
            Assert.StartsWith("Defect  A row of Box is nested deeper than 3", Run(4));
        }
    }
}
