using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Cpu;

/// <summary>The CPU back end's kernels and row functions, as C# over columns. Their lines are only there once <see cref="Bodies.Lower"/> has run.</summary>
sealed class CSharpKernels(KernelRecorder recorder)
{
    readonly List<Action> later = [];
    readonly List<CodeLine> code = [];

    /// <summary>The functions that kernels call, by the numbers of their bodies.</summary>
    readonly List<int> functions = [];
    int count;

    /// <summary>The columns of starts whose places the runtime chooses.</summary>
    public HashSet<int> Indexes => recorder.Indexes;

    /// <summary>The methods, named K0, K1 and so on.</summary>
    public IReadOnlyList<CodeLine> Finish()
    {
        foreach (var kernel in later) kernel();
        for (var i = 0; i < functions.Count; i++) AddFunction(i, recorder.Bodies[functions[i]]);
        return code;
    }

    KernelReads Later(Action kernel, IEnumerable<KernelWriter> parts, params IEnumerable<int> counts)
    {
        later.Add(kernel);
        return Bodies.ReadsOf(parts, counts);
    }

    void Do(int depth, Act act, int a = 0, int b = 0, Primitive kind = default, Primitive from = default, params Spelled[] operands) =>
        code.Add(new(act, depth, "", operands, kind, from, a, b));

    /// <summary>Adds what a writer wrote, inside so many blocks.</summary>
    void Add(int depth, IEnumerable<CodeLine> lines) => code.AddRange(lines.Select(l => l with { Depth = l.Depth + depth, A = l.Do is Act.Call or Act.WriteCall ? NumberOf(l.A) : l.A }));

    /// <summary>Adds what a body does for a row.</summary>
    void Add(int depth, KernelWriter body) => Add(depth, body.Lines.Code.Where(l => l.Do != Act.NewArray));

    /// <summary>Adds what it has before the loop over rows: arrays, and for each sum that it adds to a place of the core's own.</summary>
    void AddBefore(KernelWriter body) => Add(2, body.Lines.Code.Where(l => l.Do is Act.NewArray or Act.AddTo).Select(l => l.Do == Act.NewArray ? l with { Depth = 0 } : new(Act.NewSums, 0, l.Operands[0].Text, [], A: l.A)));

    /// <summary>Adds what a core does after its last row.</summary>
    void AddAfter(KernelWriter body) => Add(2, body.Lines.Code.Where(l => l.Do == Act.AddTo).Select(l => new CodeLine(Act.FinishSums, 0, "", [l.Operands[0]])));

    int NumberOf(int function)
    {
        if (!functions.Contains(function)) functions.Add(function);
        return functions.IndexOf(function);
    }

    /// <summary>Ends a block and leaves a line free.</summary>
    void EndBlock(int depth)
    {
        Do(depth, Act.End);
        Do(0, Act.Blank);
    }

