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
    PlanDivision divided;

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
        : label.As == Parameter.TableIndex && layouts.Tables.TryGetValue(divided.Tables[label.Of], out var indexed) && indexed.Index >= 0 ? indexed.Index
        : label.As == Parameter.TableColumn && layouts.Tables.TryGetValue(divided.Tables[label.Of], out var held) ? held.Columns[(label.Part - 1) / 64][(label.Part - 1) % 64]
        : label.As == Parameter.TableNew ? news[divided.Tables[label.Of]].New
        : label.As == Parameter.TableChanged ? news[divided.Tables[label.Of]].Changed
        : divided[partition, label] is { } other ? NumberOf(partition, other) : label.As switch
    {
        Parameter.One => One,
        Parameter.Never => never,
        Parameter.RowNumber => RowNumber,
        Parameter.TableNesting => layouts.Tables[divided.Tables[label.Of]].Nesting,
        Parameter.TableNext => layouts.Tables[divided.Tables[label.Of]].Next,
        Parameter.TableRows => layouts.Tables[divided.Tables[label.Of]].Rows,
        Parameter.Total => named.TryGetValue(label, out var total) ? total : named[label] = Count(),
        Parameter.RuleRows => rules[costs[label.Of]].Rows,
        Parameter.RuleRounds => rules[costs[label.Of]].Rounds,
        Parameter.PartRows => PartOf(label).Rows,
        Parameter.PartColumn => PartOf(label).Columns[ColumnsOf(Fact(divided.Tables[label.Of / 1024]), part => part).ToList().IndexOf(label.Part)],
        Parameter.AtHandColumn => NumberOf(partition, new(Parameter.PartColumn, label.Of * 1024 + atHand, label.Part)),
        _ => named[label],
    };

    /// <summary>For commands that are there once for each of those that have made a fact: which one the kernel is for.</summary>
    int atHand;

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

    /// <summary>Where a solution finds what trees gave its rows, and these themselves.</summary>
    Dictionary<int, Source> HeldFor(int partition, int number) => divided.Held[(partition, number)].ToDictionary(k => k.Variable.Id, k => new Source(
        k.Variable.Type, k.At.As == Located.Row ? [] : [.. layouts.Storage(k.Variable.Type).Select((_, leaf) => NumberOf(partition, k.At.First with { Part = k.At.First.Part + leaf }))]));

    /// <summary>The rows that a step finds for some values: the first of them and how many there are.</summary>
    Func<KernelWriter, (Leaf Start, Leaf Count)> Found(int partition, int number, Seq<Expr> keys, Seq<Expr> values, int side = 0)
    {
        var sought = divided.Sides[(number, side)];
        if (!sought.IsSearched) return Meets(SideOf(partition, number, side, keys), values);
        var scan = (Scan)divided.Parts[sought.From];
        var layout = layouts.Tables[scan.Table];
        return InOrder(layout, OrderOf((FactTable)layout.Table, scan.Row, keys), values, sought.How);
    }

    Route RouteOf(int partition, PlanDivision.Sought sought) =>
        new(FrameOf(partition, sought.From), [.. sought.Steps.Select(s => DefinedBy((Relation)divided.Parts[s]))]);

    /// <summary>
    /// Tells the rules which commands put rows where their keys find them, and which columns stay as they are, so that they can say what is kept beside the keys. Those are the columns of the input, and
    /// those that one command makes outside of a loop and none changes.
    /// </summary>
    void FindLookups()
    {
        const int Start = (int)Parameter.LookupStart % 32, Order = (int)Parameter.LookupOrder % 32, Beside = (int)Parameter.LookupBeside % 32;
        for (var at = 0; at < commands.Count; at++)
        {
            var place = at;
            commands[at] = Told(commands[at]) with { Body = commands[at].Body?.Select(Told).ToList() };

            MadeCommand Told(MadeCommand one)
            {
                if (one.Do != CommandKind.Lookup) return one;
                object? column = one.Arguments[Order] is null ? bodies.AddLookup((int)one.Arguments[Start]!, place) : -1;
                return one with { Arguments = [.. one.Arguments.Select((argument, i) => i == Beside ? column : argument)] };
            }
        }

        foreach (var table in plan.Contents.Tables.OfType<InputTable>())
            foreach (var column in layouts.Tables[table.Name].Columns.SelectMany(c => c)) bodies.AddSteady(column, -1);
        foreach (var (column, at) in MadeOnce()) bodies.AddSteady(column, at);
    }

    /// <summary>The columns that one command makes outside of a loop, and that command. What is not known to be otherwise counts as changing every column whose number it is told.</summary>
    Dictionary<int, int> MadeOnce()
    {
        var (made, changed) = (new Dictionary<int, int>(), new HashSet<int>());
        foreach (var (at, command) in commands.Index())
        {
            if (command.Body is { } body)
            {
                foreach (var one in body) changed.UnionWith(one.Arguments.SelectMany(NumbersIn));
                continue;
            }

            // What each of these makes, and what of its arguments is only read or counted.
            Parameter? makes = command.Do switch
            {
                CommandKind.Apply => Parameter.ApplyWrites, CommandKind.Take => Parameter.TakeTo, CommandKind.Concat => Parameter.ConcatTo, CommandKind.Settle => Parameter.SettleTo,
                CommandKind.Produce => Parameter.ProduceWrites, CommandKind.GroupTotal => Parameter.GroupTotalTotal, CommandKind.Along => Parameter.AlongResults, _ => null,
            };
            if (makes is { } parameter)
                foreach (var column in NumbersIn(command.Arguments[(int)parameter % 32]))
                    if (!made.TryAdd(column, at) && made[column] != at) changed.Add(column);
            if (command.Do is CommandKind.Produce) changed.UnionWith(NumbersIn(command.Arguments[(int)Parameter.ProduceChanges % 32]));
            else if (command.Do is CommandKind.Along) changed.UnionWith(NumbersIn(command.Arguments[(int)Parameter.AlongChanges % 32]));
            else if (makes is null && command.Do is not (CommandKind.Lookup or CommandKind.Sort or CommandKind.Divide or CommandKind.Pick or CommandKind.Keep or CommandKind.PickBest or CommandKind.RunningTotal))
                changed.UnionWith(command.Arguments.SelectMany(NumbersIn));
        }

        return made.Where(m => !changed.Contains(m.Key)).ToDictionary();

        // What kernels read is not known yet, and nothing of it is changed.
        static IEnumerable<int> NumbersIn(object? argument) => argument switch
        {
            int number => [number],
            IEnumerable<int> numbers => numbers,
            IEnumerable<IReadOnlyList<int>> lists => lists.SelectMany(l => l),
            IEnumerable<object[]> records => records.SelectMany(r => r).SelectMany(NumbersIn),
            _ => [],
        };
    }

    /// <summary>Rows that were put into buckets for a step.</summary>
    Side SideOf(int partition, int number, int side, Seq<Expr> keys)
    {
        // The rows are those of the step itself, but the columns may be of another one that looks for the same.
        if (bucketed.TryGetValue((number, side), out var known)) return known;
        var route = RouteOf(partition, divided.Sides[(number, side)]);
        var (maker, which) = divided.BucketsOf(number, side);
        var place = Times.Of(maker, 2 * which);

        // Where rows are looked up, the lists have the words of keys too, and are chosen when it runs.
        if (divided.BackEnds[partition].LooksRowsUp) return bucketed[(number, side)] = new(route, [], named[new(Parameter.LookupStart, place + 1, 0)], named[new(Parameter.LookupMembers, place + 1, 0)]);
        return bucketed[(number, side)] = new(
            route, [.. Enumerable.Range(1, keys.Sum(k => WordCount(k.Type))).Select(word => named[new(Parameter.ApplyWrites, place, word)])],
            named[new(Parameter.GatherStart, place + 1, 0)], named[new(Parameter.GatherMembers, place + 1, 0)]);
    }

    /// <summary>Adds the commands of a rule, and says what they make of its fact.</summary>
    /// <returns>For a fact with places there are no columns, and the count is -1 if nobody counts.</returns>
    (int Rows, IReadOnlyList<int> Columns) Take(PlanDivision.Step step, Rule rule, FactTable fact)
    {
        setsOf.Clear();
        Add(step);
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
        return divided.BackEnds[step.Partition].WritesAlong
            ? (named[new(Parameter.AlongResults, place, Labels.InRecord(0, 1, 0))], named[new(Parameter.AlongResults, place, Labels.InRecord(0, 3, 0))])
            : (named[new(Parameter.WriteBytesSize, place, 0)], named[new(Parameter.WriteBytesOutput, place, 0)]);
    }

    /// <summary>What there is for each column of a fact, by <see cref="Labels.PartOf"/>.</summary>
    IEnumerable<int> ColumnsOf(FactTable fact, Func<int, int> of) => fact.Columns.SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => of(Labels.PartOf(column, leaf))));

    /// <summary>Adds the commands of a solution, and remembers where its results are.</summary>
    void Take(PlanDivision.Step step, Solved solved)
    {
        Add(step);
        foreach (var result in step.Results)
        {
            int Of(int field, int place) => named[new(Parameter.AlongResults, result.At.At, Labels.InRecord(result.Item, field, place))];
            var made = solved.Results[result.Number];
            Keep(
                made, result.Goes, Of(1, 0), result.Goes == Landing.Bytes ? Of(3, 0) : RowNumber,
                result.Goes is Landing.Next or Landing.Every ? [.. ColumnsOf(Fact(((Emit)made.Output).Fact), part => Of(2, part))] : [], result.IsFinal);
        }
    }

    /// <summary>The kernels that several commands have become, and what each of them makes.</summary>
    readonly List<(KernelWriter Kernel, Reads Writes)> several = [];

    /// <summary>
    /// Ends the kernels of several commands, once all others are there. What one of these commands handed only to the next is not stored, and has no column.
    /// </summary>
    void EndSeveral()
    {
        if (several.Count == 0) return;
        var read = recorder.Read;
        foreach (var record in recorder.Records) read.UnionWith([.. record.Columns, .. record.Values, .. record.Words, record.Depth]);
        foreach (var layout in layouts.Tables.Values)
            read.UnionWith([.. layout.Columns.SelectMany(c => c), layout.Index, layout.Nesting, layout.First, layout.Count, layout.Owners, layout.Next, layout.Slots, layout.Stamps, layout.Bits, layout.Words, layout.Direct?.IsThere ?? -1, .. layout.Direct?.Columns ?? []]);
        foreach (var command in commands) Name(command);
        foreach (var (kernel, writes) in several) writes.Leave(kernel.EndSeveral(read.Contains));

        void Name(MadeCommand command)
        {
            foreach (var argument in command.Arguments) Numbers(argument);
            foreach (var inner in command.Body ?? []) Name(inner);
        }

        // Which numbers are columns is not looked at: one that is none only keeps a column that nobody needs.
        void Numbers(object? argument)
        {
            if (argument is int number) read.Add(number);
            else if (argument is Reads reads) read.UnionWith(several.Any(s => ReferenceEquals(s.Writes, reads)) ? [] : reads.Said);
            else if (argument is not (null or string)) foreach (var one in argument as System.Collections.IEnumerable ?? Array.Empty<object>()) Numbers(one);
        }
    }

    /// <summary>Adds the commands that rules made for a step.</summary>
    void Add(PlanDivision.Step step)
    {
        var partition = step.Partition;
        foreach (var argument in step.Commands.SelectMany(c => step.Arguments[c.At]))
            if (argument.Value.Is is Giving.NewColumn or Giving.NewCount)
                named.Add(NameOf(argument), argument.Value.Is == Giving.NewCount ? Count() : Column(argument.Value.Stored switch { Stored.Wide => 'w', Stored.Text => 'b', Stored.Small => 's', _ => 'n' }));
        PlaceSpreading(step);

        // The tables that this step is the first to look rows up in have where those begin from now on.
        foreach (var table in divided.Begun.Where(b => b.Partition == partition && b.Step == now).Select(b => b.Table))
        {
            var (layout, number) = (layouts.Tables[table], divided.NumberOf(table));
            (layout.First, layout.Count) = (NumberOf(partition, new(Parameter.TableFirst, number, 0)), NumberOf(partition, new(Parameter.TableCount, number, 0)));
        }
        PlaceUnited(step);
        isAtOnce = step.Flows.Count > 0;
        if (isAtOnce) PlaceFlow(step);
        foreach (var command in step.Commands.Where(c => c is { Do: CommandKind.Merge, At.Inside: 0 } && step.Arguments[c.At].Any(a => a.Value.Is == Giving.Grown))) PlaceGrown(step.Arguments[command.At].ToLookup(a => a.As));
        var storing = new Dictionary<Label, KernelReads>();
        var made = new Dictionary<Label, int>();
        var storingAt = new Dictionary<Label, int>();
        var (all, one, loops) = (commands, rule, new Dictionary<int, List<MadeCommand>>());
        // Commands that go over the same rows one after the other are one kernel, if none asks for what another has stored at a row that is not its own.
        // On a card each command is started by itself and reads from memory what the one before it had in registers.
        var together = new List<(Action<KernelWriter> Store, IReadOnlyList<int> Writes)>();
        KernelWriter? joined = null;

        // The facts of one rule whose values are each put at the place of its row.
        var scattered = divided.Finished.Where(f => f.Key.Partition == partition).SelectMany(f => f)
            .Where(f => f.How is { Way: FinishingWay.Scattered, Parts: 1 }).Select(f => f.Fact.Name).ToHashSet();

        // The columns that rows are sorted by as they are: which bits are turned around in each, and which half of it is meant.
        var asTheyAre = new Dictionary<Label, (int Turn, int Half)>();
        var parted = step.Commands.SelectMany(PartsOf).ToList();
        for (var at = 0; at < parted.Count; at++)
        {
            var (command, part) = parted[at];
            if (step.Rules.Count > 0) rule = command.Rule is { } of ? costsOf.GetValueOrDefault(of.Index, -1) : -1;
            // Rules say what is part of a flow, and so is not a command of its own.
            if (divided.InFlows.Contains((partition, command.At))) continue;
            commands = command.At.Inside > 0 ? loops[command.At.At] : all;
            if (IsOnlyCopied(command, part) || IsOnlySorted(command, part)) continue;
            if (at + 1 < parted.Count && GoesWith(command, part, parted[at + 1]))
            {
                together.Add((StoreOf(command, part), WritesOf(command)));
                continue;
            }

            var (_, count, lists) = CommandTables.Forms[(int)command.Do];
            var arguments = new object?[count];
            foreach (var list in lists) arguments[(int)list % 32] = new List<int>();
            KernelReads reads = default;

            // What all kernels of a command read has to be known first.
            var kernelsOf = step.Arguments[command.At].Where(a => a.Value.Is == Giving.Kernel).ToDictionary(a => (a.As, a.Item, a.Field), a => Kernel(command, a.Value, part, ref reads));
            foreach (var argument in step.Arguments[command.At])
                if (argument.Value.Is == Giving.Kernel)
                    made.TryAdd(argument.Value.Label, kernelsOf[(argument.As, argument.Item, argument.Field)]);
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
                    Giving.KernelMade => made[value.Label],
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

            if (together.Count > 0)
            {
                // What they make together, and what they read that none of them makes.
                const int Reads = (int)Parameter.ApplyReads % 32, Writes = (int)Parameter.ApplyWrites % 32;
                List<int> earlier = [.. together.SelectMany(t => t.Writes)];
                var writes = new Reads([], _ => [], [.. earlier, .. (List<int>)arguments[Writes]!]);
                (arguments[Reads], arguments[Writes]) = (reads.Columns.Without(earlier), writes);
                several.Add((joined!, writes));
                together.Clear();
            }

            if (command.Do == CommandKind.Sort && step.Arguments[command.At].Where(a => a.As == Parameter.SortWords && a.Place > 0).OrderBy(a => a.Place).ToList() is var sorted && sorted.Exists(a => asTheyAre.ContainsKey(a.Value.Label)))
            {
                var read = sorted.ConvertAll(a => asTheyAre.GetValueOrDefault(a.Value.Label));
                arguments[(int)Parameter.SortTurns % 32] = read.ConvertAll(r => r.Turn);
                if (read.Exists(r => r.Half != 0)) arguments[(int)Parameter.SortHalves % 32] = read.ConvertAll(r => r.Half);
            }

            if (command.Do == CommandKind.Loop)
            {
                // On a processor whose rounds grow one fact, a closure can be found as bits before them.
                commands.Add(new(CommandKind.Loop, rule, now, arguments[..2], loops[command.At.At] = []));
            }
            else
            {
                Command(command.Do, arguments);
            }

            // The CPU chooses these buckets when it runs.
            if (command.Do == CommandKind.Lookup) cpu.Indexes.Add((int)arguments[(int)Parameter.LookupStart % 32]!);
        }

        (commands, rule) = (all, one);

        // Where a rule only hands on columns that are there, or the numbers of rows, to a fact whose values are then put at their places, those are read
        // where they are, and nothing is copied. Nobody else reads what such a rule gives.
        bool IsOnlyCopied(Command command, int part)
        {
            if (command.At.Inside > 0 || together.Count > 0 || !IsPlain(command)) return false;
            List<Label> given = [.. step.Arguments[command.At].Where(a => a.Value.Is == Giving.NewColumn && a.Place > 0).Select(NameOf)];
            if (given.Count == 0 || !given.TrueForAll(IsPutInPlace)) return false;
            if (step.Arguments.SelectMany(a => a).Any(a => a.Value.Is == Giving.KernelMade && a.Value.Label == KernelOf(command).Label)) return false;
            var writer = recorder.Try(StoreOf(command, part));
            List<int?> copied = [.. given.Select(name => writer.CopiedInto(named[name]))];
            if (writer.CanStop || copied.Contains(null)) return false;
            foreach (var (name, column) in given.Zip(copied)) named[name] = column!.Value;
            return true;
        }

        // Where the words that rows are sorted by are the numbers of columns that are there, those are sorted by as they are, and the sort is told which bits it has to
        // turn around. Nobody else reads the words but who asks whether they are equal, which is the same without that. That asks for whole columns.
        bool IsOnlySorted(Command command, int part)
        {
            if (command.At.Inside > 0 || together.Count > 0 || !IsPlain(command)) return false;
            List<Label> given = [.. step.Arguments[command.At].Where(a => a.Value.Is == Giving.NewColumn && a.Place > 0).Select(NameOf)];
            if (given.Count == 0 || given.Exists(name => divided.StandingFor(partition, name).Any())) return false;
            var readers = step.Arguments.SelectMany(a => a).Where(a => a.Value.Is == Giving.Column && given.Contains(a.Value.Label)).Select(a => a.As).Distinct().ToList();
            if (!readers.Contains(Parameter.SortWords) || readers.Exists(a => a is not (Parameter.SortWords or Parameter.DivideWords))) return false;
            if (step.Arguments.SelectMany(a => a).Any(a => a.Value.Is == Giving.KernelMade && a.Value.Label == KernelOf(command).Label)) return false;
            var writer = recorder.Try(StoreOf(command, part));
            List<(int Column, int Turn, int Half)?> words = [.. given.Select(name => writer.WordOf(named[name]))];
            if (writer.CanStop || words.Contains(null) || (readers.Count > 1 && words.Exists(w => w!.Value.Half != 0))) return false;
            foreach (var (name, word) in given.Zip(words)) (named[name], asTheyAre[name]) = (word!.Value.Column, (word.Value.Turn, word.Value.Half));
            return true;
        }

        bool IsPutInPlace(Label name) =>
            step.Made.Any(m => m.First.As == name.As && m.First.Of == name.Of && divided.Parts[m.Output.Index] is Emit emit && scattered.Contains(emit.Fact))
            && !divided.StandingFor(partition, name).Any() && !step.Arguments.SelectMany(a => a).Any(a => a.Value.Is == Giving.Column && a.Value.Label == name);

        // Whether a command and the next one, with those that are put together already, can be one.
        bool GoesWith(Command command, int part, (Command Command, int Part) next)
        {
            var (isInside, isNextInside) = (command.At.Inside > 0, next.Command.At.Inside > 0);
            if (!isMerged || target == Target.Cpu || !IsPlain(command) || !IsPlain(next.Command) || isInside != isNextInside || (isInside && command.At.At != next.Command.At.At)) return false;
            if (command.Rule != next.Command.Rule || divided!.InFlows.Contains((partition, next.Command.At)) || RowsOf(command, part) != RowsOf(next.Command, next.Part)) return false;
            if (step.Arguments.SelectMany(a => a).Any(a => a.Value.Is == Giving.KernelMade && a.Value.Label == KernelOf(command).Label)) return false;
            var writer = recorder.Try(All([.. together, (StoreOf(command, part), WritesOf(command)), (StoreOf(next.Command, next.Part), [])]));
            return !writer.IsApart && !writer.CanStop;
        }

        // A command that computes one entry of its columns for each row.
        bool IsPlain(Command command) =>
            command.Do == CommandKind.Apply && KernelOf(command) is var kernel && divided!.MadeAs[(partition, (KernelForm)kernel.Number)] == KernelForm.Each
            && step.Arguments[command.At].All(a => a.As != Parameter.ApplyScales && (a.As != Parameter.ApplyScale || (a.Value.Is == Giving.Number && a.Value.Number == 1)));

        Handed KernelOf(Command command) => step.Arguments[command.At].First(a => a.Value.Is == Giving.Kernel).Value;

        IReadOnlyList<int> WritesOf(Command of) => [.. step.Arguments[of.At].Where(a => a.Value.Is == Giving.NewColumn && a.Place > 0).Select(a => named[NameOf(a)])];

        int RowsOf(Command command, int part)
        {
            var rows = step.Arguments[command.At].Where(a => a.Value.Is == Giving.Count).Select(a => NumberOf(partition, a.Value.Label)).FirstOrDefault(-1);
            return rows >= 0 ? rows : produced[TableOf(step.Arguments[command.At].First(a => a.Value.Is == Giving.Earlier)).Name][part].Rows;
        }

        Action<KernelWriter> StoreOf(Command command, int part)
        {
            var told = divided!.Tells.GetValueOrDefault((partition, KernelOf(command).Label));
            var writes = WritesOf(command);
            return w =>
            {
                atHand = part;

                // What says itself where it stores something gives nothing.
                if (Tell(w, partition, told!) is { Count: > 0 } given) w.StoreAt(writes, given, w.Current);
            };
        }

        Action<KernelWriter> All(IReadOnlyList<(Action<KernelWriter> Store, IReadOnlyList<int> Writes)> bodies) => w =>
        {
            joined = w;
            w.BeginSeveral();
            foreach (var (store, writes) in bodies)
            {
                store(w);
                w.Follow(writes);
            }
        };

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
            if ((KernelForm)kernel.Number == KernelForm.AtOnce) return AddFlow(step, command, out reads);
            List<PlanDivision.Does> tasks = [.. divided!.Bodies[(partition, kernel.Label)]];
            var told = divided.Tells.GetValueOrDefault((partition, kernel.Label));
            atHand = part;
            var inFold = 0;
            IReadOnlyList<Leaf> Give(KernelWriter w) => Tell(w, partition, told!);
            var writes = WritesOf(command);
            List<int> changes = [.. step.Arguments[command.At].Where(a => a.As is Parameter.ProduceChanges or Parameter.UpdateChanges).Select(a => NumberOf(partition, a.Value.Label))];
            var rows = RowsOf(command, part);
            void Store(KernelWriter w) => StoreOf(command, part)(w);

            var form = divided.MadeAs[(partition, (KernelForm)kernel.Number)];
            var (columns, counts) = form switch
            {
                KernelForm.Climb or KernelForm.Ascend or KernelForm.Rise => Solve((Relation)tasks[0].Node, partition, told!, tasks[0].Of, form, writes),
                KernelForm.SpreadCount or KernelForm.SpreadFirst or KernelForm.Spread or KernelForm.SpreadInRounds or KernelForm.Link => AddSpread(step, command, kernel.Label, rows, form),
                KernelForm.Fold => Folding(),
                KernelForm.Along or KernelForm.Measure => Along(kernel.Number == (int)KernelForm.Measure),
                KernelForm.Classify => own.Add(w => Tell(w, partition, told!, 1), [named[new(Parameter.AlongClass, command.At.At, 0)]], rows),
                KernelForm.Each when together.Count > 0 => own.Add(All([.. together, (Store, writes)]), [.. together.SelectMany(t => t.Writes), .. writes], rows),
                KernelForm.Each => own.Add(Store, writes, rows),
                KernelForm.Bytes => cpu.AddAlong([], _ => [], (w, _) =>
                {
                    Give(w);
                    w.Write(0, ((WriteBytes)tasks[^1].Node).Pieces);
                }, [null], []),
                KernelForm.Pieces => AddPieces(writes),
                KernelForm.MorePieces => AddMorePieces(),
                KernelForm.Stage => card.AddStage(Store, writes, rows),
                KernelForm.Some => card.AddStage(StoreSome, writes, rows),
                KernelForm.SomeInPlace => cpu.AddUpdate(StoreSome, writes),
                KernelForm.Stream => cpu.AddStream(w => Give(w), writes, changes),
                KernelForm.Total or KernelForm.RowTotal => cpu.AddTotal(w => Give(w), writes, step.Arguments[command.At].First(a => a.As == Parameter.ProduceFolds).Value.Number, (KernelForm)kernel.Number == KernelForm.RowTotal),
                KernelForm.Update => cpu.AddUpdate(w => Give(w), changes),
                KernelForm.Change => card.AddStage(w => Give(w), [], rows, changes),
                KernelForm.SharedChange => card.AddStage(w => Give(w), [], rows, changes, isShared: true),
                KernelForm.Count when told is not null => CountInto(w => Give(w)[0], rows, Own(Parameter.CountNumbers)),
                KernelForm.Count => CountParts(partition, kernel.Label, named[new(Parameter.CountNumbers, kernel.Label.Of, 0)], rows),
                KernelForm.Chain => card.AddChain(w => Give(w), writes, Own(Parameter.ChainHeads), Own(Parameter.ChainNext)),
                KernelForm.Compact => card.AddCompact(w => Give(w), writes, rows),
                KernelForm.Counting => Emplace(writes[0]),
                KernelForm.CountingAndStoring => EmplaceAtOnce(),
                KernelForm.Storing => storing[kernel.Label],
                _ => throw new NotSupportedException(form.ToString()),
            };
            reads = reads.Columns is null ? new(columns, counts) : new(reads.Columns.With(columns), reads.Counts.With(counts));
            // A kernel that counts is made together with the one that stores, which gets the number after it, however many others
            // count before any of them stores.
            if ((KernelForm)kernel.Number == KernelForm.Storing) return storingAt[kernel.Label];
            var first = kernels;
            if ((KernelForm)kernel.Number == KernelForm.Counting) storingAt.Add(kernel.Label, first + 1);
            kernels += kernel.Number == (int)KernelForm.Fold ? inFold : kernel.Number == (int)KernelForm.Counting && card.AddedOnePass ? 3 : kernel.Number is (int)KernelForm.Counting or (int)KernelForm.CountingAndStoring ? 2 : 1;
            return first;

            IReadOnlyList<int> Stored() => [.. step.Arguments[command.At].Where(a => a.Value.Is == Giving.NewColumn).OrderBy(a => a.As == Parameter.FoldResults && step.Last.Contains((a.Item, a.Field))).Select(a => named[NameOf(a)])];

            IReadOnlyList<int> Changes(Parameter of) => [.. step.Arguments[command.At].Where(a => a.As == of && a.Place > 0).Select(a => NumberOf(partition, a.Value.Label))];

            KernelReads AddPieces(IReadOnlyList<int> into) => card.Add(w =>
            {
                Give(w);
                var (of, number) = (tasks[^1].Of, tasks[^1].Number);
                var pieces = divided!.Pieces[of];
                var written = new Dictionary<Slot, IReadOnlyList<Leaf>>(ReferenceEqualityComparer.Instance);
                var end = number == ByteWriting.MostKernels - 1 ? pieces.Count : Math.Min(pieces.Count, (number + 1) * ByteWriting.PiecesInKernel);
                for (var i = number * ByteWriting.PiecesInKernel; i < end; i++)
                {
                    var leaves = LeavesOf(w, pieces[i], written);
                    for (var j = 0; j < 4; j++) w.Store(into[j], leaves[j], pieces.Count, i);
                }
            }, into, rows);

            KernelReads AddMorePieces()
            {
                List<int> into = [.. Enumerable.Range(1, 4).Select(part => named[new(Parameter.ApplyWrites, command.At.At - tasks[^1].Number, part)])];
                var (read, others) = AddPieces(into);
                return new(read.With(into), others);
            }

            KernelReads Folding()
            {
                (var made, inFold) = AddFold(partition, divided!.Folds[(partition, now)], told!, (Solved)tasks[0].Node, rows, Stored());
                return made;
            }

            KernelReads Along(bool isMeasure) => AddAlong(
                (Solved)tasks[0].Node, partition, told!, !isMeasure && divided.Quick.Contains((partition, tasks[0].Of)), divided.Tabled.Contains(tasks[0].Of),
                [.. step.Results.Where(r => r.At == command.At).OrderBy(r => r.Item).Select(r => (r.Goes, (IReadOnlyList<int>)[.. step.Arguments[command.At].Where(a => a.As == Parameter.AlongResults && a.Item == r.Item && a.Field == 2 && a.Place > 0).Select(a => named[NameOf(a)])]))],
                Changes(Parameter.AlongChanges), isMeasure);

            // The first kernel finds where the rows of each begin, and not only how many there are.
            KernelReads EmplaceAtOnce()
            {
                var (counting, stores) = card.AddEmplace(w => Give(w), writes, Own(Parameter.EmplaceSizes), rows);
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
                var (counting, stores) = card.AddEmplace(w => Give(w), WritesOf(other), sizes, rows);
                storing.Add(kernel.Label, stores);
                return counting;
            }
        }
    }

    /// <summary>Counts the rows of which something is so.</summary>
    KernelReads CountInto(Func<KernelWriter, Leaf> isSo, int rows, int numbers)
    {
        IReadOnlyList<(int, Action<KernelWriter>)> parts = [(rows, w => w.CountRow(isSo(w), numbers, 0))];
        return own.AddCount(parts, numbers, rows);
    }

    /// <summary>Finishes the facts that nothing makes after a step, and says where their tables are.</summary>
    void FinishAll(int partition)
    {
        List<(FactTable Fact, int Number, Finishing How)> all = [.. divided.Finished[(partition, now)]];

        // Rows in their final places may refer to each other, so all of those tables come first.
        foreach (var (fact, number, _) in all.Where(f => f.How.Way == FinishingWay.AsItIs)) Named(fact, number);
        var after = commands.Count;
        if (divided.After(partition, now) is { } made) Add(made);
        Own(commands, after, (all.Count == 1 ? "fact " : "facts ") + string.Join(", ", all.Select(f => f.Fact.Name)), null, One);
        foreach (var (fact, number, _) in all) Named(fact, number);

        // Combining a fact's rows is for none of the rules that make them.
        void Named(FactTable fact, int number)
        {
            var first = commands.Count;
            Place(fact, number);
            Own(commands, first, "fact " + fact.Name, null, One);
        }

        void Place(FactTable fact, int number)
        {
            int Of(Parameter parameter, int part = 0) => divided[partition, new(parameter, number, part)] is { } name && (name.As is Parameter.PartColumn or Parameter.PartRows or Parameter.TableRows || named.ContainsKey(name) || name.As == Parameter.Never) ? NumberOf(partition, name) : -1;
            var isDirect = uses.Of(fact.Name).Way == FinishingWay.InPlace;
            List<int> columns = isDirect ? [.. ColumnsFor(fact).SelectMany(c => c)] : [.. ColumnsOf(fact, part => Of(Parameter.TableColumn, part))];
            var next = 0;
            var (isThere, places) = isDirect ? PlacesOf(fact) : (-1, []);
            layouts.Tables[fact.Name] = new(fact, Of(Parameter.TableRows), [.. fact.Columns.Select((_, i) => (IReadOnlyList<int>)[.. layouts.Storage(fact, i).Select(_ => columns[next++])])])
            {
                Direct = isDirect ? new(isThere, [.. places], IsWord: uses.Of(fact.Name).IsKeptAsWord) : null,
                Index = Of(Parameter.TableIndex), First = Of(Parameter.TableFirst), Count = Of(Parameter.TableCount), Nesting = nestings.TryGetValue(fact.Name, out var depths) ? depths : Of(Parameter.TableNesting),
                UnknownRows = Math.Max(0, Of(Parameter.TableUnknownRows)),
                Unknown = fact.Limit > 0 ? [.. fact.Columns.Take(fact.Keys).SelectMany((_, column) => layouts.Storage(fact, column).Select((_, leaf) => Of(Parameter.TableUnknown, Labels.PartOf(column, leaf))))] : [],
            };
        }
    }
}
