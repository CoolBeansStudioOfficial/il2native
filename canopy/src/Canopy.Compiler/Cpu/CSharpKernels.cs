using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Cpu;

/// <summary>The CPU back end's kernels and row functions, as C# over columns.</summary>
/// <param name="storage">How each column is stored.</param>
sealed class CSharpKernels(Layouts layouts, IReadOnlyList<char> storage)
{
    readonly IReadOnlyList<char> storage = storage;
    readonly Dictionary<(string, string, string), CSharpFunction> functions = [];

    /// <summary>The tables that each row function reads, itself or through others.</summary>
    readonly Dictionary<string, IReadOnlyList<string>> tablesOf = [];

    readonly Dictionary<TableLayout, int> places = new(ReferenceEqualityComparer.Instance);
    readonly List<CodeLine> code = [];
    int count;

    /// <summary>The methods, named K0, K1 and so on.</summary>
    public IReadOnlyList<CodeLine> Code => code;

    void Do(int depth, Act act, int a = 0, int b = 0, Primitive kind = default, Primitive from = default, params Leaf[] operands) =>
        code.Add(new(act, depth, "", operands, kind, from, a, b));

    /// <summary>Adds what a writer wrote, inside so many blocks.</summary>
    void Add(int depth, IEnumerable<CodeLine> lines) => code.AddRange(lines.Select(l => l with { Depth = l.Depth + depth }));

    /// <summary>Ends a block and leaves a line free.</summary>
    void EndBlock(int depth)
    {
        Do(depth, Act.End);
        Do(0, Act.Blank);
    }

    /// <summary>Adds a kernel, and returns the columns and the row counts it reads.</summary>
    /// <param name="isUpdate">Whether it changes columns that exist already, in any place.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) Add(Action<KernelWriter> body, IReadOnlyList<int> writes, bool isUpdate = false)
    {
        var writer = new CSharpWriter(layouts, this);
        body(writer);
        Do(0, Act.Kernel, count++);
        Name(writer.OwnReads.Concat(writes));
        Add(2, writer.Arrays);
        Do(2, Act.FromFirst);
        if (!isUpdate && Vectors(body) is { } lines)
        {
            Do(2, Act.OverVectors);
            Add(3, lines);
            EndBlock(2);
        }

        Do(2, Act.OverRest);
        Add(3, writer.Code);
        if (writer.CanStop) Do(3, Act.NextLabel);
        Do(2, Act.End);
        Add(2, writer.Endings);
        Do(0, Act.EndOfKernel);
        return (writer.Reads, writer.Counts);
    }

