using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Expand = Canopy.Compiler.Plan.Expand;
using Task = Canopy.Compiler.Rules.Task;

namespace Canopy.Compiler.Division;

/// <summary>
/// Takes over what Canopy's own rules made of a step. Here the names of columns and row counts become numbers, and what bodies do is recorded.
/// </summary>
sealed partial class Divider
{
    readonly PlanDivision divided;

    /// <summary>The numbers of columns and of row counts that rules named.</summary>
    readonly Dictionary<Label, int> named = [];

    /// <summary>The facts that the sets come from which variables of a rule are.</summary>
    readonly Dictionary<int, string?> setsOf = [];

    /// <summary>What steps look for that rules put into buckets.</summary>
    readonly Dictionary<(int User, int Number), Side> bucketed = [];

    /// <summary>
    /// The number of something that rules name. What is said of a table is where the table is now, whoever made it. So rules read what C# makes
    /// by the names that a table has, and C# reads what rules make through the same layouts.
    /// </summary>
    int NumberOf(int partition, Label label) =>
        // A table that grows is where its repeat has it, and not yet what it becomes.
        label.As == Parameter.TableRows && layouts.Tables.TryGetValue(divided.Tables[label.Of], out var table) ? table.Rows
        : divided[partition, label] is { } other ? NumberOf(partition, other) : label.As switch
    {
        Parameter.One => One,
        Parameter.Never => never,
        Parameter.RowNumber => RowNumber,
        Parameter.TableRows => layouts.Tables[divided.Tables[label.Of]].Rows,
        Parameter.Total => named.TryGetValue(label, out var total) ? total : named[label] = Count(),
        Parameter.RuleRows => rules[costs[label.Of]].Rows,
        Parameter.RuleRounds => rules[costs[label.Of]].Rounds,
        Parameter.TableColumn => layouts.Tables[divided.Tables[label.Of]].Columns[(label.Part - 1) / 64][(label.Part - 1) % 64],
        Parameter.PartRows => PartOf(label).Rows,
        Parameter.PartColumn => PartOf(label).Columns[ColumnsOf(Fact(divided.Tables[label.Of / 1024]), part => part).ToList().IndexOf(label.Part)],
        _ => named[label],
    };

    /// <summary>What one of those that make a fact has made.</summary>
    (int Rows, IReadOnlyList<int> Columns) PartOf(Label label) => produced[divided.Tables[label.Of / 1024]][label.Of % 1024];

    /// <summary>The name of what a command makes.</summary>
    static Label NameOf(Argument argument) =>
        new(argument.As, argument.At.Inside > 0 ? argument.At.Inside : argument.At.At, argument.Field == 0 ? argument.Place : Labels.InRecord(argument.Item, argument.Field, argument.Place));

    /// <summary>The rows of a relation that are stored, or those of a table.</summary>
    /// <param name="number">The number of its node.</param>
    Frame FrameOf(int partition, int number) => divided!.Parts[number] switch
    {
        Unit => new(One, []),
        Scan scan => new(layouts.Tables[scan.Table].Rows, new() { [scan.Row.Id] = new(scan.Row.Type, []) }),
        _ => new(
            NumberOf(partition, new(Parameter.RelationRows, number, 0)),
            divided.Kept[number].Where(k => k.As == Located.Row || divided[partition, NameOf(number, k.Variable, 0)] is not null).ToDictionary(k => k.Variable.Id, k => new Source(
                k.Variable.Type, k.As == Located.Row ? [] : [.. layouts.Storage(k.Variable.Type).Select((_, leaf) => NumberOf(partition, NameOf(number, k.Variable, leaf)))], setsOf.GetValueOrDefault(k.Variable.Id),
                k.As == Located.Inverted))),
    };

    /// <summary>The name of a column of a variable of the rows of a relation.</summary>
    static Label NameOf(int relation, Local variable, int leaf) => new(Parameter.RelationColumn, relation, Labels.PartOf(variable.Id, leaf));

    /// <summary>What the places of a group have for its totals.</summary>
    (int IsThere, IReadOnlyList<Reduced> Values) PlacesOf(int group)
    {
        int Of(int place) => named[new(Parameter.ApplyWrites, Times.Of(group, 0), place)];
        return (Of(1), [.. divided.Totals[group].Select(t => new Reduced(t.Total.Combine, t.Total.Value.Type, Of(2 + t.Place)))]);
    }

    /// <summary>Where a solution finds what trees gave its rows, and these themselves.</summary>
    Dictionary<int, Source> HeldFor(int partition, int number) => divided.Held[(partition, number)].ToDictionary(k => k.Variable.Id, k => new Source(
        k.Variable.Type, k.At.As == Located.Row ? [] : [.. layouts.Storage(k.Variable.Type).Select((_, leaf) => NumberOf(partition, k.At.First with { Part = k.At.First.Part + leaf }))]));

