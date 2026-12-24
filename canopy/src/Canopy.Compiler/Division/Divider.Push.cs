using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>What the kernels of repeats do whose facts spread, by the numbers that <see cref="SpreadDividing"/> gives them.</summary>
sealed partial class Divider
{
    /// <summary>One place where a rule reads a growing fact.</summary>
    /// <param name="Read">How it reads it, or null if it goes through the facts themselves.</param>
    sealed record Wait(string Fact, FactOf? Read);

    /// <summary>What each rule waits for, or null if a rule must know one growing fact to find out which other it needs.</summary>
    static Dictionary<Rule, IReadOnlyList<Wait>>? WaitsOf(Repeat repeat, Dictionary<string, Growing> growing)
    {
        var all = new Dictionary<Rule, IReadOnlyList<Wait>>();
        foreach (var step in repeat.Rules)
        {
            if (Reads(step.Output, growing)) return null;
            var (from, steps) = StepsOf(step.Rows, growing)!.Value;
            List<Wait> waits = from is Scan scan && growing.ContainsKey(scan.Table) ? [new(scan.Table, null)] : [];
            var open = OpenVariables(steps, growing);
            foreach (var read in Nodes.All(step.Rows).OfType<FactOf>().Where(f => growing.ContainsKey(f.Fact)).Distinct())
            {
                if (IsOpen(read.Row, open, growing)) return null;
                waits.Add(new(read.Fact, read));
            }

            all.Add(step, waits);
        }

        return all;
    }

    static bool IsOpen(object part, HashSet<int> open, Dictionary<string, Growing> growing) => Reads(part, growing) || VariablesOf([part]).Overlaps(open);

    /// <summary>The variables whose value depends on growing facts.</summary>
    static HashSet<int> OpenVariables(IReadOnlyList<Relation> steps, Dictionary<string, Growing> growing)
    {
        var open = new HashSet<int>();
        foreach (var part in steps)
        {
            if (part is Let let && IsOpen(let.Value, open, growing)) open.Add(let.Variable.Id);
            if (part is Present present && IsOpen(present.Optional, open, growing)) open.Add(present.Value.Id);
        }

        return open;
    }

    /// <summary>The facts of a repeat, by their names.</summary>
    Dictionary<string, Growing> GrowingIn(PlanDivision.Step step) => step.Grows.Select(number => new Growing((FactTable)divided.Declared[divided.Grown[number]])).ToDictionary(g => g.Fact.Name);

    /// <summary>The number of a fact of a repeat.</summary>
    int NumberOf(PlanDivision.Step step, string fact) => step.Grows.First(number => divided.Tables[divided.Grown[number]] == fact);

    /// <summary>Adds the commands of a repeat whose facts spread, and remembers what it leaves.</summary>
    void TakeSpreading(PlanDivision.Step step)
    {
        Take(step);
        var first = step.Grows[0];
        foreach (var (i, (owner, _, rule, _)) in step.Rules.Index())
            rules.Add((rule.Name, IsSolved ? -1 : named[Spread.CountOf(first, i)], RowNumber, divided.WaitsOf[owner].Any() ? named[Spread.RoundsOf(first)] : One));
        foreach (var fact in GrowingIn(step).Keys) layouts.Tables.Remove(fact);
        Leave(step);
    }

    /// <summary>Remembers the tables that a repeat leaves.</summary>
    void Leave(PlanDivision.Step step)
    {
        foreach (var made in step.Left)
        {
            var fact = (FactTable)divided.Declared[divided.Grown[made.Fact.Index]];
            produced[fact.Name] = [(NumberOf(step.Partition, made.Rows), [.. ColumnsOf(fact, part => NumberOf(step.Partition, made.First with { Part = part }))])];
            finished.Add(fact.Name);
        }
    }

    /// <summary>While facts spread, rules read them where they are.</summary>
    void PlaceSpreading(PlanDivision.Step step)
    {
        foreach (var number in step.Grows)
        {
            if (!named.TryGetValue(Spread.BitsOf(number), out var bits)) continue;
            var fact = (FactTable)divided.Declared[divided.Grown[number]];
            var columns = ColumnsFor(fact);
            if (named.TryGetValue(Spread.RowsAsFacts(number), out var rows)) columns = [[rows], .. columns.Skip(1)];
            layouts.Tables.Add(fact.Name, new(fact, KeyRows(fact), columns) { Bits = bits, Words = named.GetValueOrDefault(Spread.ValuesOf(number), -1) });
        }
    }

