using Canopy.Compiler.Cpu;
using Canopy.Compiler.Cuda;
using Canopy.Compiler.Plan;
using Canopy.Compiler.WebGpu;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>A pipeline divided into commands for one back end, with its kernels.</summary>
/// <param name="Cpu">The kernels of the CPU, as methods.</param>
/// <param name="Texts">All constant texts that rows write, one after another. They are only there for graphics cards.</param>
sealed record DividedPipeline(
    string Columns, int Counts, IReadOnlyList<TableLayout> Inputs, IReadOnlyList<TableLayout> Facts,
    IReadOnlyList<(string Name, int Rows, int Bytes, int Rounds)> Rules, IReadOnlyList<MadeCommand> Commands, int Kernels, string Cpu, IReadOnlyList<string> Card, string Texts);

/// <summary>
/// Divides a plan the unmerged way: one step, one kernel. What a step gives the next is stored in columns, and only
/// the variables that are still needed are kept.
/// </summary>
sealed partial class Divider
{
    const int One = 0;
    const int RowNumber = -1;

    sealed record Frame(int Rows, Dictionary<int, Source> Variables);

    readonly Pipeline plan;
    readonly Target target;

    /// <summary>Whether this is a division for a graphics card, or else the CPU's.</summary>
    readonly bool isGpu;

    /// <summary>Whether the project leaves this back end out.</summary>
    readonly bool isLeftOut;
    readonly Layouts layouts;
    readonly List<char> storage = [];
    List<MadeCommand> commands = [];
    readonly List<(string Name, int Rows, int Bytes, int Rounds)> rules = [];
    readonly Dictionary<string, List<(int Rows, IReadOnlyList<int> Columns)>> produced = [];
    readonly KernelRecorder recorder;
    readonly CSharpKernels cpu;
    readonly Bodies bodies;

    /// <summary>The kernels for a graphics card, in the language of the one back end that this is for.</summary>
    readonly CardKernels card;

    /// <summary>The back end of the target.</summary>
    readonly TargetKernels own;
    readonly CudaKernels? cuda;
    int counts = 1;

    /// <summary>A row count that is always zero.</summary>
    readonly int never;
    int kernels;
    int rule = -1;

    /// <summary>Which step of the plan commands are made for, as <see cref="Time.Step"/>.</summary>
    int now;

    Divider(Pipeline plan, Target target, Bodies bodies, PlanDivision divided, bool isMerged, bool isLeftOut, int depth)
    {
        (this.plan, this.target, isGpu, this.bodies, this.divided, this.isMerged, this.isLeftOut) = (plan, target, target != Target.Cpu, bodies, divided, isMerged, isLeftOut);
        inputs = [.. plan.Inputs];
        layouts = new(plan.Contents, divided.Columns);
        recorder = new KernelRecorder(bodies, layouts, storage, target);
        cpu = new(recorder, depth);
        cuda = target == Target.Cuda ? new(recorder) : null;
        card = cuda ?? (CardKernels)new WgslKernels(recorder);
        own = isGpu ? card : cpu;
        never = Count();
        uses = divided.UsesOf(plan, target);
    }

    /// <summary>Divides a pipeline. What its kernels do goes to the other bodies of the program, and the rest can be asked for once the lines of all are there.</summary>
    /// <param name="divided">What rules made of its steps.</param>
    /// <param name="depth">How deep the CPU's methods are in classes and namespaces.</param>
    public static Func<DividedPipeline> Divide(Pipeline plan, Target target, Bodies bodies, PlanDivision divided, bool isMerged, bool isWanted = true, int depth = 0) =>
        new Divider(plan, target, bodies, divided, isMerged, !isWanted, depth).Divide();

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

    /// <summary>The tables that the host supplies.</summary>
    readonly List<string> inputs;

    Func<DividedPipeline> Divide()
    {
        foreach (var table in plan.Contents.Tables.OfType<InputTable>())
        {
            var rows = Count();
            layouts.Tables.Add(table.Name, new(table, rows, ColumnsFor(table)));
        }

        var steps = plan.Contents.Stages.SelectMany(s => s.Steps).ToList();
        var facts = plan.Contents.Tables.OfType<FactTable>().ToList();
        foreach (var fact in facts) produced.Add(fact.Name, []);

        // What a back end does not have, rules did not divide for it.
        var partition = 0;
        if (Missing(facts) is { } missing)
        {
            commands = [];
            Command(CommandKind.Unsupported, missing);
            foreach (var fact in facts.Where(f => !layouts.Tables.ContainsKey(f.Name))) layouts.Tables.Add(fact.Name, new(fact, never, ColumnsFor(fact)));
            steps = [];
        }
        else
        {
            partition = divided.PartitionOf(plan, target);
            FinishAll(partition);
        }

        foreach (var (number, step) in steps.Index())
        {
            now = 2 * number + 1;
            var (first, before) = (commands.Count, rules.Count);
            if (step is Repeat repeat)
            {
                RunRepeat();
            }
            else if (step is Solved solved)
            {
                var made = divided[plan, target, number]!;
                // Rules say where a solution is a fold.
                if (divided.Folds.TryGetValue((made.Partition, now), out var folded)) Take(made, solved, folded);
                else Take(made, solved);
            }
            else
            {
                rule = rules.Count;
                Run(((RunRule)step).Rule);
                rule = -1;
            }

            // What no rule of the step has to itself is its own, unless the step is one rule.
            var work = step is Repeat grows ? "repeat " + grows.Name : step is Solved pass ? "pass over " + pass.Name : "step";
            Own(commands, first, work, step is not Repeat && rules.Count == before + 1 ? before : null, rules.Count > before ? rules[before].Rounds : One);
            now++;
            FinishAll(partition);
        }

        recorder.Counts = counts;
        EndSeveral();
        if (target == Target.Cpu) FindLookups();

        // What rules said of the plan holds every table of the runs that said it, and writing the kernels needs none of it.
        divided = null!;
        return () => new(
            new string([.. storage]), counts, [.. inputs.Select(i => layouts.Tables[i])], [.. facts.Select(f => layouts.Tables[f.Name])],
            rules, commands, kernels, isGpu ? "" : cpu.Finish(), isGpu ? card.Finish() : [], texts.ToString());
    }

