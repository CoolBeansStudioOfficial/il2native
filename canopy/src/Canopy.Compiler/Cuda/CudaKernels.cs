using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernels. They are written in the C that <see cref="CudaText"/> reads, and leave as PTX. A column is a pointer to its values, 64-bit
/// numbers and <c>double</c> are the card's own, and the threads of a warp work together.
/// </summary>
/// <param name="storage">How each column is stored.</param>
sealed partial class CudaKernels(Layouts layouts, IReadOnlyList<char> storage) : CardKernels
{
    /// <summary>Where row counts begin in the state. <c>Canopy.Cuda.CudaState</c> has the same number.</summary>
    const int FirstCount = 16;

    readonly IReadOnlyList<char> storage = storage;
    readonly List<string> kernels = [];

    // The kernel being written: its functions, and the columns and sizes that it needs.
    readonly Dictionary<(string, string), CudaFunction> functions = [];
    readonly SortedSet<int> pointers = [];
    readonly SortedSet<int> sizes = [];
    StringBuilder called = new();
    int names;

    void Begin()
    {
        functions.Clear();
        pointers.Clear();
        sizes.Clear();
        called = new();
    }

    static string CountAt(int rows) => $"state[{FirstCount + rows}u]";

    /// <summary>What writers wrote and other pieces that are no text yet, by the numbers that stand for them in a kernel.</summary>
    readonly List<IReadOnlyList<CodeLine>> pieces = [];

    /// <summary>Puts what a writer wrote into a kernel's text.</summary>
    string Lines(KernelWriter writer) => Piece([.. writer.Code.Select(l => l with { Depth = l.Depth + 1 })]);

    string Piece(params CodeLine[] lines)
    {
        pieces.Add(lines);
        return $"§{pieces.Count - 1}§";
    }

    /// <summary>A kernel's text, with its pieces where their numbers are.</summary>
    IReadOnlyList<CodeLine> Whole(string text) =>
        [.. text.Split('§').SelectMany((part, i) => i % 2 == 1 ? pieces[int.Parse(part, System.Globalization.CultureInfo.InvariantCulture)] : part.Length == 0 ? [] : (CodeLine[])[new(Act.Put, 0, "", [part])])];

    CudaWriter Written(Action<KernelWriter> body)
    {
        var writer = new CudaWriter(layouts, this);
        body(writer);
        writer.CloseLoops();
        return writer;
    }

    static KernelReads ReadsOf(IEnumerable<KernelWriter> writers, params int[] counts) =>
        new([.. writers.SelectMany(w => w.Reads).Distinct()], [.. writers.SelectMany(w => w.Counts).Concat(counts).Distinct()]);

    /// <summary>Finishes a kernel: declares where its columns are, and finds that once for each thread.</summary>
    void Finish(string own, string text)
    {
        var declared = new StringBuilder();
        string Place(int column) => $"({PointerOf(column)})state[slots + {2 * column}u]";
        string Size(int column) => $"(uint)(state[slots + {2 * column + 1}u] >> {SizeOf(column) switch { 8 => 3, 4 => 2, _ => 0 }}u)";

        // There are not registers enough for very many. Reading again where a column is takes less than putting that aside.
        var areKept = pointers.Count <= MostKept;
        foreach (var column in pointers) declared.Append(areKept ? $"own {PointerOf(column)} c{column};\n" : $"const ulong c{column} = {Place(column)};\n");
        foreach (var column in sizes) declared.Append(areKept ? $"own uint n{column};\n" : $"const uint n{column} = {Size(column)};\n");
        declared.Append(own).Append(called).Append("void find_columns() {\n");
        foreach (var column in areKept ? pointers : []) declared.Append($"    c{column} = {Place(column)};\n");
        foreach (var column in areKept ? sizes : []) declared.Append($"    n{column} = {Size(column)};\n");
        kernels.Add(declared.Append("}\n").Append(text).ToString());
    }

    int SizeOf(int column) => storage[column] switch { 'w' => 8, 'b' or 's' => 1, _ => 4 };

