using System.Reflection;
using Canopy;
using Canopy.Parallel;

namespace CanopyTests;

/// <summary>
/// Sorting is stable, so a key that no two rows share and that rises with the rows says nothing that their order does not. It has no words,
/// and the rows are still in the order that the rules ask for: with ties, keys that fall, and rows that come in another order.
/// </summary>
public class SortTests
{
    const string Source = """
        [Table] public readonly partial record struct R(int Key, long Wide, bool Flag, int Tag);
        [Table] public readonly partial record struct S(int Key, int Tag);

        [Stage(Reads = [typeof(R), typeof(S)])]
        public static class Rules
        {
            static Write Line(int tag) => Write.Unsigned((ulong)tag) + Write.Text(",");

            [Rule] static Bytes ByKey(Table<R> rs) => (from r in rs.Rows orderby r.Key, r select r).WriteBytes(r => Line(r.Tag));
            [Rule] static Bytes ByWide(Table<R> rs) => (from r in rs.Rows where r.Flag orderby r.Wide, r.Key, r select r).WriteBytes(r => Line(r.Tag));
            [Rule] static Bytes Falling(Table<R> rs) => (from r in rs.Rows orderby r.Key descending, r select r).WriteBytes(r => Line(r.Tag));
            [Rule] static Bytes RowsFalling(Table<R> rs) => (from r in rs.Rows orderby r.Key, r descending select r).WriteBytes(r => Line(r.Tag));
            [Rule] static Bytes RowFirst(Table<R> rs) => (from r in rs.Rows orderby r, r.Key select r).WriteBytes(r => Line(r.Tag));

            // After a join the rows do not come in the order of the second table, so both keys are needed.
            [Rule] static Bytes Joined(Table<R> rs, Table<S> ss) =>
                (from r in rs.Rows join s in ss.Rows on r.Key equals s.Key orderby s.Tag % 3, s, r select new { r, s }).WriteBytes(x => Line(x.r.Tag) + Line(x.s.Tag));
        }

        [Pipeline(Inputs = [typeof(R), typeof(S)], Stages = [typeof(Rules)], Outputs = [])] public static partial class P;

        public static class Fill
        {
            public static P.Input Of(int rows)
            {
                var input = new P.Input();
                for (var i = 0; i < rows; i++) input.R.Add(new(i * 7919 % 13 - 6, (i * 31 % 11 - 5) * 5000000000L, i % 5 != 0, i));
                for (var i = 0; i < 3 + rows / 2000; i++) input.S.Add(new(i % 13 - 6, i * 17 % 101));
                return input;
            }
        }
        """;

    static readonly Lazy<Assembly> Program = new(() => Build.Load(Source));

    [Fact]
    public void Rows_are_in_order_on_every_device()
    {
        var pipeline = Program.Value.GetType("P")!;
        var fill = Program.Value.GetType("Fill")!.GetMethod("Of")!;
        foreach (var rows in (int[])[0, 1, 2, 100, 3000, 70_000])
        {
            var input = fill.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, input, rows <= 100 ? Device.Scalar : Devices.Parallel.First());
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{rows} rows, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}");
            }
        }
    }

    [Fact]
    public void Keys_that_rise_with_the_rows_have_no_words()
    {
        var property = Program.Value.GetType("P")!.GetProperty("Program", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var program = ((Func<ParallelProgram>)property.GetValue(null)!)();
        foreach (var schedule in (Schedule[])[program.CpuSchedule, program.WebGpuSchedule, program.CudaSchedule])
        {
            // By key, by wide key and key, falling keys, key and falling rows, the row, and the joined rows by three.
            var words = schedule.Commands.OfType<Sort>().Select(s => s.Words.Length).Order();
            Assert.Equal([1, 1, 1, 2, 3, 3], words);
        }
    }
}
