using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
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

    static string Lines(KernelWriter writer) => string.Concat(((CudaWriter)writer).Body.Select(l => "    " + l + "\n"));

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
        foreach (var column in pointers) declared.Append($"own {PointerOf(column)} c{column};\n");
        foreach (var column in sizes) declared.Append($"own uint n{column};\n");
        declared.Append(own).Append(called).Append("void find_columns() {\n");
        foreach (var column in pointers) declared.Append($"    c{column} = ({PointerOf(column)})state[slots + {2 * column}u];\n");
        foreach (var column in sizes) declared.Append($"    n{column} = (uint)(state[slots + {2 * column + 1}u] / {SizeOf(column)}ul);\n");
        kernels.Add(declared.Append("}\n").Append(text).ToString());
    }

    int SizeOf(int column) => storage[column] switch { 'w' => 8, 'b' or 's' => 1, _ => 4 };

    string PointerOf(int column) => storage[column] switch { 'w' => "ulong*", 'b' or 's' => "byte*", _ => "uint*" };

    const string Find = "find_columns();";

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

    public override IReadOnlyList<string> Finish(int counts) => [.. kernels.Select(k => PtxWriter.Write($"const uint slots = {FirstCount + counts}u;\n{k}"))];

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
        var type = result.Count == 1 ? CudaWriter.Type(result[0]) : $"R{number}";
        var writer = new CudaWriter(layouts, this);
        writer.Write(function, parameters, type);
        functions.Add(key, known = new($"F{number}", type, writer.Reads));
        if (result.Count > 1) called.Append($"struct R{number} {{ {string.Concat(result.Select((kind, i) => $"{CudaWriter.Type(kind)} v{i}; "))}}};\n");
        var list = string.Join(", ", parameters.SelectMany(p => p.Leaves).Select(l => $"{CudaWriter.Type(l.Kind)} {l.Text}"));
        called.Append($"{type} F{number}({list}) {{\n{Lines(writer)}}}\n");
        return known;
    }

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
                var slots_ = (ulong*)c{{layout.Slots}};
                var hash = {{held.Select((_, i) => i).Aggregate("0u", (hash, i) => $"hash_word({hash}, w{i})")}};
                var place = hash % size;
                while (true) {
                    var other = slots_[place];
                    if (other == 0xfffffffffffffffful) { return false; }
                    var row = (uint)other;
                    if ((uint)(other >> 32) == hash && {{string.Join(" && ", held.Select((column, i) => $"c{column}[row] == w{i}"))}}) { return true; }
                    place += 1u;
                    if (place == size) { place = 0u; }
                }
                return false;
            }

            """);
    }

    sealed record CudaFunction(string Name, string Type, IReadOnlyCollection<int> Reads);

    sealed class CudaWriter(Layouts layouts, CudaKernels kernels) : KernelWriter(layouts)
    {
        string? resultType;

        public IReadOnlyList<string> Body => Lines;

        protected override Leaf Row => new("i", Primitive.I32);

        public void Write(Function function, IReadOnlyList<Value> parameters, string result)
        {
            resultType = result;
            WriteFunction(function, parameters);
        }

        public static string Type(Primitive kind) => kind switch
        {
            Primitive.Bool => "bool",
            Primitive.I8 or Primitive.I16 or Primitive.I32 => "int",
            Primitive.I64 => "long",
            Primitive.U64 => "ulong",
            Primitive.F32 => "float",
            Primitive.F64 => "double",
            _ => "uint",
        };

        static bool IsSigned(Primitive kind) => kind is Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64;

        protected override string TypeName(Primitive kind) => Type(kind);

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

        string Place(int column)
        {
            kernels.pointers.Add(column);
            return $"c{column}";
        }

        string Size(int column)
        {
            kernels.sizes.Add(column);
            return $"n{column}";
        }

        protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
        {
            var stored = kernels.storage[column];
            var value = $"{Place(column)}[{row}]";
            if (mayBeMissing || (stored is 'b' or 's' && resultType is not null) || stored == 'b') value = $"((uint){row} < {Size(column)} ? {value} : {(stored == 'w' ? "0ul" : "0u")})";
            if (stored == 'w' && !Layouts.IsWide(kind)) return Fitted($"(uint){value}", kind);
            return new(kind switch
            {
                Primitive.Bool => $"({value} != 0u)",
                Primitive.F32 => $"as_float({value})",
                Primitive.F64 => $"as_double({value})",
                _ => $"({Type(kind)}){value}",
            }, kind);
        }

        /// <summary>The low bits of a number as a small one.</summary>
        static Leaf Fitted(string value, Primitive kind) => new(kind switch
        {
            Primitive.Bool => $"({value} != 0u)",
            Primitive.I8 => $"(sbyte)({value})",
            Primitive.U8 => $"(byte)({value})",
            Primitive.I16 => $"(short)({value})",
            Primitive.U16 => $"(ushort)({value})",
            _ => $"({Type(kind)})({value})",
        }, kind);

        protected override Leaf LoadRowCount(int rows) => new($"(int){CountAt(rows)}", Primitive.I32);

        protected override void StoreColumn(int column, string place, Leaf value) =>
            Line($"{Place(column)}[{place}] = {Stored(column, value)};");

        string Stored(int column, Leaf value) => kernels.storage[column] == 'w' ? WideOf(value) : WordOf(value);

        /// <summary>Stores the words of a key, and gives their hash.</summary>
        public string Store(IReadOnlyList<int> columns, IReadOnlyList<Leaf> words)
        {
            for (var i = 0; i < words.Count; i++) Store(columns[i], words[i]);
            return Let(HashOf(words), Primitive.U32);
        }

        /// <summary>Keeps what a row makes for later.</summary>
        public void Keep(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values)
        {
            for (var i = 0; i < values.Count; i++) Line($"x{i} = {Stored(columns[i], values[i])};");
            CountMade();
        }

        static string HashOf(IReadOnlyList<Leaf> words) => words.Aggregate("0u", (hash, word) => $"hash_word({hash}, {WordOf(word)})");

        protected override string HeadOf(int heads, IReadOnlyList<Leaf> words) => $"(int){Place(heads)}[{HashOf(words)} % {Size(heads)}]";

        protected override string NextOf(int next, string row) => $"(int){Place(next)}[{row}]";

        protected override string NextOfSet(int next, string row, Leaf isUnknown, Leaf everything) =>
            $"({isUnknown.Text} ? ({row} + 1 < {everything.Text} ? {row} + 1 : -1) : (int){Place(next)}[{row}])";

        protected override string LoopText => "while (true) {";

        public override string NewArray(int count)
        {
            var name = NewName();
            Line($"int {name}[{count}];");
            return name;
        }

        public override void StopRow() => Line("return;");

        public override Leaf Await(int column, Leaf row)
        {
            Reads.Add(column);
            var name = Variable("-1", Primitive.I32);
            Line($"for (uint i_ = 0u; i_ < 65536u && {row.Text} >= 0 && {name} < 0; i_++) {{ {name} = (int)read(&{Place(column)}[{row.Text}]); }}");
            return new(name, Primitive.I32);
        }

        public override Leaf TakeOne(int column, Leaf row)
        {
            Reads.Add(column);
            return new(Let($"(int)atomicAdd(&{Place(column)}[{row.Text}], none)", Primitive.I32), Primitive.I32);
        }

        public override void Mark(int column, Leaf row) => Line($"{Place(column)}[{row.Text}] = 1u;");

        public override void Raise(int column, Leaf row, Leaf word, bool isSmallest) =>
            Line($"{(isSmallest ? "atomicMin" : "atomicMax")}(&{Place(column)}[{row.Text}], {WordOf(word)});");

        public override void AddTo(int column, Leaf row, Leaf amount) => Line($"atomicAdd(&{Place(column)}[{row.Text}], {WideOf(amount)});");

        public override Leaf IsSampled(Leaf row) => new(Let($"is_sampled({row.Text})", Primitive.Bool), Primitive.Bool);

        public override void CountMade() => Line("made += 1u;");

        public override void StoreMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => StoreAt(columns, values, new("made", Primitive.U32));

        protected override string SkipText(bool isInLoop) => isInLoop ? "continue;" : "return;";

        public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) =>
            new(Let($"(int)({HashOf(words)} % max((uint){buckets.Text}, 1u))", Primitive.I32), Primitive.I32);

        protected override Leaf Has(int grown, IReadOnlyList<Leaf> words)
        {
            var layout = Layouts.Tables.Values.First(t => t.Grown == grown);
            Reads.Add(layout.Slots);
            Reads.UnionWith(layout.Held);
            kernels.AddHas(layout);
            return new($"has{grown}({string.Join(", ", words.Select(WordOf))})", Primitive.Bool);
        }

        protected override Leaf LoadBit(int column, Leaf row) =>
            new($"((uint){row.Text} / 32u < {Size(column)} ? (({Place(column)}[(uint){row.Text} >> 5] >> ((uint){row.Text} & 31u)) & 1u) != 0u : false)", Primitive.Bool);

        public override void SetBit(Leaf condition, int column, Leaf row) => Line($"if ({condition.Text}) {{ mark{column}((uint){row.Text}); }}");

        public override Leaf Member => new("(int)place", Primitive.I32);

        public override void SetWord(Leaf condition, int bits, Leaf row, Leaf word) =>
            Line($"if ({condition.Text}) {{ mark{bits}((uint){row.Text}, {WordOf(word)}); }}");

        public override void CountRow(Leaf condition, int column, int part) => Line($"if ({condition.Text}) {{ number{part} += 1u; }}");

        /// <summary>The low 32 bits of a number.</summary>
        static string WordOf(Leaf value) => value.Kind switch
        {
            Primitive.F32 => $"as_uint({value.Text})",
            Primitive.F64 => $"(uint)as_ulong({value.Text})",
            Primitive.U8 or Primitive.U16 or Primitive.U32 => value.Text,
            _ => $"(uint){value.Text}",
        };

        static string WideOf(Leaf value) => value.Kind switch
        {
            Primitive.F64 => $"as_ulong({value.Text})",
            Primitive.F32 => $"(ulong)as_uint({value.Text})",
            Primitive.U64 => value.Text,
            _ => IsSigned(value.Kind) ? $"(ulong)(long){value.Text}" : $"(ulong){value.Text}",
        };

        protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) => new($"({condition.Text} ? {ifTrue.Text} : {ifFalse.Text})", ifTrue.Kind);

        protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result)
        {
            var text = value.Text;
            var isWide = Layouts.IsWide(value.Kind);
            return kind switch
            {
                UnaryKind.Not => new($"!{text}", result),
                UnaryKind.Negate when result is Primitive.F32 or Primitive.F64 => new($"-{text}", result),
                UnaryKind.Negate => Fitted($"-{text}", result),
                UnaryKind.Complement => Fitted($"~{text}", result),
                _ => new($"{kind switch { UnaryKind.PopCount => "popc", UnaryKind.LeadingZeros => "clz", _ => "ctz" }}({(isWide ? text : WordOf(value))})", result),
            };
        }

        protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result)
        {
            var (a, b, type) = (left.Text, right.Text, left.Kind);
            var compared = kind switch
            {
                BinaryKind.Equal => "==", BinaryKind.NotEqual => "!=", BinaryKind.Less => "<", BinaryKind.LessOrEqual => "<=", BinaryKind.Greater => ">",
                BinaryKind.GreaterOrEqual => ">=", _ => null,
            };
            if (compared is not null) return new($"({a} {compared} {b})", result);
            if (type == Primitive.Bool) return new($"({a} {kind switch { BinaryKind.And => "&&", BinaryKind.Or => "||", BinaryKind.Xor => "!=", _ => throw new NotSupportedException(kind.ToString()) }} {b})", result);
            var suffix = type switch { Primitive.I64 => "i64", Primitive.U64 => "u64", Primitive.F32 => "f32", Primitive.F64 => "f64", _ => IsSigned(type) ? "i32" : "u32" };
            if (type is Primitive.F32 or Primitive.F64)
                return new($"{kind switch { BinaryKind.Add => "add", BinaryKind.Subtract => "sub", BinaryKind.Multiply => "mul", BinaryKind.Divide => "div", _ => throw new NotSupportedException(kind.ToString()) }}_{suffix}({a}, {b})", result);

            var isWide = Layouts.IsWide(type);
            var by = $"({WordOf(right)} & {(isWide ? 63 : 31)}u)";
            var bits = isWide ? $"(ulong){a}" : $"(uint){a}";
            var text = kind switch
            {
                BinaryKind.And => $"{a} & {b}",
                BinaryKind.Or => $"{a} | {b}",
                BinaryKind.Xor => $"{a} ^ {b}",
                BinaryKind.Add => $"{a} + {b}",
                BinaryKind.Subtract => $"{a} - {b}",
                BinaryKind.Multiply => $"{a} * {b}",
                BinaryKind.Divide => $"{a} / {b}",
                BinaryKind.Remainder => $"{a} % {b}",
                BinaryKind.Min => $"min({a}, {b})",
                BinaryKind.Max => $"max({a}, {b})",
                BinaryKind.AddSaturating or BinaryKind.SubtractSaturating when type is Primitive.I32 or Primitive.U32 || isWide => $"{(kind == BinaryKind.AddSaturating ? "add" : "sub")}_sat_{suffix}({a}, {b})",
                BinaryKind.AddSaturating or BinaryKind.SubtractSaturating => Clamped(),
                BinaryKind.ShiftLeft => $"{a} << {by}",
                BinaryKind.ShiftRight => $"{a} >> {by}",
                BinaryKind.ShiftRightUnsigned => $"{bits} >> {by}",
                BinaryKind.RotateLeft => $"rotl{(isWide ? 64 : 32)}({bits}, {WordOf(right)})",
                BinaryKind.RotateRight => $"rotl{(isWide ? 64 : 32)}({bits}, 0u - {WordOf(right)})",
                _ => throw new NotSupportedException(kind.ToString()),
            };
            return Fitted(text, result);

            string Clamped()
            {
                var (least, most) = type switch { Primitive.I8 => (-128, 127), Primitive.U8 => (0, 255), Primitive.I16 => (-32768, 32767), _ => (0, 65535) };
                return $"min(max((int){a} {(kind == BinaryKind.AddSaturating ? "+" : "-")} (int){b}, {least}), {most})";
            }
        }

        protected override Leaf Convert(Leaf value, Primitive to)
        {
            var (from, text) = (value.Kind, value.Text);
            if (from == to) return value;
            if (from == Primitive.F32)
            {
                var wide = new Leaf(Let($"f64_from_f32({text})", Primitive.F64), Primitive.F64);
                return to == Primitive.F64 ? wide : Convert(wide, to);
            }

            if (from == Primitive.F64)
                return to switch
                {
                    Primitive.F32 => new($"f32_from_f64({text})", to),
                    Primitive.I64 => new($"i64_from_f64({text})", to),
                    Primitive.U64 => new($"u64_from_f64({text})", to),
                    Primitive.U32 => new($"u32_from_f64({text})", to),
                    _ => Fitted($"i32_from_f64({text})", to),
                };
            return to is Primitive.F32 or Primitive.F64 ? new($"({Type(to)}){text}", to) : Fitted(text, to);
        }

        protected override IReadOnlyList<Leaf> WordsOf(Leaf value)
        {
            var wide = value.Kind == Primitive.F64 ? $"as_ulong({value.Text})" : $"(ulong){value.Text}";
            IReadOnlyList<string> words = value.Kind switch
            {
                Primitive.U64 => [$"(uint)({wide} >> 32)", $"(uint){wide}"],
                Primitive.I64 or Primitive.F64 => [$"(uint)({wide} >> 32) ^ 0x80000000u", $"(uint){wide}"],
                Primitive.F32 or Primitive.I8 or Primitive.I16 or Primitive.I32 => [$"{WordOf(value)} ^ 0x80000000u"],
                _ => [WordOf(value)],
            };
            return [.. words.Select(w => new Leaf(Let(w, Primitive.U32), Primitive.U32))];
        }

        protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned)
        {
            var name = NewName();
            Line($"var {name} = leb_of({WideOf(value)}, {(isSigned ? "true" : "false")});");
            return
            [
                new($"{name}.size", Primitive.I32), new($"{name}.first", Primitive.U32), new($"{name}.second", Primitive.U32),
                new($"{name}.third", Primitive.U32),
            ];
        }

        protected override string Let(string value, Primitive kind) => Variable(value, kind);

        protected override string Variable(string? value, Primitive kind)
        {
            var name = NewName();
            Line(value is null ? $"{Type(kind)} {name};" : $"{Type(kind)} {name} = {value};");
            return name;
        }

        protected override void While(string condition) => Line($"while ({condition}) {{");

        protected override string For(string counter, int count) => $"for (int {counter} = 0; {counter} < {count}; {counter}++) {{";

        protected override Value Call(Function function, IReadOnlyList<Value> arguments)
        {
            var called = kernels.Function(function, arguments);
            foreach (var column in called.Reads) Reads.Add(column);
            var result = Layouts.Leaves(function.Result);
            var name = NewName();
            Line($"{called.Type} {name} = {called.Name}({string.Join(", ", arguments.SelectMany(a => a.Leaves).Select(l => l.Text))});");
            return new(function.Result, [.. result.Select((kind, i) => new Leaf(result.Count == 1 ? name : $"{name}.v{i}", kind))]);
        }

        protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves) =>
            Line(leaves.Count == 1 ? $"return {leaves[0].Text};" : $"{{ {resultType} result_; {string.Concat(leaves.Select((l, i) => $"result_.v{i} = {l.Text}; "))}return result_; }}");
    }
}