    /// <summary>Adds a kernel, and returns the columns and the row counts it reads.</summary>
    /// <param name="isUpdate">Whether it changes columns that exist already, in any place.</param>
    public KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, bool isUpdate = false)
    {
        var writer = recorder.Record(body, isUpdate ? writes : null, mayBeVectors: !isUpdate);
        return Later(() =>
        {
            Do(0, Act.Kernel, count++);
            Name(writer.Lines.Names.Concat(writes));
            AddBefore(writer);
            Do(2, Act.FromFirst);
            if (writer.Lines.Vectors is { } lines)
            {
                Do(2, Act.OverVectors);
                Add(3, lines);
                EndBlock(2);
            }

            Do(2, Act.OverRest);
            Add(3, writer);
            if (writer.CanStop) Do(3, Act.NextLabel);
            Do(2, Act.End);
            AddAfter(writer);
            Do(0, Act.EndOfKernel);
        }, [writer]);
    }

    /// <summary>Goes over the rows of several parts, one part after another.</summary>
    void OverParts(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<KernelWriter> writers, Action<int>? after = null)
    {
        for (var i = 0; i < parts.Count; i++)
        {
            Do(2, Act.EndOfPart, parts[i].Rows);
            Do(2, Act.OverPart);
            Add(3, writers[i]);
            EndBlock(2);
            after?.Invoke(i);
            Do(2, Act.NextPart, parts[i].Rows);
        }
    }

    /// <summary>Adds a kernel that goes over the rows of several parts, one part after another.</summary>
    public KernelReads AddSweep(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<int> marks, bool isCount)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return Later(() =>
        {
            Do(0, Act.Kernel, count++);
            Name(writers.SelectMany(w => w.Lines.Names).Concat(marks));
            Do(2, Act.NameBefore);
            if (isCount) Do(2, Act.NameNumber);
            OverParts(parts, writers, i =>
            {
                if (isCount) Do(2, Act.AddNumber, marks[0], i);
            });
            Do(0, Act.EndOfKernel);
        }, writers, parts.Select(p => p.Rows));
    }

    static Dictionary<int, (int Fact, Spreading Spreads)> Numbered(IReadOnlyList<Spreading> facts) =>
        facts.Select((f, i) => (f, i)).ToDictionary(p => p.f.Known, p => (p.f.Uses.Count == 0 ? -1 : p.i, p.f));

    void Declare(IEnumerable<int> columns, IReadOnlyList<Spreading> facts)
    {
        Do(0, Act.Kernel, count++);
        Name(columns.Concat(facts.Select(f => f.Known)).Concat(facts.Select(f => f.Words).Where(w => w >= 0)));
        foreach (var fact in facts) Do(2, Act.NameRows, fact.Known, fact.Rows);
    }

    /// <summary>Adds a kernel that marks what is so before anything spreads.</summary>
    public KernelReads AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts)
    {
        var spreads = Numbered(facts);
        var writers = parts.Select(p => recorder.Record(p.Body, spreads: spreads)).ToList();
        return Later(() =>
        {
            Declare(writers.SelectMany(w => w.Lines.Names), facts);
            Do(2, Act.NameBefore);
            OverParts(parts, writers);
            Do(0, Act.EndOfKernel);
        }, writers, parts.Select(p => p.Rows).Concat(facts.Select(f => f.Rows)));
    }

    /// <summary>Adds a kernel that goes on with one fact after another until none is left, or until it has looked at enough rows.</summary>
    public KernelReads AddPush(IReadOnlyList<Spreading> facts)
    {
        var spreads = Numbered(facts);
        var writers = facts.SelectMany(f => f.Uses).Where(u => u.Body is not null).ToDictionary(u => u, u => recorder.Record(u.Body!, spreads: spreads));
        List<int> lists = [.. facts.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)];
        var reads = Later(() =>
        {
            Declare(writers.Values.SelectMany(w => w.Lines.Names).Concat(lists), facts);
            Do(2, Act.TakeFact);
            for (var i = 0; i < facts.Count; i++)
            {
                if (facts[i].Uses.Count == 0) continue;
                Do(4, Act.OfFact, i);
                foreach (var use in facts[i].Uses)
                {
                    Do(4, use.Start < 0 ? Act.OwnRow : Act.OverMembers, use.Start);
                    if (use.Target >= 0)
                    {
                        Do(5, Act.ReachMember, use.Members, spreads[use.Target].Fact, operands: Text(use.Target));
                    }
                    else
                    {
                        Do(5, Act.NameMember, use.Members);
                        Add(5, writers[use]);
                    }

                    EndBlock(4);
                }

                Do(4, Act.Break);
            }

            Do(3, Act.End);
            Do(2, Act.End);
            Do(0, Act.EndOfKernel);
        }, writers.Values, facts.Select(f => f.Rows));
        return reads with { Columns = [.. reads.Columns, .. lists.Distinct()] };
    }

    /// <summary>Goes over all rows, several at a time as far as that is possible.</summary>
    void OverRows(KernelWriter writer)
    {
        if (writer.Lines.Vectors is { } lines)
        {
            Do(2, Act.FromFirst);
            Do(2, Act.OverVectors);
            if (lines.Any(l => l.Do == Act.VectorMade && l.Operands.Count == 0)) Do(3, Act.VectorAll);
            Add(3, lines);
            EndBlock(2);
            Do(2, Act.OverRest);
        }
        else Do(2, Act.OverAll);

        Add(3, writer);
        EndBlock(2);
    }

    /// <summary>
    /// Adds a merged kernel. Its body makes rows by giving a list of values for the columns that are written, inside
    /// whatever loops it began.
    /// </summary>
    public KernelReads AddStream(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, IReadOnlyList<int> changes)
    {
        var writer = recorder.Record(w => w.Make(-1, body(w), writes), changes, mayBeVectors: changes.Count == 0);
        return Later(() =>
        {
            Do(0, Act.Kernel, count++);
            Name(writer.Lines.Names.Concat(changes));
            AddBefore(writer);
            for (var i = 0; i < writes.Count; i++) Do(2, Act.NameOnly, 0, i, from: recorder.StoredAs(writes[i]));
            Do(2, Act.NoneMade);
            OverRows(writer);
            Do(2, Act.GiveMade);
            AddAfter(writer);
            Do(0, Act.EndOfKernel);
        }, [writer]);
    }

    /// <summary>
    /// Adds a kernel of the general form. Its body goes over one row, or over the range of one, and changes the leaves
    /// that are carried.
    /// </summary>
    /// <param name="carried">The kinds of what is carried from outside, and how each begins at the very first row.</param>
    /// <param name="writes">The columns of each result, null for one that writes bytes, or none for one that stores its rows itself.</param>
    /// <param name="stored">The columns that results store themselves.</param>
    /// <param name="mayBeVectors">Whether it may go over several rows at a time.</param>
    public KernelReads AddAlong(
        IReadOnlyList<Primitive> carried, Func<KernelWriter, IReadOnlyList<Leaf>> begin, Action<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<IReadOnlyList<int>?> writes, IReadOnlyCollection<int> stored,
        bool mayBeVectors = false)
    {
        var starts = recorder.Record(begin);
        var writer = recorder.Record(w => body(w, State(w, "s", carried)), stored, mayBeVectors);
        return Later(() =>
        {
            Do(0, Act.Kernel, count++);
            Name(writer.Lines.Names.Concat(starts.Lines.Names).Concat(stored));
            AddBefore(writer);
            for (var r = 0; r < writes.Count; r++)
            {
                if (writes[r] is not { } columns)
                {
                    Do(2, Act.NameWritten, r);
                    continue;
                }

                // Its rows are put where they belong, and not one after another.
                if (columns.Count == 0) continue;
                Do(2, Act.NameResult, r);
                for (var i = 0; i < columns.Count; i++) Do(2, Act.NameMade, r, i, from: recorder.StoredAs(columns[i]));
            }

            for (var i = 0; i < carried.Count; i++) Do(2, Act.TakeCarried, i, kind: carried[i]);
            if (starts.Lines.Given.Count > 0)
            {
                Do(2, Act.IfFirst);
                Add(3, starts);
                for (var i = 0; i < starts.Lines.Given.Count; i++) Do(3, Act.KeepState, i, operands: starts.Lines.Given[i].Text);
                EndBlock(2);
            }

            OverRows(writer);
            for (var i = 0; i < carried.Count; i++) Do(2, Act.GiveCarried, i, kind: carried[i], operands: $"s{i}");
            for (var r = 0; r < writes.Count; r++)
                if (writes[r] is { Count: > 0 })
                    Do(2, Act.GiveResult, r);
            AddAfter(writer);
            Do(0, Act.EndOfKernel);
        }, [writer, starts]);
    }

    /// <summary>What is known of a row, which the kernel around a body has names for and changes.</summary>
    static IReadOnlyList<Leaf> State(KernelWriter w, string name, IReadOnlyList<Primitive> kinds) => [.. kinds.Select((kind, i) => w.Variable($"{name}{i}", kind))];

    /// <summary>
    /// Adds a kernel that solves rows from their parents'. See <see cref="Canopy.Compiler.Division"/>'s command Climb.
    /// </summary>
    /// <param name="begin">What a row without a parent gets.</param>
    /// <param name="step">What is known after a row, from what is known before it. Stores what is wanted of both.</param>
    /// <param name="known">The columns of what is known after each row, which its children read.</param>
    public KernelReads AddClimb(
        int link, int done, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> step)
    {
        var starts = recorder.Record(begin);
        starts.Prefix = "b";
        var writer = recorder.Record(w => step(w, State(w, "s", kinds)));
        return Later(() =>
        {
            var (first, next) = (starts.Lines.Given, writer.Lines.Given);
            Do(0, Act.Kernel, count++);
            Name(writer.Lines.Names.Concat(starts.Lines.Names).Concat(writes).Append(link).Append(done));
            Add(2, starts);
            Do(2, Act.ClimbInOrder, link);
            for (var i = 0; i < kinds.Count; i++) Do(4, Act.StateOfParent, i, known[i], kinds[i], operands: first[i].Text);
            Add(4, writer);
            Do(2, Act.ClimbUp, link, done);
            for (var i = 0; i < kinds.Count; i++) Do(3, Act.StateAbove, i, known[i], kinds[i], operands: first[i].Text);
            Do(3, Act.AlongPath);
            Add(4, writer);
            for (var i = 0; i < kinds.Count; i++) Do(4, Act.KeepState, i, operands: next[i].Text);
            Do(4, Act.EndOfClimb, 0, done);
            Do(0, Act.EndOfKernel);
        }, [writer, starts]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children. It begins at rows without any and climbs, and whoever solves the last
    /// child of a row goes on with that row.
    /// </summary>
    /// <param name="fold">Combines what is known of the children before one with that one.</param>
    public KernelReads AddAscend(
        int link, int waits, int start, int members, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> fold, Action<KernelWriter, IReadOnlyList<Leaf>> step)
    {
        var starts = recorder.Record(begin);
        starts.Prefix = "b";
        var folding = recorder.Record(w => fold(w, State(w, "s", kinds), [.. kinds.Select((kind, i) => w.Named($"a{i}", kind))]));
        folding.Prefix = "f";
        var writer = recorder.Record(w => step(w, [.. kinds.Select((kind, i) => w.Named($"s{i}", kind))]));
        return Later(() =>
        {
            var (first, combined) = (starts.Lines.Given, folding.Lines.Given);
            Do(0, Act.Kernel, count++);
            Name(starts.Lines.Names.Concat(folding.Lines.Names).Concat(writer.Lines.Names).Concat(writes).Concat([link, waits, start, members]));
            Add(2, starts);
            Do(2, Act.AscendFrom, start);
            for (var i = 0; i < kinds.Count; i++) Do(3, Act.BeginState, i, operands: first[i].Text);
            Do(3, Act.OverChildren, start, members);
            for (var i = 0; i < kinds.Count; i++) Do(4, Act.StateOfChild, i, known[i], kinds[i]);
            Add(4, folding);
            for (var i = 0; i < kinds.Count; i++) Do(4, Act.KeepState, i, operands: combined[i].Text);
            EndBlock(3);

            // The names inside a block may be those outside it.
            Do(3, Act.Begin);
            Add(4, writer);
            Do(2, Act.EndOfAscend, link, waits);
            Do(0, Act.EndOfKernel);
        }, [starts, folding, writer]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children, whose states may be combined in any order. If parents come before
    /// or after all their children, one core goes over the rows once. Otherwise it climbs from those without children.
    /// </summary>
    /// <param name="step">Stores what a row has, given the number of its children's state, and gives the number of its own.</param>
    public KernelReads AddRise(int link, int words, IReadOnlyList<int> writes, int states, IReadOnlyList<int> combined, int start, Func<KernelWriter, Leaf, Leaf> step)
    {
        var writer = recorder.Record(w => [step(w, w.Named("state", Primitive.I32))]);
        const int Bits = 3;
        var table = Enumerable.Range(0, 1 << 2 * Bits).Select(i => (A: i >> Bits, B: i & (1 << Bits) - 1)).Select(p => p.A < states && p.B < states ? combined[p.A * states + p.B] : 0);
        return Later(() =>
        {
            var next = writer.Lines.Given[0];
            Do(0, Act.Kernel, count++);
            Name(writer.Lines.Names.Concat(writes).Concat([link, words]));
            Do(2, Act.NameCombined, operands: string.Join(", ", table));
            Do(2, Act.RiseInOrder, words);
            Add(4, writer);
            Do(4, Act.GiveToParent, link, words, operands: next.Text);
            Do(2, Act.RiseUp, words, start);
            Add(3, writer);
            Do(3, Act.EndOfRise, link, operands: next.Text);
            Do(0, Act.EndOfKernel);
        }, [writer]);
    }

    /// <summary>Gives a kernel's columns their names.</summary>
    void Name(IEnumerable<int> columns)
    {
        foreach (var column in columns.Distinct())
        {
            Do(2, Act.NameColumn, column, from: recorder.StoredAs(column));
            if (Indexes.Contains(column)) Do(2, Act.NameIndex, column);
        }
    }

    static string Text(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Adds a row function. One without results writes the bytes that it describes.</summary>
    void AddFunction(int number, KernelWriter function)
    {
        var results = function.Results!;
        if (results.Count <= 1)
        {
            Do(0, Act.Function, number, results.Count == 0 ? 1 : 0, results.FirstOrDefault());
        }
        else
        {
            Do(0, Act.FunctionOfSeveral);
            for (var i = 0; i < results.Count; i++) Do(0, i == 0 ? Act.FirstKind : Act.NextKind, kind: results[i]);
            Do(0, Act.EndOfKinds, number);
        }

        foreach (var leaf in function.Parameters) Do(0, Act.Parameter, kind: leaf.Kind, operands: leaf.Text);
        Do(0, Act.EndOfParameters);
        Name(function.Lines.Names);
        Add(2, function.Lines.Code);
        Do(0, Act.EndOfKernel);
    }
}
