using Canopy.Compiler.Cuda;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>What finds the rows of a growing fact by the hash of some words.</summary>
/// <param name="Words">Gives the words of a row, whose columns are there already.</param>
sealed record FlowIndex(IReadOnlyList<int> Columns, int Heads, int Next, Func<KernelWriter, IReadOnlyList<Leaf>> Words);

/// <summary>A fact of a repeat that has no rounds.</summary>
/// <param name="Rows">Where it says at the end how many there are.</param>
/// <param name="Candidates">What rules found that wait for nothing, and what others found before.</param>
/// <param name="Known">Its columns.</param>
/// <param name="Identity">How many of its words tell facts apart. The others must be the same then.</param>
/// <param name="Ready">A column that says of which rows everything is written.</param>
/// <param name="Uses">What each new one is for: the rules that read it.</param>
sealed record FlowFact(
    TableLayout Layout, int Rows, (int Rows, IReadOnlyList<int> Columns) Candidates, IReadOnlyList<int> Known, int Identity, int Ready, int Nesting,
    Func<KernelWriter, (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words)> Candidate, List<FlowIndex> Indexes, List<Action<KernelWriter>> Uses);

/// <summary>
/// Repeats without rounds, for a card whose threads go on whatever others do. Rounds that find little take as long as starting all of their
/// kernels, and most rules find nothing in most rounds. So one kernel stays until nothing is left. Whoever takes a new fact goes through every
/// rule that reads it, and what that gives is a new fact for others to take. A fact can be found before it is taken, so of two that belong
/// together whoever comes later finds the other one. The facts of a repeat only grow, so the order in which they come makes no difference.
/// </summary>
sealed partial class Divider
{
    /// <summary>The repeat that is being made without rounds, by its facts.</summary>
    Dictionary<string, FlowFact>? flow;

    /// <summary>Whether a repeat can do without rounds.</summary>
    bool CanFlow(Dictionary<string, Growing> growing, Dictionary<Rule, IReadOnlyList<Drive>> drives) =>
        cuda is not null && IsSolved && growing.Count <= CudaFlow.MostFacts && drives.Values.All(d => d.All(one => one.Fact is not null))
        && growing.Values.All(f => f.Fact.Limit == 0 && (f.Fact.Combine is Combining.Union or Combining.Only || (f.Fact.Combine == Combining.Any && !f.Fact.HasValue)));

    void Flow(Repeat repeat, Dictionary<string, Growing> growing, Dictionary<Rule, IReadOnlyList<Drive>> drives)
    {
        // What rules find that read no growing fact. There are no tables yet to look into.
        flow = [];
        List<Rule> begins = [];
        var numbers = new Dictionary<Rule, int>();
        List<int> counted = [];
        foreach (var step in repeat.Rules)
        {
            // What a helper costs is no cost of a rule that anyone wrote.
            numbers.Add(step, rule = helpers.ContainsKey(((Emit)step.Output).Fact) ? -1 : rules.Count);
            if (rule >= 0) rules.Add((step.Name, Count(), RowNumber, One));
            if (!NeedsFacts(step, growing) && !Reads(step, growing)) Produce(step, growing);
            else if (rule >= 0) counted.Add(rule);
            if (!NeedsFacts(step, growing) && Reads(step, growing)) begins.Add(step);
            rule = -1;
        }

        foreach (var fact in growing.Values)
        {
            fact.Parts.AddRange(produced[fact.Fact.Name]);
            fact.Candidates = (Count(), [.. ColumnsFor(fact.Fact).SelectMany(c => c)]);
            Command("Concat", fact.Parts.Select(p => p.Rows), fact.Parts.Select(p => p.Columns), fact.Candidates.Rows, fact.Candidates.Columns);
            fact.Parts.Clear();
            var sources = SourcesOf(fact.Fact, fact.Candidates.Columns);
            var layout = layouts.Tables[fact.Fact.Name];
            flow.Add(fact.Fact.Name, new(
                layout, fact.Known.Rows, fact.Candidates, fact.Known.Columns, (fact.Fact.Combine == Combining.Union ? fact.Fact.Columns : fact.Fact.Columns.Take(fact.Fact.Keys)).Sum(c => WordCount(c.Type)), Column(),
                fact.Fact.Nesting, w => Made(w, fact.Fact, [.. sources.Select(w.Read)]), [], []));
        }

        // Rules that only look whether there is a fact begin with all their rows.
        var first = new List<(int Rows, Action<KernelWriter> Body)>();
        foreach (var step in begins)
        {
            var route = RouteOf(step.Rows, VariablesOf(((Emit)step.Output).Columns));
            first.Add((route.From.Rows, w => Go(w, route, step)));
        }

        foreach (var step in repeat.Rules)
            foreach (var begin in drives[step])
            {
                drive = begin;
                var route = RouteOf(step.Rows, VariablesOf(((Emit)step.Output).Columns));
                drive = null;
                flow[begin.Fact!].Uses.Add(w => Go(w, route, step));
            }

        var control = Column();
        List<FlowFact> all = [.. flow.Values];
        var (reads, looked) = cuda!.AddFlow(all, first, counted.Count, control);
        flow = null;
        Command(
            "Flow", kernels++, reads, looked, first.Select(f => f.Rows), control,
            $"[{string.Join(", ", growing.Values.Zip(all, (g, f) => TextOf(g.Fact, f)))}]", counted.Select(r => rules[r].Rows));

        string TextOf(FactTable fact, FlowFact f)
        {
            string Many(IEnumerable<int> list) => $"[{string.Join(", ", list.Where(c => c >= 0))}]";
            var layout = f.Layout;
            var places = IsAboutRow(fact) ? KeyRows(fact) : RowNumber;
            return $"new({f.Rows}, {f.Candidates.Rows}, {Many([.. f.Known, .. layout.Held, layout.Next, .. f.Indexes.SelectMany(i => i.Columns.Append(i.Next))])}, {f.Ready}, {layout.Slots}, "
                + $"{Many(f.Indexes.Select(i => i.Heads))}, {places}, {Many([layout.Index, layout.First])}, {layout.Count}, {(fact.Combine == Combining.Only ? OnlyOne(fact) : "null")}, {(fact.Nesting > 0 ? $"\"{TooDeep(fact)}\"" : "null")})";
        }

        void Go(KernelWriter w, Route route, Rule step)
        {
            var emit = (Emit)step.Output;
            w.Bind(route.From.Variables);
            foreach (var one in route.Steps)
            {
                if (one.Goes is { } goes) goes.Enter(w, goes.Range is { } range ? range(w) is var (start, count) ? w.Over(start, count) : default : goes.Walk!(w));
                else one.Run!(w);
            }

            if (counted.IndexOf(numbers[step]) is >= 0 and var number) w.CountRow(w.Bool(true), 0, number);
            var names = growing.Keys.ToList();
            var (values, words) = Made(w, growing[emit.Fact].Fact, [.. emit.Columns.Select(w.Evaluate)]);
            CudaKernels.Insert(w, names.IndexOf(emit.Fact), values, words);
        }

        (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words) Made(KernelWriter w, FactTable fact, IReadOnlyList<Value> values) => (
            [.. values.SelectMany(w.Parts), .. fact.Nesting > 0 ? [Nesting(w, fact, values)] : (Leaf[])[]], [.. values.SelectMany(v => w.Words(v))]);
    }
}