    readonly System.Text.StringBuilder texts = new();
    readonly Dictionary<string, int> textAt = [];
    int textSize;

    /// <summary>
    /// Where the bytes of a constant text are among those of the input. All texts are after the input's own bytes, from the next whole word
    /// on, so a row copies a text of any length like it does a range.
    /// </summary>
    Leaf PlaceOf(KernelWriter w, string text)
    {
        if (!layouts.Tables.TryGetValue(Reading.Model.Bytes.Name, out var bytes))
        {
            layouts.Tables.Add(Reading.Model.Bytes.Name, bytes = new(Reading.Model.Bytes, Count(), ColumnsFor(Reading.Model.Bytes)));
            inputs.Add(Reading.Model.Bytes.Name);
        }

        if (!textAt.TryGetValue(text, out var at))
        {
            textAt.Add(text, at = textSize);
            texts.Append(text);
            textSize += System.Text.Encoding.UTF8.GetByteCount(text);
        }

        return w.Op(BinaryKind.Add, w.Op(BinaryKind.And, w.Op(BinaryKind.Add, w.RowCount(bytes.Rows), w.Int(3)), w.Int(-4)), w.Int(at));
    }

    /// <summary>What a plan needs that this back end does not have yet.</summary>
    string? Missing(IReadOnlyList<FactTable> facts) =>
        isLeftOut ? "kernels for this pipeline, because its project leaves them out"
        : divided.TooManyStates.Contains(divided.PartitionOf(plan, target)) ? "maps with so many states"
        : null;

    /// <summary>Whether the plan is a solution, whose rules are no longer looked at one by one.</summary>
    bool IsSolved => uses.IsSolved;

    // Columns and commands.

    /// <summary>
    /// Gives commands that are for no rule to one: to <paramref name="only"/> if the step is that rule, and else to an entry of their own, so
    /// that the time they take is reported by name. Its name has a space, which the name of no rule has.
    /// </summary>
    void Own(List<MadeCommand> all, int first, string name, int? only, int rounds)
    {
        var owner = only;
        for (var i = first; i < all.Count; i++)
        {
            var command = all[i];
            if (command.Body is List<MadeCommand> body) Own(body, 0, name, only, rounds);
            if (command.Rule >= 0) continue;
            if (owner is null)
            {
                var known = rules.FindIndex(r => r.Name == name);
                owner = known >= 0 ? known : rules.Count;
                if (known < 0) rules.Add((name, -1, RowNumber, rounds));
            }

            all[i] = command with { Rule = owner.Value };
        }
    }

    int Count() => counts++;

    int Column(char kind = 'n')
    {
        storage.Add(kind);
        return storage.Count - 1;
    }

    IReadOnlyList<int> ColumnsFor(PlanType type) => [.. layouts.Storage(type).Select(Column)];

    IReadOnlyList<IReadOnlyList<int>> ColumnsFor(TableDeclaration table) =>
        [.. table.Columns.Select((_, i) => (IReadOnlyList<int>)[.. layouts.Storage(table, i).Select(Column)])];

    /// <summary>Adds a command. Lists are taken as they are now, because whoever has them may go on with them.</summary>
    void Command(CommandKind kind, params object?[] arguments) =>
        commands.Add(new(kind, rule, now, [.. arguments.Select(a => a switch { IEnumerable<int> list => (int[])[.. list], IEnumerable<IReadOnlyList<int>> lists => (IReadOnlyList<int>[])[.. lists], _ => a })]));

    void Apply(Frame rows, IReadOnlyList<int> writes, Action<KernelWriter> body, int scale = 1, IReadOnlyList<int>? scales = null)
    {
        void Bound(KernelWriter writer)
        {
            writer.Bind(rows.Variables);
            body(writer);
        }

        var (reads, looked) = own.Add(Bound, writes, rows.Rows);
        if (scales?.Any(s => s != scale) == true) Command(CommandKind.Apply, kernels++, rows.Rows, scale, reads, looked, writes, scales);
        else Command(CommandKind.Apply, kernels++, rows.Rows, scale, reads, looked, writes);
    }

