using Canopy;
using Canopy.Examples.Coverage;

namespace CanopyTests;

/// <summary>Rows that refer to rows the same repeat makes.</summary>
public class NestingTests
{
    [Fact]
    public void Nested_rows_mean_the_same_in_the_plan()
    {
        var (deepest, most) = (0, 0);
        for (var seed = 0; seed < 50; seed++)
        {
            var result = Agreement.Run(typeof(Nested), Inputs.Shapes(seed), Device.Scalar);
            Agreement.Check(typeof(Nested), result, seed);
            foreach (var device in Devices.For(seed)) Agreement.Same(typeof(Nested), result, Agreement.Run(typeof(Nested), Inputs.Shapes(seed), device), $"seed {seed}, {device.Name}");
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

                    // A device that records its rounds asks for more, and the host runs again (section 4.1).
                    while (result.Status == RunStatus.NeedsMoreRounds) result = P.Run(input, device, result.Next);
                    return $"{result.Status} {result.Problem} {string.Join(" ", result.Output!.Seen)} {string.Join(" ", result.Output.Last)}";
                }
            }
            """);
        string Run(Device device) => (string)program.GetType("Host")!.GetMethod("Run")!.Invoke(null, [device])!;
        var expected = Run(Device.Scalar);
        Assert.All(Devices.For(100), device => Assert.Equal(expected, Run(device)));
    }

    /// <summary>
    /// A fact that comes rounds later than the nested row that asks for it is met by that row all the same, along whichever reference a rule
    /// finds it.
    /// </summary>
    [Fact]
    public void A_nested_row_meets_a_fact_that_comes_later()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(Ref<N>? Before, Ref<N>? Other, int Kind);
            [Fact(Combine.Any, Nesting = 4)] public readonly partial record struct Made(Ref<N> By, int Slot, Ref<Made>? In);
            [Fact(Combine.Only)] public readonly partial record struct RowsOf(Ref<N> N, Ref<Made> Rows);
            [Fact(Combine.Any)] public readonly partial record struct Holds(Ref<Made> Of, Ref<Made> Part);
            [Fact(Combine.Any)] public readonly partial record struct HoldsToo(Ref<Made> Of, Ref<Made> Part);
            [Repeat(BoundedBy = "how long chains are")] static class Chains
            {
                [Rule] static Facts<Made> AtOnce(Table<N> ns) => from n in ns.Rows select new Made(n, n.Kind, null);
                [Rule] static Facts<RowsOf> First(Table<Made> made) => from one in made.Rows where one.Slot == 0 select new RowsOf(one.By, one);
                [Rule] static Facts<RowsOf> Next(Table<N> ns) => from n in ns.Rows where n.Kind != 0 from before in n.Before from rows in before.RowsOf select new RowsOf(n, rows);
                [Rule] static Facts<Holds> Inputs(Table<Made> made) => from one in made.Rows where one.Slot != 0 from before in one.By.Before from rows in before.RowsOf select new Holds(one, rows);
                [Rule] static Facts<HoldsToo> Others(Table<Made> made) => from one in made.Rows where one.Slot != 0 from other in one.By.Other from rows in other.RowsOf select new HoldsToo(one, rows);
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Chains)])] public static class S;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Holds), typeof(HoldsToo), typeof(Made)])] public static partial class P;
            public static class Host
            {
                public static string Run(Device device)
                {
                    var input = new P.Input();
                    Ref<N>? last = null;
                    Ref<N>? first = null;
                    for (var i = 0; i < 40; i++)
                    {
                        last = input.N.Add(new(last, i % 3 == 0 ? first : last, i % 8));
                        if (i == 5) first = last;
                    }

                    var result = P.Run(input, device);

                    // A device that records its rounds asks for more, and the host runs again (section 4.1).
                    while (result.Status == RunStatus.NeedsMoreRounds) result = P.Run(input, device, result.Next);
                    return $"{result.Status} {result.Problem} {result.Output!.Holds.Count} {string.Join(" ", result.Output!.Holds)} {string.Join(" ", result.Output!.HoldsToo)}";
                }
            }
            """);
        string Run(Device device) => (string)program.GetType("Host")!.GetMethod("Run")!.Invoke(null, [device])!;
        var expected = Run(Device.Scalar);
        Assert.StartsWith("Done  35 ", expected);
        Assert.All(Devices.For(40), device => Assert.Equal(expected, Run(device)));
    }

    /// <summary>A row may refer to nested rows of an earlier repeat only. Then no row of its own repeat is at the depths below.</summary>
    [Fact]
    public void Rows_that_refer_to_nested_rows_of_an_earlier_repeat_get_their_places()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(int Value);
            [Fact(Combine.Any, Nesting = 3)] public readonly partial record struct Box(int X, Ref<Box>? In);
            [Fact(Combine.Any, Nesting = 8)] public readonly partial record struct Mark(Ref<Box> Box, Ref<Mark>? Of);
            [Repeat(BoundedBy = "depth")] static class Boxing
            {
                [Rule] static Facts<Box> First(Table<N> ns) => from n in ns select new Box(n.Value, null);
                [Rule] static Facts<Box> Next(Table<Box> boxes) => from box in boxes.Rows where box.Nesting < 2 select new Box((box.X + 1) % 50, box);
            }
            [Repeat(BoundedBy = "depth")] static class Marking
            {
                [Rule] static Facts<Mark> First(Table<Box> boxes) => from box in boxes.Rows where box.Nesting == 2 select new Mark(box, null);
                [Rule] static Facts<Mark> Next(Table<Mark> marks) => from mark in marks.Rows where mark.Nesting < 5 select new Mark(mark.Box, mark);
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Boxing)])] public static class S;
            [Stage(Reads = [typeof(Box)], Rules = [typeof(Marking)])] public static class T;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S), typeof(T)], Outputs = [typeof(Box), typeof(Mark)])] public static partial class P;
            public static class Host
            {
                public static string Run(Device device)
                {
                    var input = new P.Input();
                    foreach (var value in (int[])[41, 7, 30]) input.N.Add(new(value));
                    var result = P.Run(input, device);
                    while (result.Status == RunStatus.NeedsMoreRounds) result = P.Run(input, device, result.Next);
                    return $"{result.Status} {result.Problem} {result.Output!.Mark.Count} {string.Join(" ", result.Output!.Mark)}";
                }
            }
            """);
        string Run(Device device) => (string)program.GetType("Host")!.GetMethod("Run")!.Invoke(null, [device])!;
        var expected = Run(Device.Scalar);
        Assert.StartsWith("Done  9 ", expected);
        Assert.All(Devices.For(20), device => Assert.Equal(expected, Run(device)));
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

                    // A device that records its rounds asks for more, and the host runs again (section 4.1).
                    while (result.Status == RunStatus.NeedsMoreRounds) result = P.Run(input, device, result.Next);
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
