using System.Reflection;
using Canopy;

namespace CanopyTests;

/// <summary>
/// Groups are found by a table where they are few, and rows whose sort words are all the same stay as they are. Neither may change a
/// result: groups of one to five words, few and many, and words that are the same in every row or only in the rows of one core.
/// </summary>
public class GroupingTests
{
    const string Source = """
        using System.Linq;

        [Table] public readonly partial record struct R(int A, int B, int C, long D, int V, int Tag);

        [Table] public readonly partial record struct Q(int K, int V);

        [Fact(Combine.Sum)] public readonly partial record struct Met(int A, long V);
        [Fact(Combine.Sum)] public readonly partial record struct One(int A, long V);
        [Fact(Combine.Sum)] public readonly partial record struct Four(int A, int B, long D, long V);
        [Fact(Combine.Sum)] public readonly partial record struct Five(int A, int B, int C, long D, long V);
        [Fact(Combine.Max)] public readonly partial record struct Most(int A, int V, int Tag);
        [Fact(Combine.Any)] public readonly partial record struct Seen(int A);
        [Fact(Combine.Any)] public readonly partial record struct SeenTwo(int A, long D);

        [Stage(Reads = [typeof(R), typeof(Q)])]
        public static class Rules
        {
            static Write Line(int tag) => Write.Unsigned((ulong)tag) + Write.Text(",");

            // Keys of one word, hashed: found in one table if no two rows of Q share one, and otherwise by lists.
            [Rule] static Facts<Met> Meet(Table<R> rs, Table<Q> qs) => from r in rs.Rows join q in qs.Rows on r.A equals q.K select new Met(r.B, q.V);
            [Rule] static Facts<One> ByOne(Table<R> rs) => from r in rs.Rows select new One(r.A, r.V);
            [Rule] static Facts<Four> ByFour(Table<R> rs) => from r in rs.Rows select new Four(r.A, r.B, r.D, r.V);
            [Rule] static Facts<Five> ByFive(Table<R> rs) => from r in rs.Rows select new Five(r.A, r.B, r.C, r.D, r.V);
            [Rule] static Facts<Most> Best(Table<R> rs) => from r in rs.Rows select new Most(r.A, r.V, r.Tag);
            [Rule] static Facts<Seen> Distinct(Table<R> rs) => from r in rs.Rows select new Seen(r.A);
            [Rule] static Facts<SeenTwo> DistinctTwo(Table<R> rs) => from r in rs.Rows select new SeenTwo(r.A, r.D);
            [Rule] static Bytes ByC(Table<R> rs) => (from r in rs.Rows orderby r.C, r select r).WriteBytes(r => Line(r.Tag));
        }

        [Pipeline(Inputs = [typeof(R), typeof(Q)], Stages = [typeof(Rules)], Outputs = [typeof(Met), typeof(One), typeof(Four), typeof(Five), typeof(Most), typeof(Seen), typeof(SeenTwo)])]
        public static partial class P;

        public static class Fill
        {
            public static P.Input Of(int rows, int different, int same, int seed)
            {
                var random = new System.Random(seed);
                var input = new P.Input();
                var keys = System.Linq.Enumerable.Range(0, different).Select(_ => random.Next(int.MinValue, int.MaxValue)).ToArray();
                // Minus one, which also marks an empty place, is looked for whether or not Q has it. Q has two of each three keys.
                keys[0] = -1;
                for (var i = 0; i < different; i++)
                    if (i % 3 != 0 || same == 1) input.Q.Add(new(keys[i], i % 10 + 1));
                if (same == 2) input.Q.Add(new(keys[different - 1], 5));
                for (var i = 0; i < rows; i++)
                {
                    // C is one number in every row, or one in each quarter of them, or as different as the others.
                    var c = same == 0 ? 7 : same == 1 ? i / System.Math.Max(rows / 4, 1) : keys[random.Next(different)];
                    var a = keys[random.Next(different)];
                    input.R.Add(new(a, random.Next(3), c, a % 3 * 5000000000L, random.Next(100), i));
                }

                return input;
            }
        }
        """;

    static readonly Lazy<Assembly> Program = new(() => Build.Load(Source));

    [Fact]
    public void Groups_are_those_of_a_plain_loop()
    {
        var pipeline = Program.Value.GetType("P")!;
        var fill = Program.Value.GetType("Fill")!.GetMethod("Of")!;
        var seed = 0;

        // With its lowest bounds the CPU groups by a table what has fewer rows than are sampled to say how many groups there may be.
        var lowest = Canopy.Cpu.CpuBounds.Chosen(new System.Random(0), isLowest: true);
        Device[] devices = [Device.Cores, Device.SingleCore, new Canopy.Cpu.CpuDevice(new(1, int.MaxValue) { Bounds = lowest }), new Canopy.Cpu.CpuDevice(new(4, 1) { Bounds = lowest })];
        foreach (var rows in (int[])[1, 3, 100, 3000, 5000, 100_000])
            foreach (var different in (int[])[1, 7, 1000, 50_000])
                foreach (var same in (int[])[0, 1, 2])
                {
                    var input = fill.Invoke(null, [rows, different, same, ++seed])!;
                    var expected = Agreement.Run(pipeline, input, Device.Scalar);
                    foreach (var device in devices)
                        Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{rows} rows, {different} different, C {same}, {device.Name}");
                }
    }
}