    /// <summary>What a relation does with each row of its input.</summary>
    /// <param name="number">The number of its node.</param>
    /// <param name="isTurned">For a join: whether rows of its second side look for some of the first.</param>
    Step StepOf(int partition, Relation relation, int number, bool isTurned = false)
    {
        switch (relation)
        {
            case Members members: return new(GoOver(members));
            case Join join when isTurned: return new(Found(partition, number, join.LeftKeys, join.RightKeys, 1));
            case Join join: return new(Found(partition, number, join.RightKeys, join.LeftKeys));
            case Exists exists when divided.Sides[(number, 0)].IsSearched: return HasSome(Found(partition, number, exists.OtherKeys, exists.Keys));
            case Exists exists: return HasSome(SideOf(partition, number, 0, exists.OtherKeys), exists.Keys);
            case Fewer fewer: return HasFewer(fewer, Counted(0, fewer.KeysOfOne, fewer.OneKeys), Counted(1, fewer.KeysOfTwo, fewer.TwoKeys));
            default: return StepOf(relation);
        }

        Func<KernelWriter, Leaf> Counted(int side, Seq<Expr> keys, Seq<Expr> values)
        {
            if (!divided.Sides[(number, side)].IsSearched) return CountIn(SideOf(partition, number, side, keys), values);
            var found = Found(partition, number, keys, values, side);
            return w => found.Range!(w).Count;
        }
    }

    /// <summary>Goes over the rows that a step finds for some values.</summary>
    Goes Found(int partition, int number, Seq<Expr> keys, Seq<Expr> values, int side = 0)
    {
        var sought = divided.Sides[(number, side)];
        if (!sought.IsSearched) return Meets(SideOf(partition, number, side, keys), values);
        var scan = (Scan)divided.Parts[sought.From];
        var layout = layouts.Tables[scan.Table];
        return InOrder(layout, RouteOf(partition, sought), OrderOf((FactTable)layout.Table, scan.Row, keys), values);
    }

    Route RouteOf(int partition, PlanDivision.Sought sought) =>
        new(FrameOf(partition, sought.From), [.. sought.Steps.Select(s => StepOf(partition, (Relation)divided.Parts[s], s))], []);

    /// <summary>Rows that were put into buckets for a step.</summary>
    Side SideOf(int partition, int number, int side, Seq<Expr> keys)
    {
        // The rows are those of the step itself, but the columns may be of another one that looks for the same.
        if (bucketed.TryGetValue((number, side), out var known)) return known;
        var route = RouteOf(partition, divided.Sides[(number, side)]);
        var (maker, which) = divided.BucketsOf(number, side);
        var place = Times.Of(maker, 2 * which);
        if (named.TryGetValue(new(Parameter.ChainHeads, place, 0), out var heads))
            return bucketed[(number, side)] = new(
                route, [.. Enumerable.Range(1, keys.Sum(k => WordCount(k.Type))).Select(word => named[new(Parameter.ChainWords, place, word)])], heads, named[new(Parameter.ChainNext, place, 0)]);

        // On the CPU the buckets have the words of keys too, and are chosen when it runs.
        if (!isGpu) return bucketed[(number, side)] = new(route, [], -1, -1, named[new(Parameter.LookupStart, place + 1, 0)], named[new(Parameter.LookupMembers, place + 1, 0)]);
        return bucketed[(number, side)] = new(
            route, [.. Enumerable.Range(1, keys.Sum(k => WordCount(k.Type))).Select(word => named[new(Parameter.ApplyWrites, place, word)])], -1, -1,
            named[new(Parameter.GatherStart, place + 1, 0)], named[new(Parameter.GatherMembers, place + 1, 0)]);
    }

    /// <summary>Adds the commands of a rule, and says what they make of its fact.</summary>
    /// <returns>For a fact with places there are no columns, and the count is -1 if nobody counts.</returns>
    (int Rows, IReadOnlyList<int> Columns) Take(PlanDivision.Step step, Rule rule, FactTable fact)
    {
        setsOf.Clear();
        FindEnough(rule, fact);
        Add(step);
        enough.Clear();
        if (GoesToPlaces(fact)) return (step.Made.Count == 0 ? -1 : NumberOf(step.Partition, step.Made[0].Rows), []);
        var made = step.Made.Single();
        return (NumberOf(step.Partition, made.Rows), ColumnsAt(step.Partition, made.First, fact));
    }

    /// <summary>Adds the commands of a rule that writes bytes, and says how many there are and where.</summary>
    (int Bytes, int Output) TakeBytes(PlanDivision.Step step)
    {
        setsOf.Clear();
        Take(step);
        var place = step.Commands[^1].At.At;
        return isGpu
            ? (named[new(Parameter.WriteBytesSize, place, 0)], named[new(Parameter.WriteBytesOutput, place, 0)])
            : (named[new(Parameter.AlongResults, place, Labels.InRecord(0, 1, 0))], named[new(Parameter.AlongResults, place, Labels.InRecord(0, 3, 0))]);
    }

