using Canopy;

namespace CanopyTests;

/// <summary>Section 2.7: outputs whose rows write very many pieces, which cards store with several kernels and which no solution takes in.</summary>
public class WritingTests
{
    const int Texts = 260;

    /// <summary>Each row writes one of many texts, numbers, and the bytes of a name again and again, more than one kernel of a card stores.</summary>
    static string SourceOf(int parts) => $$"""
        using System.Linq;

        [Table] public readonly partial record struct Item(int Kind, long Number, bool IsLong, Range<byte> Name);

        [Stage(Reads = [typeof(Item), typeof(byte)])]
        public static class Writing
        {
            [Rule] static Bytes Out(Table<Item> items) => (from item in items.Rows orderby item select item).WriteBytes(item => Pieces.All(item));

            // A second output over the same rows.
            [Rule] static Bytes Few(Table<Item> items) => (from item in items.Rows orderby item select item).WriteBytes(item => Write.Byte((byte)item.Kind) + Write.Unsigned((ulong)item.Number));

            // Short pieces next to each other, which cards join, with every length that the first ones can have, full of ones, and parted by some that cannot be joined.
            [Rule]
            static Bytes Near(Table<Item> items) => (from item in items.Rows orderby item select item).WriteBytes(item =>
                Write.Unsigned((ulong)item.Number) + Write.Byte((byte)item.Kind) + Write.UInt16((ushort)item.Number) + Write.UInt32((uint)(item.Number >> 7)) + Write.Text("; ") + Write.UInt16(65535)
                + Write.Signed(item.Number) + Write.Text("x") + Write.UInt64(ulong.MaxValue) + Write.Byte(255) + Write.UInt16(65535) + Write.Text("(") + Write.Bytes(item.Name) + Write.Text(")") + Write.Text("\u00e9\u20ac")
                + (item.IsLong ? Write.Byte(1) + Write.Unsigned((ulong)item.Kind & 1023) + Write.Text("yes") : Write.Text("no") + Write.Byte(2)) + Write.UInt32((uint)item.Kind) + Write.UInt32(uint.MaxValue) + Write.Byte(3));
        }

        public static class Pieces
        {
            static Write One(int kind) => kind switch
            {
                {{string.Join("\n        ", Enumerable.Range(0, Texts).Select(i => $"{i} => Write.Text(\"text {i};\"),"))}}
                _ => Write.Text("none"),
            };

            static Write Part(Ref<Item> item, int at) => One(item.Kind + at) + Write.Signed(item.Number >> (at & 31)) + (item.IsLong ? Write.Bytes(item.Name) + Write.Byte((byte)at) : Write.Nothing);

            public static Write All(Ref<Item> item) => {{string.Join(" + ", Enumerable.Range(0, parts).Select(i => $"Part(item, {i})"))}};
        }

        [Pipeline(Inputs = [typeof(Item), typeof(byte)], Stages = [typeof(Writing)], Outputs = [])] public static partial class P;

        public static class Host
        {
            public static (byte[], byte[], byte[], string) Of(int rows, Device device, bool isUnsolved)
            {
                var random = new System.Random(rows);
                var input = new P.Input();
                for (var i = 0; i < rows; i++)
                    input.Item.Add(new(random.Next(-3, 300), random.NextInt64() >> random.Next(64), random.Next(3) == 0, input.Bytes.AddRange([.. Enumerable.Range(0, random.Next(9)).Select(_ => (byte)random.Next(256))])));
                RunOptions options = new() { Unsolved = isUnsolved };
                while (true)
                {
                    var result = P.Run(input, device, options);
                    if (result.Status == RunStatus.Done) return (result.Output!.Out.ToArray(), result.Output.Few.ToArray(), result.Output.Near.ToArray(), "");
                    if (result.Next is not { } next) return ([], [], [], $"{result.Status} {result.Problem}");
                    options = next;
                }
            }
        }
        """;

    static readonly Lazy<System.Reflection.Assembly> Program = new(() => Build.Load(SourceOf(40)));

    [Theory]
    [InlineData(0), InlineData(1), InlineData(70), InlineData(900)]
    [Trait("Takes", "Long")]
    public void Rows_with_very_many_pieces_are_written_the_same_everywhere(int rows)
    {
        var of = Program.Value.GetType("Host")!.GetMethod("Of")!;
        var expected = ((byte[], byte[], byte[], string))of.Invoke(null, [rows, Device.Scalar, false])!;
        Assert.Equal("", expected.Item4);
        foreach (var isUnsolved in (bool[])[false, true])
            foreach (var device in Devices.For(rows))
            {
                var given = ((byte[], byte[], byte[], string))of.Invoke(null, [rows, device, isUnsolved])!;
                Assert.True(given.Item4 == "" && expected.Item3.AsSpan().SequenceEqual(given.Item3) && expected.Item1.AsSpan().SequenceEqual(given.Item1) && expected.Item2.AsSpan().SequenceEqual(given.Item2),
                    $"{device.Name}, unsolved {isUnsolved}: {given.Item4} {given.Item1.Length} and {given.Item2.Length} bytes for {expected.Item1.Length} and {expected.Item2.Length}, the first differs at {expected.Item1.AsSpan().CommonPrefixLength(given.Item1)}");
            }
    }

    /// <summary>
    /// Section 3.5: no kernel grows with all that a rule may write, neither in a solution nor without one. A row that writes twice as much has more kernels and no longer ones. Those that drivers were timed
    /// with, which took them no longer than smaller ones would have, had up to 1.2 million characters.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Very_many_pieces_make_no_very_long_kernel()
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var twice = Build.Load(SourceOf(80));
        foreach (var form in new[] { "ParallelParts", "SolvedParts" })
        {
            Canopy.Parallel.ParallelProgram Of(System.Reflection.Assembly program) => (Canopy.Parallel.ParallelProgram)program.GetType("P")!.GetNestedType(form, Any)!.GetProperty("Program", Any)!.GetValue(null)!;
            var (one, two) = (Of(Program.Value), Of(twice));
            foreach (var (few, many) in new[] { (one.WebGpu, two.WebGpu), (one.Cuda, two.Cuda) })
            {
                Assert.True(many.Count > few.Count, $"{form}: {few.Count} and {many.Count} kernels");
                Assert.InRange(many.Max(k => k.Length), 1, few.Max(k => k.Length) * 5 / 4);
                Assert.InRange(many.Max(k => k.Length), 1, 1_300_000);
            }
        }
    }
}