    /// <summary>Adds a kernel of such a repeat.</summary>
    /// <param name="body">The name of its body.</param>
    KernelReads AddSpread(PlanDivision.Step step, Command command, PlanDivision.Does task, Label body, int rows, IReadOnlyList<int> writes, bool isLink)
    {
        var (growing, first, isRead) = (GrowingIn(step), step.Grows[0], task.Node is FactOf or Scan);
        int Known(string fact) => named[Spread.BitsOf(NumberOf(step, fact))];
        int Column(Label name) => named.GetValueOrDefault(name, -1);
        int IndexOf(Rule rule) => step.Rules.Index().First(r => ReferenceEquals(r.Item.Rule, rule)).Index;
        Frame FrameFor(Rule rule)
        {
            var from = divided.SpreadsFrom[step.Rules[IndexOf(rule)].Owner];
            return divided.Parts[from] is Scan scan && growing.TryGetValue(scan.Table, out var fact) ? new(KeyRows(fact.Fact), new() { [scan.Row.Id] = new(scan.Row.Type, []) }) : FrameOf(step.Partition, from);
        }

        IReadOnlyList<(int Read, Wait Wait)> WaitsFor(Rule rule) => [.. divided.WaitsOf[step.Rules[IndexOf(rule)].Owner].Select(read => (read, WaitAt(read)))];
        Wait WaitAt(int read) => divided.Parts[read] is FactOf fact ? new(fact.Fact, fact) : new(((Scan)divided.Parts[read]).Table, null);

        KernelReads Compute(Action<KernelWriter> kernel) => isGpu ? card.Add(kernel, writes, rows) : cpu.Add(kernel, writes);
        KernelReads Counted(IReadOnlyList<(int Rows, Func<KernelWriter, Leaf> Flag)> parts)
        {
            var numbers = named[new(Parameter.CountNumbers, body.Of, 0)];
            var all = parts.Select((p, i) => (p.Rows, (Action<KernelWriter>)(w => w.CountRow(p.Flag(w), numbers, i)))).ToList();
            return isGpu ? card.AddCount(all, numbers, rows) : cpu.AddSweep(all, [numbers], isCount: true);
        }

        if (isRead)
        {
            var (rule, wait) = (divided.RuleOf(task.Of), WaitAt(task.Of));
            var frame = FrameFor(rule);
            if (isLink)
            {
                var (reads, counts) = card.AddLinks(LinkOf(rule, wait, frame, growing, (w, isKnown) => Walk(w, rule, isKnown ? wait : null, !isKnown))!);
                return new(reads, counts.With([frame.Rows]));
            }

            var (key, value) = (Column(Spread.KeyOf(task.Of)), Column(Spread.MarkedBy(task.Of)));
            switch (task.Number)
            {
                case Spread.Keys:
                    return Compute(w =>
                    {
                        w.Bind(frame.Variables);
                        var holds = Walk(w, rule, value >= 0 ? wait : null, onlyFinished: value < 0);
                        if (key >= 0) w.Store(key, w.If(holds, w.Evaluate(wait.Read!.Row).Only, w.Int(-1)));
                        if (value >= 0) w.Store(value, w.If(holds, w.Evaluate(((Emit)rule.Output).Columns[0]).Only, w.Int(-1)));
                    });
                case Spread.Waiting: return Counted([(rows, w => IsRow(w, w.Column(key)))]);
                default:
                    // What the body reads of its rows is laid out in the order in which they are visited.
                    var laid = LaidOut(rule);
                    var row = (Local)laid[0].Row;
                    return Compute(w =>
                    {
                        w.Bind(new Dictionary<int, Source> { [row.Id] = new(row.Type, [named[Spread.MembersOf(task.Of)]]) });
                        for (var i = 0; i < laid.Count; i++) w.Store(ColumnsLaid(task.Of, i, laid[i].Type), w.Evaluate(laid[i]));
                    });
            }
        }

        switch (task.Number)
        {
            // What is so from the start: what other rules found, and what these find without knowing anything.
            case Spread.Mark:
                var parts = growing.Values.SelectMany(f => produced[f.Fact.Name].Select(p =>
                    (p.Rows, (Action<KernelWriter>)(w =>
                    {
                        if (f.IsFlag) w.SetBit(w.Bool(true), Known(f.Fact.Name), w.Column(p.Columns[0]));
                        else w.SetWord(w.Bool(true), Known(f.Fact.Name), w.Column(p.Columns[0]), w.Words(w.Read(SourcesOf(f.Fact, p.Columns)[1]))[0]);
                    })))).ToList();
                foreach (var (_, node, rule, _) in step.Rules.Where(r => step.Commands.Any(c => c.At.At == Spread.PlaceOf(Spread.Starts, r.Node, 0))))
                {
                    var frame = FrameFor(rule);
                    parts.Add((frame.Rows, w =>
                    {
                        w.Bind(frame.Variables);
                        Mark(w, rule, null);
                    }));
                }

                return isGpu ? card.AddFirst(parts, Facts(), named[Spread.ChangedIn(first)], rows) : cpu.AddFirst(parts, Facts());

            case Spread.Push:
                var passed = step.Arguments[command.At].Count(a => a.As == Parameter.PushLinks && a.Value.Is == Giving.Kernel);
                return isGpu ? card.AddPush(Facts(), named[Spread.ChangedIn(first)], passed) : cpu.AddPush(Facts());

            case Spread.Counts:
                return Counted([.. step.Rules.Skip(IndexOf((Rule)task.Node)).Take(Spread.MostCounted).Select(r =>
                {
                    var frame = FrameFor(r.Rule);
                    return (frame.Rows, (Func<KernelWriter, Leaf>)(w =>
                    {
                        w.Bind(frame.Variables);
                        return Walk(w, r.Rule, null, false);
                    }));
                })]);

            default:
                // The place says which fact it is.
                var number = step.Grows.First(n => Spread.PlaceOf(Spread.Given, n, 0) == body.Of);
                var type = ((FactTable)divided.Declared[divided.Grown[number]]).Columns[1].Type;
                return Compute(w => w.Store(writes, w.FromWord(type, w.ColumnAt(named[Spread.ValuesOf(number)], w.Column(named[Spread.IndexOf(number)]), Primitive.U32))));
        }

        // The columns of its own row that a rule reads, as far as they are laid out.
        IReadOnlyList<ColumnOf> LaidOut(Rule rule) => [.. divided.LaidOut[step.Rules[IndexOf(rule)].Owner].Select(node => (ColumnOf)divided.Parts[node])];

        IReadOnlyList<int> ColumnsLaid(int read, int place, PlanType type) => [.. layouts.Storage(type).Select((_, leaf) => named[Spread.LaidOut(read, place, leaf)])];

        // The facts, with the rows that wait for each.
        IReadOnlyList<Spreading> Facts()
        {
            var uses = step.Rules.SelectMany(r => WaitsFor(r.Rule).Select(w => (r.Rule, w.Read, w.Wait))).ToLookup(w => w.Wait.Fact);
            return [.. step.Grows.Select(number =>
            {
                var fact = (FactTable)divided.Declared[divided.Grown[number]];
                var next = Column(Spread.NewOf(number, isLater: false));
                return new Spreading(
                    KeyRows(fact), named[Spread.BitsOf(number)], next < 0 ? [] : [next, named[Spread.NewOf(number, isLater: true)]], [.. uses[fact.Name].Select(u => Using(u.Rule, u.Read))],
                    Column(Spread.ValuesOf(number)), fact.Combine == Combining.Min);
            })];
        }

        // If a fact is all that rows wait for, what they mark is known already.
        Waiting Using(Rule rule, int read)
        {
            var (start, value, isOnly) = (Column(Spread.StartOf(read)), Column(Spread.MarkedBy(read)), WaitsFor(rule).Count == 1);
            if (value >= 0) return new(start, start < 0 ? value : named[Spread.MembersOf(read)], Known(((Emit)rule.Output).Fact), null, isOnly);
            var (frame, laid) = (FrameFor(rule), named.ContainsKey(Spread.HowManyWait(read)) ? LaidOut(rule) : []);
            return new(start, Column(Spread.MembersOf(read)), -1, w =>
            {
                for (var i = 0; i < laid.Count; i++) w.Suppose(laid[i], w.ReadAt(new(laid[i].Type, ColumnsLaid(read, i, laid[i].Type)), w.Member));
                w.Bind(frame.Variables);
                Mark(w, rule, null);
            }, isOnly);
        }

        // Whether a rule's row gives something. It may take what it waits for as known, or leave out all that is still open.
        Leaf Walk(KernelWriter w, Rule rule, Wait? known, bool onlyFinished)
        {
            var (from, steps) = StepsOf(rule.Rows, growing)!.Value;
            var open = OpenVariables(steps, growing);
            if (known?.Read is { } read) w.Suppose(read);
            var holds = from is Scan scan && growing.ContainsKey(scan.Table) && known is not { Read: null } && !onlyFinished ? w.Bit(Known(scan.Table), w.Here) : w.Bool(true);
            foreach (var part in steps)
            {
                switch (part)
                {
                    case Filter filter when !onlyFinished || !IsOpen(filter.Condition, open, growing):
                        holds = w.Op(BinaryKind.And, holds, w.Evaluate(filter.Condition).Only);
                        break;
                    case Let let when !onlyFinished || !open.Contains(let.Variable.Id): w.Define(let.Variable.Id, w.Evaluate(let.Value)); break;
                    case Present present when !onlyFinished || !open.Contains(present.Value.Id):
                        var optional = w.Evaluate(present.Optional);
                        holds = w.Op(BinaryKind.And, holds, optional.Leaves[0]);
                        w.Define(present.Value.Id, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
                        break;
                }
            }

            return holds;
        }

        void Mark(KernelWriter w, Rule rule, Wait? known)
        {
            var holds = Walk(w, rule, known, false);
            var emit = (Emit)rule.Output;
            if (growing[emit.Fact].IsFlag) w.SetBit(holds, Known(emit.Fact), w.Evaluate(emit.Columns[0]).Only);
            else w.SetWord(holds, Known(emit.Fact), w.Evaluate(emit.Columns[0]).Only, w.Words(w.Evaluate(emit.Columns[1]))[0]);
        }
    }

    // Facts that linked rows have together.

    /// <summary>The columns that say which group each row is in, for facts whose places are those of groups.</summary>
    readonly Dictionary<string, int> grouped = [];

    /// <summary>Adds a kernel of a repeat whose rules hand a fact on along the same links both ways. See <see cref="Rules.Uniting"/>.</summary>
    /// <param name="part">Which of the parts that earlier rules made it goes over, if it does that.</param>
    KernelReads AddUnited(PlanDivision.Step step, int what, int rows, IReadOnlyList<int> writes, IReadOnlyList<int> changes, int part)
    {
        var (number, fact) = (step.Grows[0], (FactTable)divided.Declared[divided.Grown[step.Grows[0]]]);
        KernelReads Compute(Action<KernelWriter> kernel) => isGpu ? card.Add(kernel, writes, rows) : cpu.Add(kernel, writes);
        switch (what)
        {
            case Unite.From or Unite.To:
                var there = step.Rules.Select(r => HandingOf(r.Rule, fact.Name)).OfType<Handing>().First();

                // A link that does not count has no ends.
                var type = new OptionalType((what == Unite.From ? there.From : there.To).Type);
                var end = there.Conditions.Aggregate((Expr)new Some(type, what == Unite.From ? there.From : there.To), (all, condition) => new Choose(type, condition, all, new None(type)));
                return Compute(w =>
                {
                    w.Bind(new Dictionary<int, Source> { [there.Link.Id] = new(there.Link.Type, []) });
                    w.Store(writes, w.Evaluate(end));
                });
            case Unite.Start:
                return Compute(w =>
                {
                    w.Store(writes[0], w.Int(0));
                    if (writes.Count > 1) w.Store(writes[1], Beginning(w, fact.Combine));
                });
            case Unite.Earlier:
                var (isThere, places) = ReducedOf(fact);
                var sources = SourcesOf(fact, produced[fact.Name][part].Columns);
                void Give(KernelWriter w) => Reduce(w, isThere, places, w.ColumnAt(grouped[fact.Name], w.Read(sources[0]).Only), [.. sources.Skip(1).Select(w.Read)]);
                return isGpu ? card.AddStage(Give, [], rows, changes, isShared: true) : cpu.Add(Give, changes, isUpdate: true);
            case Unite.HasAny: return Compute(w => w.Store(writes[0], w.ColumnAt(ReducedOf(fact).IsThere, w.Column(grouped[fact.Name]))));
            default: return Compute(w => w.Store(writes, Read(w, ReducedOf(fact).Values[0], w.ColumnAt(grouped[fact.Name], w.Column(named[Unite.IndexOf(number)])))));
        }
    }

    /// <summary>Adds the commands of such a repeat, and remembers what it leaves.</summary>
    void TakeUnited(PlanDivision.Step step)
    {
        Take(step);
        var fact = divided.Tables[divided.Grown[step.Grows[0]]];
        grouped.Remove(fact);
        foreach (var (_, _, rule, _) in step.Rules) rules.Add((rule.Name, -1, RowNumber, One));
        Leave(step);
    }

    /// <summary>What rules give goes to the places of groups while such a repeat is divided.</summary>
    void PlaceUnited(PlanDivision.Step step)
    {
        if (step.Grows is not [var number] || !named.TryGetValue(Unite.GroupOf(number), out var group)) return;
        grouped.Add(divided.Tables[divided.Grown[number]], group);
    }
}
