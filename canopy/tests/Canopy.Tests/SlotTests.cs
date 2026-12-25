using Canopy;
using Canopy.Cuda;
using Canopy.WebGpu;

namespace CanopyTests;

/// <summary>
/// A card's kernels get the numbers of places in the run's state, which follow all columns. A program with very many columns, as one of the
/// compiler's own has, has places beyond any 16 bits, so a kernel must get them whole. The bounds number them as such a program does.
/// </summary>
public class SlotTests
{
    const string Source = """
        [Table] public readonly partial record struct Node(int Kind);
        [Table] public readonly partial record struct Part(Ref<Node> Of, Ref<Node> Is);
        [Fact(Combine.Any)] public readonly partial record struct Grows(Ref<Node> Node);
        [Repeat(BoundedBy = "how deep the parts are")] static class Depending
        {
            [Rule] static Facts<Grows> Itself(Table<Node> all) => from node in all.Rows where node.Kind == 0 select new Grows(node);
            [Rule] static Facts<Grows> ByParts(Table<Part> parts) => from part in parts.Rows where part.Is.Grows select new Grows(part.Of);
        }
        [Stage(Reads = [typeof(Node), typeof(Part)], Rules = [typeof(Depending)])] public static class S;
        [Pipeline(Inputs = [typeof(Node), typeof(Part)], Stages = [typeof(S)], Outputs = [typeof(Grows)])] public static partial class P;
        public static class Fill
        {
            public static P.Input Of(int nodes)
            {
                var input = new P.Input();
                var all = new System.Collections.Generic.List<Ref<Node>>();
                for (var i = 0; i < nodes; i++) all.Add(input.Node.Add(new(i % 97 == 0 ? 0 : 1)));
                for (var i = 0; i + 1 < nodes; i++) input.Part.Add(new(all[i / 3], all[i + 1]));
                return input;
            }
        }
        """;

    [Theory]
    [InlineData(0)]
    [InlineData(33_000)]
    [InlineData(70_000)]
    [Trait("Needs", "Cards")]
    public void Places_keep_their_numbers_however_high_they_are(int from_)
    {
        var assembly = Build.Load(Source);
        var pipeline = assembly.GetType("P")!;
        var input = assembly.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [3000])!;
        var expected = Agreement.Run(pipeline, input, Device.SingleCore);
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library))
            {
                if (device is GpuDevice gpu) gpu.Bounds = gpu.Bounds with { SlotsFrom = from_ };
                if (device is CudaDevice cuda) cuda.Bounds = cuda.Bounds with { SlotsFrom = from_ };
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"from {from_}, {device.Name}");
            }
        });
    }

    /// <summary>A run that keeps every table gives hundreds of columns to the host, more than one preparation of a card has room for.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Hundreds_of_tables_come_back()
    {
        const int Facts = 200;
        var all = Enumerable.Range(0, Facts).ToList();
        var assembly = Build.Load($$"""
            [Table] public readonly partial record struct Node(int Kind);
            {{string.Join("\n", all.Select(i => $"[Fact(Combine.Only)] public readonly partial record struct F{i}(Ref<Node> Node, int Kind);"))}}
            [Stage(Reads = [typeof(Node)])] public static class S
            {
                {{string.Join("\n", all.Select(i => $"[Rule] static Facts<F{i}> Make{i}(Table<Node> all) => from node in all.Rows where node.Kind % {i + 2} == 0 select new F{i}(node, node.Kind + {i});"))}}
            }
            [Pipeline(Inputs = [typeof(Node)], Stages = [typeof(S)], Outputs = [{{string.Join(", ", all.Select(i => $"typeof(F{i})"))}}])] public static partial class P;
            public static class Fill
            {
                public static P.Input Of()
                {
                    var input = new P.Input();
                    for (var i = 0; i < 1000; i++) input.Node.Add(new(i));
                    return input;
                }
            }
            """);
        var pipeline = assembly.GetType("P")!;
        var input = assembly.GetType("Fill")!.GetMethod("Of")!.Invoke(null, null)!;
        var expected = Agreement.Run(pipeline, input, Device.SingleCore);
        foreach (var device in Devices.Parallel) Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), device.Name);
    }
}
