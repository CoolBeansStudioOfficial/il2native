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
sealed partial class CudaKernels(KernelRecorder recorder) : CardKernels
{
    /// <summary>Where row counts begin in the state. <c>Canopy.Cuda.CudaState</c> has the same number.</summary>
    const int FirstCount = 16;

    /// <summary>What writes each kernel once the lines of all bodies are there.</summary>
    readonly List<Action> later = [];
    readonly List<string> kernels = [];

    // The kernel being written: its functions, by the numbers of their bodies, and the sets, columns and sizes that it needs.
    readonly Dictionary<int, int> functions = [];
    readonly HashSet<int> sets = [];
    readonly SortedSet<int> pointers = [];
    readonly SortedSet<int> sizes = [];
    StringBuilder called = new();
    int names;

    /// <summary>Columns that other threads write while the kernel runs. A thread must not remember what it has read of them.</summary>
    readonly HashSet<int> live = [];

    void Begin()
    {
        live.Clear();
        functions.Clear();
        sets.Clear();
        pointers.Clear();
        sizes.Clear();
        called = new();
    }

    static string CountAt(int rows) => $"state[{FirstCount + rows}u]";

    /// <summary>What writers wrote and other pieces that are no text yet, by the numbers that stand for them in a kernel.</summary>
    readonly List<IReadOnlyList<CodeLine>> pieces = [];

    /// <summary>Puts what a body does into a kernel's text, with the functions that it calls.</summary>
    string Lines(KernelWriter body, int number = 0) => Piece([.. Code(body, number)]);

    /// <summary>What a body does, with the functions that it calls among those of the kernel.</summary>
    IReadOnlyList<CodeLine> Code(KernelWriter body, int number = 0)
    {
        pointers.UnionWith(body.Lines.Names);
        sizes.UnionWith(body.Lines.Sizes);
        foreach (var set in body.Lines.Sets) AddHas(recorder.Sets[set]);
        foreach (var function in body.Lines.Functions) AddFunction(function);
        return [.. body.Lines.Code.Select(l => l with { Depth = l.Depth + 1, A = l.Do == Act.Call ? functions[l.A] : l.Do == Act.ReturnAll ? number : l.A })];
    }

    string Piece(params CodeLine[] lines)
    {
        pieces.Add(lines);
        return $"§{pieces.Count - 1}§";
    }

    /// <summary>A kernel's text, with its pieces where their numbers are.</summary>
    IReadOnlyList<CodeLine> Whole(string text) =>
        [.. text.Split('§').SelectMany((part, i) => i % 2 == 1 ? pieces[int.Parse(part, System.Globalization.CultureInfo.InvariantCulture)] : part.Length == 0 ? [] : (CodeLine[])[new(Act.Put, 0, "", [part])])];

    KernelReads Later(Action kernel, IEnumerable<KernelWriter> parts, params IEnumerable<int> counts)
    {
        later.Add(() =>
        {
            Begin();
            kernel();
        });
        return recorder.Bodies.ReadsOf(parts, counts);
    }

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

    int SizeOf(int column) => recorder.StoredAs(column) switch { Primitive.I64 => 8, Primitive.U8 => 1, _ => 4 };

    string PointerOf(int column) => (live.Contains(column) ? "live " : "") + recorder.StoredAs(column) switch { Primitive.I64 => "ulong*", Primitive.U8 => "byte*", _ => "uint*" };

    const string Find = "find_columns();";

    /// <summary>Of how many columns a thread keeps the places in registers.</summary>
    const int MostKept = 40;

