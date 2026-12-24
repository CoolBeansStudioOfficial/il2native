using Canopy.Compiler.Cpu;
using Canopy.Compiler.Cuda;
using Canopy.Compiler.Plan;
using Canopy.Compiler.WebGpu;
using AlongResult = Canopy.Parallel.AlongResult;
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
    readonly HashSet<string> readThroughRow;
    readonly CSharpKernels cpu;
    readonly Bodies bodies;

    /// <summary>The kernels for a graphics card, in the language of the one back end that this is for.</summary>
    readonly CardKernels card;
    readonly CudaKernels? cuda;
    int counts = 1;

    /// <summary>A row count that is always zero.</summary>
    readonly int never;
    int kernels;
    int rule = -1;

    /// <summary>Which step of the plan commands are made for, as <see cref="Time.Step"/>.</summary>
    int now;

    Divider(Pipeline plan, Target target, Bodies bodies, PlanDivision? divided, bool isMerged, bool isLeftOut, int depth)
    {
        (this.plan, this.target, isGpu, this.bodies, this.divided, this.isMerged, this.isLeftOut) = (plan, target, target != Target.Cpu, bodies, divided, isMerged, isLeftOut);
        inputs = [.. plan.Inputs];
        layouts = new(plan.Contents);
        var recorder = new KernelRecorder(bodies, layouts, storage, target);
        cpu = new(recorder, depth);
        cuda = target == Target.Cuda ? new(recorder) : null;
        card = cuda ?? (CardKernels)new WgslKernels(recorder);
        never = Count();
        uses = new(plan, layouts, isGpu);
        readThroughRow = [.. Nodes.All(plan.Contents).OfType<FactOf>().Select(f => f.Fact)];
    }

    /// <summary>Divides a pipeline. What its kernels do goes to the other bodies of the program, and the rest can be asked for once the lines of all are there.</summary>
    /// <param name="divided">What rules made of its steps, or null to divide all of them here.</param>
    /// <param name="depth">How deep the CPU's methods are in classes and namespaces.</param>
    public static Func<DividedPipeline> Divide(Pipeline plan, Target target, Bodies bodies, PlanDivision? divided, bool isMerged, bool isWanted = true, int depth = 0) =>
        new Divider(plan, target, bodies, divided, isMerged, !isWanted, depth).Divide();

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
        var last = new Dictionary<string, PlanStep>();
        foreach (var step in steps)
            foreach (var rule in Reading.Model.RulesOf(step))
                if (rule.Output is Emit emit)
                    last[emit.Fact] = step;
        var facts = plan.Contents.Tables.OfType<FactTable>().ToList();
        foreach (var fact in facts)
        {
            produced.Add(fact.Name, []);
            if (!last.ContainsKey(fact.Name)) Finish(fact);
        }

        if (Missing(facts) is { } missing)
        {
            commands = [];
            Command(CommandKind.Unsupported, missing);
            foreach (var fact in facts.Where(f => !layouts.Tables.ContainsKey(f.Name))) layouts.Tables.Add(fact.Name, new(fact, never, ColumnsFor(fact)));
            steps = [];
        }

        foreach (var (number, step) in steps.Index())
        {
            now = 2 * number + 1;
            if (step is Repeat repeat)
            {
                Run(repeat);
            }
            else if (step is Solved solved)
            {
                var made = divided![plan, target, number]!;
                if (isGpu) Take(made, solved, divided.Folds[(made.Partition, now)]);
                else Take(made, solved);
            }
            else
            {
                rule = rules.Count;
                Run(((RunRule)step).Rule);
                rule = -1;
            }

            // Rows in their final places may refer to each other, so all of those tables come first.
            now++;
            var ended = facts.Where(f => last.TryGetValue(f.Name, out var end) && ReferenceEquals(end, step)).ToList();
            var placed = ended.Where(f => finished.Contains(f.Name) && produced[f.Name].Count == 1).ToList();
            foreach (var fact in placed)
            {
                var layout = Place(fact, produced[fact.Name][0].Rows, produced[fact.Name][0].Columns);
                if (nestings.TryGetValue(fact.Name, out var depths)) layout.Nesting = depths;
            }

            foreach (var fact in placed) Find(layouts.Tables[fact.Name], produced[fact.Name][0].Columns[0]);
            foreach (var fact in ended.Except(placed).Where(f => !layouts.Tables.ContainsKey(f.Name))) Finish(fact);
        }

        return () => new(
            new string([.. storage]), counts, [.. inputs.Select(i => layouts.Tables[i])], [.. facts.Select(f => layouts.Tables[f.Name])],
            rules, commands, kernels, isGpu ? "" : cpu.Finish(), isGpu ? card.Finish(counts) : [], texts.ToString());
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
        : isGpu && !CanFold() ? "maps with so many states"
        : null;

    /// <summary>Whether the plan is a solution, whose rules are no longer looked at one by one.</summary>
    bool IsSolved => uses.IsSolved;

    // Columns and commands.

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

        var (reads, looked) = isGpu ? card.Add(Bound, writes, rows.Rows) : cpu.Add(Bound, writes);
        if (scales?.Any(s => s != scale) == true) Command(CommandKind.Apply, kernels++, rows.Rows, scale, reads, looked, writes, scales);
        else Command(CommandKind.Apply, kernels++, rows.Rows, scale, reads, looked, writes);
    }

    /// <summary>Adds a kernel that changes columns in place, and gives the parts of its command.</summary>
    object[] AddUpdate(Frame rows, IReadOnlyList<int> changes, Action<KernelWriter> body, bool isShared = false)
    {
        void Bound(KernelWriter w)
        {
            w.Bind(rows.Variables);
            body(w);
        }

        var (reads, looked) = isGpu ? card.AddStage(Bound, [], rows.Rows, changes, isShared) : cpu.Add(Bound, changes, isUpdate: true);
        return [kernels++, rows.Rows, reads, looked, changes];
    }

    static readonly Dictionary<int, Source> NoVariables = [];

    int Sort(IReadOnlyList<int> words, int rows)
    {
        var order = Column();
        Command(CommandKind.Sort, words, rows, order);
        return order;
    }

    (int Groups, int Start) Groups(IEnumerable<int> words, int order, int rows)
    {
        var (groups, start) = (Count(), Column());
        Command(CommandKind.Divide, words, order, rows, groups, start);
        return (groups, start);
    }

    int Pick(int order, int start, int groups, bool last)
    {
        var row = Column();
        Command(CommandKind.Pick, order, start, groups, last, row);
        return row;
    }

    /// <summary>The row of each group whose words come first, or last. That needs no other order than the one that groups have.</summary>
    int PickBest(IReadOnlyList<int> words, int order, int rows, int start, int groups, bool last)
    {
        var row = Column();
        Command(CommandKind.PickBest, words, order, rows, start, groups, last, row);
        return row;
    }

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

    (int Rows, int Index) Keep(int flags, int rows)
    {
        var (kept, index) = (Count(), Column());
        Command(CommandKind.Keep, flags, rows, kept, index);
        return (kept, index);
    }

    (int Rows, int Owner, int Row) Expand(int start, int count, int rows)
    {
        var (expanded, owner, row) = (Count(), Column(), Column());
        Command(CommandKind.Expand, start, count, rows, expanded, owner, row);
        return (expanded, owner, row);
    }

    /// <summary>The rows an index names, with only the variables that are needed.</summary>
    Frame Gather(Frame frame, int index, int rows, HashSet<int> needed)
    {
        var kept = frame.Variables.Where(v => needed.Contains(v.Key)).ToList();
        var from = kept.SelectMany(v => v.Value.Columns).Distinct().ToList();
        var to = Take(index, rows, from);
        return new(rows, kept.ToDictionary(
            v => v.Key,
            v => v.Value with { Columns = v.Value.Columns.Count == 0 ? [index] : [.. v.Value.Columns.Select(c => to[from.IndexOf(c)])] }));
    }

    static HashSet<int> VariablesOf(IEnumerable<object?> parts) =>
        [.. parts.Where(p => p is not null).SelectMany(p => Nodes.All(p!)).OfType<Local>().Select(l => l.Id)];

    static HashSet<int> With(HashSet<int> needed, params object?[] parts)
    {
        var all = VariablesOf(parts);
        all.UnionWith(needed);
        return all;
    }

    // Rules.

    void Run(Rule step)
    {
        if (step.Output is Emit emit)
        {
            var fact = (FactTable)plan.Contents.Tables.First(t => t.Name == emit.Fact);
            var made = divided?[plan, target, (now - 1) / 2];
            if (GoesToPlaces(fact))
            {
                if (made is null) RunToPlaces(step, fact);
                else rules.Add((step.Name, Take(made, step, fact).Rows, RowNumber, One));
                return;
            }

            var part = made is null ? Emitted(step, emit) : Take(made, step, fact);
            produced[emit.Fact].Add(part);
            rules.Add((step.Name, part.Rows, RowNumber, One));
            return;
        }

        var write = (WriteBytes)step.Output;
        var needed = VariablesOf(write.Pieces);
        var sorted = InOrder(Rows(step.Rows, With(needed, [.. write.Order])), write.Order, needed);
        if (!isGpu)
        {
            // Each block of rows writes its own bytes, one row after another, and nothing that a row does not write.
            var (reads, looked) = cpu.AddAlong([], _ => [], (w, _) =>
            {
                w.Bind(sorted.Variables);
                w.Write(0, write.Pieces);
            }, [null], []);
            var (count, output) = (Count(), Column('b'));
            Command(CommandKind.Along, kernels++, -1, sorted.Rows, reads, looked, (IReadOnlyList<int>[])[[]], 0, (AlongResult[])[new(count, [], output, -1)], (IReadOnlyList<int>)[]);
            rules.Add((step.Name, count, output, One));
            return;
        }

        var pieces = PiecesOf(layouts, write);
        var parts = Enumerable.Range(0, 4).Select(_ => Column()).ToList();
        Apply(sorted, parts, w =>
        {
            for (var i = 0; i < pieces.Count; i++)
            {
                var leaves = LeavesOf(w, pieces[i]);
                for (var j = 0; j < 4; j++) w.Store(parts[j], leaves[j], pieces.Count, i);
            }
        }, pieces.Count);
        WritePieces(step.Name, sorted.Rows, pieces, parts);
    }

    /// <summary>A place for one piece of what a row writes: a piece, or one of two by a condition. Null for nothing.</summary>
    internal sealed record Slot(Piece? Piece, Expr? Condition = null, Slot? IfTrue = null, Slot? IfFalse = null)
    {
        public bool HasRange => Piece is RangePiece or TextPiece || IfTrue?.HasRange == true || IfFalse?.HasRange == true;
    }

    /// <summary>
    /// The places for the pieces that a row writes, at least one. Pieces that exclude each other share one, so there are as many as the
    /// longest row needs.
    /// </summary>
    internal static IReadOnlyList<Slot> PiecesOf(Layouts layouts, WriteBytes write)
    {
        var all = Of(write.Pieces);
        return all.Count > 0 ? all : [new(null)];

        List<Slot> Of(Seq<Piece> pieces)
        {
            var slots = new List<Slot>();
            foreach (var piece in pieces)
            {
                if (piece is CallPiece call)
                {
                    var called = layouts.Description(call.Description);
                    slots.AddRange(Of(Nodes.Replace(called.Pieces, called.Parameters.Select((p, i) => (p.Id, Value: call.Arguments[i])).ToDictionary(p => p.Id, p => p.Value))));
                    continue;
                }

                if (piece is not ChoosePiece choose)
                {
                    slots.Add(new(piece));
                    continue;
                }

                var (first, second) = (Of(choose.IfTrue), Of(choose.IfFalse));
                for (var i = 0; i < Math.Max(first.Count, second.Count); i++) slots.Add(new(null, choose.Condition, first.ElementAtOrDefault(i), second.ElementAtOrDefault(i)));
            }

            return slots;
        }
    }

    /// <summary>A piece's length and its three words. One that is not written has no length, and its words do not matter.</summary>
    IReadOnlyList<Leaf> LeavesOf(KernelWriter w, Slot? slot)
    {
        if (slot?.Piece is TextPiece text) return [w.Int(System.Text.Encoding.UTF8.GetByteCount(text.Text)), PlaceOf(w, text.Text), w.Int(0), w.Int(-1)];
        if (slot?.Condition is not { } condition) return slot?.Piece is { } piece ? w.Piece(piece) : [w.Int(0), w.Int(0), w.Int(0), w.Int(0)];
        var holds = w.Evaluate(condition).Only;
        var (first, second) = (LeavesOf(w, slot.IfTrue), LeavesOf(w, slot.IfFalse));
        return [.. first.Zip(second, (a, b) => (a, b)).Select((both, i) =>
            i > 0 && slot.IfFalse is null ? both.a : i > 0 && slot.IfTrue is null ? both.b : both.a == both.b ? both.a
            : i == 0 ? w.If(holds, both.a, both.b) : w.If(holds, w.As(Primitive.U32, both.a), w.As(Primitive.U32, both.b)))];
    }

    void WritePieces(string name, int rows, IReadOnlyList<Slot> pieces, IReadOnlyList<int> parts)
    {
        var (bytes, output) = (Count(), Column('b'));
        var input = pieces.Any(p => p.HasRange) ? layouts.Tables[Reading.Model.Bytes.Name].Columns[0][0] : RowNumber;
        Command(CommandKind.WriteBytes, rows, pieces.Count, parts[0], parts[1], parts[2], parts[3], input, bytes, output);
        rules.Add((name, bytes, output, One));
    }

    /// <summary>The facts a rule produces, before they are combined.</summary>
    (int Rows, IReadOnlyList<int> Columns) Emitted(Rule step, Emit emit)
    {
        var fact = Fact(emit.Fact);
        // In a round, a rule goes over what is new alone, even if it only passes that on.
        if (isMerged && (drive is not null || IsRoute(step.Rows)))
        {
            FindEnough(step, fact);
            var writes = ColumnsFor(fact).SelectMany(c => c).ToList();
            var route = RouteOf(step.Rows, VariablesOf(emit.Columns));
            if (flow is null && repeating.ContainsKey(fact.Name) && IsAboutRow(fact) && !fact.HasValue)
            {
                // A fact that is there already need not be made again. A reference that is missing is dropped before.
                var index = layouts.Tables[fact.Name].Index;
                route.Steps.Add(new(w => w.Require(w.Op(BinaryKind.Less, w.ColumnAt(index, w.Evaluate(emit.Columns[0]).Only), w.Int(0))), _ => { }));
            }

            var made = Make(route, writes, w => emit.Columns.SelectMany(c => w.Parts(w.Evaluate(c))), isSet: IsSolved && fact.Combine != Combining.Sum && route.Steps.Any(s => s.Goes is not null));
            enough.Clear();
            return (made, writes);
        }

        var rows = Rows(step.Rows, VariablesOf(emit.Columns));
        var columns = ColumnsFor(fact);
        Apply(rows, [.. columns.SelectMany(c => c)], w =>
        {
            for (var i = 0; i < columns.Count; i++) w.Store(columns[i], w.Evaluate(emit.Columns[i]));
        });
        return (rows.Rows, [.. columns.SelectMany(c => c)]);
    }

    Frame InOrder(Frame rows, Seq<SortKey> order, HashSet<int> needed) =>
        Gather(rows, Order(rows, order), rows.Rows, needed);

    int Order(Frame rows, Seq<SortKey> order) =>
        Sort(Words(rows, w => order.SelectMany(k => w.Words(w.Evaluate(k.Value), k.Descending)), order.Sum(k => WordCount(k.Value.Type))), rows.Rows);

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

    IReadOnlyList<int> KeyWords(Frame rows, IReadOnlyList<Expr> keys) =>
        Words(rows, w => keys.SelectMany(k => w.Words(w.Evaluate(k))), keys.Sum(k => WordCount(k.Type)));

    /// <summary>Divides a relation, and gives at least the variables that are needed after it.</summary>
    Frame Rows(Relation relation, HashSet<int> needed)
    {
        if (ready.TryGetValue(relation, out var known)) return known;
        if (isMerged && IsRoute(relation)) return Merged(relation, needed);
        switch (relation)
        {
            case Unit: return new(One, []);
            case Scan scan: return new(layouts.Tables[scan.Table].Rows, new() { [scan.Row.Id] = new(scan.Row.Type, []) });

            case Filter filter:
            {
                var rows = Rows(filter.Input, With(needed, filter.Condition));
                var flags = Column();
                Apply(rows, [flags], w => w.Store(flags, w.Evaluate(filter.Condition).Only));
                var (kept, index) = Keep(flags, rows.Rows);
                return Gather(rows, index, kept, needed);
            }

            case Let let:
            {
                var rows = Rows(let.Input, With(needed, let.Value));
                return needed.Contains(let.Variable.Id) ? new(rows.Rows, new(rows.Variables) { [let.Variable.Id] = Compute(rows, let.Value) }) : rows;
            }

            case Present present:
            {
                var rows = Rows(present.Input, With(needed, present.Optional));
                var flags = Column();
                var isNeeded = needed.Contains(present.Value.Id);
                var values = isNeeded ? ColumnsFor(present.Value.Type) : [];
                Apply(rows, [flags, .. values], w =>
                {
                    var optional = w.Evaluate(present.Optional);
                    w.Store(flags, optional.Leaves[0]);
                    if (isNeeded) w.Store(values, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
                });
                var (kept, index) = Keep(flags, rows.Rows);
                if (isNeeded) rows = new(rows.Rows, new(rows.Variables) { [present.Value.Id] = new(present.Value.Type, values) });
                return Gather(rows, index, kept, needed);
            }

            case Expand expand:
            {
                var rows = Rows(expand.Input, With(needed, expand.Range));
                var (start, count) = (Column(), Column());
                Apply(rows, [start, count], w => w.Store([start, count], w.Evaluate(expand.Range)));
                var (expanded, owner, row) = Expand(start, count, rows.Rows);
                var result = Gather(rows, owner, expanded, needed);
                result.Variables[expand.Row.Id] = new(expand.Row.Type, [row]);
                return result;
            }

            case Members members: return Divide(members, needed);

            case Join join:
            {
                var left = Rows(join.Left, With(needed, [.. join.LeftKeys]));
                var right = Rows(join.Right, With(needed, [.. join.RightKeys]));
                var (leftWords, rightWords) = (KeyWords(left, join.LeftKeys), KeyWords(right, join.RightKeys));

                // Rows of the right side are put into buckets. Then each row of the left goes over one bucket.
                var (bucket, first, inOrder) = (Column(), Column(), Column());
                Apply(new(right.Rows, NoVariables), [bucket], w => w.Store(bucket, w.Bucket([.. rightWords.Select(c => w.Column(c))], w.RowCount(right.Rows))));
                Command(CommandKind.Gather, bucket, RowNumber, right.Rows, right.Rows, first, inOrder);
                var (start, count, equal) = (Column(), Column(), Column());
                Apply(new(left.Rows, NoVariables), [start, count], w =>
                    w.StoreAt([start, count], BucketOf(w, first, w.Bucket([.. leftWords.Select(c => w.Column(c))], w.RowCount(right.Rows))) is var (s, c) ? [s, c] : [], w.Here));
                var (met, owner, place) = Expand(start, count, left.Rows);
                var other = Take(place, met, [inOrder])[0];
                Apply(new(met, NoVariables), [equal], w => w.Store(equal, leftWords.Zip(rightWords, (a, b) =>
                    w.Op(BinaryKind.Equal, w.ColumnAt(a, w.Column(owner)), w.ColumnAt(b, w.Column(other)))).Aggregate(w.Bool(true), (x, y) => w.Op(BinaryKind.And, x, y))));
                var (matched, index) = Keep(equal, met);
                var indexes = Take(index, matched, [owner, other]);
                var (leftIndex, rightIndex) = (indexes[0], indexes[1]);
                var result = Gather(left, leftIndex, matched, needed);
                foreach (var variable in Gather(right, rightIndex, matched, needed).Variables) result.Variables[variable.Key] = variable.Value;
                return result;
            }

            case Group group: return Divide(group, needed);
            case SolveDown or SolveUp or Follow or Collapse or Visit or SolveSequence: return TreeRows(relation);
            case Number number:
            {
                var rows = InOrder(Rows(number.Input, With(needed, [.. number.Order])), number.Order, needed);
                rows.Variables[number.Position.Id] = new(number.Position.Type, []);
                return rows;
            }

            case RunningTotal running:
            {
                var rows = Rows(running.Input, With(needed, [.. running.Order, running.Amount]));
                var sorted = InOrder(rows, running.Order, With(needed, running.Amount));
                var (amount, before) = (Column('w'), Column('w'));
                Apply(sorted, [amount], w => w.Store(amount, w.Evaluate(running.Amount).Only));
                Command(CommandKind.RunningTotal, amount, sorted.Rows, before);
                sorted.Variables[running.Before.Id] = new(running.Before.Type, [before]);
                return sorted;
            }
        }

        throw new NotSupportedException(relation.GetType().Name);
    }

    /// <summary>Gives a value columns of its own, unless it already has some.</summary>
    Source Compute(Frame rows, Expr value)
    {
        if (value is Local local) return rows.Variables[local.Id];
        if (value is ColumnOf { Row: Local row } column && rows.Variables[row.Id].Columns.Count == 0)
        {
            var table = layouts.Tables[column.Table];
            var stored = table.Columns[table.Position(column.Name)];
            if (stored.All(c => storage[c] is not ('b' or 's'))) return new(value.Type, stored);
        }

        return Store();

        Source Store()
        {
            var columns = ColumnsFor(value.Type);
            string? set = null;
            Apply(rows, columns, w =>
            {
                var result = w.Evaluate(value);
                set = result.Set;
                w.Store(columns, result);
            });
            return new(value.Type, columns, set);
        }
    }

    Frame Divide(Members members, HashSet<int> needed)
    {
        var rows = Rows(members.Input, With(needed, members.Set));
        var (start, count, unknown) = (Column(), Column(), Column());
        string? name = null;
        Apply(rows, [start, count, unknown], w =>
        {
            var set = w.Evaluate(members.Set);
            name = set.Set!;
            var isUnknown = w.Op(BinaryKind.Less, set.Leaves[1], w.Int(0));
            var everything = members.Member.Type is RefType row ? w.RowCount(layouts.Tables[row.Table].Rows) : w.Int(0);
            w.Store(start, w.If(isUnknown, w.Int(0), set.Leaves[0]));
            w.Store(count, w.If(isUnknown, everything, set.Leaves[1]));
            w.Store(unknown, isUnknown);
        });
        var (expanded, owner, row) = Expand(start, count, rows.Rows);
        var result = Gather(rows, owner, expanded, needed);
        if (!needed.Contains(members.Member.Id)) return result;

        var layout = layouts.Tables[name!];
        var fact = (FactTable)layout.Table;
        var stored = layout.Columns[fact.Keys];
        if (fact.Limit == 0)
        {
            result.Variables[members.Member.Id] = new(members.Member.Type, Take(row, expanded, stored));
            return result;
        }

        var wasUnknown = Take(owner, expanded, [unknown])[0];
        var member = Column();
        Apply(result, [member], w =>
        {
            var place = w.Column(row);
            w.Store(member, w.If(w.Column(wasUnknown, Primitive.Bool), place, w.ColumnAtOrNothing(stored[0], place)));
        });
        result.Variables[members.Member.Id] = new(members.Member.Type, [member]);
        return result;
    }

    Frame Divide(Group group, HashSet<int> needed)
    {
        if (isMerged && group.KeyValues is [{ Type: RefType }] && group.Totals.All(t => IsReducible(t.Combine, t.Value.Type))) return DivideByPlace(group, needed);
        var rows = Rows(group.Input, VariablesOf([.. group.KeyValues, .. group.Totals.Select(t => t.Value)]));
        var words = KeyWords(rows, group.KeyValues);
        var order = Sort(words, rows.Rows);
        var (groups, start) = Groups(words, order, rows.Rows);
        var result = new Frame(groups, []);
        var first = Pick(order, start, groups, last: false);
        for (var i = 0; i < group.Keys.Count; i++)
        {
            if (!needed.Contains(group.Keys[i].Id)) continue;
            var source = Compute(rows, group.KeyValues[i]);
            result.Variables[group.Keys[i].Id] = source with { Columns = source.Columns.Count == 0 ? [first] : Take(first, groups, source.Columns) };
        }

        foreach (var total in group.Totals.Where(t => needed.Contains(t.Result.Id)))
        {
            if (total.Combine is Combining.Min or Combining.Max)
            {
                var chosen = PickBest(KeyWords(rows, [total.Value]), order, rows.Rows, start, groups, last: total.Combine == Combining.Max);
                var source = Compute(rows, total.Value);
                result.Variables[total.Result.Id] = source with { Columns = source.Columns.Count == 0 ? [chosen] : Take(chosen, groups, source.Columns) };
                continue;
            }

            // Any counts what is true and All what is not.
            var amount = Column('w');
            Apply(rows, [amount], w =>
            {
                var value = w.Evaluate(total.Value).Only;
                w.Store(amount, w.As(Primitive.I64, total.Combine == Combining.All ? w.Not(value) : value));
            });
            result.Variables[total.Result.Id] = new(
                total.Result.Type, [Total(amount, order, rows.Rows, start, groups)], IsInverted: total.Combine == Combining.All);
        }

        return result;
    }

    // Facts.

    /// <summary>Combines everything the rules produced for one fact into its final, sorted table.</summary>
    void Finish(FactTable fact)
    {
        if (IsReducible(fact) || IsDirect(fact))
        {
            FinishByPlace(fact);
            return;
        }

        var parts = produced[fact.Name];
        var columns = ColumnsFor(fact);
        var flat = columns.SelectMany(c => c).ToList();
        int rows;
        if (parts.Count == 1)
        {
            rows = parts[0].Rows;
            var next = 0;
            columns = [.. columns.Select(c => (IReadOnlyList<int>)[.. c.Select(_ => parts[0].Columns[next++])])];
            flat = [.. parts[0].Columns];
        }
        else
        {
            rows = Count();
            Command(CommandKind.Concat, parts.Select(p => p.Rows), parts.Select(p => p.Columns), rows, flat);
        }

        if (isMerged && fact.AtMostOnePerRow && fact.Combine != Combining.Sum && fact.Nesting == 0)
        {
            FinishByRow(fact, rows, flat);
            return;
        }

        // The words of the key come first.
        var sources = columns.Select((c, i) => new Source(fact.Columns[i].Type, c)).ToList();
        var ordered = fact.Combine == Combining.Sum ? sources.Take(fact.Keys).ToList() : sources;
        var words = Words(new(rows, NoVariables), w => ordered.SelectMany(s => w.Words(w.Read(s))), ordered.Sum(s => WordCount(s.Type)));
        var keyWords = words.Take(sources.Take(fact.Keys).Sum(s => WordCount(s.Type))).ToList();
        if (fact.Nesting > 0)
        {
            // How deep a row is nested follows from its key, so it can lead.
            var depth = Column();
            Apply(new(rows, NoVariables), [depth], w => w.Store(depth, Nesting(w, fact, [.. sources.Select(w.Read)])));
            (words, keyWords) = ([depth, .. words], [depth, .. keyWords]);
            RequireNone(rows, w => w.Op(BinaryKind.Greater, w.Column(depth), w.Int(fact.Nesting)), TooDeep(fact));
            flat.Add(depth);
        }

        var order = Sort(words, rows);

        if (fact.Combine == Combining.Union)
        {
            FinishSet(fact, columns, words, keyWords, order, rows);
            return;
        }

        var (groups, start) = Groups(keyWords, order, rows);
        if (fact.Combine == Combining.Only)
        {
            var (distinct, _) = Groups(words, order, rows);
            Command(CommandKind.MustEqual, groups, distinct, OnlyOne(fact));
        }

        var picked = Pick(order, start, groups, last: fact.Combine is Combining.Max or Combining.Any);
        var kept = fact.Combine == Combining.Sum ? columns.Take(fact.Keys).SelectMany(c => c).ToList() : flat;
        var final = Take(picked, groups, kept).ToList();
        if (fact.Combine == Combining.Sum) final.Add(Total(columns[fact.Keys][0], order, rows, start, groups));
        var deep = fact.Nesting > 0 ? final[final.Count - 1] : -1;
        if (deep >= 0) final.RemoveAt(final.Count - 1);
        var whole = Place(fact, groups, final);
        whole.Nesting = deep;
        Find(whole, final[0]);
    }

    /// <summary>Lets a finished table's facts be found by the row they are about, if a rule does that.</summary>
    void Find(TableLayout layout, int key)
    {
        if (!readThroughRow.Contains(layout.Table.Name)) return;
        layout.Index = Column();
        Command(CommandKind.Scatter, key, RowNumber, layout.Rows, KeyRows((FactTable)layout.Table), layout.Index, -1);
    }

    int KeyRows(FactTable fact) => layouts.Tables[((RefType)fact.Columns[0].Type).Table].Rows;

    TableLayout Place(FactTable fact, int rows, IReadOnlyList<int> flat)
    {
        var next = 0;
        var layout = new TableLayout(fact, rows, [.. fact.Columns.Select((_, i) => (IReadOnlyList<int>)[.. layouts.Storage(fact, i).Select(_ => flat[next++])])]);
        layouts.Tables.Add(fact.Name, layout);
        return layout;
    }

    void FinishSet(FactTable fact, IReadOnlyList<IReadOnlyList<int>> columns, IReadOnlyList<int> words, IReadOnlyList<int> keyWords, int order, int rows)
    {
        var flat = columns.SelectMany(c => c).ToList();
        var (members, memberStart) = Groups(words, order, rows);
        var member = Pick(order, memberStart, members, last: false);
        var (sets, start) = Groups(Take(member, members, keyWords), RowNumber, members);
        var isRead = readThroughRow.Contains(fact.Name);
        var keyColumns = columns.Take(fact.Keys).SelectMany(c => c).ToList();

        // For each set: its row's key, where its members are in the final table, and how many there are.
        var (key, first, count) = isRead ? (Column(), Column(), Column()) : (RowNumber, RowNumber, RowNumber);
        TableLayout layout;
        if (fact.Limit == 0)
        {
            layout = Place(fact, members, Take(member, members, flat));
            if (!isRead) return;
            Apply(new(sets, NoVariables), [key, first, count], w =>
            {
                var begin = w.Column(start);
                w.Store(key, w.ColumnAt(columns[0][0], w.ColumnAt(member, begin)));
                w.Store(first, begin);
                w.Store(count, w.Op(BinaryKind.Subtract, w.Column(start, after: 1), begin));
            });
        }
        else
        {
            var (unknown, kept, amount) = (Column(), Column(), Column('w'));
            Apply(new(sets, NoVariables), [unknown, kept, amount], w =>
            {
                var size = w.Op(BinaryKind.Subtract, w.Column(start, after: 1), w.Column(start));
                var isUnknown = w.Op(BinaryKind.Greater, size, w.Int(fact.Limit));
                var left = w.If(isUnknown, w.Int(0), size);
                w.Store(unknown, isUnknown);
                w.Store(kept, left);
                w.Store(amount, w.As(Primitive.I64, left));
            });
            var (final, _, place) = Expand(start, kept, sets);
            layout = Place(fact, final, Take(Take(place, final, [member])[0], final, flat));

            var (unknownSets, which) = Keep(unknown, sets);
            layout.UnknownRows = unknownSets;
            var unknownMember = Take(Take(which, unknownSets, [start])[0], unknownSets, [member])[0];
            layout.Unknown = Take(unknownMember, unknownSets, keyColumns);
            if (!isRead) return;

            var before = Column('w');
            Command(CommandKind.RunningTotal, amount, sets, before);
            Apply(new(sets, NoVariables), [key, first, count], w =>
            {
                w.Store(key, w.ColumnAt(columns[0][0], w.ColumnAt(member, w.Column(start))));
                w.Store(first, w.As(Primitive.I32, w.Column(before, Primitive.I64)));
                w.Store(count, w.If(w.Column(unknown, Primitive.Bool), w.Int(-1), w.Column(kept)));
            });
        }

        (layout.First, layout.Count) = (Column(), Column());
        Command(CommandKind.Scatter, key, first, sets, KeyRows(fact), layout.First, 0);
        Command(CommandKind.Scatter, key, count, sets, KeyRows(fact), layout.Count, 0);
    }
}
