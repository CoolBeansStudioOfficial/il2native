using Canopy;

namespace CanopyTests;

/// <summary>
/// What a row writes is chosen in many steps, among fixed texts and texts of the input. NVIDIA's driver took one of two sources for the other where such choices share an operand, on some cards and
/// only through WebGPU.
/// </summary>
public class ChoiceTests
{
    const int Rules = 12;

    static string SourceOf(int seed)
    {
        var random = new Random(seed);
        string Condition() => random.Next(4) switch
        {
            0 => $"item.Kind == {random.Next(12)}",
            1 => "item.Is",
            2 => $"(item.Flags & {1 << random.Next(5)}) != 0",
            _ => $"Other(item) > {random.Next(12)}",
        };
        string Leaf() => random.Next(5) switch
        {
            0 or 1 => $"Write.Text(\"{new string((char)('a' + random.Next(26)), random.Next(1, 30))}\")",
            2 => "Last(item.Name)",
            3 => "Write.Bytes(item.Name)",
            _ => "Write.Nothing",
        };
        string Part(int depth) => depth == 0 ? Leaf() : random.Next(5) switch
        {
            0 => $"{Part(depth - 1)} + {Part(depth - 1)}",
            1 => $"(item.Kind switch {{ {string.Join(", ", Enumerable.Range(0, 5).Select(i => $"{i * 2} => {Part(depth - 1)}"))}, _ => {Part(depth - 1)} }})",
            _ => $"({Condition()} ? {Part(depth - 1)} : {Part(depth - 1)})",
        };
        return $$"""
            using System.Linq;

            [Table] public readonly partial record struct Item(int Kind, int Flags, bool Is, int From, Ref<Item>? Other, Range<byte> Name);

            [Stage(Reads = [typeof(Item), typeof(byte)])]
            public static class Writing
            {
                static int Other(Ref<Item> item) => item.Other is { } other ? other.Kind : -1;

                static Write Last(Range<byte> name) => Write.Bytes(name.Part(name.Count / 2, name.Count));

                {{string.Join("\n    ", Enumerable.Range(0, Rules).Select(i => $"[Rule] static Bytes Out{i}(Table<Item> items) => (from item in items.Rows orderby item select item).WriteBytes(item => {string.Join(" + ", Enumerable.Range(0, 6).Select(_ => Part(4)))});"))}}
            }

            [Pipeline(Inputs = [typeof(Item), typeof(byte)], Stages = [typeof(Writing)], Outputs = [])] public static partial class P;

            public static class Host
            {
                public static P.Input Input()
                {
                    var (random, input) = (new System.Random({{seed}}), new P.Input());
                    var all = input.Item.Reserve(3000);
                    for (var i = 0; i < 3000; i++)
                        input.Item[all[i]] = new(random.Next(12), random.Next(32), random.Next(2) == 0, random.Next(9), random.Next(3) == 0 ? null : all[random.Next(3000)],
                            input.Bytes.AddRange([.. Enumerable.Range(0, random.Next(12)).Select(_ => (byte)random.Next('A', 'Z' + 1))]));
                    return input;
                }
            }
            """;
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3)]
    public void What_is_chosen_in_many_steps_is_written_the_same_everywhere(int seed)
    {
        var program = Build.Load(SourceOf(seed));
        var type = program.GetType("P")!;
        var input = program.GetType("Host")!.GetMethod("Input")!.Invoke(null, [])!;
        var expected = Agreement.Run(type, input, Device.SingleCore);
        foreach (var device in Devices.Parallel) Agreement.SameSolved(type, input, expected, device, $"seed {seed}, {device.Name}");
    }
}