    /// <summary>What there is for each column of a fact, by <see cref="Labels.PartOf"/>.</summary>
    IEnumerable<int> ColumnsOf(FactTable fact, Func<int, int> of) => fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => of(Labels.PartOf(column, leaf))));

    /// <summary>Adds the commands of a solution, and remembers where its results are.</summary>
    void Take(PlanDivision.Step step, Solved solved)
    {
        Add(step);
        foreach (var result in step.Results)
        {
            int Of(int field, int place) => named[new(Parameter.AlongResults, result.At.At, Labels.InRecord(result.Number, field, place))];
            var made = solved.Results[result.Number];
            Keep(
                made, result.Goes, Of(1, 0), result.Goes == Landing.Bytes ? Of(3, 0) : RowNumber,
                result.Goes is Landing.Next or Landing.Every ? [.. ColumnsOf(Fact(((Emit)made.Output).Fact), part => Of(2, part))] : [], result.IsFinal);
        }
    }

    /// <summary>Adds the commands that rules made for a step.</summary>
    void Add(PlanDivision.Step step)
    {
        var partition = step.Partition;
        foreach (var table in step.Searched)
            if (layouts.Tables[table] is { First: < 0 } layout) Begin(layout, KeyRows((FactTable)layout.Table));

        // Everything gets its number first, because a kernel may be for several commands.
        foreach (var argument in step.Commands.SelectMany(c => step.Arguments[c.At]))
            if (argument.Value.Is is Giving.NewColumn or Giving.NewCount)
                named.Add(NameOf(argument), argument.Value.Is == Giving.NewCount ? Count() : Column(argument.Value.Stored switch { Stored.Wide => 'w', Stored.Text => 'b', _ => 'n' }));
        PlaceSpreading(step);
        PlaceUnited(step);
        isAtOnce = step.Flows.Count > 0;
        if (isAtOnce) PlaceFlow(step);
        foreach (var command in step.Commands.Where(c => c is { Do: CommandKind.Merge, At.Inside: 0 } && step.Arguments[c.At].Any(a => a.Value.Is == Giving.Grown))) PlaceGrown(step.Arguments[command.At].ToLookup(a => a.As));
        var storing = new Dictionary<Label, KernelReads>();
        var (all, one, loops) = (commands, rule, new Dictionary<int, List<MadeCommand>>());
        foreach (var (command, part) in step.Commands.SelectMany(PartsOf))
        {
            if (step.Rules.Count > 0) rule = command.Rule is { } of ? costsOf.GetValueOrDefault(of.Index, -1) : -1;
            if (step.Rules.Count > 0 && command.Rule is { } owner && step.Rules.First(r => r.Owner == owner.Index).Rule is var current && layouts.Tables.TryGetValue(((Emit)current.Output).Fact, out var at) && at.Table is FactTable made) FindEnough(current, made);
            // What finds rows is part of that.
            if (isAtOnce && command.Do == CommandKind.Chain && command.At.Inside > 0) continue;
            commands = command.At.Inside > 0 ? loops[command.At.At] : all;
            var (_, count, lists) = CommandTables.Forms[(int)command.Do];
            var arguments = new object?[count];
            foreach (var list in lists) arguments[(int)list % 32] = new List<int>();
            KernelReads reads = default;

            // What all kernels of a command read has to be known first.
            var kernelsOf = step.Arguments[command.At].Where(a => a.Value.Is == Giving.Kernel).ToDictionary(a => (a.As, a.Item, a.Field), a => Kernel(command, a.Value, part, ref reads));
            foreach (var argument in step.Arguments[command.At])
            {
                var (value, place) = (argument.Value, (int)argument.As % 32);
                switch (value.Is)
                {
                    case Giving.LastList: arguments[place] = new List<int>(); continue;
                    case Giving.List when argument.Field == 0: ListsOf(arguments, place).Add(new List<int>()); continue;
                    case Giving.Earlier when argument.As == Parameter.ConcatRows: ((List<int>)arguments[place]!).AddRange(produced[TableOf(argument).Name].Select(p => p.Rows)); continue;
                    case Giving.Earlier when argument.As is Parameter.TallyRows or Parameter.UpdateRows: arguments[place] = produced[TableOf(argument).Name][part].Rows; continue;
                    case Giving.Earlier: ListsOf(arguments, place).AddRange(produced[TableOf(argument).Name].Select(p => p.Columns)); continue;
                }

                object? given = value.Is switch
                {
                    Giving.Column or Giving.Count => NumberOf(partition, value.Label),
                    Giving.NewColumn or Giving.NewCount => named[NameOf(argument)],
                    Giving.Number => value.Number,
                    Giving.True => true,
                    Giving.False => false,
                    Giving.Null => null,
                    Giving.Kernel => kernelsOf[(argument.As, argument.Item, argument.Field)],
                    Giving.States => ValuesOf((Solved)divided.Bodies[(partition, new(Parameter.AlongKernel, command.At.At, 0))].Single().Node),
                    Giving.Rounds => (Parallel.Rounds)value.Number,
                    Giving.Combine => (Parallel.GrownCombine)value.Number,
                    Giving.Grown => GrownAs(value.Number),
                    Giving.TwoValues => OnlyOne(TableOf(argument)),
                    Giving.TooDeep => TooDeep(TableOf(argument)),
                    Giving.FormsLoop => FormsLoop(divided!.Tables[argument.Table!.Index]),
                    Giving.Record or Giving.List => new List<int>(),
                    Giving.ColumnsRead => reads.Columns,
                    Giving.CountsRead => reads.Counts,
                    _ => throw new NotSupportedException(value.Is.ToString()),
                };
                if (argument.Field > 0 || value.Is == Giving.Record) AddField((List<object[]>)(arguments[place] = arguments[place] as List<object[]> ?? []), argument, given!);
                else if (argument.Place > 0) (arguments[place] as List<int> ?? (List<int>)((List<IReadOnlyList<int>>)arguments[place]!)[^1]).Add((int)given!);
                else arguments[place] = given;
            }

            if (command.Do == CommandKind.Loop) commands.Add(new(CommandKind.Loop, rule, now, arguments[..2], loops[command.At.At] = []));
            else Command(command.Do, arguments);
        }

        (commands, rule) = (all, one);

        // Some commands are there once for each part of a fact that earlier rules have made.
        IEnumerable<(Command, int)> PartsOf(Command command) =>
            step.Arguments[command.At].FirstOrDefault(a => a.As is Parameter.TallyRows or Parameter.UpdateRows && a.Value.Is == Giving.Earlier) is { Table: not null } earlier
                ? produced[TableOf(earlier).Name].Select((_, i) => (command, i)) : [(command, 0)];

        FactTable TableOf(Argument argument) => (FactTable)divided!.Declared[argument.Table!.Index];

        // The fields of a record come one after another, and what is in a list after the list.
        static void AddField(List<object[]> records, Argument argument, object given)
        {
            if (argument.Field == 0) records.Add([]);
            else if (argument.Place > 0) ((List<int>)records[^1][^1]).Add((int)given);
            else records[^1] = [.. records[^1], given];
        }

        static List<IReadOnlyList<int>> ListsOf(object?[] arguments, int place)
        {
            if (arguments[place] is not List<IReadOnlyList<int>> lists) arguments[place] = lists = [];
            return lists;
        }

        int Kernel(Command command, Handed kernel, int part, ref KernelReads reads)
        {
            if ((KernelForm)kernel.Number == KernelForm.AtOnce) return AddFlow(step, command, Do, out reads);
            List<PlanDivision.Does> tasks = [.. divided!.Bodies[(partition, kernel.Label)]];
            List<int> handed = [.. divided.Handed[(partition, kernel.Label)].Select(l => NumberOf(partition, l))];
            IReadOnlyList<int> Writes(Command of) => [.. step.Arguments[of.At].Where(a => a.Value.Is == Giving.NewColumn && a.Place > 0).Select(a => named[NameOf(a)])];
            var writes = Writes(command);
            List<int> changes = [.. step.Arguments[command.At].Where(a => a.As is Parameter.ProduceChanges or Parameter.UpdateChanges).Select(a => NumberOf(partition, a.Value.Label))];
            var rows = step.Arguments[command.At].Where(a => a.Value.Is == Giving.Count).Select(a => NumberOf(partition, a.Value.Label)).FirstOrDefault(-1);
            if (rows < 0) rows = produced[TableOf(step.Arguments[command.At].First(a => a.Value.Is == Giving.Earlier)).Name][part].Rows;
            void Store(KernelWriter w) => w.StoreAt(writes, Do(w, tasks, handed), w.Current);
            var (columns, counts) = (KernelForm)kernel.Number switch
            {
                _ when tasks is [{ Do: Task.Solve }] => Climb(),
                _ when tasks is [{ Do: Task.Spread }] => AddSpread(step, command, tasks[0], kernel.Label, rows, writes, kernel.Number == (int)KernelForm.Link),
                _ when tasks is [{ Do: Task.Unite }] => AddUnited(step, tasks[0].Number, rows, writes, changes, part),
                _ when tasks is [{ Do: Task.Fold }] => AddFold(partition, divided!.Folds[(partition, now)], (Solved)tasks[0].Node, tasks[0].Number, rows, Stored(), Changes(Parameter.UpdateChanges)),
                KernelForm.Along or KernelForm.Measure => Along(kernel.Number == (int)KernelForm.Measure),
                KernelForm.Each when isGpu => card.Add(Store, writes, rows),
                KernelForm.Each => cpu.Add(Store, writes),
                KernelForm.Bytes => cpu.AddAlong([], _ => [], (w, _) =>
                {
                    Do(w, tasks, handed);
                    w.Write(0, ((WriteBytes)tasks[^1].Node).Pieces);
                }, [null], []),
                KernelForm.Pieces => card.Add(w =>
                {
                    Do(w, tasks, handed);
                    var pieces = PiecesOf(layouts, (WriteBytes)tasks[^1].Node);
                    for (var i = 0; i < pieces.Count; i++)
                    {
                        var leaves = LeavesOf(w, pieces[i]);
                        for (var j = 0; j < 4; j++) w.Store(writes[j], leaves[j], pieces.Count, i);
                    }
                }, writes, rows),
                KernelForm.Stage => card.AddStage(Store, writes, rows),
                KernelForm.Some when isGpu => card.AddStage(StoreSome, writes, rows),
                KernelForm.Some => cpu.Add(StoreSome, writes, isUpdate: true),
                KernelForm.Stream => cpu.AddStream(w => Do(w, tasks, handed), writes, changes),
                KernelForm.SharedChange when !isGpu => cpu.Add(w => Do(w, tasks, handed), changes, isUpdate: true),
                KernelForm.SharedChange => card.AddStage(w => Do(w, tasks, handed), [], rows, changes, isShared: true),
                KernelForm.Count when tasks.Count > 0 => CountInto((w, does) => Do(w, does, handed), tasks, rows, named[new(Parameter.CountNumbers, command.At.At, 0)]),
                KernelForm.Count => CountParts(partition, kernel.Label, named[new(Parameter.CountNumbers, kernel.Label.Of, 0)], rows, (w, does, given) => Do(w, does, given)),
                KernelForm.Chain when isGpu => card.AddChain(w => Do(w, tasks, handed), writes, Own(Parameter.ChainHeads), Own(Parameter.ChainNext)),
                KernelForm.Chain => cpu.Add(Store, writes),
                KernelForm.Compact => cuda!.AddCompact(w => Do(w, tasks, handed), writes, rows),
                KernelForm.Counting => Emplace(writes[0]),
                KernelForm.CountingAndStoring => EmplaceAtOnce(),
                KernelForm.Storing => storing[kernel.Label],
                _ => throw new NotSupportedException(((KernelForm)kernel.Number).ToString()),
            };
            reads = reads.Columns is null ? new(columns, counts) : new(reads.Columns.With(columns), reads.Counts.With(counts));
            var first = kernels;
            kernels += kernel.Number == (int)KernelForm.Fold ? card.KernelsInFold : kernel.Number == (int)KernelForm.CountingAndStoring ? 2 : 1;
            return first;

            // What says which rows have a result comes after the columns of all.
            IReadOnlyList<int> Stored() => [.. step.Arguments[command.At].Where(a => a.Value.Is == Giving.NewColumn).OrderBy(a => a.As == Parameter.FoldResults && a.Field == 4).Select(a => named[NameOf(a)])];

            IReadOnlyList<int> Changes(Parameter of) => [.. step.Arguments[command.At].Where(a => a.As == of && a.Place > 0).Select(a => NumberOf(partition, a.Value.Label))];

            KernelReads Climb()
            {
                var (_, tree, at, number) = tasks[0];
                return Solve((Relation)tree, at, number, command.Do, rows, writes, Changes(Parameter.UpdateChanges), command.Do == CommandKind.Count ? named[new(Parameter.CountNumbers, kernel.Label.Of, 0)] : -1);
            }

            KernelReads Along(bool isMeasure) => AddAlong(
                (Solved)tasks[0].Node, divided.GuardOf(tasks[0].Of),
                [.. step.Results.Select(r => (r.Goes, (IReadOnlyList<int>)[.. step.Arguments[command.At].Where(a => a.As == Parameter.AlongResults && a.Item == r.Number && a.Field == 2 && a.Place > 0).Select(a => named[NameOf(a)])]))],
                HeldFor(partition, tasks[0].Of), Changes(Parameter.AlongChanges), isMeasure);

            // The first kernel finds where the rows of each begin, and not only how many there are.
            KernelReads EmplaceAtOnce()
            {
                var (counting, stores) = card.AddEmplace(w => Do(w, tasks, handed), writes, Own(Parameter.EmplaceSizes), rows);
                return new(stores.Columns.With(counting.Columns), stores.Counts.With(counting.Counts));
            }

            int Own(Parameter parameter) => named[new(parameter, command.At.Inside > 0 ? command.At.Inside : command.At.At, 0)];

            void StoreSome(KernelWriter w)
            {
                w.Store(writes[^1], w.Int(-1));
                Store(w);
            }

            // Both kernels have the same body, and are made together.
            KernelReads Emplace(int sizes)
            {
                var other = step.Commands.First(c => step.Arguments[c.At].Any(a => a.Value.Is == Giving.Kernel && a.Value.Number == (int)KernelForm.Storing && a.Value.Label == kernel.Label));
                var (counting, stores) = card.AddEmplace(w => Do(w, tasks, handed), Writes(other), sizes, rows);
                storing.Add(kernel.Label, stores);
                return counting;
            }
        }

        // What a body does, and what it gives.
        IReadOnlyList<Leaf> Do(KernelWriter w, IReadOnlyList<PlanDivision.Does> tasks, IReadOnlyList<int> handed, IReadOnlyList<Leaf>? met = null)
        {
            // Finds the row that this one came from.
            var members = new Dictionary<int, Leaf>();
            var row = w.Current;
            foreach (var (over, number) in tasks.Where(t => t.Do is Task.Enter or Task.At).Select((t, i) => (t, i)).Reverse())
            {
                if (met is not null)
                {
                    members.Add(over.Of, met[number]);
                    continue;
                }

                var place = over.Number < 0 ? -1 - over.Number : over.Number;
                members.Add(over.Of, w.ColumnAt(NumberOf(partition, new(Parameter.ExpandRow, place, 0)), row));
                row = w.ColumnAt(NumberOf(partition, new(Parameter.ExpandOwner, place, 0)), row);
            }

            if (members.Count > 0 && met is null) w.Origin = row;
            var given = new List<Leaf>();
            foreach (var (task, node, of, number) in tasks)
                switch (task)
                {
                    case var _ when node is FactTable fact: GiveOfFact(w, partition, fact, of, task, number, given); break;
                    case Task.BindNew: BindNew(w, node, of); break;
                    case Task.HandOn: HandOn(w, GoesOf(partition, node, of, number)); break;
                    case Task.PutIn: PutIn(w, (Emit)node, of); break;
                    case Task.DefineMember: DefineMember(w, (Members)node); break;
                    case Task.RequireNew: w.Require(w.Op(BinaryKind.Less, w.ColumnAt(layouts.Tables[((Emit)node).Fact].Index, w.Evaluate(((Emit)node).Columns[0]).Only), w.Int(0))); break;
                    case Task.GiveWordsOfFact: given.AddRange(SourcesOf(FactOf(node), handed).SelectMany(s => w.Words(w.Read(s)))); break;
                    case Task.GiveDepth: given.Add(Nesting(w, FactOf(node), [.. SourcesOf(FactOf(node), handed).Select(w.Read)])); break;
                    case Task.GiveIsTooDeep: given.Add(w.Op(BinaryKind.Greater, w.Column(handed[0]), w.Int(FactOf(node).Nesting))); break;
                    case Task.GiveIsAtDepth: given.Add(w.Op(BinaryKind.Equal, w.Column(handed[0]), w.RowCount(handed[1]))); break;
                    case Task.GiveNextPlace: given.Add(w.Op(BinaryKind.Add, w.RowCount(handed[0]), w.Here)); break;
                    case Task.GiveFinalPlace: given.Add(w.If(IsRow(w, w.Column(handed[0])), w.ColumnAtOrNothing(handed[1], w.Column(handed[0])), w.Int(-1))); break;
                    case Task.GiveMembers:
                        var walked = GoesOf(partition, node, of, number);
                        var found = walked.Range is { } among ? among(w) is var (first, all) ? w.Over(first, all) : default : walked.Walk!(w);
                        walked.Enter(w, found);
                        given.AddRange([w.Current, found]);
                        break;
                    case Task.GiveInOrder: given.AddRange(FactInOrder(w, ((Emit)node).Fact)); break;
                    case Task.GiveReference: given.Add(ReferenceOf(w, partition, (Expr)node, of)); break;
                    case Task.Bind: w.Bind(FrameOf(partition, of).Variables); break;
                    case Task.Run: StepOf(partition, (Relation)node, of).Run!(w); break;
                    case Task.Define: StepOf(partition, (Relation)node, of).Define!(w); break;
                    case Task.GoOver:
                        var goes = GoesOf(partition, node, of, number);
                        goes.Enter(w, goes.Range is { } range ? range(w) is var (from, most) ? w.Over(from, most) : default : goes.Walk!(w));
                        break;
                    case Task.Enter: GoesOf(partition, node, of, number).Enter(w, members[of]); break;
                    case Task.At: GoesOf(partition, node, of, number).Define(w, members[of]); break;
                    case Task.StoreRange:
                        var ranged = GoesOf(partition, node, of, number).Range ?? throw new InvalidOperationException($"The rows of node {of} at step {now} for {target} are not next to each other (grown {string.Join(",", step.Grows)}, flows {step.Flows.Count}, tasks {string.Join(",", tasks.Select(t => $"{t.Do}:{t.Of}"))}): {node}");
                        var (start, count) = ranged(w);
                        given.AddRange([start, count]);
                        break;
                    case Task.GiveFact: given.AddRange(((Emit)node).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))); break;
                    case Task.GiveVariable:
                        var variable = w.Evaluate((Local)node);
                        setsOf[((Local)node).Id] = variable.Set;
                        given.AddRange(w.Parts(variable));
                        break;
                    case Task.GiveBytes: break;
                    case Task.GiveValue: given.AddRange(w.Parts(w.Evaluate((Expr)node))); break;
                    case Task.GiveWords:
                        given.AddRange(node switch
                        {
                            Group group => WordsOf(w, group.KeyValues),
                            Total best => w.Words(w.Evaluate(best.Value)),
                            Number numbered => WordsIn(w, numbered.Order),
                            WriteBytes write => WordsIn(w, write.Order),
                            _ => WordsIn(w, ((RunningTotal)node).Order),
                        });
                        break;
                    case Task.GiveAmount when node is RunningTotal running: given.Add(w.Evaluate(running.Amount).Only); break;
                    case Task.GiveAmount:
                        var (total, amount) = ((Total)node, w.Evaluate(((Total)node).Value).Only);
                        given.Add(w.As(Primitive.I64, total.Combine == Combining.All ? w.Not(amount) : amount));
                        break;
                    case Task.GiveToPlace when node is Emit emit:
                        var (isThere, values) = ReducedOf(Fact(emit.Fact));
                        var about = w.Evaluate(emit.Columns[0]).Only;
                        Reduce(w, isThere, values, grouped.TryGetValue(emit.Fact, out var groups) ? w.ColumnAt(groups, about) : about, [.. emit.Columns.Skip(1).Select(w.Evaluate)]);
                        break;
                    case Task.GiveToPlace:
                        var (hasAny, totals) = PlacesOf(of);
                        Reduce(w, hasAny, totals, w.Evaluate(((Group)node).KeyValues[0]).Only, [.. divided.Totals[of].Select(t => w.Evaluate(t.Total.Value))]);
                        break;
                    case Task.GiveStart: given.AddRange([w.Int(0), .. PlacesOf(of).Values.Select(p => Beginning(w, p.Combine))]); break;
                    case Task.GiveTotals:
                        var place = w.Column(named[new(Parameter.KeepIndex, Times.Of(of, Arranging.KeptBy), 0)]);
                        given.AddRange(PlacesOf(of).Values.SelectMany(p => w.Parts(Read(w, p, place))));
                        break;
                    case Task.GiveIsNegative: given.Add(IsNegative(w, (Expr)node, of, number)); break;
                    case Task.GiveWordsOfKeys: given.AddRange(WordsOf(w, KeysOf(node, number))); break;
                    case Task.GiveKeys:
                        var keys = KeysOf(node, number);
                        var side = SideOf(partition, of, number, keys);
                        if (!isGpu) cpu.Indexes.Add(side.Start);
                        var words = WordsOf(w, keys);
                        given.AddRange([.. words, !isGpu ? w.Int(0) : w.Bucket(words, w.RowCount(side.Route.From.Rows))]);
                        break;
                    default: throw new NotSupportedException(task.ToString());
                }

            return given;
        }

        FactTable FactOf(object output) => (FactTable)layouts.Tables[((Emit)output).Fact].Table;

        static Seq<Expr> KeysOf(object node, int side) =>
            node switch { Join join => side == 0 ? join.RightKeys : join.LeftKeys, Exists exists => exists.OtherKeys, _ => side == 0 ? ((Fewer)node).KeysOfOne : ((Fewer)node).KeysOfTwo };

        static IEnumerable<Leaf> WordsIn(KernelWriter w, Seq<SortKey> order) => order.SelectMany(k => w.Words(w.Evaluate(k.Value), k.Descending));
    }

    Goes GoesOf(int partition, object node, int of, int number) => node is FactOf read ? RowsFor(partition, read, of) : StepOf(partition, (Relation)node, of, isTurned: number < 0).Goes!;

    KernelReads CountInto(Func<KernelWriter, IReadOnlyList<PlanDivision.Does>, IReadOnlyList<Leaf>> body, IReadOnlyList<PlanDivision.Does> tasks, int rows, int numbers)
    {
        IReadOnlyList<(int, Action<KernelWriter>)> parts = [(rows, w => w.CountRow(body(w, tasks)[0], numbers, 0))];
        return isGpu ? card.AddCount(parts, numbers, rows) : cpu.AddSweep(parts, [numbers], isCount: true);
    }

    /// <summary>What a body gives that finishes a table.</summary>
    /// <param name="table">The number of the table.</param>
    void GiveOfFact(KernelWriter w, int partition, FactTable fact, int table, Task task, int number, List<Leaf> given)
    {
        int At(Parameter parameter, int command, int part) => named[new(parameter, Completing.PlaceOf(table, command), part)];
        Leaf Column(Parameter parameter, int command, int part) => w.Column(At(parameter, command, part));
        var sources = task is Task.GiveWords or Task.GiveDepth or Task.CountDeep or Task.GiveLists
            ? SourcesOf(fact, produced[fact.Name].Count == 1 ? produced[fact.Name][0].Columns : [.. ColumnsOf(fact, part => At(Parameter.ConcatTo, Completing.Joined, part))]) : [];
        switch (task)
        {
            case Task.GiveStart: given.AddRange([w.Int(0), .. fact.HasValue ? new[] { Beginning(w, fact.Combine) } : []]); break;

            case Task.GiveToPlace:
                var (isThere, places) = ReducedOf(fact);
                var made = SourcesOf(fact, produced[fact.Name][number].Columns);
                Reduce(w, isThere, places, w.Read(made[0]).Only, [.. made.Skip(1).Select(w.Read)]);
                break;

            case Task.GiveTotals: given.AddRange(w.Parts(Read(w, ReducedOf(fact).Values[0], Column(Parameter.KeepIndex, Completing.Kept, 0)))); break;

            case Task.GiveWords:
                var isByRow = uses.Of(fact.Name).Way == FinishingWay.ByRow;
                given.AddRange((isByRow && !isGpu ? sources.Skip(fact.Keys) : fact.Combine == Combining.Sum ? sources.Take(fact.Keys) : sources).SelectMany(s => w.Words(w.Read(s))));
                break;

            case Task.GiveDepth: given.Add(Nesting(w, fact, [.. sources.Select(w.Read)])); break;
            case Task.CountDeep: given.Add(w.Op(BinaryKind.Greater, Column(Parameter.ApplyWrites, Completing.Deepened, 1), w.Int(fact.Nesting))); break;

            case Task.GiveSizes:
                var sets = At(Parameter.DivideStart, Completing.DividedSets, 0);
                var size = w.Op(BinaryKind.Subtract, w.Column(sets, after: 1), w.Column(sets));
                var isUnknown = w.Op(BinaryKind.Greater, size, w.Int(fact.Limit));
                var left = w.If(isUnknown, w.Int(0), size);
                given.AddRange([isUnknown, left, w.As(Primitive.I64, left)]);
                break;

            case Task.GiveLists:
                var start = At(Parameter.DivideStart, Completing.DividedSets, 0);
                var begin = w.Column(start);
                given.Add(w.ColumnAt(sources[0].Columns[0], w.ColumnAt(At(Parameter.PickRow, Completing.Picked, 0), begin)));
                if (fact.Limit == 0)
                    given.AddRange([begin, w.Op(BinaryKind.Subtract, w.Column(start, after: 1), begin)]);
                else
                    given.AddRange(
                    [
                        w.As(Primitive.I32, w.Column(At(Parameter.RunningTotalBefore, Completing.BeforeSets, 0), Primitive.I64)),
                        w.If(w.Column(At(Parameter.ApplyWrites, Completing.Sized, 1), Primitive.Bool), w.Int(-1), Column(Parameter.ApplyWrites, Completing.Sized, 2)),
                    ]);
                break;

            case Task.GiveInOrder:
                var place = Column(Parameter.MergeIndex, Completing.MergedAll, 0);
                w.Require(IsRow(w, place));
                foreach (var part in ColumnsOf(fact, part => part)) given.Add(w.ColumnAt(At(Parameter.MergeKnown, Completing.MergedAll, part), place, recorder.StoredAs(At(Parameter.MergeKnown, Completing.MergedAll, part))));
                break;

            default: throw new NotSupportedException(task.ToString());
        }
    }

    /// <summary>Finishes the facts that nothing makes after a step, and says where their tables are.</summary>
    void FinishAll(int partition)
    {
        List<(FactTable Fact, int Number, Finishing How)> all = [.. divided.Finished[(partition, now)]];

        // Rows in their final places may refer to each other, so all of those tables come first.
        foreach (var (fact, number, _) in all.Where(f => f.How.Way == FinishingWay.AsItIs)) Place(fact, number);
        if (divided.After(partition, now) is { } made) Add(made);
        foreach (var (fact, number, _) in all) Place(fact, number);

        void Place(FactTable fact, int number)
        {
            int Of(Parameter parameter, int part = 0) => divided[partition, new(parameter, number, part)] is { } name && (name.As == Parameter.PartColumn || name.As == Parameter.PartRows || named.ContainsKey(name) || name.As == Parameter.Never) ? NumberOf(partition, name) : -1;
            var isDirect = uses.Of(fact.Name).Way == FinishingWay.InPlace;
            List<int> columns = isDirect ? [.. ColumnsFor(fact).SelectMany(c => c)] : [.. ColumnsOf(fact, part => Of(Parameter.TableColumn, part))];
            var next = 0;
            var (isThere, places) = isDirect ? ReducedOf(fact) : (-1, []);
            layouts.Tables[fact.Name] = new(fact, Of(Parameter.TableRows), [.. fact.Columns.Select((_, i) => (IReadOnlyList<int>)[.. layouts.Storage(fact, i).Select(_ => columns[next++])])])
            {
                Direct = isDirect ? new(isThere, [.. places.SelectMany(p => p.Columns)], IsWord: fact.Combine != Combining.Only) : null,
                Index = Of(Parameter.TableIndex), First = Of(Parameter.TableFirst), Count = Of(Parameter.TableCount), Nesting = nestings.TryGetValue(fact.Name, out var depths) ? depths : Of(Parameter.TableNesting),
                UnknownRows = Math.Max(0, Of(Parameter.TableUnknownRows)),
                Unknown = fact.Limit > 0 ? [.. fact.Columns.Take(fact.Keys).SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => Of(Parameter.TableUnknown, Labels.PartOf(column, leaf))))] : [],
            };
        }
    }
}
