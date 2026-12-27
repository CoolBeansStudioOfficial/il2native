using Canopy;

namespace CanopyTests;

/// <summary>
/// Trees from the leaves up whose states only rise. A card writes each state as a set of bits, so that what children are together are the bits of
/// all, beside how many are to come. Few bits share a word with that, and more have their own. One core puts the states together themselves.
/// </summary>
public class UpwardTests
{
    const string Source = """
        public enum Step { None, A, B, C, D, E }
        public enum Side { None, Left, Middle, Right, All }
        public readonly record struct Marks(bool A, bool B, bool C);
        [Table] public readonly partial record struct N(Ref<N>? Up, int X);

        [Fact(Combine.Only)] public readonly partial record struct Any(Ref<N> Row, bool Before, bool After);
        [Fact(Combine.Only)] public readonly partial record struct Every(Ref<N> Row, bool Before, bool After);
        [Fact(Combine.Only)] public readonly partial record struct Marked(Ref<N> Row, Marks Before, Marks After);
        [Fact(Combine.Only)] public readonly partial record struct Highest(Ref<N> Row, Step Before, Step After);
        [Fact(Combine.Only)] public readonly partial record struct Sides(Ref<N> Row, Side Before, Side After);

        [Stage(Reads = [typeof(N)])]
        public static class Rules
        {
            // Two different ones of the three in the middle are all, though none of the three is part of another: more than flags can say.
            static Side Both(Side a, Side b) => a == b || b == Side.None ? a : a == Side.None ? b : Side.All;
            static Side SideOf(int x, Side s) => x == 1 ? Both(s, Side.Left) : x == 2 ? Both(s, Side.Middle) : x == 3 ? Both(s, Side.Right) : s;
            static Step StepOf(int x, Step s) => x switch { 1 => s > Step.A ? s : Step.A, 2 => s > Step.B ? s : Step.B, 3 => s > Step.C ? s : Step.C, 4 => s > Step.D ? s : Step.D, 5 => Step.E, 6 => Step.None, _ => s };

            [Rule] static Facts<Any> Anys(Table<N> ns) => from s in ns.SolveUp(n => n.Up, false, (a, b) => a || b, (n, s) => s || n.X == 5) select new Any(s.Row, s.Before, s.After);
            // Here what no children give is what others take away from, and a row that is not so itself may still be so for its parent.
            [Rule] static Facts<Every> Everys(Table<N> ns) => from s in ns.SolveUp(n => n.Up, true, (a, b) => a && b, (n, s) => n.X == 6 ? !s : s && n.X != 5) select new Every(s.Row, s.Before, s.After);
            [Rule] static Facts<Marked> Markeds(Table<N> ns) =>
                from s in ns.SolveUp(n => n.Up, new Marks(false, false, false), (a, b) => new Marks(a.A || b.A, a.B || b.B, a.C || b.C), (n, s) => new Marks(s.A || n.X == 1, (s.B && n.X != 6) || n.X == 2, s.C || n.X == 3))
                select new Marked(s.Row, s.Before, s.After);
            [Rule] static Facts<Highest> Highests(Table<N> ns) => from s in ns.SolveUp(n => n.Up, Step.None, (a, b) => a > b ? a : b, (n, s) => StepOf(n.X, s)) select new Highest(s.Row, s.Before, s.After);
            [Rule] static Facts<Sides> Sidess(Table<N> ns) => from s in ns.SolveUp(n => n.Up, Side.None, (a, b) => Both(a, b), (n, s) => SideOf(n.X, s)) select new Sides(s.Row, s.Before, s.After);
        }

        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Rules)], Outputs = [typeof(Any), typeof(Every), typeof(Marked), typeof(Highest), typeof(Sides)])]
        public static partial class P;

        public static class Fill
        {
            public static P.Input Of(int rows, string shape)
            {
                var (input, random) = (new P.Input(), new System.Random(rows));
                var places = input.N.Reserve(rows);
                for (var i = 0; i < rows; i++)
                {
                    var up = i == 0 ? -1 : shape switch
                    {
                        "random" => random.Next(i),
                        "forest" => i % 100 == 0 ? -1 : i - 1 - random.Next(i % 100),
                        "star" => 0,
                        "stars" => i < 8 ? -1 : i % 8,
                        "comb" => i % 2 == 1 ? i - 1 : i - 2,
                        _ => i - 1,
                    };
                    // Few rows have something, so that not everything is so near the leaves.
                    input.N[places[i]] = new(up < 0 ? null : places[up], random.Next(8) == 0 ? 1 + random.Next(6) : 0);
                }

                return input;
            }
        }
        """;

    static readonly Lazy<System.Reflection.Assembly> Built = new(() => Build.Load(Source));

    [Theory]
    [InlineData("random", 1, 2, 700, 60_000)]
    [InlineData("forest", 150, 60_000)]
    [InlineData("star", 2, 60_000)]
    [InlineData("stars", 100, 60_000)]
    [InlineData("comb", 60, 5_000)]
    [InlineData("chain", 100, 5_000)]
    public void States_that_only_rise(string shape, params int[] sizes)
    {
        var pipeline = Built.Value.GetType("P")!;
        foreach (var rows in sizes)
        {
            var input = Built.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [rows, shape])!;
            var expected = Agreement.Run(pipeline, input, Device.SingleCore);
            foreach (var device in Devices.For(rows)) Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{shape} of {rows}, {device.Name}");
        }
    }
}