    string PointerOf(int column) => (live.Contains(column) ? "live " : "") + storage[column] switch { 'w' => "ulong*", 'b' or 's' => "byte*", _ => "uint*" };

    const string Find = "find_columns();";

    /// <summary>Of how many columns a thread keeps the places in registers.</summary>
    const int MostKept = 40;

    public override KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        Begin();
        var writer = Written(body);
        pointers.UnionWith(writes);
        Finish("", $"void each(uint row) {{\n    var i = (int)row;\n{Lines(writer)}}}\n{CudaLibrary.RowsOf(CountAt(rows), before: Find)}");
        return ReadsOf([writer]);
    }

    public override KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows, IReadOnlyList<int>? changes = null, bool isShared = false)
    {
        Begin();
        var writer = Written(body);
        pointers.UnionWith(writes.Concat(changes ?? []));
        var first = string.Concat(writes.Select(c => $"    c{c}[row] = {(storage[c] == 'w' ? "0ul" : "0u")};\n"));
        Finish("", $"void each(uint row) {{\n    var i = (int)row;\n{first}{Lines(writer)}}}\n{CudaLibrary.RowsOf(CountAt(rows), before: Find)}");
        return ReadsOf([writer]);
    }

    public override (KernelReads Counting, KernelReads Storing) AddEmplace(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int sizes, int rows)
    {
        const string Made = "own uint made;\n";

        // The first says at once where the rows of each begin. Its script says where the total goes, and where the places are.
        Begin();
        var counting = Written(w =>
        {
            body(w);
            w.CountMade();
        });
        Finish(Made, $"void each(int i) {{\n{Lines(counting)}}}\n" + CudaLibrary.Chain(
            CountAt(rows), "made = 0u; each((int)row); return made;", "words(2u)[row] = place;", "state[arg(1u)] = total;", before: Find));

        Begin();
        var storing = Written(w =>
        {
            w.StoreMade(writes, body(w));
            w.CountMade();
        });
        pointers.UnionWith(writes);
        Finish(Made, $"void make(int i) {{\n{Lines(storing)}}}\nvoid each(uint row) {{ made = words(0u)[row]; make((int)row); }}\n{CudaLibrary.RowsOf(CountAt(rows), before: Find)}");
        return (ReadsOf([counting]), ReadsOf([storing]));
    }

    /// <summary>
    /// Adds a kernel that makes at most one row from each. What it makes is kept in registers until it is known where it goes, so
    /// everything is read and computed once.
    /// </summary>
    public KernelReads AddCompact(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int rows)
    {
        Begin();
        var writer = new CudaWriter(layouts, this);
        writer.Keep(writes, body(writer));
        writer.CloseLoops();
        pointers.UnionWith(writes);
        var kinds = writes.Select(c => storage[c] == 'w' ? "ulong" : "uint").ToList();
        var words = kinds.Sum(k => k == "ulong" ? 2 : 1);
        var each = words <= 2 ? 8 : words <= 6 ? 4 : words <= 12 ? 2 : 1;
        var own = "own uint made;\n" + string.Concat(kinds.Select((k, n) => $"own {k} x{n};\n"));
        Finish(own, $"void each(int i) {{\n{Lines(writer)}}}\n" + CudaLibrary.Chain(
            CountAt(rows), "made = 0u; each((int)row); return made;",
            $"if (value != 0u) {{ {string.Concat(writes.Select((c, n) => $"c{c}[place] = x{n}; "))}}}", "state[arg(1u)] = total;",
            isFlag: true, each, before: Find,
            keep: j => string.Concat(kinds.Select((_, n) => $"var k{j}_{n} = x{n}; ")), give: j => string.Concat(kinds.Select((_, n) => $"x{n} = k{j}_{n}; "))));
        return ReadsOf([writer]);
    }

    public override (bool LeavesOut, bool GoesOver) IsPartial(Action<KernelWriter> body)
    {
        var (before, functionsBefore, pointersBefore, sizesBefore) = (called, functions.ToList(), pointers.ToList(), sizes.ToList());
        Begin();
        var writer = new CudaWriter(layouts, this);
        body(writer);
        var result = (writer.HasRequired, writer.IsInLoop);
        Begin();
        called = before;
        foreach (var known in functionsBefore) functions.Add(known.Key, known.Value);
        pointers.UnionWith(pointersBefore);
        sizes.UnionWith(sizesBefore);
        return result;
    }

    public override KernelReads AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next)
    {
        Begin();
        var writer = new CudaWriter(layouts, this);
        var hash = writer.Store(columns, words(writer));
        pointers.UnionWith([.. columns, heads, next]);
        sizes.Add(heads);
        Finish("", $$"""
            void each(uint place) {
                var row = place + (uint)at(1u);
                var i = (int)row;
            {{Lines(writer)}}    c{{next}}[row] = atomicExchange(&c{{heads}}[{{hash}} % n{{heads}}], row);
            }

            """ + CudaLibrary.RowsOf("at(0u)", before: Find));
        return ReadsOf([writer]);
    }

    /// <summary>A function that goes on with a row of whichever part it is in.</summary>
    string Parts(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, List<CudaWriter> writers)
    {
        var text = new StringBuilder("void each(uint number) {\n    var row = number;\n");
        foreach (var part in parts)
        {
            var writer = Written(part.Body);
            writers.Add(writer);
            text.Append($"    if (row < (uint){CountAt(part.Rows)}) {{\n        var i = (int)row;\n{Lines(writer)}        return;\n    }}\n    row -= (uint){CountAt(part.Rows)};\n");
        }

        return text.Append("}\n").ToString();
    }

    public override KernelReads AddCount(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, int numbers, int rows)
    {
        Begin();
        var writers = new List<CudaWriter>();
        var body = Parts(parts, writers);
        pointers.Add(numbers);

        // Every thread counts for itself, and at the end one of each warp adds what all of them found.
        var own = string.Concat(parts.Select((_, p) => $"own uint number{p};\n"));
        var after = string.Concat(parts.Select((_, p) => $"number{p} = shuffle(warp_sum(number{p}), 31u); if (lane == 0u && number{p} != 0u) {{ atomicAdd(&c{numbers}[{p}], number{p}); }}\n"));
        Finish(own, body + CudaLibrary.RowsOf(CountAt(rows), after, Find));
        return ReadsOf(writers, [.. parts.Select(p => p.Rows)]);
    }

    public override IReadOnlyList<string> Finish(int counts) => [.. Generation.CudaWriter.Write([.. kernels.Select(k => Whole($"const uint slots = {FirstCount + counts}u;\n{k}"))]).Select(PtxWriter.Write)];

    /// <summary>A row function, written once for each choice of the facts its sets come from.</summary>
    CudaFunction Function(Function function, IReadOnlyList<Value> arguments)
    {
        var key = (function.Name, string.Join(",", arguments.Select(a => a.Set)));
        if (functions.TryGetValue(key, out var known)) return known;
        var parameters = arguments.Select((a, i) => new Value(
            function.Parameters[i].Type,
            [.. layouts.Leaves(function.Parameters[i].Type).Select((kind, j) => new Leaf($"p{i}_{j}", kind))], a.Set)).ToList();
        var result = layouts.Leaves(function.Result);
        var number = names++;
        var writer = new CudaWriter(layouts, this);
        writer.Write(function, parameters, number);
        functions.Add(key, known = new(number, writer.Reads));
        if (result.Count > 1) called.Append($"struct R{number} {{ {string.Concat(result.Select((kind, i) => $"{TypeOf(kind)} v{i}; "))}}};\n");
        var list = string.Join(", ", parameters.SelectMany(p => p.Leaves).Select(l => $"{TypeOf(l.Kind)} {l.Text}"));
        called.Append($"{(result.Count == 1 ? TypeOf(result[0]) : $"R{number}")} F{number}({list}) {{\n{Lines(writer)}}}\n");
        return known;
    }

    string TypeOf(Primitive kind) => Piece(new CodeLine(Act.PutType, 0, "", [], kind));

    /// <summary>The function that says whether a growing set has a member. A place holds the whole hash of what it is for, and the row.</summary>
    void AddHas(TableLayout layout)
    {
        var name = $"bool has{layout.Grown}(";
        pointers.UnionWith([.. layout.Held, layout.Slots]);
        sizes.Add(layout.Slots);
        if (called.ToString().Contains(name)) return;
        var held = layout.Held;
        called.Append(name).Append(string.Join(", ", held.Select((_, i) => $"uint w{i}"))).Append($$"""
            ) {
                var size = n{{layout.Slots}} / 2u;
                if (size == 0u) { return false; }
                var slots_ = ({{(live.Contains(layout.Slots) ? "live " : "")}}ulong*)c{{layout.Slots}};
                var hash = {{held.Select((_, i) => i).Aggregate("0u", (hash, i) => $"hash_word({hash}, w{i})")}};
                var place = hash % size;
                while (true) {
                    var other = slots_[place];
                    if (other == 0xfffffffffffffffful) { return false; }
                    var row = (uint)other;
                    if ((uint)(other >> 32) == hash && row < 0xfffffffeu && {{string.Join(" && ", held.Select((column, i) => $"c{column}[row] == w{i}"))}}) { return true; }
                    place += 1u;
                    if (place == size) { place = 0u; }
                }
                return false;
            }

            """);
    }

    sealed record CudaFunction(int Number, IReadOnlyCollection<int> Reads);

    sealed class CudaWriter(Layouts layouts, CudaKernels kernels) : KernelWriter(layouts)
    {
        /// <summary>The number of the function that this is, or -1 in a kernel.</summary>
        int function = -1;

        protected override Leaf Row => new("i", Primitive.I32);

        public void Write(Function function, IReadOnlyList<Value> parameters, int number)
        {
            this.function = number;
            WriteFunction(function, parameters);
        }

        /// <summary>A number. One with a fraction is given as its bits.</summary>
        protected override Leaf Literal(Primitive kind, string value) => new(kind switch
        {
            Primitive.Bool => value is "0" or "false" ? "false" : "true",
            Primitive.I8 or Primitive.I16 or Primitive.I32 => value,
            Primitive.I64 => $"{value}l",
            Primitive.U64 => $"{value}ul",
            Primitive.F32 => $"as_float((uint){value}l)",
            Primitive.F64 => $"as_double((ulong){value}{(value[0] == '-' ? "l" : "ul")})",
            _ => $"{value}u",
        }, kind);

        // What a kernel needs to know of a column.

        int Place(int column)
        {
            kernels.pointers.Add(column);
            return column;
        }

        int Size(int column)
        {
            kernels.sizes.Add(column);
            return Place(column);
        }

        int IsWide(int column) => kernels.storage[column] == 'w' ? 1 : 0;

        protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
        {
            var stored = kernels.storage[column];
            var isChecked = mayBeMissing || stored == 'b' || (stored == 's' && function >= 0);
            return Compute(Act.Load, kind, [row], stored switch { 'w' => Primitive.I64, 'b' or 's' => Primitive.U8, _ => Primitive.I32 }, isChecked ? Size(column) : Place(column), isChecked ? 1 : 0);
        }

        protected override Leaf LoadRowCount(int rows) => Compute(Act.RowCount, Primitive.I32, [], a: rows);

        protected override void StoreColumn(int column, string place, Leaf value) => Do(Act.Store, [place, value], a: Place(column), b: IsWide(column));

        /// <summary>Whether columns may have less room than there are places. What has no room is not stored.</summary>
        public bool ChecksRoom { get; init; }

        public override void StoreAt(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values, Leaf place)
        {
            if (!ChecksRoom || columns.Count == 0) base.StoreAt(columns, values, place);
            else When(new($"((uint){place.Text} < n{Size(columns[0])})", Primitive.Bool), () => base.StoreAt(columns, values, place));
        }

        /// <summary>Stores the words of a key, and gives their hash.</summary>
        public string Store(IReadOnlyList<int> columns, IReadOnlyList<Leaf> words)
        {
            for (var i = 0; i < words.Count; i++) Store(columns[i], words[i]);
            var name = NewName();
            Add(new(Act.HashedKey, 0, name, [], Primitive.U32));
            HashOf(words);
            Do(Act.EndOfLine);
            return name;
        }

        /// <summary>Keeps what a row makes for later.</summary>
        public void Keep(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values)
        {
            for (var i = 0; i < values.Count; i++) Do(Act.KeepMade, [values[i]], a: i, b: IsWide(columns[i]));
            CountMade();
        }

        /// <summary>Keeps a fact in registers, and says into which table it goes.</summary>
        public override void Insert(int fact, IReadOnlyList<Leaf> values, IReadOnlyList<Leaf> words)
        {
            var kept = kernels.kept[fact];
            for (var i = 0; i < values.Count; i++) Do(Act.KeepMade, [values[i]], a: kept.Values[i], b: IsWide(kept.Columns[i]));
            for (var i = 0; i < words.Count; i++) Do(Act.KeepMade, [words[i]], a: kept.Words[i], b: 0);
            Do(Act.Put, $"target = {fact}u;\n");
        }

        public override void Go(Leaf start, Leaf count) => Do(Act.Put, $"next_first = (uint){start.Text}; next_count = {count.Text} > 0 ? (uint){count.Text} : 0u;\n");

        public override void Follow(Leaf first) => Do(Act.Put, $"next_first = (uint){first.Text}; next_count = {first.Text} >= 0 ? 1u : 0u;\n");

        public override void CountFor(int number) => Do(Act.Put, $"made_by = {number}u;\n");

        void HashOf(IReadOnlyList<Leaf> words)
        {
            foreach (var _ in words) Do(Act.Hash);
            Do(Act.NoHash);
            foreach (var word in words) Do(Act.Hashed, word);
        }

        protected override void BeginAlong(string row, int heads, int next, IReadOnlyList<Leaf> words)
        {
            Add(new(Act.OverChain, 0, row, [], A: Size(heads)));
            HashOf(words);
            Add(new(Act.EndOfChain, 0, row, [], A: heads, B: Place(next)));
        }

        public override Leaf FirstOf(int heads, IReadOnlyList<Leaf> words) => ColumnAt(heads, Bucket(words, new($"n{Size(heads)}", Primitive.U32)));

        protected override void BeginAlongSet(string row, int next, Leaf start, Leaf isUnknown, Leaf everything) => Add(new(Act.OverSet, 0, row, [start, isUnknown, everything], A: Place(next)));

        public override string NewArray(int count)
        {
            var name = NewName();
            Add(new(Act.NewArray, 0, name, [], A: count));
            return name;
        }

        public override void StopRow() => Do(Act.StopRow);

        public override Leaf Await(int column, Leaf row)
        {
            Reads.Add(column);
            var name = Variable("-1", Primitive.I32);
            Do(Act.AwaitRow, [name, row], a: Place(column));
            return new(name, Primitive.I32);
        }

        public override Leaf TakeOne(int column, Leaf row)
        {
            Reads.Add(column);
            return Compute(Act.TakeOne, Primitive.I32, [row], a: Place(column));
        }

        public override void Mark(int column, Leaf row) => Do(Act.Mark, [row], a: Place(column));

        public override void Raise(int column, Leaf row, Leaf word, bool isSmallest) => Do(isSmallest ? Act.Lower : Act.Raise, [row, word], a: Place(column));

        public override void AddTo(int column, Leaf row, Leaf amount) => Do(Act.AddTo, [row, amount], a: Place(column));

        public override Leaf IsSampled(Leaf row) => Compute(Act.IsSampled, Primitive.Bool, [row]);

        public override void CountMade() => Do(Act.CountMade);

        public override void StoreMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => StoreAt(columns, values, new("made", Primitive.U32));

        protected override string SkipText(bool isInLoop) => isInLoop ? "continue;" : "return;";

        public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets)
        {
            var result = Compute(Act.Bucket, Primitive.I32, []);
            HashOf(words);
            Do(Act.EndOfBucket, buckets);
            return result;
        }

        protected override Leaf Has(int grown, IReadOnlyList<Leaf> words)
        {
            var layout = Layouts.Tables.Values.First(t => t.Grown == grown);
            Reads.Add(layout.Slots);
            Reads.UnionWith(layout.Held);
            kernels.AddHas(layout);
            var result = Compute(Act.Has, Primitive.Bool, [], a: grown);
            for (var i = 0; i < words.Count; i++) Do(i == 0 ? Act.FirstWord : Act.NextWord, words[i]);
            Do(Act.EndOfCall);
            return result;
        }

        protected override Leaf LoadBit(int column, Leaf row) => Compute(Act.HasBit, Primitive.Bool, [row], a: Size(column));

        public override void SetBit(Leaf condition, int column, Leaf row) => Do(Act.Reach, [condition, row], a: column);

        public override Leaf Member => new("(int)place", Primitive.I32);

        public override void SetWord(Leaf condition, int bits, Leaf row, Leaf word) => Do(Act.SpreadLower, [condition, row, word], a: bits);

        public override void CountRow(Leaf condition, int column, int part) => Do(Act.CountRow, [condition], a: column, b: part);

        protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) => Compute(Act.Choose, ifTrue.Kind, [condition, ifTrue, ifFalse]);

        protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result) => Compute(Act.Unary, result, [value], a: (int)kind);

        protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result) => Compute(Act.Binary, result, [left, right], a: (int)kind);

        protected override Leaf Convert(Leaf value, Primitive to)
        {
            if (value.Kind == to) return value;
            if (value.Kind != Primitive.F32) return Compute(Act.Convert, to, [value]);
            var wide = Compute(Act.Convert, Primitive.F64, [value]);
            return to == Primitive.F64 ? wide : Convert(wide, to);
        }

        protected override IReadOnlyList<Leaf> WordsOf(Leaf value) =>
            [.. (Layouts.IsWide(value.Kind) ? (int[])[1, 2] : [0]).Select(which => Compute(Act.Word, Primitive.U32, [value], a: which))];

        protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned)
        {
            var name = Compute(Act.Leb, Primitive.I32, [value], a: isSigned ? 1 : 0).Text;
            return
            [
                new($"{name}.size", Primitive.I32), new($"{name}.first", Primitive.U32), new($"{name}.second", Primitive.U32),
                new($"{name}.third", Primitive.U32),
            ];
        }

        protected override string Let(string value, Primitive kind) => Compute(Act.Copy, kind, [value]).Text;

        protected override string Variable(string? value, Primitive kind) => Compute(value is null ? Act.Declare : Act.Vary, kind, value is null ? [] : [value]).Text;

        protected override Value Call(Function function, IReadOnlyList<Value> arguments)
        {
            var called = kernels.Function(function, arguments);
            foreach (var column in called.Reads) Reads.Add(column);
            var result = Layouts.Leaves(function.Result);
            var name = Compute(Act.Call, result[0], [], a: called.Number, b: result.Count == 1 ? 0 : 1).Text;
            var leaves = arguments.SelectMany(a => a.Leaves).ToList();
            for (var i = 0; i < leaves.Count; i++) Do(i == 0 ? Act.FirstOperand : Act.NextOperand, leaves[i]);
            Do(Act.EndOfCall);
            return new(function.Result, [.. result.Select((kind, i) => new Leaf(result.Count == 1 ? name : $"{name}.v{i}", kind))]);
        }

        protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves)
        {
            if (leaves.Count == 1)
            {
                Do(Act.Return, leaves[0]);
                return;
            }

            Do(Act.ReturnAll, [], a: function);
            for (var i = 0; i < leaves.Count; i++) Do(Act.ReturnField, [leaves[i]], a: i);
            Do(Act.EndOfLine, [], a: 1);
        }
    }
}
