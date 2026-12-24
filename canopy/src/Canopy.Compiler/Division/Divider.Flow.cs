using Canopy.Compiler.Cuda;
using Canopy.Compiler.Plan;
using Canopy.Compiler.WebGpu;
using AdvancePart = Canopy.Parallel.AdvancePart;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Task = Canopy.Compiler.Rules.Task;
using FlowTable = Canopy.Parallel.FlowTable;

namespace Canopy.Compiler.Division;

/// <summary>What finds the rows of a growing fact by the hash of some words.</summary>
/// <param name="Words">Gives the words of a row, whose columns are there already.</param>
sealed record FlowIndex(IReadOnlyList<int> Columns, int Heads, int Next, Func<KernelWriter, IReadOnlyList<Leaf>> Words);

/// <summary>A fact of a repeat that has no rounds.</summary>
/// <param name="Rows">Where it says at the end how many there are.</param>
/// <param name="Candidates">What rules found that wait for nothing, and what others found before.</param>
/// <param name="Known">Its columns.</param>
/// <param name="Held">The columns of the words that it is found by, and what else must be the same.</param>
/// <param name="Identity">How many of these words tell facts apart.</param>
/// <param name="Keys">Instead of them, all columns that are no more than what a rule gives, if what is stored tells facts apart. On CUDA they have no more than 64 bits together then.</param>
/// <param name="KeyColumns">How many of its columns tell facts apart.</param>
/// <param name="Ready">A column that says of which rows everything is written.</param>
/// <param name="Uses">What each new one is for: the rules that read it.</param>
sealed record FlowFact(
    TableLayout Layout, int Rows, (int Rows, IReadOnlyList<int> Columns) Candidates, IReadOnlyList<int> Known, IReadOnlyList<int> Held, int Identity, IReadOnlyList<int> Keys, int KeyColumns, int Ready, int Nesting,
    Func<KernelWriter, (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words)> Candidate, List<FlowIndex> Indexes, List<IReadOnlyList<FlowStage>> Uses);

/// <summary>
/// A part of a rule. Wherever a row meets several others, one part ends, and the next one is for each of them. So threads can share those.
/// </summary>
/// <param name="Body">Writes it. It is given the rows that were met before, of which the last is the one it is for. The first part has none.</param>
/// <param name="Next">The column that says which row is after the one it is for, or -1 if they are next to each other.</param>
sealed record FlowStage(Action<KernelWriter, IReadOnlyList<Leaf>> Body, int Next);

/// <summary>
/// Takes over the repeats that rules make at once, in one kernel or in a few for all rules together: the parts of their rules, and the tables
/// of their facts with all that finds rows in them.
/// </summary>
sealed partial class Divider
{
    /// <summary>Whether the facts being made are new rows themselves, and not places in lists of what is new.</summary>
    bool isAtOnce;

    /// <summary>The columns of the growing tables, which no command makes by itself then.</summary>
    void PlaceFlow(PlanDivision.Step step)
    {
        foreach (var number in step.Grows)
        {
            var fact = (FactTable)divided!.Declared[divided.Grown[number]];
            var growing = new Growing(fact) { Known = (Count(), [.. ColumnsFor(fact).SelectMany(c => c), .. fact.Nesting > 0 ? [Column()] : new int[0]]) };
            layouts.Tables.Add(fact.Name, Layout(growing, [.. SourcesOf(fact, growing.Known.Columns).Select(s => s.Columns)]));
            var (place, next) = (Repeating.MergedAt(number), 0);
            named[new(Parameter.MergeKnownRows, place, 0)] = growing.Known.Rows;
            for (var column = 0; column < fact.Columns.Count; column++)
                foreach (var leaf in Enumerable.Range(0, layouts.Storage(fact, column).Length)) named[new(Parameter.MergeKnown, place, Labels.PartOf(column, leaf))] = growing.Known.Columns[next++];
            if (fact.Nesting > 0) named[new(Parameter.MergeKnown, place, Unfolding.DepthPart)] = growing.Known.Columns[next];
        }
    }

