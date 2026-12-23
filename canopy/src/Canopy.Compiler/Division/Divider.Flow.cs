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
/// <param name="Held">The columns of the words that it is found by, and what else must be the same.</param>
/// <param name="Identity">How many of these tell facts apart.</param>
/// <param name="Keys">Instead of them: columns that have no more than 64 bits together, and tell facts apart as they are stored.</param>
/// <param name="Ready">A column that says of which rows everything is written.</param>
/// <param name="Uses">What each new one is for: the rules that read it.</param>
sealed record FlowFact(
    TableLayout Layout, int Rows, (int Rows, IReadOnlyList<int> Columns) Candidates, IReadOnlyList<int> Known, IReadOnlyList<int> Held, int Identity, IReadOnlyList<int> Keys, int Ready, int Nesting,
    Func<KernelWriter, (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words)> Candidate, List<FlowIndex> Indexes, List<IReadOnlyList<FlowStage>> Uses);

/// <summary>
/// A part of a rule. Wherever a row meets several others, one part ends, and the next one is for each of them. So threads can share those.
/// </summary>
/// <param name="Body">Writes it. It is given the rows that were met before, of which the last is the one it is for. The first part has none.</param>
/// <param name="Next">The column that says which row is after the one it is for, or -1 if they are next to each other.</param>
sealed record FlowStage(Action<KernelWriter, IReadOnlyList<Leaf>> Body, int Next);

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
        cuda is not null && IsSolved && growing.Count <= CudaFlow.MostFacts && drives.Values.Sum(d => d.Count) + growing.Count + drives.Count <= CudaFlow.MostUses
        && drives.Values.All(d => d.All(one => one.Fact is not null))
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
            var keys = IsKeyed(fact.Fact) ? layout.Columns.SelectMany(c => c).ToList() : [];
            flow.Add(fact.Fact.Name, new(
                layout, fact.Known.Rows, fact.Candidates, fact.Known.Columns, keys.Count > 0 ? [] : layout.Held, (fact.Fact.Combine == Combining.Union ? fact.Fact.Columns : fact.Fact.Columns.Take(fact.Fact.Keys)).Sum(c => WordCount(c.Type)), keys, Column(),
                fact.Fact.Nesting, w => Made(w, fact.Fact, [.. sources.Select(w.Read)]), [], []));
        }

        // Rules that only look whether there is a fact begin with all their rows.
        var first = new List<(int Rows, IReadOnlyList<FlowStage> Stages)>();
        foreach (var step in begins)
        {
            var route = RouteOf(step.Rows, VariablesOf(((Emit)step.Output).Columns));
            first.Add((route.From.Rows, StagesOf(route, step)));
        }

        foreach (var step in repeat.Rules)
            foreach (var begin in drives[step])
            {
                drive = begin;
                var route = RouteOf(step.Rows, VariablesOf(((Emit)step.Output).Columns));
                drive = null;
                flow[begin.Fact!].Uses.Add(StagesOf(route, step));
            }

        var control = Column();
        List<FlowFact> all = [.. flow.Values];
        var (reads, looked) = cuda!.AddFlow(all, first, counted.Count, control, out var given, out var tasks, out var taskWords);
        flow = null;
        Command(
            "Flow", kernels++, reads, looked, given, control, tasks, taskWords,
            $"[{string.Join(", ", growing.Values.Zip(all, (g, f) => TextOf(g.Fact, f)))}]", counted.Select(r => rules[r].Rows));

        string TextOf(FactTable fact, FlowFact f)
        {
            string Many(IEnumerable<int> list) => $"[{string.Join(", ", list.Where(c => c >= 0))}]";
            var layout = f.Layout;
            var places = IsAboutRow(fact) ? KeyRows(fact) : RowNumber;
            return $"new({f.Rows}, {f.Candidates.Rows}, {Many([.. f.Known, .. f.Held, layout.Next, .. f.Indexes.SelectMany(i => i.Columns.Append(i.Next))])}, {f.Ready}, {layout.Slots}, "
                + $"{Many(f.Keys.Count > 0 ? f.Keys : f.Held.Take(f.Identity))}, {Text(f.Keys.Count > 0)}, {Many(f.Indexes.Select(i => i.Heads))}, {places}, {Many([layout.Index, layout.First])}, {layout.Count}, {(fact.Combine == Combining.Only ? OnlyOne(fact) : "null")}, {(fact.Nesting > 0 ? $"\"{TooDeep(fact)}\"" : "null")})";
        }

        IReadOnlyList<FlowStage> StagesOf(Route route, Rule step)
        {
            List<int> ends = [.. Enumerable.Range(0, route.Steps.Count).Where(i => route.Steps[i].Goes is not null), route.Steps.Count];
            var emit = (Emit)step.Output;
            return ends.ConvertAll(end =>
            {
                var stage = ends.IndexOf(end);
                var before = stage == 0 ? null : route.Steps[ends[stage - 1]].Goes;
                return new FlowStage((w, members) => Write(w, members, stage, end), before is { Range: null } ? before.Next : -1);
            });

            void Write(KernelWriter w, IReadOnlyList<Leaf> members, int stage, int end)
            {
                w.Bind(route.From.Variables);
                var met = 0;
                for (var i = 0; i < end; i++)
                {
                    var isOver = stage > 0 && i < ends[stage - 1];
                    if (route.Steps[i].Goes is { } goes) (isOver ? goes.Define : goes.Enter)(w, members[met++]);
                    else (isOver ? route.Steps[i].Define! : route.Steps[i].Run!)(w);
                }

                if (end < route.Steps.Count)
                {
                    var next = route.Steps[end].Goes!;
                    if (next.Range is { } range) CudaKernels.Go(w, range(w));
                    else CudaKernels.Follow(w, next.First!(w));
                    return;
                }

                if (counted.IndexOf(numbers[step]) is >= 0 and var number) CudaKernels.CountFor(w, number);
                var (values, words) = Made(w, growing[emit.Fact].Fact, [.. emit.Columns.Select(w.Evaluate)]);
                CudaKernels.Insert(w, growing.Keys.ToList().IndexOf(emit.Fact), values, words);
            }
        }

        (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words) Made(KernelWriter w, FactTable fact, IReadOnlyList<Value> values) => (
            [.. values.SelectMany(w.Parts), .. fact.Nesting > 0 ? [Nesting(w, fact, values)] : (Leaf[])[]], IsKeyed(fact) ? [] : [.. values.SelectMany(v => w.Words(v))]);

        // Rules that ask whether a set has a member compare words.
        bool IsKeyed(FactTable fact) =>
            layouts.Tables[fact.Name].Slots >= 0 && fact.Combine != Combining.Only && fact.Columns.Sum(c => WordCount(c.Type)) <= 2 && fact.Columns.All(c => IsExact(c.Type))
            && !repeat.Rules.Any(r => Nodes.All(r).Any(n => n is SetContains));

        // Whether values are the same exactly if what is stored of them is.
        bool IsExact(PlanType type) =>
            type is OptionalType optional ? optional.Of is RefType
            : layouts.Structure(type) is { } structure ? structure.Fields.All(f => IsExact(f.Type))
            : layouts.Leaves(type).All(k => k is not (Primitive.F32 or Primitive.F64));
    }
}
