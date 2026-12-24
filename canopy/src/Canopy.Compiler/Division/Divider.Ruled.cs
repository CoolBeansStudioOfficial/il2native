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
    readonly PlanDivision? divided;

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
    int NumberOf(int partition, Label label) => divided![partition, label] is { } other ? NumberOf(partition, other) : label.As switch
    {
        Parameter.One => One,
        Parameter.Never => never,
        Parameter.RowNumber => RowNumber,
        Parameter.TableRows => layouts.Tables[divided.Tables[label.Of]].Rows,
        Parameter.TableColumn => layouts.Tables[divided.Tables[label.Of]].Columns[(label.Part - 1) / 64][(label.Part - 1) % 64],
        Parameter.PlaceIsThere => reduced[divided.Tables[label.Of]].IsThere,
        Parameter.PlaceValue => reduced[divided.Tables[label.Of]].Values[0].Columns[label.Part - 1],
        _ => named[label],
    };

    /// <summary>The name of what a command makes.</summary>
    static Label NameOf(Argument argument) => new(argument.As, argument.At.Inside > 0 ? argument.At.Inside : argument.At.At, argument.Place);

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
        return (Of(1), [.. divided!.Totals[group].Select(t => new Reduced(t.Total.Combine, t.Total.Value.Type, Of(2 + t.Place)))]);
    }

    /// <summary>What a relation does with each row of its input.</summary>
    /// <param name="number">The number of its node.</param>
    Step StepOf(int partition, Relation relation, int number)
    {
        switch (relation)
        {
            case Members members: return new(GoOver(members));
            case Join join: return new(Found(partition, number, join.RightKeys, join.LeftKeys));
            case Exists exists when divided!.Sides[(number, 0)].IsSearched: return HasSome(Found(partition, number, exists.OtherKeys, exists.Keys));
            case Exists exists: return HasSome(SideOf(partition, number, 0, exists.OtherKeys), exists.Keys);
            case Fewer fewer: return HasFewer(fewer, Counted(0, fewer.KeysOfOne, fewer.OneKeys), Counted(1, fewer.KeysOfTwo, fewer.TwoKeys));
            default: return StepOf(relation);
        }

        Func<KernelWriter, Leaf> Counted(int side, Seq<Expr> keys, Seq<Expr> values)
        {
            if (!divided!.Sides[(number, side)].IsSearched) return CountIn(SideOf(partition, number, side, keys), values);
            var found = Found(partition, number, keys, values, side);
            return w => found.Range!(w).Count;
        }
    }

    /// <summary>Goes over the rows that a step finds for some values.</summary>
    Goes Found(int partition, int number, Seq<Expr> keys, Seq<Expr> values, int side = 0)
    {
        var sought = divided!.Sides[(number, side)];
        if (!sought.IsSearched) return Meets(SideOf(partition, number, side, keys), values);
        var scan = (Scan)divided.Parts[sought.From];
        var layout = layouts.Tables[scan.Table];
        return InOrder(layout, RouteOf(partition, sought), OrderOf((FactTable)layout.Table, scan.Row, keys), values);
    }

    Route RouteOf(int partition, PlanDivision.Sought sought) =>
        new(FrameOf(partition, sought.From), [.. sought.Steps.Select(s => StepOf(partition, (Relation)divided!.Parts[s], s))], []);

    /// <summary>Rows that were put into buckets for a step.</summary>
    Side SideOf(int partition, int number, int side, Seq<Expr> keys)
    {
        // The rows are those of the step itself, but the columns may be of another one that looks for the same.
        if (bucketed.TryGetValue((number, side), out var known)) return known;
        var route = RouteOf(partition, divided!.Sides[(number, side)]);
        var (maker, which) = divided.BucketsOf(number, side);
        var place = Times.Of(maker, 2 * which);
        return bucketed[(number, side)] = new(
            route, [.. Enumerable.Range(1, keys.Sum(k => WordCount(k.Type))).Select(word => named[new(Parameter.ApplyWrites, place, word)])], -1, -1,
            named[new(Parameter.GatherStart, place + 1, 0)], named[new(Parameter.GatherMembers, place + 1, 0)]);
    }

    /// <summary>Adds the commands of a rule, and says what they make of its fact.</summary>
    /// <returns>For a fact with places there are no columns, and the count is -1 if nobody counts.</returns>
    (int Rows, IReadOnlyList<int> Columns) Take(PlanDivision.Step step, Rule rule, FactTable fact)
    {
        var partition = step.Partition;
        setsOf.Clear();
        if (GoesToPlaces(fact)) ReducedOf(fact);
        FindEnough(rule, fact);
        foreach (var table in step.Searched)
            if (layouts.Tables[table] is { First: < 0 } layout) Begin(layout, KeyRows((FactTable)layout.Table));

        // Everything gets its number first, because a kernel may be for several commands.
        foreach (var argument in step.Commands.SelectMany(c => step.Arguments[c.At]))
            if (argument.Value.Is is Giving.NewColumn or Giving.NewCount)
                named.Add(NameOf(argument), argument.Value.Is == Giving.NewCount ? Count() : Column(argument.Value.Stored switch { Stored.Wide => 'w', Stored.Text => 'b', _ => 'n' }));
        var storing = new Dictionary<Label, KernelReads>();
        foreach (var command in step.Commands)
        {
            var (_, count, lists) = CommandTables.Forms[(int)command.Do];
            var arguments = new object?[count];
            foreach (var list in lists) arguments[(int)list % 32] = new List<int>();
            KernelReads reads = default;
            foreach (var argument in step.Arguments[command.At])
            {
                var (value, place) = (argument.Value, (int)argument.As % 32);
                if (value.Is == Giving.LastList)
                {
                    arguments[place] = new List<int>();
                    continue;
                }

                object? given = value.Is switch
                {
                    Giving.Column or Giving.Count => NumberOf(partition, value.Label),
                    Giving.NewColumn or Giving.NewCount => named[NameOf(argument)],
                    Giving.Number => value.Number,
                    Giving.True => true,
                    Giving.False => false,
                    Giving.Null => null,
                    Giving.Kernel => Kernel(command, value, out reads),
                    Giving.ColumnsRead => reads.Columns,
                    Giving.CountsRead => reads.Counts,
                    _ => throw new NotSupportedException(value.Is.ToString()),
                };
                if (argument.Place > 0) ((List<int>)arguments[place]!).Add((int)given!);
                else arguments[place] = given;
            }

            Command(command.Do, arguments);
        }

        enough.Clear();
        if (GoesToPlaces(fact)) return (step.Made.Count == 0 ? -1 : NumberOf(partition, step.Made[0].Rows), []);
        var made = step.Made.Single();
        return (
            NumberOf(partition, made.Rows),
            [.. fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => named[made.First with { Part = Labels.PartOf(column, leaf) }]))]);

        int Kernel(Command command, Handed kernel, out KernelReads reads)
        {
            List<PlanDivision.Does> tasks = [.. divided!.Bodies[(partition, kernel.Label)]];
            IReadOnlyList<int> Writes(Command of) => [.. step.Arguments[of.At].Where(a => a.Value.Is == Giving.NewColumn && a.Place > 0).Select(a => named[NameOf(a)])];
            var writes = Writes(command);
            List<int> changes = [.. step.Arguments[command.At].Where(a => a.As is Parameter.ProduceChanges or Parameter.UpdateChanges).Select(a => NumberOf(partition, a.Value.Label))];
            var rows = step.Arguments[command.At].Where(a => a.Value.Is == Giving.Count).Select(a => NumberOf(partition, a.Value.Label)).First();
            void Store(KernelWriter w) => w.StoreAt(writes, Do(w, tasks), w.Current);
            reads = (KernelForm)kernel.Number switch
            {
                KernelForm.Each when isGpu => card.Add(Store, writes, rows),
                KernelForm.Each => cpu.Add(Store, writes),
                KernelForm.Stage => card.AddStage(Store, writes, rows),
                KernelForm.Some when isGpu => card.AddStage(StoreSome, writes, rows),
                KernelForm.Some => cpu.Add(StoreSome, writes, isUpdate: true),
                KernelForm.Stream => cpu.AddStream(w => Do(w, tasks), writes, changes),
                KernelForm.SharedChange => card.AddStage(w => Do(w, tasks), [], rows, changes, isShared: true),
                KernelForm.Compact => cuda!.AddCompact(w => Do(w, tasks), writes, rows),
                KernelForm.Counting => Emplace(writes[0]),
                KernelForm.Storing => storing[kernel.Label],
                _ => throw new NotSupportedException(((KernelForm)kernel.Number).ToString()),
            };
            return kernels++;

            void StoreSome(KernelWriter w)
            {
                w.Store(writes[^1], w.Int(-1));
                Store(w);
            }

            // Both kernels have the same body, and are made together.
            KernelReads Emplace(int sizes)
            {
                var other = step.Commands.First(c => step.Arguments[c.At].Any(a => a.Value.Is == Giving.Kernel && a.Value.Number == (int)KernelForm.Storing && a.Value.Label == kernel.Label));
                var (counting, stores) = card.AddEmplace(w => Do(w, tasks), Writes(other), sizes, rows);
                storing.Add(kernel.Label, stores);
                return counting;
            }
        }

        // What a body does, and what it gives.
        IReadOnlyList<Leaf> Do(KernelWriter w, IReadOnlyList<PlanDivision.Does> tasks)
        {
            // Finds the row that this one came from.
            var members = new Dictionary<int, Leaf>();
            var row = w.Current;
            foreach (var over in tasks.Where(t => t.Do is Task.Enter or Task.At).Reverse())
            {
                members.Add(over.Of, w.ColumnAt(named[new(Parameter.ExpandRow, over.Number, 0)], row));
                row = w.ColumnAt(named[new(Parameter.ExpandOwner, over.Number, 0)], row);
            }

            if (members.Count > 0) w.Origin = row;
            var given = new List<Leaf>();
            foreach (var (task, node, of, number) in tasks)
                switch (task)
                {
                    case Task.Bind: w.Bind(FrameOf(partition, of).Variables); break;
                    case Task.Run: StepOf(partition, (Relation)node, of).Run!(w); break;
                    case Task.Define: StepOf(partition, (Relation)node, of).Define!(w); break;
                    case Task.GoOver:
                        var goes = StepOf(partition, (Relation)node, of).Goes!;
                        var (from, most) = goes.Range!(w);
                        goes.Enter(w, w.Over(from, most));
                        break;
                    case Task.Enter: StepOf(partition, (Relation)node, of).Goes!.Enter(w, members[of]); break;
                    case Task.At: StepOf(partition, (Relation)node, of).Goes!.Define(w, members[of]); break;
                    case Task.StoreRange:
                        var (start, count) = StepOf(partition, (Relation)node, of).Goes!.Range!(w);
                        given.AddRange([start, count]);
                        break;
                    case Task.GiveFact: given.AddRange(((Emit)node).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))); break;
                    case Task.GiveVariable:
                        var variable = w.Evaluate((Local)node);
                        setsOf[((Local)node).Id] = variable.Set;
                        given.AddRange(w.Parts(variable));
                        break;
                    case Task.GiveValue: given.AddRange(w.Parts(w.Evaluate((Expr)node))); break;
                    case Task.GiveWords:
                        given.AddRange(node switch
                        {
                            Group group => WordsOf(w, group.KeyValues),
                            Total best => w.Words(w.Evaluate(best.Value)),
                            Number numbered => WordsIn(w, numbered.Order),
                            _ => WordsIn(w, ((RunningTotal)node).Order),
                        });
                        break;
                    case Task.GiveAmount when node is RunningTotal running: given.Add(w.Evaluate(running.Amount).Only); break;
                    case Task.GiveAmount:
                        var (total, amount) = ((Total)node, w.Evaluate(((Total)node).Value).Only);
                        given.Add(w.As(Primitive.I64, total.Combine == Combining.All ? w.Not(amount) : amount));
                        break;
                    case Task.GiveToPlace when node is Emit emit:
                        var (isThere, values) = reduced[emit.Fact];
                        Reduce(w, isThere, values, w.Evaluate(emit.Columns[0]).Only, [.. emit.Columns.Skip(1).Select(w.Evaluate)]);
                        break;
                    case Task.GiveToPlace:
                        var (hasAny, totals) = PlacesOf(of);
                        Reduce(w, hasAny, totals, w.Evaluate(((Group)node).KeyValues[0]).Only, [.. divided!.Totals[of].Select(t => w.Evaluate(t.Total.Value))]);
                        break;
                    case Task.GiveStart: given.AddRange([w.Int(0), .. PlacesOf(of).Values.Select(p => Beginning(w, p.Combine))]); break;
                    case Task.GiveTotals:
                        var place = w.Column(named[new(Parameter.KeepIndex, Times.Of(of, Arranging.KeptBy), 0)]);
                        given.AddRange(PlacesOf(of).Values.SelectMany(p => w.Parts(Read(w, p, place))));
                        break;
                    case Task.GiveKeys:
                        var keys = node switch { Join join => join.RightKeys, Exists exists => exists.OtherKeys, _ => number == 0 ? ((Fewer)node).KeysOfOne : ((Fewer)node).KeysOfTwo };
                        var side = SideOf(partition, of, number, keys);

                        // On the CPU the numbers themselves are the buckets if they are close to each other. That is known when it runs.
                        var areNumbers = !isGpu && side.Words.Count <= 2;
                        if (areNumbers) cpu.Indexes.Add(side.Start);
                        var words = WordsOf(w, keys);
                        given.AddRange([.. words, areNumbers ? w.Int(0) : w.Bucket(words, w.RowCount(side.Route.From.Rows))]);
                        break;
                    default: throw new NotSupportedException(task.ToString());
                }

            return given;
        }

        static IEnumerable<Leaf> WordsIn(KernelWriter w, Seq<SortKey> order) => order.SelectMany(k => w.Words(w.Evaluate(k.Value), k.Descending));
    }
}
