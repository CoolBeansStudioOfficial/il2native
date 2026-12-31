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

    const string Closure = """
        [Table] public readonly partial record struct Person(int Age);
        [Table] public readonly partial record struct Knows(Ref<Person> Who, Ref<Person> Whom);
        [Fact(Combine.Any)] public readonly partial record struct Reaches(Ref<Person> From, Ref<Person> To);
        [Repeat(BoundedBy = "pairs of people")] static class Reaching
        {
            [Rule] static Facts<Reaches> Direct(Table<Knows> all) => from k in all select new Reaches(k.Who, k.Whom);
            [Rule] static Facts<Reaches> Further(Table<Reaches> all, Table<Knows> knows) => from r in all join k in knows on r.To equals k.Who select new Reaches(r.From, k.Whom);
        }
        [Stage(Reads = [typeof(Person), typeof(Knows)], Rules = [typeof(Reaching)])] public static class S;
        [Pipeline(Inputs = [typeof(Person), typeof(Knows)], Stages = [typeof(S)], Outputs = [typeof(Reaches)])] public static partial class P;
        public static class Fill
        {
            public static P.Input Of(int people)
            {
                var input = new P.Input();
                var all = new System.Collections.Generic.List<Ref<Person>>();
                for (var i = 0; i < people; i++) all.Add(input.Person.Add(new(i)));
                for (var i = 0; i < people; i++)
                    for (var k = 1; k <= 5; k++) input.Knows.Add(new(all[i], all[(i * 7 + k) % people]));
                return input;
            }
        }
        """;

    /// <summary>
    /// The rows of bits of a closure name places as columns, so these must be an even number of numbers after the first column's, wherever
    /// the bounds say they begin. Also over a graph with no rows at all.
    /// </summary>
    [Theory]
    [InlineData(70_000, 0)]
    [InlineData(70_001, 0)]
    [InlineData(70_000, 100)]
    [InlineData(70_001, 100)]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void Closures_find_their_places_however_high_they_are(int from_, int people)
    {
        var assembly = Build.Load(Closure);
        var pipeline = assembly.GetType("P")!;
        var input = assembly.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [people])!;
        var expected = Agreement.Run(pipeline, input, Device.SingleCore);
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library))
            {
                if (device is GpuDevice gpu) gpu.Bounds = gpu.Bounds with { SlotsFrom = from_, CloseAfter = 0 };
                if (device is CudaDevice cuda) cuda.Bounds = cuda.Bounds with { SlotsFrom = from_, CloseAfter = 0 };
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"from {from_}, {people} people, {device.Name}");
            }
        });
    }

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
    [Trait("Takes", "Long")]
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
