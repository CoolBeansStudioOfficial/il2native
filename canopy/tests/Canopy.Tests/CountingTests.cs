using Canopy;

namespace CanopyTests;

/// <summary>
/// Rows whose number is found by one kernel and stored by another, where several are counted before any of them is stored: facts that
/// several rules make, in a program that is solved.
/// </summary>
public class CountingTests
{
    const string Source = """
        [Table] public readonly partial record struct N(Ref<N> Next, int X);
        [Fact(Combine.Only)] public readonly partial record struct Parent(Ref<N> N, Ref<N> V);
        [Fact(Combine.Only)] public readonly partial record struct Number(Ref<N> N, int V);
        [Fact(Combine.Only)] public readonly partial record struct Wide(Ref<N> N, long V);
        static class Rules
        {
            [Rule] static Facts<Parent> Up(Table<N> ns) => from n in ns.Rows where n.X > 1 select new Parent(n, n.Next);
            [Rule] static Facts<Parent> UpToo(Table<N> ns) => from n in ns.Rows where n.X > 2 select new Parent(n, n.Next);
            [Rule] static Facts<Number> OwnToo(Table<N> ns) => from n in ns.Rows where n.X < 2 select new Number(n, n.X + 7);
            [Rule] static Facts<Wide> LongsToo(Table<N> ns) => from n in ns.Rows where n.X == 5 select new Wide(n, n.X * 100000000000L);
            [Rule] static Facts<Number> Own(Table<N> ns) => from n in ns.Rows where n.X < 4 select new Number(n, n.X + 7);
            [Rule] static Facts<Wide> Longs(Table<N> ns) => from n in ns.Rows where n.X != 3 select new Wide(n, n.X * 100000000000L);
        }
        [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class S;
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Parent), typeof(Number), typeof(Wide)])]
        public static partial class P;
        public static class Fill
        {
            public static void Tables(P.Input input, Random random, int size)
            {
                var nodes = input.N.Reserve(size);
                for (var i = 0; i < size; i++) input.N[nodes[i]] = new(nodes[random.Next(size)], random.Next(6));
            }
        }
        """;

    [Fact]
    public void Several_rules_count_before_any_of_them_stores()
    {
        var assembly = Build.Load(Source);
        var pipeline = assembly.GetType("P")!;
        foreach (var size in new[] { 0, 7, 300, 5000 })
        {
            var input = Activator.CreateInstance(pipeline.GetNestedType("Input")!)!;
            assembly.GetType("Fill")!.GetMethod("Tables")!.Invoke(null, [input, new Random(size), size]);
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            foreach (var device in Devices.For(size))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"size {size}, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"size {size}, {device.Name}");
            }
        }
    }
}
