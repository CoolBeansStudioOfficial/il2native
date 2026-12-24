using Canopy.Compiler.Cuda;
using Canopy.Compiler.Plan;
using Canopy.Compiler.WebGpu;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Task = Canopy.Compiler.Rules.Task;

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
/// <param name="Better">How its value improves, or null if it stays what it is at first.</param>
/// <param name="Uses">What each new one is for: the rules that read it.</param>
sealed record FlowFact(
    TableLayout Layout, int Rows, (int Rows, IReadOnlyList<int> Columns) Candidates, IReadOnlyList<int> Known, IReadOnlyList<int> Held, int Identity, IReadOnlyList<int> Keys, int KeyColumns, int Ready, int Nesting, FlowBetter? Better,
    Func<KernelWriter, (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words)> Candidate, List<FlowIndex> Indexes, List<IReadOnlyList<FlowStage>> Uses);

/// <summary>How a value improves: a number that one of the card's operations keeps the best of.</summary>
/// <param name="Type">What the number is in the kernel.</param>
/// <param name="Pending">A column that says which rows are in the list, or -1 if no rule reads the fact.</param>
/// <param name="List">Rows that are new or have a better value.</param>
sealed record FlowBetter(bool IsLeast, string Type, int Pending, int List);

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
    /// <summary>What the command has to know if the repeat is a closure.</summary>
    IReadOnlyList<int> closing = [];

    /// <summary>Whether the facts being made are new rows themselves, and not places in lists of what is new.</summary>
    bool isAtOnce;

    /// <summary>Says where the growing tables are that one command makes.</summary>
    void PlaceFlow(PlanDivision.Step step)
    {
        var command = step.Commands.First(c => c.Do is CommandKind.Flow or CommandKind.Advance);
        foreach (var (number, item) in step.Grows.Select((g, i) => (g, i)))
        {
            var fact = (FactTable)divided!.Declared[divided.Grown[number]];
            var given = step.Arguments[command.At].Where(a => a.As == CommandTables.Of(command.Do, 7) && a.Item == item && a.Field > 0).ToLookup(a => a.Field);
            int Of(int field, int place = 0) => given[field].SingleOrDefault(a => a.Place == place) is { Value.Is: Giving.NewColumn or Giving.NewCount } made ? named[NameOf(made)] : -1;
            List<int> Among(int from, int to) => [.. given[FlowTables.Columns].Where(a => a.Place > from && a.Place < to).Select(a => named[NameOf(a)])];
            var isSet = fact.Combine == Combining.Union;

            // Words that are never compared have no columns.
            IReadOnlyList<int> WordsHeld() =>
            [
                .. fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).SelectMany((kind, leaf) =>
                    Enumerable.Range(0, kind == 'w' ? 2 : 1).Select(word => Of(FlowTables.Columns, FlowTables.WordPlace(column, leaf, word))))),
            ];
            var columns = SourcesOf(fact, Among(0, FlowTables.DepthAt)).ConvertAll(s => s.Columns);
            layouts.Tables.Add(fact.Name, new(fact, Of(FlowTables.Rows), columns)
            {
                Grown = GrownAs(number),
                Index = isSet ? -1 : Of(FlowTables.Firsts, 1),
                First = isSet ? Of(FlowTables.Firsts, 1) : -1,
                Count = Of(FlowTables.Sizes),
                Owners = columns[0][0],
                Next = Of(FlowTables.Columns, FlowTables.NextAt),
                Slots = Of(FlowTables.Slots),
                Held = given[FlowTables.IsKeyed].Single().Value.Is == Giving.True ? [] : WordsHeld(),
                Nesting = Of(FlowTables.Columns, FlowTables.DepthAt),
            });
        }
    }

    delegate IReadOnlyList<Leaf> Running(KernelWriter w, IReadOnlyList<PlanDivision.Does> tasks, IReadOnlyList<int> handed, IReadOnlyList<Leaf>? met);

    /// <summary>Records all parts of rules, and gives the number of the first kernel.</summary>
    int AddFlow(PlanDivision.Step step, Command command, Running run, out KernelReads reads)
    {
        var partition = step.Partition;
        var given = step.Arguments[command.At].ToLookup(a => (a.As, a.Item, a.Field));
        var tables = CommandTables.Of(command.Do, 7);
        List<int> counted = [.. step.Rules.Where(r => !r.IsHelper && step.Flows.Any(f => divided!.RuleOf(f.Read) == r.Rule)).Select(r => costsOf[r.Owner])];
        var all = new List<FlowFact>();
        puts.Clear();
        foreach (var (number, item) in step.Grows.Select((g, i) => (g, i)))
        {
            var fact = (FactTable)divided!.Declared[divided.Grown[number]];
            var layout = layouts.Tables[fact.Name];
            var isKeyed = given[(tables, item, FlowTables.IsKeyed)].Single().Value.Is == Giving.True;
            var place = Repeating.CandidatesAt(number);
            var candidates = ColumnsAt(partition, new(Parameter.ConcatTo, place, 0), fact);
            var sources = SourcesOf(fact, candidates);
            var identity = fact.Columns.Take(fact.Combine == Combining.Union ? fact.Columns.Count : fact.Keys).ToList();
            List<int> known = [.. layout.Columns.SelectMany(c => c)];
            var keys = isKeyed ? known : [];
            var words = identity.Sum(c => WordCount(c.Type));
            var better = cuda is null || NumberOf(fact) is not { } type ? null : new FlowBetter(fact.Combine == Combining.Min, type, ColumnOf(FlowTables.Pending), ColumnOf(FlowTables.List));
            var held = isKeyed ? [] : better is not null ? layout.Held.Take(words).ToList() : cuda is null ? Enumerable.Repeat(-1, fact.Columns.Sum(c => WordCount(c.Type))).ToList() : layout.Held;
            var part = new FlowFact(
                layout, layout.Rows, (named[new(Parameter.ConcatTotal, place, 0)], candidates), [.. known, .. fact.Nesting > 0 ? [layout.Nesting] : (int[])[]], held, words, keys,
                identity.Sum(c => layouts.Storage(c.Type).Length), cuda is null ? -1 : named[NameOf(given[(tables, item, FlowTables.Ready)].Single())], fact.Nesting, better, w => Made(w, fact, isKeyed, [.. sources.Select(w.Read)]), [], []);
            int ColumnOf(int field) => given[(tables, item, field)].Single() is { Value.Is: Giving.NewColumn } made ? named[NameOf(made)] : -1;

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
            puts[fact.Name] = (puts.Count, (w, values) => Made(w, fact, isKeyed, values));
        }

        foreach (var (rule, i) in step.Rules.Where(r => counted.Contains(costsOf[r.Owner])).Select((r, i) => (r, i))) countedAs[rule.Node] = i;

        var first = new List<(int Rows, IReadOnlyList<FlowStage> Stages)>();
        foreach (var use in step.Flows.OrderBy(f => f.Read).GroupBy(f => (f.Of, f.Drive, divided!.RuleOf(f.Read))))
        {
            List<FlowStage> stages = [.. use.OrderBy(f => f.End).Select(StageOf)];
            if (use.Key.Of is { } of) all[step.Grows.ToList().IndexOf(of)].Uses.Add(stages);
            else first.Add((FrameOf(partition, use.First().Read).Rows, stages));
        }

        if (cuda is not null) closing = Closing(step, all);

        // What rules say of the tasks and the records must be what the kernels were written with.
        int Said(int parameter) => given[(CommandTables.Of(command.Do, parameter), 0, 0)].Single().Value.Number;
        if (cuda is null)
        {
            var (columns, counts) = ((WgslKernels)card).AddAdvance(all, first, out _, out _, out var parts, out var recordWords);
            if (recordWords != Said(6)) throw new InvalidOperationException($"A record has {recordWords} words, and not {Said(6)}.");
            reads = new(columns, counts);
            return (kernels += parts.Count + 3) - parts.Count - 3;
        }

        reads = cuda.AddFlow(all, first, counted.Count, named[NameOf(given[(Parameter.FlowControl, 0, 0)].Single())], out _, out var tasksOfAll, out var taskWords);
        if (tasksOfAll != Said(5) || taskWords != Said(6)) throw new InvalidOperationException($"There are {tasksOfAll} tasks of {taskWords} words, and not {Said(5)} of {Said(6)}.");
        return kernels++;

        FlowStage StageOf(PlanDivision.FlowUse use)
        {
            List<PlanDivision.Does> tasks = [.. divided!.Bodies[(partition, use.Body)]];
            var before = tasks.Where(t => t.Do == Task.Enter).Select(t => GoesOf(partition, t.Node, t.Of, t.Number)).FirstOrDefault();
            return new((w, members) => run(w, tasks, [], members), before is { Range: null } ? before.Next : -1);
        }

        (IReadOnlyList<Leaf> Values, IReadOnlyList<Leaf> Words) Made(KernelWriter w, FactTable fact, bool isKeyed, IReadOnlyList<Value> values) => (
            [.. values.SelectMany(w.Parts), .. fact.Nesting > 0 ? [Nesting(w, fact, values)] : (Leaf[])[]], isKeyed ? [] : [.. values.Take(cuda is null || NumberOf(fact) is null ? values.Count : fact.Keys).SelectMany(v => w.Words(v))]);
    }

    /// <summary>What a value that improves is in a kernel, if <see cref="Flowing.Improves"/> says that a card can keep the best of two in one step.</summary>
    string? NumberOf(FactTable fact)
    {
        if (fact.Combine is not (Combining.Min or Combining.Max) || !fact.HasValue) return null;
        return fact.Columns[fact.Keys].Type is RefType or OptionalType { Of: RefType } ? "int"
            : layouts.Leaves(fact.Columns[fact.Keys].Type)[0] switch { Primitive.I32 => "int", Primitive.U32 => "uint", Primitive.I64 => "long", _ => "ulong" };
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
