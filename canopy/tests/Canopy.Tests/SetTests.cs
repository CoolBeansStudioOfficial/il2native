using Canopy;

namespace CanopyTests;

/// <summary>Section 2.4: a row function may choose between values, and so between the sets of two facts.</summary>
public class SetTests
{
    const string Start = """
        [Table] public readonly partial record struct N(Ref<N>? Up, int Weight, uint Length);
        [Table] public readonly partial record struct L(Ref<N> From, int Key);

        [Fact(Combine.Union)] public readonly partial record struct Low(Ref<N> N, Ref<N> Of);
        [Fact(Combine.Union, Limit = 3)] public readonly partial record struct High(Ref<N> N, Ref<N> Of);
        [Fact(Combine.Union)] public readonly partial record struct Reach(Ref<N> N, Ref<N> Of);
        [Fact(Combine.Any)] public readonly partial record struct Asked(Ref<N> N, Ref<N> Of);
        [Fact(Combine.Any)] public readonly partial record struct Passed(Ref<N> N, Ref<N> Of);
        [Fact(Combine.Any)] public readonly partial record struct Member(Ref<N> N, Ref<N> Of);
        [Fact(Combine.Any)] public readonly partial record struct Open(Ref<N> N);

        [Stage(Reads = [typeof(N), typeof(L)])] public static class Sets
        {
            [Rule] static Facts<Low> Lows(Table<L> ls, Table<N> ns) => from l in ls join n in ns.Rows on l.Key equals n.Weight where n.Weight < 2 select new Low(l.From, n);
            [Rule] static Facts<High> Highs(Table<L> ls, Table<N> ns) => from l in ls join n in ns.Rows on l.Key equals n.Weight where n.Weight >= 2 select new High(l.From, n);
        }

        """;

    const string End = """
        public static class Fill
        {
            public static object Of(int size)
            {
                var input = new P.Input();
                var random = new System.Random(size);
                var nodes = input.N.Reserve(size);
                for (var i = 0; i < size; i++) input.N[nodes[i]] = new(i == 0 ? null : nodes[random.Next(i)], random.Next(9), (uint)random.Next(9));
                for (var i = 0; i < size * 3; i++) input.L.Add(new(nodes[random.Next(size)], random.Next(9)));
                return input;
            }
        }
        """;

    public static TheoryData<string, string> Forms => new()
    {
        { "Ternary", "[Rule] static Facts<Asked> R(Table<L> ls, Table<N> ns) => from l in ls join n in ns.Rows on l.Key equals n.Weight where (l.From.Weight > 4 ? l.From.Low : l.From.High).Contains(n) select new Asked(l.From, n);" },
        { "Parameter", "static bool Has(Set<Ref<N>> set, Ref<N> of) => set.Contains(of); static bool Either(bool first, Set<Ref<N>> one, Set<Ref<N>> other, Ref<N> of) => Has(first ? one : other, of); [Rule] static Facts<Asked> R(Table<L> ls, Table<N> ns) => from l in ls join n in ns.Rows on l.Key equals n.Weight where Either(l.From.Weight % 2 == 0, l.From.High, l.From.Low, n) select new Asked(l.From, n);" },
        { "Let", "[Rule] static Facts<Asked> R(Table<L> ls, Table<N> ns) => from l in ls join n in ns.Rows on l.Key equals n.Weight let chosen = l.From.Weight > 4 ? l.From.Low : l.From.High where chosen.Contains(n) || chosen.IsUnknown select new Asked(l.From, n);" },
        { "Unknown", "[Rule] static Facts<Asked> R(Table<N> ns) => from n in ns.Rows where (n.Weight > 4 ? n.Low : n.High).IsUnknown select new Asked(n, n);" },
        { "Statements", "static bool Either(bool first, Set<Ref<N>> one, Set<Ref<N>> other, Ref<N> of) { var chosen = first ? one : other; if (chosen.IsUnknown) return false; return chosen.Contains(of); } [Rule] static Facts<Asked> R(Table<L> ls, Table<N> ns) => from l in ls join n in ns.Rows on l.Key equals n.Weight where Either(l.From.Weight % 2 == 0, l.From.High, l.From.Low, n) select new Asked(l.From, n);" },
        { "Switch", "static bool Pick(int which, Set<Ref<N>> one, Set<Ref<N>> other, Ref<N> of) => (which switch { 0 => one, 1 => other, _ => which > 3 ? one : other }).Contains(of); [Rule] static Facts<Asked> R(Table<L> ls, Table<N> ns) => from l in ls join n in ns.Rows on l.Key equals n.Weight where Pick(l.From.Weight, l.From.High, l.From.Low, n) select new Asked(l.From, n);" },
    };

    [Theory]
    [MemberData(nameof(Forms))]
    [Trait("Takes", "Long")]
    public void A_choice_between_the_sets_of_two_facts_agrees(string name, string rules)
    {
        var assembly = Build.Load(Start + $$"""
            [Stage(Reads = [typeof(N), typeof(L), typeof(Low), typeof(High)])] public static class Choosing
            {
                {{rules}}
            }
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(Sets), typeof(Choosing)], Outputs = [typeof(Asked)])]
            public static partial class P;

            """ + End);
        var (pipeline, fill) = (assembly.GetType("P")!, assembly.GetType("Fill")!.GetMethod("Of")!);
        Devices.WithOwn(library =>
        {
            foreach (var size in (int[])[1, 40, 700])
            {
                var input = fill.Invoke(null, [size])!;
                var expected = Agreement.Run(pipeline, input, Device.Scalar);
                foreach (var device in Devices.References.Concat(Devices.On(library)))
                {
                    Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{name}, size {size}, {device.Name}");
                    Agreement.SameSolved(pipeline, input, expected, device, $"{name}, size {size}, {device.Name}");
                }
            }
        });
    }
}
