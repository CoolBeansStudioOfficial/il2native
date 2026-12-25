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

    /// <summary>
    /// One fact after another gets a million rows, and one more in the round after. Room for hardly more than the rows that there are is
    /// enough, though the columns that move leave stretches behind. The allowance is said, as a run guesses less at first.
    /// </summary>
    [Fact]
    public void Room_for_the_rows_there_are_is_enough()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(bool Start, long A);
            [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To);
            [Fact(Combine.Only)] public readonly partial record struct Ra(Ref<N> N, long V);
            [Fact(Combine.Only)] public readonly partial record struct Rb(Ref<N> N, long V);
            [Fact(Combine.Only)] public readonly partial record struct Rc(Ref<N> N, long V);
            [Fact(Combine.Only)] public readonly partial record struct Rd(Ref<N> N, long V);

            [Fact(Combine.Only)] public readonly partial record struct Re(Ref<N> N, long V);
            [Fact(Combine.Only)] public readonly partial record struct Rf(Ref<N> N, long V);

            // One fact after another gets a million rows in a round of its own, and one row more in the round after that.
            [Repeat(BoundedBy = "the longest path")]
            static class Spreading
            {
                [Rule] static Facts<Ra> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new Ra(n, n.A);
                [Rule] static Facts<Rb> FromRa(Table<N> ns) => from n in ns.Rows where n.Start from v in n.Ra select new Rb(n, v);
                [Rule] static Facts<Rc> FromRb(Table<N> ns) => from n in ns.Rows where n.Start from v in n.Rb select new Rc(n, v);
                [Rule] static Facts<Rd> FromRc(Table<N> ns) => from n in ns.Rows where n.Start from v in n.Rc select new Rd(n, v);
                [Rule] static Facts<Re> FromRd(Table<N> ns) => from n in ns.Rows where n.Start from v in n.Rd select new Re(n, v);
                [Rule] static Facts<Rf> FromRe(Table<N> ns) => from n in ns.Rows where n.Start from v in n.Re select new Rf(n, v);
                [Rule] static Facts<Ra> StepRa(Table<L> ls) => from l in ls from v in l.From.Ra select new Ra(l.To, v);
                [Rule] static Facts<Rb> StepRb(Table<L> ls) => from l in ls from v in l.From.Rb select new Rb(l.To, v);
                [Rule] static Facts<Rc> StepRc(Table<L> ls) => from l in ls from v in l.From.Rc select new Rc(l.To, v);
                [Rule] static Facts<Rd> StepRd(Table<L> ls) => from l in ls from v in l.From.Rd select new Rd(l.To, v);
                [Rule] static Facts<Re> StepRe(Table<L> ls) => from l in ls from v in l.From.Re select new Re(l.To, v);
                [Rule] static Facts<Rf> StepRf(Table<L> ls) => from l in ls from v in l.From.Rf select new Rf(l.To, v);
            }

            [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Spreading)])] static class Spread;
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(Spread)], Outputs = [typeof(Ra), typeof(Rb), typeof(Rc), typeof(Rd), typeof(Re), typeof(Rf)])]
            public static partial class P;

            public static class Host
            {
                public static P.Input Fill()
                {
                    var input = new P.Input();
                    var ns = input.N.Reserve((1 << 20) + 1);
                    for (var i = 0; i < ns.Count; i++) input.N[ns[i]] = new(i < 1 << 20, i);
                    input.L.Add(new(ns[0], ns[1 << 20]));
                    return input;
                }
            }
            """);
        var pipeline = program.GetType("P")!;
        var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [])!;
        foreach (var device in Devices.For(1 << 20).Where(d => d is Canopy.Cuda.CudaDevice))
        {
            // The first guess of a run is small, and the one after it gets what the host allows.
            (object Result, RunStatus Status, string? Problem) Twice(long memory)
            {
                var first = Agreement.TryRun(pipeline, input, device, memory);
                return first.Status == RunStatus.NeedsMoreRoom ? Agreement.TryRun(pipeline, input, device, memory) : first;
            }

            var (result, status, problem) = Twice(1L << 30);
            var needed = (long)result.GetType().GetProperty("MemoryNeeded")!.GetValue(result)!;
            var (_, second, why) = Twice(Room);
            Assert.True(second == RunStatus.Done, $"{device.Name}: {second} {why}; with a large allowance {status} {problem}, and {needed} bytes");
        }
    }

    // What the run holds at most is 264 MB. Where no column is pushed down it needs more than 315 MB, as what is free lies in stretches, and
    // where a column that is full gets twice its rows it holds 369 MB.
    const long Room = 270_000_000;
}