    delegate IReadOnlyList<Leaf> Running(KernelWriter w, IReadOnlyList<PlanDivision.Does> tasks, IReadOnlyList<int> handed, IReadOnlyList<Leaf>? met);

    void AddFlow(PlanDivision.Step step, CommandKind kind, Running run)
    {
        var partition = step.Partition;
        var asksForMembers = step.Rules.Any(r => Nodes.All(r.Rule).Any(n => n is SetContains));
        List<int> counted = [.. step.Rules.Where(r => !r.IsHelper && step.Flows.Any(f => divided!.RuleOf(f.Read) == r.Rule)).Select(r => costsOf[r.Owner])];
        var all = new List<FlowFact>();
        puts.Clear();
        foreach (var number in step.Grows)
        {
            var fact = (FactTable)divided!.Declared[divided.Grown[number]];
            var layout = layouts.Tables[fact.Name];
            var place = Repeating.CandidatesAt(number);
            var candidates = ColumnsAt(partition, new(Parameter.ConcatTo, place, 0), fact);
            var sources = SourcesOf(fact, candidates);
            var identity = fact.Columns.Take(fact.Combine == Combining.Union ? fact.Columns.Count : fact.Keys).ToList();
            List<int> known = [.. layout.Columns.SelectMany(c => c)];
            var keys = IsKeyed(fact) ? known : [];
            var part = new FlowFact(
                layout, layout.Rows, (named[new(Parameter.ConcatTotal, place, 0)], candidates), [.. known, .. fact.Nesting > 0 ? [layout.Nesting] : (int[])[]], keys.Count > 0 ? [] : layout.Held, identity.Sum(c => WordCount(c.Type)), keys,
                identity.Sum(c => layouts.Storage(c.Type).Length), cuda is null ? -1 : Column(), fact.Nesting, w => Made(w, fact, [.. sources.Select(w.Read)]), [], []);

            // Rows are put into lists by their words as they come.
            foreach (var chain in step.Commands.Where(c => c.Do == CommandKind.Chain && c.At.Inside > 0))
            {
                List<PlanDivision.Does> tasks = [.. divided.Bodies[(partition, step.Arguments[chain.At].Single(a => a.Value.Is == Giving.Kernel).Value.Label)]];
                if (((Scan)tasks[0].Node).Table != fact.Name) continue;
                part.Indexes.Add(new(
                    [.. step.Arguments[chain.At].Where(a => a.As == Parameter.ChainWords).Select(a => named[NameOf(a)])], named[new(Parameter.ChainHeads, chain.At.Inside, 0)], named[new(Parameter.ChainNext, chain.At.Inside, 0)],
                    w => run(w, tasks, [], null)));
            }

            all.Add(part);
            puts[fact.Name] = (puts.Count, (w, values) => Made(w, fact, values));
        }

        foreach (var (rule, i) in step.Rules.Where(r => counted.Contains(costsOf[r.Owner])).Select((r, i) => (r, i))) countedAs[rule.Node] = i;

        var first = new List<(int Rows, IReadOnlyList<FlowStage> Stages)>();
        foreach (var use in step.Flows.GroupBy(f => (f.Of, f.Drive, divided!.RuleOf(f.Read))))
        {
            List<FlowStage> stages = [.. use.OrderBy(f => f.End).Select(StageOf)];
            if (use.Key.Of is { } of) all[step.Grows.ToList().IndexOf(of)].Uses.Add(stages);
            else first.Add((FrameOf(partition, use.First().Read).Rows, stages));
        }

        var tables = all.ConvertAll(TableOf);
        var made = counted.Select(r => rules[r].Rows);
        if (cuda is null)
        {
            var (columns, counts) = ((WgslKernels)card).AddAdvance(all, first, out var starts, out var uses, out var parts, out var recordWords);
            Command(kind, kernels, columns, counts, starts, uses, parts.Select(p => new AdvancePart(p.HasFacts, p.GoesOn, p.HasLists)).ToList(), recordWords, tables, made);
            kernels += parts.Count + 3;
            return;
        }

        var control = Column();
        var (reads, looked) = cuda.AddFlow(all, first, counted.Count, control, out var given, out var tasksOfAll, out var taskWords);
        Command(kind, kernels++, reads, looked, given, control, tasksOfAll, taskWords, tables, made);

        FlowStage StageOf(PlanDivision.FlowUse use)
        {
            List<PlanDivision.Does> tasks = [.. divided!.Bodies[(partition, use.Body)]];
            var before = tasks.Where(t => t.Do == Task.Enter).Select(t => GoesOf(partition, t.Node, t.Of, t.Number)).FirstOrDefault();
            return new((w, members) => run(w, tasks, [], members), before is { Range: null } ? before.Next : -1);
        }

        FlowTable TableOf(FlowFact f)
        {
            int[] Many(IEnumerable<int> list) => [.. list.Where(c => c >= 0)];
            var (layout, fact) = (f.Layout, (FactTable)f.Layout.Table);
            var places = IsAboutRow(fact) ? KeyRows(fact) : RowNumber;
            var held = cuda is null ? [] : f.Held;
            return new(
                f.Rows, f.Candidates.Rows, Many([.. f.Known, .. held, layout.Next, .. f.Indexes.SelectMany(i => i.Columns.Append(i.Next))]), f.Ready, cuda is null ? -1 : layout.Slots,
                Many(f.Keys.Count > 0 ? f.Keys : held.Take(f.Identity)), f.Keys.Count > 0, Many(f.Indexes.Select(i => i.Heads)), places, Many([layout.Index, layout.First]), layout.Count,
                fact.Combine == Combining.Only ? OnlyOne(fact) : null, fact.Nesting > 0 ? TooDeep(fact) : null);
        }

        // Rules that ask whether a set has a member compare words.
        bool IsKeyed(FactTable fact) => fact.Columns.All(c => IsExact(c.Type))
            && (cuda is null || (layouts.Tables[fact.Name].Slots >= 0 && fact.Combine != Combining.Only && fact.Columns.Sum(c => WordCount(c.Type)) <= 2 && !asksForMembers));

        (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words) Made(KernelWriter w, FactTable fact, IReadOnlyList<Value> values) => (
            [.. values.SelectMany(w.Parts), .. fact.Nesting > 0 ? [Nesting(w, fact, values)] : (Leaf[])[]], IsKeyed(fact) ? [] : [.. values.SelectMany(v => w.Words(v))]);

        // Whether values are the same exactly if what is stored of them is.
        bool IsExact(PlanType type) =>
            type is OptionalType optional ? optional.Of is RefType
            : layouts.Structure(type) is { } structure ? structure.Fields.All(f => IsExact(f.Type))
            : layouts.Leaves(type).All(k => k is not (Primitive.F32 or Primitive.F64));
    }

    /// <summary>Ends a part of a rule: says for which rows the next one is, or puts in a fact.</summary>
    void HandOn(KernelWriter w, Goes goes)
    {
        if (goes.Range is { } range && range(w) is var (start, count)) w.Go(start, count);
        else w.Follow(goes.First!(w));
    }

    readonly Dictionary<string, (int Number, Func<KernelWriter, IReadOnlyList<Value>, (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words)> Made)> puts = [];
    readonly Dictionary<int, int> countedAs = [];

    void PutIn(KernelWriter w, Emit emit, int number)
    {
        if (countedAs.TryGetValue(divided!.RuleNodeOf(number), out var rule)) w.CountFor(rule);
        var (fact, made) = puts[emit.Fact];
        var (values, words) = made(w, [.. emit.Columns.Select(w.Evaluate)]);
        w.Insert(fact, values, words);
    }
}
