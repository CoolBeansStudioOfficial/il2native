using Canopy;

namespace CanopyTests;

/// <summary>Section 4.2: the columns of a repeat have room for exactly their rows, and get longer as it goes.</summary>
public class ColumnRoomTests
{
    static readonly Lazy<System.Reflection.Assembly> Uneven = new(() => Build.Load("""
        [Table] public readonly partial record struct N(bool Start, long Weight);
        [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To);
        [Fact(Combine.Any)] public readonly partial record struct Live(Ref<N> N);
        [Fact(Combine.Min)] public readonly partial record struct Depth(Ref<N> N, int V);
        [Fact(Combine.Union, Limit = 3)] public readonly partial record struct Sources(Ref<N> N, Ref<N> V);

        [Repeat(BoundedBy = "the longest path")]
        static class Spreading
        {
            [Rule] static Facts<Live> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new Live(n);
            [Rule] static Facts<Live> Reach(Table<L> ls) => from l in ls where l.From.Live select new Live(l.To);
            [Rule] static Facts<Depth> First(Table<N> ns) => from n in ns.Rows where n.Start select new Depth(n, 0);
            [Rule] static Facts<Depth> Deeper(Table<L> ls) => from l in ls from d in l.From.Depth select new Depth(l.To, Arithmetic.AddSaturating(d, 1));
            [Rule] static Facts<Sources> Own(Table<N> ns) => from n in ns.Rows where n.Start select new Sources(n, n);
            [Rule] static Facts<Sources> Flow(Table<L> ls) => from l in ls from s in l.From.Sources select new Sources(l.To, s);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Spreading)])] static class Spread;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(Spread)], Outputs = [typeof(Live), typeof(Depth), typeof(Sources)])]
        public static partial class P;

        public static class Host
        {
            // A line, along which rows come one at a time, and from some of its rows many others at once, so that the facts grow unevenly.
            public static P.Input Fill(int rows)
            {
                var input = new P.Input();
                var line = Math.Min(rows, 600);
                var random = new Random(rows);
                var ns = input.N.Reserve(rows);
                for (var i = 0; i < rows; i++) input.N[ns[i]] = new(i % 197 == 0 && i < line, i);
                for (var i = 0; i + 1 < line; i++) input.L.Add(new(ns[i], ns[i + 1]));
                for (var i = line; i < rows; i++) input.L.Add(new(ns[random.Next(i % 7 == 0 ? line : i)], ns[i]));
                return input;
            }
        }
        """));

    [Fact]
    public void Facts_that_grow_unevenly_are_all_kept()
    {
        var program = Uneven.Value;
        var pipeline = program.GetType("P")!;
        foreach (var rows in (int[])[100, 3000])
        {
            var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{rows} rows, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}");
            }
        }
    }
}