    public override KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = recorder.Record(body);
        return Later(() =>
        {
            pointers.UnionWith(writes);
            Finish("", $"void each(uint row) {{\n    var i = (int)row;\n{Lines(writer)}}}\n{CudaLibrary.RowsOf(CountAt(rows), before: Find)}");
        }, [writer]);
    }

    public override KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows, IReadOnlyList<int>? changes = null, bool isShared = false)
    {
        var writer = recorder.Record(body, changes);
        return Later(() =>
        {
            pointers.UnionWith(writes.Concat(changes ?? []));
            var first = string.Concat(writes.Select(c => $"    c{c}[row] = {(recorder.IsWide(c) ? "0ul" : "0u")};\n"));
            Finish("", $"void each(uint row) {{\n    var i = (int)row;\n{first}{Lines(writer)}}}\n{CudaLibrary.RowsOf(CountAt(rows), before: Find)}");
        }, [writer]);
    }

    public override (KernelReads Counting, KernelReads Storing) AddEmplace(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int sizes, int rows)
    {
        const string Made = "own uint made;\n";

        // The first says at once where the rows of each begin. Its script says where the total goes, and where the places are.
        var counting = recorder.Record(w =>
        {
            body(w);
            w.CountMade();
        });
        var counted = Later(() => Finish(Made, $"void each(int i) {{\n{Lines(counting)}}}\n" + CudaLibrary.Chain(
            CountAt(rows), "made = 0u; each((int)row); return made;", "words(2u)[row] = place;", "state[arg(1u)] = total;", before: Find)), [counting]);

        var storing = recorder.Record(w =>
        {
            w.StoreMade(writes, body(w));
            w.CountMade();
        });
        return (counted, Later(() =>
        {
            pointers.UnionWith(writes);
            Finish(Made, $"void make(int i) {{\n{Lines(storing)}}}\nvoid each(uint row) {{ made = words(0u)[row]; make((int)row); }}\n{CudaLibrary.RowsOf(CountAt(rows), before: Find)}");
        }, [storing]));
    }

    /// <summary>
    /// Adds a kernel that makes at most one row from each. What it makes is kept in registers until it is known where it goes, so
    /// everything is read and computed once.
    /// </summary>
    public KernelReads AddCompact(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = recorder.Record(w => w.KeepMade(writes, body(w)));
        return Later(() =>
        {
            pointers.UnionWith(writes);
            var kinds = writes.Select(c => recorder.IsWide(c) ? "ulong" : "uint").ToList();
            var words = kinds.Sum(k => k == "ulong" ? 2 : 1);
            var each = words <= 2 ? 8 : words <= 6 ? 4 : words <= 12 ? 2 : 1;
            var own = "own uint made;\n" + string.Concat(kinds.Select((k, n) => $"own {k} x{n};\n"));
            Finish(own, $"void each(int i) {{\n{Lines(writer)}}}\n" + CudaLibrary.Chain(
                CountAt(rows), "made = 0u; each((int)row); return made;",
                $"if (value != 0u) {{ {string.Concat(writes.Select((c, n) => $"c{c}[place] = x{n}; "))}}}", "state[arg(1u)] = total;",
                isFlag: true, each, before: Find,
                keep: j => string.Concat(kinds.Select((_, n) => $"var k{j}_{n} = x{n}; ")), give: j => string.Concat(kinds.Select((_, n) => $"x{n} = k{j}_{n}; "))));
        }, [writer]);
    }

    public override (bool LeavesOut, bool GoesOver) IsPartial(Action<KernelWriter> body)
    {
        var writer = recorder.Try(body);
        return (writer.HasRequired, writer.GoesOver);
    }

    public override KernelReads AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next)
    {
        var writer = recorder.Record(w => [w.StoreKey(columns, words(w))]);
        return Later(() =>
        {
            pointers.UnionWith([.. columns, heads, next]);
            sizes.Add(heads);
            Finish("", $$"""
                void each(uint place) {
                    var row = place + (uint)at(1u);
                    var i = (int)row;
                {{Lines(writer)}}    c{{next}}[row] = atomicExchange(&c{{heads}}[{{writer.Lines.Given[0].Text}} % n{{heads}}], row);
                }

                """ + CudaLibrary.RowsOf("at(0u)", before: Find));
        }, [writer]);
    }

    /// <summary>A function that goes on with a row of whichever part it is in.</summary>
    string Parts(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<KernelWriter> writers)
    {
        var text = new StringBuilder("void each(uint number) {\n    var row = number;\n");
        foreach (var (part, writer) in parts.Zip(writers))
            text.Append($"    if (row < (uint){CountAt(part.Rows)}) {{\n        var i = (int)row;\n{Lines(writer)}        return;\n    }}\n    row -= (uint){CountAt(part.Rows)};\n");
        return text.Append("}\n").ToString();
    }

    public override KernelReads AddCount(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, int numbers, int rows)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return Later(() =>
        {
            var body = Parts(parts, writers);
            pointers.Add(numbers);

            // Every thread counts for itself, and at the end one of each warp adds what all of them found.
            var own = string.Concat(parts.Select((_, p) => $"own uint number{p};\n"));
            var after = string.Concat(parts.Select((_, p) => $"number{p} = shuffle(warp_sum(number{p}), 31u); if (lane == 0u && number{p} != 0u) {{ atomicAdd(&c{numbers}[{p}], number{p}); }}\n"));
            Finish(own, body + CudaLibrary.RowsOf(CountAt(rows), after, Find));
        }, writers, parts.Select(p => p.Rows));
    }

    public override IReadOnlyList<string> Finish(int counts)
    {
        foreach (var kernel in later) kernel();
        return [.. Generation.CudaWriter.Write([.. kernels.Select(k => Whole($"const uint slots = {FirstCount + counts}u;\n{k}"))]).Select(PtxWriter.Write)];
    }

    /// <summary>Adds a row function and those that it calls, unless the kernel has it already.</summary>
    void AddFunction(int body)
    {
        if (functions.ContainsKey(body)) return;
        var function = recorder.Bodies[body];
        var number = names++;
        var lines = Lines(function, number);
        functions.Add(body, number);
        var result = function.Results!;
        if (result.Count > 1) called.Append($"struct R{number} {{ {string.Concat(result.Select((kind, i) => $"{TypeOf(kind)} v{i}; "))}}};\n");
        var list = string.Join(", ", function.Parameters.Select(l => $"{TypeOf(l.Kind)} {l.Text}"));
        called.Append($"{(result.Count == 1 ? TypeOf(result[0]) : $"R{number}")} F{number}({list}) {{\n{lines}}}\n");
    }

    string TypeOf(Primitive kind) => Piece(new CodeLine(Act.PutType, 0, "", [], kind));

    /// <summary>The function that says whether a growing set has a member. A place holds the whole hash of what it is for, and the row.</summary>
    void AddHas(TableLayout layout)
    {
        if (!sets.Add(layout.Grown)) return;
        pointers.UnionWith([.. layout.Held, layout.Slots]);
        sizes.Add(layout.Slots);
        var held = layout.Held;
        called.Append($"bool has{layout.Grown}(").Append(string.Join(", ", held.Select((_, i) => $"uint w{i}"))).Append($$"""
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
}