    /// <summary>Adds a kernel that goes over the rows of several parts, one part after another.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddSweep(
        IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<int> marks, bool isCount)
    {
        var writers = parts.Select(p =>
        {
            var writer = new CSharpWriter(layouts, this);
            p.Body(writer);
            return writer;
        }).ToList();
        Do(0, Act.Kernel, count++);
        Name(writers.SelectMany(w => w.OwnReads).Concat(marks));
        Do(2, Act.NameBefore);
        if (isCount) Do(2, Act.NameNumber);
        for (var i = 0; i < parts.Count; i++)
        {
            Do(2, Act.EndOfPart, parts[i].Rows);
            Do(2, Act.OverPart);
            Add(3, writers[i].Code);
            EndBlock(2);
            if (isCount) Do(2, Act.AddNumber, marks[0], i);
            Do(2, Act.NextPart, parts[i].Rows);
        }

        Do(0, Act.EndOfKernel);
        return ([.. writers.SelectMany(w => w.Reads).Distinct()], [.. writers.SelectMany(w => w.Counts).Concat(parts.Select(p => p.Rows)).Distinct()]);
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
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts)
    {
        var spreads = Numbered(facts);
        var writers = parts.Select(p =>
        {
            var writer = new CSharpWriter(layouts, this) { Spreads = spreads };
            p.Body(writer);
            return writer;
        }).ToList();
        Declare(writers.SelectMany(w => w.OwnReads), facts);
        Do(2, Act.NameBefore);
        for (var i = 0; i < parts.Count; i++)
        {
            Do(2, Act.EndOfPart, parts[i].Rows);
            Do(2, Act.OverPart);
            Add(3, writers[i].Code);
            EndBlock(2);
            Do(2, Act.NextPart, parts[i].Rows);
        }

        Do(0, Act.EndOfKernel);
        return ([.. writers.SelectMany(w => w.Reads).Distinct()], [.. writers.SelectMany(w => w.Counts).Concat(parts.Select(p => p.Rows)).Concat(facts.Select(f => f.Rows)).Distinct()]);
    }

    /// <summary>Adds a kernel that goes on with one fact after another until none is left, or until it has looked at enough rows.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddPush(IReadOnlyList<Spreading> facts)
    {
        var spreads = Numbered(facts);
        var writers = facts.SelectMany(f => f.Uses).Where(u => u.Body is not null).ToDictionary(u => u, use =>
        {
            var writer = new CSharpWriter(layouts, this) { Spreads = spreads };
            use.Body!(writer);
            return writer;
        });
        List<int> lists = [.. facts.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)];
        Declare(writers.Values.SelectMany(w => w.OwnReads).Concat(lists), facts);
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
                    Add(5, writers[use].Code);
                }

                EndBlock(4);
            }

            Do(4, Act.Break);
        }

        Do(3, Act.End);
        Do(2, Act.End);
        Do(0, Act.EndOfKernel);
        return ([.. writers.Values.SelectMany(w => w.Reads).Concat(lists).Distinct()], [.. writers.Values.SelectMany(w => w.Counts).Concat(facts.Select(f => f.Rows)).Distinct()]);
    }

    /// <summary>
    /// Adds a merged kernel. Its body makes rows by giving a list of values for the columns that are written, inside
    /// whatever loops it began.
    /// </summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddStream(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, IReadOnlyList<int> changes)
    {
        var writer = new CSharpWriter(layouts, this);
        writer.Make(-1, body(writer), writes);
        writer.CloseLoops();
        Do(0, Act.Kernel, count++);
        Name(writer.OwnReads.Concat(changes));
        Add(2, writer.Arrays);
        for (var i = 0; i < writes.Count; i++) Do(2, Act.NameOnly, 0, i, from: StoredAs(writes[i]));
        Do(2, Act.NoneMade);
        if (changes.Count == 0 && writes.All(w => storage[w] == 'n') && Stream(body) is { } lines)
        {
            Do(2, Act.FromFirst);
            Do(2, Act.OverVectors);
            Add(3, lines);
            EndBlock(2);
            Do(2, Act.OverRest);
        }
        else Do(2, Act.OverAll);

        Add(3, writer.Code);
        EndBlock(2);
        Do(2, Act.GiveMade);
        Add(2, writer.Endings);
        Do(0, Act.EndOfKernel);
        return (writer.Reads, writer.Counts);
    }

    /// <summary>
    /// Adds a kernel of the general form. Its body goes over one row, or over the range of one, and changes the leaves
    /// that are carried.
    /// </summary>
    /// <param name="carried">The kinds of what is carried from outside, and how each begins at the very first row.</param>
    /// <param name="writes">The columns of each result, null for one that writes bytes, or none for one that stores its rows itself.</param>
    /// <param name="stored">The columns that results store themselves.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddAlong(
        IReadOnlyList<Primitive> carried, Func<KernelWriter, IReadOnlyList<Leaf>> begin, Action<CSharpWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<IReadOnlyList<int>?> writes, IReadOnlyCollection<int> stored)
    {
        var writer = new CSharpWriter(layouts, this);
        var starts = new CSharpWriter(layouts, this);
        var first = begin(starts);
        var variables = carried.Select((kind, i) => new Leaf($"s{i}", kind)).ToList();
        body(writer, variables);
        writer.CloseLoops();
        Do(0, Act.Kernel, count++);
        Name(writer.OwnReads.Concat(starts.OwnReads).Concat(stored));
        Add(2, writer.Arrays);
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
            for (var i = 0; i < columns.Count; i++) Do(2, Act.NameMade, r, i, from: StoredAs(columns[i]));
        }

        for (var i = 0; i < carried.Count; i++) Do(2, Act.TakeCarried, i, kind: carried[i]);
        if (first.Count > 0)
        {
            Do(2, Act.IfFirst);
            Add(3, starts.Code);
            for (var i = 0; i < first.Count; i++) Do(3, Act.KeepState, i, operands: first[i].Text);
            EndBlock(2);
        }

        Do(2, Act.OverAll);
        Add(3, writer.Code);
        EndBlock(2);
        for (var i = 0; i < carried.Count; i++) Do(2, Act.GiveCarried, i, kind: carried[i], operands: variables[i].Text);
        for (var r = 0; r < writes.Count; r++)
            if (writes[r] is { Count: > 0 })
                Do(2, Act.GiveResult, r);
        Add(2, writer.Endings);
        Do(0, Act.EndOfKernel);
        return ([.. writer.Reads.Concat(starts.Reads).Distinct()], [.. writer.Counts.Concat(starts.Counts).Distinct()]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their parents'. See <see cref="Canopy.Compiler.Division"/>'s command Climb.
    /// </summary>
    /// <param name="begin">What a row without a parent gets.</param>
    /// <param name="step">What is known after a row, from what is known before it. Stores what is wanted of both.</param>
    /// <param name="known">The columns of what is known after each row, which its children read.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddClimb(
        int link, int done, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> step)
    {
        var (starts, writer) = (new CSharpWriter(layouts, this) { Prefix = "b" }, new CSharpWriter(layouts, this));
        var first = begin(starts);
        var state = kinds.Select((kind, i) => new Leaf($"s{i}", kind)).ToList();
        var next = step(writer, state).Select(writer.Keep).ToList();
        Do(0, Act.Kernel, count++);
        Name(writer.OwnReads.Concat(starts.OwnReads).Concat(writes).Append(link).Append(done));
        Add(2, starts.Code);
        Do(2, Act.ClimbInOrder, link);
        for (var i = 0; i < kinds.Count; i++) Do(4, Act.StateOfParent, i, known[i], kinds[i], operands: first[i].Text);
        Add(4, writer.Code);
        Do(2, Act.ClimbUp, link, done);
        for (var i = 0; i < kinds.Count; i++) Do(3, Act.StateAbove, i, known[i], kinds[i], operands: first[i].Text);
        Do(3, Act.AlongPath);
        Add(4, writer.Code);
        for (var i = 0; i < kinds.Count; i++) Do(4, Act.KeepState, i, operands: next[i].Text);
        Do(4, Act.EndOfClimb, 0, done);
        Do(0, Act.EndOfKernel);
        return ([.. writer.Reads.Concat(starts.Reads).Distinct()], [.. writer.Counts.Concat(starts.Counts).Distinct()]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children. It begins at rows without any and climbs, and whoever solves the last
    /// child of a row goes on with that row.
    /// </summary>
    /// <param name="fold">Combines what is known of the children before one with that one.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddAscend(
        int link, int waits, int start, int members, IReadOnlyList<int> known, IReadOnlyList<int> writes, IReadOnlyList<Primitive> kinds,
        Func<KernelWriter, IReadOnlyList<Leaf>> begin, Func<KernelWriter, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>, IReadOnlyList<Leaf>> fold, Action<KernelWriter, IReadOnlyList<Leaf>> step)
    {
        CSharpWriter starts = new(layouts, this) { Prefix = "b" }, folding = new(layouts, this) { Prefix = "f" }, writer = new(layouts, this);
        var first = begin(starts);
        var state = kinds.Select((kind, i) => new Leaf($"s{i}", kind)).ToList();
        var combined = fold(folding, state, [.. kinds.Select((kind, i) => new Leaf($"a{i}", kind))]).Select(folding.Keep).ToList();
        step(writer, state);
        Do(0, Act.Kernel, count++);
        Name(starts.OwnReads.Concat(folding.OwnReads).Concat(writer.OwnReads).Concat(writes).Concat([link, waits, start, members]));
        Add(2, starts.Code);
        Do(2, Act.AscendFrom, start);
        for (var i = 0; i < kinds.Count; i++) Do(3, Act.BeginState, i, operands: first[i].Text);
        Do(3, Act.OverChildren, start, members);
        for (var i = 0; i < kinds.Count; i++) Do(4, Act.StateOfChild, i, known[i], kinds[i]);
        Add(4, folding.Code);
        for (var i = 0; i < kinds.Count; i++) Do(4, Act.KeepState, i, operands: combined[i].Text);
        EndBlock(3);

        // The names inside a block may be those outside it.
        Do(3, Act.Begin);
        Add(4, writer.Code);
        Do(2, Act.EndOfAscend, link, waits);
        Do(0, Act.EndOfKernel);
        CSharpWriter[] all = [starts, folding, writer];
        return ([.. all.SelectMany(w => w.Reads).Distinct()], [.. all.SelectMany(w => w.Counts).Distinct()]);
    }

    /// <summary>
    /// Adds a kernel that solves rows from their children, whose states may be combined in any order. If parents come before
    /// or after all their children, one core goes over the rows once. Otherwise it climbs from those without children.
    /// </summary>
    /// <param name="step">Stores what a row has, given the number of its children's state, and gives the number of its own.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddRise(
        int link, int words, IReadOnlyList<int> writes, int states, IReadOnlyList<int> combined, int start, Func<KernelWriter, Leaf, Leaf> step)
    {
        var writer = new CSharpWriter(layouts, this);
        var next = writer.Keep(step(writer, new("state", Primitive.I32)));
        const int Bits = 3;
        var table = Enumerable.Range(0, 1 << 2 * Bits).Select(i => (A: i >> Bits, B: i & (1 << Bits) - 1)).Select(p => p.A < states && p.B < states ? combined[p.A * states + p.B] : 0);
        Do(0, Act.Kernel, count++);
        Name(writer.OwnReads.Concat(writes).Concat([link, words]));
        Do(2, Act.NameCombined, operands: string.Join(", ", table));
        Do(2, Act.RiseInOrder, words);
        Add(4, writer.Code);
        Do(4, Act.GiveToParent, link, words, operands: next.Text);
        Do(2, Act.RiseUp, words, start);
        Add(3, writer.Code);
        Do(3, Act.EndOfRise, link, operands: next.Text);
        Do(0, Act.EndOfKernel);
        return (writer.Reads, writer.Counts);
    }

    /// <summary>Gives a kernel's columns their names.</summary>
    void Name(IEnumerable<int> columns)
    {
        foreach (var column in columns.Distinct())
        {
            Do(2, Act.NameColumn, column, from: StoredAs(column));
            if (Indexes.Contains(column)) Do(2, Act.NameIndex, column);
        }
    }

    /// <summary>The columns of starts whose places the runtime chooses.</summary>
    public HashSet<int> Indexes { get; } = [];

    /// <summary>What kind of number a column has.</summary>
    Primitive StoredAs(int column) => storage[column] switch { 'w' => Primitive.I64, 'b' or 's' => Primitive.U8, _ => Primitive.I32 };

    static string Text(int number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The same kernel for several rows at a time, some of which it keeps and puts next to each other. Whether a row is kept cannot be
    /// foreseen, and here nothing depends on that but where the next ones go.
    /// </summary>
    IReadOnlyList<CodeLine>? Stream(Func<KernelWriter, IReadOnlyList<Leaf>> body) => Vectors(w =>
    {
        var values = body(w);
        ((VectorWriter)w).Make(values);
    });

    /// <summary>The same kernel for several rows at a time, or null if it has operations without a vector form.</summary>
    IReadOnlyList<CodeLine>? Vectors(Action<KernelWriter> body)
    {
        var writer = new VectorWriter(layouts, storage);
        try
        {
            body(writer);
        }
        catch (VectorWriter.NoVectorForm)
        {
            return null;
        }

        // Rows that are written from their own number need it as a vector.
        return writer.Code.Any(l => l.Operands.Any(o => o.Text == VectorWriter.Rows)) ? [new(Act.VectorRows, 0, "", []), .. writer.Code] : writer.Code;
    }

    /// <summary>A row function, written once for each choice of the facts its sets come from, and for each place that the facts it reads are in.</summary>
    CSharpFunction Function(Function function, IReadOnlyList<Value> arguments) =>
        Method(function, arguments, layouts.Leaves(function.Result), (writer, parameters) => writer.Write(function, parameters));

    /// <summary>A row function that writes the bytes it describes.</summary>
    CSharpFunction Written(Description description, IReadOnlyList<Value> arguments) =>
        Method(description, arguments, [], (writer, parameters) => writer.Write(description, parameters));

    CSharpFunction Method(RowFunction function, IReadOnlyList<Value> arguments, IReadOnlyList<Primitive> results, Action<CSharpWriter, IReadOnlyList<Value>> write)
    {
        if (!tablesOf.TryGetValue(function.Name, out var read)) tablesOf.Add(function.Name, read = [.. Checks.Dependencies.TablesReadBy(function, layouts.RowFunction, name => layouts.Tables[name].Table)]);

        // Facts are somewhere else once the repeat that makes them has ended.
        var from = read.Where(layouts.Tables.ContainsKey).Select(name => layouts.Tables[name]).Select(t => places.TryGetValue(t, out var place) ? place : places[t] = places.Count);
        var key = (function.Name, string.Join(",", arguments.Select(a => a.Set)), string.Join(",", from));
        if (functions.TryGetValue(key, out var known)) return known;
        var writer = new CSharpWriter(layouts, this);
        var parameters = arguments.Select((a, i) => new Value(
            function.Parameters[i].Type,
            [.. layouts.Leaves(function.Parameters[i].Type).Select((kind, j) => new Leaf($"p{i}_{j}", kind))], a.Set)).ToList();
        write(writer, parameters);
        var number = functions.Count;
        functions.Add(key, known = new(number, writer.Reads));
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

        foreach (var leaf in parameters.SelectMany(p => p.Leaves)) Do(0, Act.Parameter, kind: leaf.Kind, operands: leaf.Text);
        Do(0, Act.EndOfParameters);
        Add(2, writer.Code);
        Do(0, Act.EndOfKernel);
        return known;
    }

    sealed record CSharpFunction(int Number, IReadOnlyCollection<int> Reads);

    public sealed class CSharpWriter(Layouts layouts, CSharpKernels kernels) : KernelWriter(layouts)
    {
        bool inFunction;

        /// <summary>The columns this kernel reads itself.</summary>
        public SortedSet<int> OwnReads { get; } = [];

        /// <summary>What declares the arrays, before the loop over rows.</summary>
        public List<CodeLine> Arrays { get; } = [];

        /// <summary>What a core does after its last row.</summary>
        public List<CodeLine> Endings { get; } = [];

        /// <summary>Whether the kernel can leave a row from within a loop.</summary>
        public bool CanStop { get; private set; }

        public override string NewArray(int count)
        {
            var name = NewName();
            Arrays.Add(new(Act.NewArray, 0, name, [], A: count));
            return name;
        }

        // Reading what is there first keeps cores from taking a place from each other for nothing.

        public override void Mark(int column, Leaf row) => Do(Act.Mark, [row.Text], a: column);

        public override void Raise(int column, Leaf row, Leaf word, bool isSmallest) =>
            Do(isSmallest ? Act.Lower : Act.Raise, [row.Text, Let(word.Text, Primitive.U32)], a: column);

        public override void Claim(int isThere, IReadOnlyList<int> columns, Leaf row, IReadOnlyList<Leaf> parts, bool isOnce, string problem)
        {
            if (isOnce)
            {
                StoreAt(columns, parts, row);
                if (isThere >= 0) Do(Act.SetOne, [row.Text], a: isThere);
                return;
            }

            if (isThere < 0)
            {
                Do(Act.ClaimOne, [row.Text, parts[0].Text, problem], parts[0].Kind, a: columns[0], b: IsWide(columns[0]));
                return;
            }

            Do(Act.Claim, [row.Text], a: isThere);
            for (var i = 0; i < columns.Count; i++) Do(Act.ClaimColumn, [row.Text, parts[i].Text], parts[i].Kind, a: columns[i], b: IsWide(columns[i]));
            Do(Act.EndOfClaim, [row.Text], a: isThere);
            if (columns.Count == 0) return;
            Do(Act.ElseClaimed);
            for (var i = 0; i < columns.Count; i++) Do(i == 0 ? Act.Differs : Act.NextDiffers, [row.Text, parts[i].Text], parts[i].Kind, a: columns[i], b: IsWide(columns[i]));
            Do(Act.EndOfDiffers, problem);
        }

        int IsWide(int column) => kernels.storage[column] == 'w' ? 1 : 0;

        public override void AddTo(int column, Leaf row, Leaf amount)
        {
            var name = NewName();
            Arrays.Add(new(Act.NewSums, 0, name, [], A: column));
            Do(Act.AddTo, name, row.Text, amount.Text);
            Endings.Add(new(Act.FinishSums, 0, "", [name]));
        }

        public override Leaf IsSampled(Leaf row) => Compute(Act.IsSampled, Primitive.Bool, [row.Text]);

        public override void StopRow()
        {
            CanStop = true;
            Do(Act.StopRow);
        }

        public override Leaf Await(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            return Compute(Act.Await, Primitive.I32, [row.Text], a: column);
        }

        public override Leaf TakeOne(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            return Compute(Act.TakeOne, Primitive.I32, [row.Text], a: column);
        }

        protected override Leaf Row => new("i", Primitive.I32);

        public void Write(Function function, IReadOnlyList<Value> parameters)
        {
            inFunction = true;
            WriteFunction(function, parameters);
        }

        public void Write(Description description, IReadOnlyList<Value> parameters)
        {
            inFunction = true;
            for (var i = 0; i < parameters.Count; i++) Define(description.Parameters[i].Id, parameters[i]);
            Write(0, description.Pieces);
        }

        protected override Leaf Literal(Primitive kind, string value)
        {
            const string Bits = "global::System.BitConverter";
            return new(kind switch
            {
                Primitive.Bool => value == "0" ? "false" : value,
                Primitive.F32 => value == "0" ? "0f" : $"{Bits}.UInt32BitsToSingle({value}u)",
                Primitive.F64 => value == "0" ? "0d" : $"{Bits}.UInt64BitsToDouble({value}ul)",
                Primitive.I32 => value == "-2147483648" ? "int.MinValue" : Signed(value),
                Primitive.U32 => value + "u",
                Primitive.I64 => value == "-9223372036854775808" ? "long.MinValue" : Signed(value + "L"),
                Primitive.U64 => value + "ul",
                Primitive.I8 => $"(sbyte){Signed(value)}",
                Primitive.U8 => $"(byte){Signed(value)}",
                Primitive.I16 => $"(short){Signed(value)}",
                _ => $"(ushort){Signed(value)}",
            }, kind);
        }

        static string Signed(string value) => value.StartsWith("-", StringComparison.Ordinal) ? $"({value})" : value;

        protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
        {
            if (!inFunction) OwnReads.Add(column);
            return Compute(Act.Load, kind, [row], kernels.StoredAs(column), column, inFunction ? 2 : mayBeMissing ? 1 : 0);
        }

        protected override Leaf LoadRowCount(int rows) => Compute(Act.RowCount, Primitive.I32, [], a: rows);

        protected override void StoreColumn(int column, string place, Leaf value) => Do(Act.Store, [place, value.Text], value.Kind, a: column, b: IsWide(column));

        protected override Leaf Has(int grown, IReadOnlyList<Leaf> words)
        {
            var result = Compute(Act.Has, Primitive.Bool, [], a: grown);
            foreach (var word in words) Do(Act.NextWord, word.Text);
            Do(Act.EndOfCall);
            return result;
        }

        protected override Leaf LoadBit(int column, Leaf row)
        {
            OwnReads.Add(column);
            return Compute(Act.HasBit, Primitive.Bool, [row.Text], a: column);
        }

        /// <summary>Which number each fact has while it spreads, by its bits, or -1 if nothing waits for it.</summary>
        public IReadOnlyDictionary<int, (int Fact, Spreading Spreads)> Spreads { get; init; } = new Dictionary<int, (int, Spreading)>();

        public override void SetBit(Leaf condition, int column, Leaf row) => Do(Act.Reach, [condition.Text, row.Text], a: column, b: Spreads[column].Fact);

        public override Leaf Member => new("at", Primitive.I32);

        public override void SetWord(Leaf condition, int bits, Leaf row, Leaf word) =>
            Do(Spreads[bits].Spreads.IsSmallest ? Act.SpreadLower : Act.SpreadRaise, [condition.Text, row.Text, Text(Spreads[bits].Spreads.Words), word.Text], a: bits, b: Spreads[bits].Fact);

        /// <summary>Adds a row to one result, or to the only one if that is -1.</summary>
        public void Make(int result, IReadOnlyList<Leaf> values, IReadOnlyList<int> writes)
        {
            Do(Act.Grow, [], a: result);
            for (var i = 0; i < writes.Count; i++) Do(Act.GrowColumn, [], from: kernels.StoredAs(writes[i]), a: result, b: i);
            Do(Act.EndOfGrow);
            for (var i = 0; i < writes.Count; i++) Do(Act.StoreMade, [values[i].Text], values[i].Kind, kernels.StoredAs(writes[i]), result, i);
            Do(Act.CountMade, [], a: result);
        }

        /// <summary>Writes pieces of bytes to one result of the general form.</summary>
        public void Write(int result, IEnumerable<Piece> pieces)
        {
            foreach (var piece in pieces)
                switch (piece)
                {
                    case TextPiece text: Do(Act.WriteText, [Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text.Text, true)], a: result); break;
                    case CallPiece call:
                        var arguments = call.Arguments.Select(Evaluate).ToList();
                        var called = kernels.Written(Layouts.Description(call.Description), arguments);
                        Reads.UnionWith(called.Reads);
                        Do(Act.WriteCall, [], a: called.Number, b: result);
                        foreach (var leaf in arguments.SelectMany(a => a.Leaves)) Do(Act.NextOperand, leaf.Text);
                        Do(Act.EndOfCall);
                        break;
                    case FixedPiece number: Do(Act.WriteFixed, [Evaluate(number.Value).Only.Text], a: result, b: number.Size); break;
                    case LebPiece leb: Do(leb.Signed ? Act.WriteSigned : Act.WriteUnsigned, [Evaluate(leb.Value).Only.Text], a: result); break;
                    case RangePiece range:
                        var (bytes, input) = (Evaluate(range.Bytes), Layouts.Tables[Reading.Model.Bytes.Name].Columns[0][0]);
                        Reads.Add(input);
                        OwnReads.Add(input);
                        Do(Act.WriteRange, [bytes.Leaves[0].Text, bytes.Leaves[1].Text], from: inFunction ? Primitive.U8 : default, a: result, b: input);
                        break;
                    case ChoosePiece choose: When(Evaluate(choose.Condition).Only, () => Write(result, choose.IfTrue), () => Write(result, choose.IfFalse)); break;
                    default: throw new NotSupportedException(piece.GetType().Name);
                }
        }

        public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets)
        {
            var result = Compute(Act.Bucket, Primitive.I32, []);
            HashOf(words);
            Do(Act.EndOfBucket, buckets.Text);
            return result;
        }

        void HashOf(IReadOnlyList<Leaf> words)
        {
            foreach (var _ in words) Do(Act.Hash);
            Do(Act.NoHash);
            foreach (var word in words) Do(Act.Hashed, word.Text);
        }

        public override Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets)
        {
            if (!kernels.Indexes.Contains(start)) return Bucket(words, buckets);
            var result = Compute(Act.Place, Primitive.I32, [], a: start);
            for (var i = 0; i < words.Count; i++) Do(i == 0 ? Act.FirstWord : Act.NextWord, words[i].Text);
            Do(Act.EndOfCall);
            return result;
        }

        public override Leaf HasKey(int start, int members, Leaf at, IReadOnlyList<Leaf> words)
        {
            Reads.Add(members);
            OwnReads.Add(members);
            var result = Compute(Act.HasKey, Primitive.Bool, [at.Text], a: start, b: members);
            foreach (var word in words) Do(Act.NextWord, word.Text);
            Do(Act.EndOfCall);
            return result;
        }

        public override Leaf RowOf(int start, int members, Leaf at)
        {
            if (!kernels.Indexes.Contains(start)) return base.RowOf(start, members, at);
            Reads.Add(members);
            OwnReads.Add(members);
            return Compute(Act.RowOf, Primitive.I32, [at.Text], a: start, b: members);
        }

        protected override void BeginAlong(string row, int heads, int next, IReadOnlyList<Leaf> words)
        {
            OwnReads.Add(heads);
            OwnReads.Add(next);
            BeginLoop(Act.OverChain, row, a: heads);
            HashOf(words);
            BeginLoop(Act.EndOfChain, row, a: heads, b: next);
        }

        protected override void BeginAlongSet(string row, int next, Leaf start, Leaf isUnknown, Leaf everything)
        {
            OwnReads.Add(next);
            BeginLoop(Act.OverSet, row, [start.Text, isUnknown.Text, everything.Text], next, isUnknown.Text == "false" ? 0 : 1);
        }

        void BeginLoop(Act act, string row, IReadOnlyList<Leaf>? operands = null, int a = 0, int b = 0) => Add(new(act, 0, row, operands ?? [], A: a, B: b));

        public override void CountRow(Leaf condition, int column, int part) => Do(Act.CountRow, condition.Text);

        protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) => Compute(Act.Choose, ifTrue.Kind, [condition.Text, ifTrue.Text, ifFalse.Text]);

        protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result) => Compute(Act.Unary, result, [value.Text], value.Kind, (int)kind);

        protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result) => Compute(Act.Binary, result, [left.Text, right.Text], left.Kind, (int)kind);

        protected override Leaf Convert(Leaf value, Primitive to) => Compute(Act.Convert, to, [value.Text], value.Kind);

        protected override IReadOnlyList<Leaf> WordsOf(Leaf value) =>
            [.. (Layouts.IsWide(value.Kind) ? (int[])[1, 2] : [0]).Select(which => Compute(Act.Word, Primitive.U32, [value.Text], value.Kind, which))];

        protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned)
        {
            var name = Compute(Act.Leb, Primitive.I32, [value.Text], a: isSigned ? 1 : 0).Text;
            return
            [
                new($"{name}.Length", Primitive.I32), new($"{name}.First", Primitive.I32), new($"{name}.Second", Primitive.I32),
                new($"{name}.Third", Primitive.I32),
            ];
        }

        protected override string Let(string value, Primitive kind) => Compute(Act.Copy, kind, [value]).Text;

        protected override string Variable(string? value, Primitive kind) => Compute(value is null ? Act.Declare : Act.Copy, kind, value is null ? [] : [value]).Text;

        protected override Value Call(Function function, IReadOnlyList<Value> arguments)
        {
            var called = kernels.Function(function, arguments);
            foreach (var column in called.Reads) Reads.Add(column);
            var result = Layouts.Leaves(function.Result);
            var name = Compute(Act.Call, default, [], a: called.Number).Text;
            foreach (var leaf in arguments.SelectMany(a => a.Leaves)) Do(Act.NextOperand, leaf.Text);
            Do(Act.EndOfCall);
            return new(function.Result, [.. result.Select((kind, i) => new Leaf(result.Count == 1 ? name : $"{name}.Item{i + 1}", kind))]);
        }

        protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves)
        {
            if (leaves.Count == 1)
            {
                Do(Act.Return, leaves[0].Text);
                return;
            }

            Do(Act.ReturnAll);
            for (var i = 0; i < leaves.Count; i++) Do(i == 0 ? Act.FirstOperand : Act.NextOperand, leaves[i].Text);
            Do(Act.EndOfCall);
        }
    }
}