    /// <summary>Adds a kernel that changes columns in place, and gives the parts of its command.</summary>
    static readonly Dictionary<int, Source> NoVariables = [];

    (int Groups, int Start) Groups(IEnumerable<int> words, int order, int rows)
    {
        var (groups, start) = (Count(), Column());
        Command(CommandKind.Divide, words, order, rows, groups, start);
        return (groups, start);
    }

    /// <summary>The row of each group whose words come first, or last. That needs no other order than the one that groups have.</summary>
    int Total(int value, int order, int rows, int start, int groups)
    {
        var total = Column('w');
        Command(CommandKind.GroupTotal, value, order, rows, start, groups, total);
        return total;
    }

    IReadOnlyList<int> Take(int index, int rows, IReadOnlyList<int> from)
    {
        if (from.Count == 0) return from;
        var to = from.Select(c => Column(storage[c])).ToList();
        Command(CommandKind.Take, index, rows, from, to);
        return to;
    }

    (int Rows, int Owner, int Row) Expand(int start, int count, int rows)
    {
        var (expanded, owner, row) = (Count(), Column(), Column());
        Command(CommandKind.Expand, start, count, rows, expanded, owner, row);
        return (expanded, owner, row);
    }

    // Rules.

    void Run(Rule step)
    {
        var made = divided[plan, target, (now - 1) / 2]!;
        if (step.Output is not Emit emit)
        {
            var (bytes, output) = TakeBytes(made);
            rules.Add((step.Name, bytes, output, One));
            return;
        }

        var part = Take(made, step, Fact(emit.Fact));
        if (!GoesToPlaces(Fact(emit.Fact))) produced[emit.Fact].Add(part);
        rules.Add((step.Name, part.Rows, RowNumber, One));
    }

    /// <summary>A place for one piece of what a row writes: a piece, or one of two by a condition. Null for nothing.</summary>
    internal sealed record Slot(Piece? Piece, Expr? Condition = null, Slot? IfTrue = null, Slot? IfFalse = null);

    /// <summary>A piece's length and its three words. One that is not written has no length, and its words do not matter.</summary>
    /// <param name="written">What was found for each place before: the same place can be in many lists, and is walked once.</param>
    IReadOnlyList<Leaf> LeavesOf(KernelWriter w, Slot? slot, Dictionary<Slot, IReadOnlyList<Leaf>> written)
    {
        if (slot is null) return Leaves(w, null, written);
        return written.TryGetValue(slot, out var known) ? known : written[slot] = Leaves(w, slot, written);
    }

    IReadOnlyList<Leaf> Leaves(KernelWriter w, Slot? slot, Dictionary<Slot, IReadOnlyList<Leaf>> written)
    {
        if (slot?.Piece is TextPiece text) return [w.Int(System.Text.Encoding.UTF8.GetByteCount(text.Text)), PlaceOf(w, text.Text), w.Int(0), w.Int(-1)];
        if (slot?.Condition is not { } condition) return slot?.Piece is { } piece ? w.Piece(piece) : [w.Int(0), w.Int(0), w.Int(0), w.Int(0)];
        var holds = w.Evaluate(condition).Only;
        var (first, second) = (LeavesOf(w, slot.IfTrue, written), LeavesOf(w, slot.IfFalse, written));
        return [.. first.Zip(second, (a, b) => (a, b)).Select((both, i) =>
            i > 0 && slot.IfFalse is null ? both.a : i > 0 && slot.IfTrue is null ? both.b : both.a == both.b ? both.a
            : i == 0 ? w.If(holds, both.a, both.b) : w.If(holds, w.As(Primitive.U32, both.a), w.As(Primitive.U32, both.b)))];
    }

    /// <summary>The facts a rule produces, before they are combined.</summary>
    IReadOnlyList<int> Words(Frame rows, Func<KernelWriter, IEnumerable<Leaf>> words, int count)
    {
        var columns = Enumerable.Range(0, count).Select(_ => Column()).ToList();
        if (count == 0) return columns;
        Apply(rows, columns, w =>
        {
            var i = 0;
            foreach (var word in words(w)) w.Store(columns[i++], word);
        });
        return columns;
    }

    int WordCount(PlanType type) =>
        type is OptionalType { Of: RefType } ? 1 : layouts.Leaves(type).Sum(k => Layouts.IsWide(k) ? 2 : 1);

    /// <summary>Gives a value columns of its own, unless it already has some.</summary>
    int KeyRows(FactTable fact) => layouts.Tables[((RefType)fact.Columns[0].Type).Table].Rows;

    /// <summary>How many rows a fact that spreads could have: its last key says which.</summary>
    int SpreadRows(FactTable fact) => layouts.Tables[((RefType)fact.Columns[fact.Keys - 1].Type).Table].Rows;
}
