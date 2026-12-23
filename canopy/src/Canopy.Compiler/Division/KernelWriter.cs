using System.Globalization;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>One number, bool or reference inside a kernel: a leaf of something that the kernel computes.</summary>
readonly record struct Leaf(Ref<Quantity> Of, int Number, Primitive Kind);

/// <summary>What all kernels of a division have in common.</summary>
/// <param name="storage">How each column is stored.</param>
sealed class KernelRecorder(Bodies bodies, Layouts layouts, IReadOnlyList<char> storage, Target target)
{
    readonly Dictionary<string, List<KernelWriter>> functions = [];

    public Bodies Bodies => bodies;

    public Layouts Layouts => layouts;

    public Target Target => target;

    /// <summary>The columns of starts that numbers may find their place in without a hash.</summary>
    public HashSet<int> Indexes { get; } = [];

    /// <summary>The growing sets in which kernels look for something, by their numbers.</summary>
    public Dictionary<int, TableLayout> Sets { get; } = [];

    public Primitive StoredAs(int column) => storage[column] switch { 'w' => Primitive.I64, 'b' or 's' => Primitive.U8, _ => Primitive.I32 };

    public bool IsWide(int column) => storage[column] == 'w';

    public bool IsText(int column) => storage[column] == 'b';

    /// <summary>What a body does, for a kernel or a part of one.</summary>
    /// <param name="changes">The columns that the kernel changes in any place, so that it matters when it reads them.</param>
    /// <param name="mayBeVectors">Whether it may do several rows at a time.</param>
    /// <param name="spreads">Which facts it lets spread, by their bits, and the number of each.</param>
    public KernelWriter Record(
        Func<KernelWriter, IReadOnlyList<Leaf>> body, IEnumerable<int>? changes = null, bool mayBeVectors = false, IReadOnlyDictionary<int, (int Fact, Spreading Spreads)>? spreads = null)
    {
        var writer = new KernelWriter(this, changes, mayBeVectors, spreads);
        writer.Give(body(writer));
        writer.CloseLoops();
        return writer;
    }

    public KernelWriter Record(
        Action<KernelWriter> body, IEnumerable<int>? changes = null, bool mayBeVectors = false, IReadOnlyDictionary<int, (int Fact, Spreading Spreads)>? spreads = null) => Record(
        w =>
        {
            body(w);
            return [];
        }, changes, mayBeVectors, spreads);

    /// <summary>Records something only to look at it.</summary>
    public KernelWriter Try(Action<KernelWriter> body) => new KernelRecorder(new(), layouts, storage, target).Record(body);

    /// <summary>A row function, once for each choice of the facts its sets come from.</summary>
    public KernelWriter Function(Function function, IReadOnlyList<Value> arguments) =>
        Method(function.Name, [.. function.Parameters.Zip(arguments, (p, a) => (p.Type, a.Set))], layouts.Leaves(function.Result), (w, parameters) => w.Write(function, parameters));

    /// <summary>A row function that writes the bytes it describes.</summary>
    public KernelWriter Written(Description description, IReadOnlyList<Value> arguments) =>
        Method(description.Name, [.. description.Parameters.Zip(arguments, (p, a) => (p.Type, a.Set))], [], (w, parameters) =>
        {
            for (var i = 0; i < parameters.Count; i++) w.Define(description.Parameters[i].Id, parameters[i]);
            w.Write(0, description.Pieces);
        });

    /// <summary>The function that finds a member among the sorted members of a set.</summary>
    public KernelWriter Search(FactTable fact, IReadOnlyList<int> columns, string set) =>
        Method($"members of {fact.Name}", [(new SetType(fact.Columns[fact.Keys].Type), set), (fact.Columns[fact.Keys].Type, null)], [Primitive.Bool], (w, parameters) =>
            w.Return([w.IsAmong(new(fact.Columns[fact.Keys].Type, columns), parameters[0], parameters[1])]));

    /// <summary>What a kernel needs to know of where a table is.</summary>
    public readonly record struct TablePlace(TableLayout Layout, int Index, int Nesting, int First, int Count);

    public TablePlace PlaceOf(string table) => layouts.Tables[table] is var layout ? new(layout, layout.Index, layout.Nesting, layout.First, layout.Count) : default;

    KernelWriter Method(string name, IReadOnlyList<(PlanType Type, string? Set)> parameters, IReadOnlyList<Primitive> results, Action<KernelWriter, IReadOnlyList<Value>> write)
    {
        var key = $"{name} {string.Join(",", parameters.Select(p => p.Set))}";
        if (!functions.TryGetValue(key, out var known)) functions.Add(key, known = []);

        // Where a fact is may have changed since.
        if (known.FirstOrDefault(f => f.Tables.All(r => r.Value == PlaceOf(r.Key))) is { } same) return same;
        var writer = new KernelWriter(this, null, false, null, results);
        List<Value> values = [.. parameters.Select((p, i) => new Value(p.Type, [.. layouts.Leaves(p.Type).Select((kind, j) => writer.Named($"p{i}_{j}", kind))], p.Set))];
        writer.Parameters = [.. parameters.SelectMany((p, i) => layouts.Leaves(p.Type).Select((kind, j) => new Spelled($"p{i}_{j}", kind)))];
        write(writer, values);
        known.Add(writer);
        return writer;
    }
}

/// <summary>
/// Records what a kernel does. It decides nothing: by which operations something is computed, where and in what order is found by rules, for
/// all kernels together.
/// </summary>
sealed class KernelWriter
{
    readonly record struct Known(QuantityKind Form, int Shape, int Size, Primitive Kind, int Number, int Kept, int Place, string Text, int A, int B, int C);

    readonly KernelRecorder recorder;
    readonly Bodies bodies;
    readonly Layouts layouts;
    readonly HashSet<int> changes;
    readonly IReadOnlyDictionary<int, (int Fact, Spreading Spreads)>? spreads;
    readonly Dictionary<Known, Ref<Quantity>> quantities = [];
    readonly Dictionary<int, Value> variables = [];
    readonly Dictionary<int, Expr> later = [];

    /// <summary>Variables of rows that loops inside the kernel go over.</summary>
    readonly Dictionary<int, (Source Source, Leaf Row)> attached = [];
    readonly Dictionary<Expr, Value> supposed = [];
    IReadOnlyDictionary<int, Source> sources = new Dictionary<int, Source>();

    /// <summary>What changes while the kernel runs, and what each was when it was last looked at.</summary>
    readonly HashSet<Ref<Quantity>> changing = [];
    readonly Dictionary<Ref<Quantity>, Ref<Quantity>> looked = [];
    readonly Stack<Ref<Block>> loops = new();
    Ref<Block> block;
    int effects;

    /// <param name="results">What a function gives. A kernel has none.</param>
    public KernelWriter(KernelRecorder recorder, IEnumerable<int>? changes, bool mayBeVectors, IReadOnlyDictionary<int, (int Fact, Spreading Spreads)>? spreads, IReadOnlyList<Primitive>? results = null)
    {
        (this.recorder, bodies, layouts, this.changes, this.spreads, Results) = (recorder, recorder.Bodies, recorder.Layouts, [.. changes ?? []], spreads, results);
        (Body, Number) = bodies.Add(this, recorder.Target, results is not null, mayBeVectors);
        block = bodies.Blocks.Add(new(Body, null, 0, 0, 0));
        Current = Only(QuantityKind.Row, Primitive.I32);
    }

    public Ref<Body> Body { get; }

    /// <summary>What the names of this part of a kernel begin with, if other parts share its scope.</summary>
    public string Prefix { get; set; } = "t";

    /// <summary>The number of the body.</summary>
    public int Number { get; }

    public KernelRecorder Recorder => recorder;

    /// <summary>For a function: what it gives, and what its parameters are called.</summary>
    public IReadOnlyList<Primitive>? Results { get; }

    public IReadOnlyList<Spelled> Parameters { get; set; } = [];

    /// <summary>The tables that it reads, and where each is, with those of the functions it calls.</summary>
    public Dictionary<string, KernelRecorder.TablePlace> Tables { get; } = [];

    /// <summary>The lines, once they are found.</summary>
    public Lines Lines { get; set; } = Lines.None;

    // Quantities.

    Ref<Quantity> Add(
        QuantityKind form, Primitive kind, int number = 0, Ref<Shape>? shape = null, int size = 1, Ref<Kept>? kept = null, Ref<FactPlace>? place = null, string text = "",
        Ref<Quantity>? a = null, Ref<Quantity>? b = null, Ref<Quantity>? c = null)
    {
        var key = new Known(form, shape?.Index ?? -1, size, kind, number, kept?.Index ?? -1, place?.Index ?? -1, text, a?.Index ?? -1, b?.Index ?? -1, c?.Index ?? -1);
        if (quantities.TryGetValue(key, out var known)) return known;
        return quantities[key] = bodies.Add(new Quantity(Body, form, shape, size, kind, number, kept, place, Range<byte>.Empty, null, a, b, c), text);
    }

    Leaf Only(QuantityKind form, Primitive kind, int number = 0, Ref<Quantity>? a = null, Ref<Quantity>? b = null, Ref<Quantity>? c = null) => new(Add(form, kind, number, a: a, b: b, c: c), 0, kind);

    static IReadOnlyList<Leaf> All(Ref<Quantity> of, IReadOnlyList<Primitive> kinds) => [.. kinds.Select((kind, i) => new Leaf(of, i, kind))];

    Value Whole(PlanType type, Ref<Quantity> of, string? set = null) => new(type, All(of, layouts.Leaves(type)), set);

    Ref<Shape>? ShapeOf(PlanType type)
    {
        var form = type switch
        {
            OptionalType { Of: RefType } => Grouped.Reference,
            OptionalType optional => layouts.Structure(optional.Of) is null ? Grouped.Optional : Grouped.OptionalStruct,
            _ => layouts.Structure(type) is null ? Grouped.Plain : Grouped.Struct,
        };
        var leaves = layouts.Leaves(type);
        return form == Grouped.Plain && leaves.Count == 1 ? null : bodies.Shape(form, leaves);
    }

    /// <summary>A leaf as something of its own. One that changes is what it is now.</summary>
    Ref<Quantity> Of(Leaf leaf)
    {
        if (changing.Contains(leaf.Of)) return Now(leaf);
        return bodies[leaf.Of].Quantity.Size == 1 ? leaf.Of : Add(QuantityKind.Part, leaf.Kind, leaf.Number, a: leaf.Of);
    }

    Ref<Quantity> Now(Leaf leaf) => looked.TryGetValue(leaf.Of, out var known) ? known : looked[leaf.Of] = Giving(Act.Copy, leaf.Kind, a: leaf.Of).Of;

    /// <summary>Some leaves as a list, in which those that belong together are one part.</summary>
    Ref<Quantity> List(IReadOnlyList<Leaf> leaves)
    {
        var parts = new List<Ref<Quantity>>();
        for (var i = 0; i < leaves.Count;)
        {
            var (first, count) = (leaves[i], 1);
            while (i + count < leaves.Count && leaves[i + count].Of == first.Of && leaves[i + count].Number == first.Number + count) count++;
            if (changing.Contains(first.Of)) parts.Add(Now(first));
            else if (first.Number == 0 && count == bodies[first.Of].Quantity.Size) parts.Add(first.Of);
            else parts.Add(Add(QuantityKind.Part, first.Kind, first.Number, bodies.Shape(Grouped.Plain, [.. leaves.Skip(i).Take(count).Select(l => l.Kind)]), count, a: first.Of));
            i += count;
        }

        while (parts.Count > 1)
        {
            var next = new List<Ref<Quantity>>();
            for (var i = 0; i < parts.Count; i += 2)
                next.Add(i + 1 == parts.Count ? parts[i] : Add(QuantityKind.Both, default, size: bodies[parts[i]].Quantity.Size + bodies[parts[i + 1]].Quantity.Size, a: parts[i], b: parts[i + 1]));
            parts = next;
        }

        return parts.Count == 0 ? Add(QuantityKind.None, default, size: 0) : parts[0];
    }

    /// <summary>A value as one thing with all its leaves.</summary>
    Ref<Quantity> Of(Value value)
    {
        var shape = ShapeOf(value.Type);
        if (shape is null) return Of(value.Only);
        if (value.Leaves[0] is { Number: 0, Of: var whole } && bodies[whole].Quantity is var known && known.Shape == shape && value.Leaves.Select((l, i) => l.Of == whole && l.Number == i).All(isIt => isIt)) return whole;
        return Add(QuantityKind.Make, value.Leaves[0].Kind, shape: shape, size: value.Leaves.Count, a: List(value.Leaves));
    }

    // Effects.

    Ref<Effect> Do(Act act, Primitive kind = default, Primitive from = default, int x = 0, int y = 0, int z = 0, Ref<Block>? opens = null, int head = -1, params Ref<Quantity>?[] operands)
    {
        var number = effects++;
        return bodies.Add(new Effect(
            block, number, head < 0 ? number : head, act, kind, from, x, y, z, opens, operands.ElementAtOrDefault(0), operands.ElementAtOrDefault(1), operands.ElementAtOrDefault(2), operands.ElementAtOrDefault(3)));
    }

    Leaf Giving(Act act, Primitive kind, Primitive from = default, int x = 0, int y = 0, Ref<Quantity>? a = null, Ref<Quantity>? b = null, Ref<Quantity>? c = null)
    {
        var effect = Do(act, kind, from, x, y, operands: [a, b, c]);
        return new(bodies.Add(new Quantity(Body, QuantityKind.Result, null, 1, kind, 0, null, null, Range<byte>.Empty, effect, null, null, null)), 0, kind);
    }

    /// <summary>Adds a block after an effect that begins it.</summary>
    /// <param name="from">The number of the effect before which everything comes that is computed for the block and is there before it.</param>
    Ref<Block> Inner(int from, bool isLoop) => bodies.Blocks[block] is var outer ? bodies.Blocks.Add(new(Body, block, from, outer.Loops + (isLoop ? 1 : 0), outer.Depth + 1)) : throw new InvalidOperationException();

    void Begin(int from, bool isLoop, Act act = Act.Begin)
    {
        var inner = Inner(from, isLoop);
        Do(act, opens: inner);
        block = inner;
        looked.Clear();
    }

    void End()
    {
        block = bodies.Blocks[block].Outer!;
        looked.Clear();
        Do(Act.End);
    }

    // What rules are made of.

    /// <summary>The number of the row being computed, wherever it came from.</summary>
    public Leaf Current { get; }

    /// <summary>
    /// The row whose variables are bound. It is the one being computed, unless the kernel goes over what rows expanded to.
    /// </summary>
    public Leaf Here => Origin ?? Current;

    /// <summary>The row that the one being computed came from, if it is another one.</summary>
    public Leaf? Origin { get; set; }

    /// <summary>For what waits for a fact: where the row is among all that wait.</summary>
    public Leaf Member => Only(QuantityKind.Member, Primitive.I32);

    /// <summary>Something that the kernel around this has a name for.</summary>
    public Leaf Named(string name, Primitive kind) => new(Add(QuantityKind.Named, kind, text: name), 0, kind);

    /// <summary>The same for something that this changes.</summary>
    public Leaf Variable(string name, Primitive kind)
    {
        var leaf = Named(name, kind);
        changing.Add(leaf.Of);
        return leaf;
    }

    public Leaf Constant(Primitive kind, string value)
    {
        var text = kind == Primitive.Bool && value == "0" ? "false" : value;
        return new(Add(QuantityKind.Const, kind, text switch { "true" => 1, "false" => 2, "0" => 3, _ => 0 }, text: text), 0, kind);
    }

    public Leaf Int(int value) => Constant(Primitive.I32, value.ToString(CultureInfo.InvariantCulture));

    public Leaf Bool(bool value) => Constant(Primitive.Bool, value ? "true" : "false");

    public Leaf Op(BinaryKind kind, Leaf left, Leaf right) =>
        Only(QuantityKind.Binary, kind is >= BinaryKind.Equal and <= BinaryKind.GreaterOrEqual ? Primitive.Bool : left.Kind, (int)kind, Of(left), Of(right));

    public Leaf Not(Leaf value) => Only(QuantityKind.Unary, Primitive.Bool, (int)UnaryKind.Not, Of(value));

    public Leaf If(Leaf condition, Leaf ifTrue, Leaf ifFalse) => Only(QuantityKind.Select, ifTrue.Kind, 0, Of(condition), Of(ifTrue), Of(ifFalse));

    public Leaf As(Primitive kind, Leaf value) => value.Kind == kind ? value : Only(QuantityKind.Convert, kind, 0, Of(value));

    public Leaf RowCount(int rows) => Only(QuantityKind.RowCount, Primitive.I32, rows);

    /// <summary>A column at a distance from the row being computed.</summary>
    public Leaf Column(int column, Primitive kind = Primitive.I32, int after = 0) => Load(column, after == 0 ? Here : Op(BinaryKind.Add, Here, Int(after)), kind, mayBeMissing: false);

    /// <summary>A column at another row.</summary>
    public Leaf ColumnAt(int column, Leaf row, Primitive kind = Primitive.I32) => Load(column, row, kind, mayBeMissing: false);

    /// <summary>A column at a row that may not exist. It then has no meaning.</summary>
    public Leaf ColumnAtOrNothing(int column, Leaf row) => Load(column, row, Primitive.I32, mayBeMissing: true);

    Ref<Kept> KeptIn(IReadOnlyList<int> columns, Storing form = Storing.Leaves) => bodies.Kept(form, [.. columns.Select(c => new KeptColumn(c, recorder.StoredAs(c), recorder.IsText(c)))]);

    Leaf Load(int column, Leaf row, Primitive kind, bool mayBeMissing) =>
        changes.Contains(column) ? Giving(Act.Load, kind, recorder.StoredAs(column), column, mayBeMissing ? 1 : 0, Of(row))
        : new(Add(QuantityKind.Load, kind, mayBeMissing ? 1 : 0, kept: KeptIn([column]), a: Of(row)), 0, kind);

    Value Load(Source source, Leaf row, bool mayBeMissing)
    {
        if (source.Columns.Count == 0) return new(source.Type, [row]);
        if (source.Columns.Any(changes.Contains)) return LoadNow(source, row, mayBeMissing);
        var form = source.Type is OptionalType { Of: RefType } ? Storing.Reference : source.IsInverted ? Storing.Inverted : Storing.Leaves;
        var leaves = layouts.Leaves(source.Type);
        return Whole(source.Type, Add(QuantityKind.Load, leaves[0], mayBeMissing ? 1 : 0, ShapeOf(source.Type), leaves.Count, KeptIn(source.Columns, form), a: Of(row)), source.Set);
    }

    /// <summary>The same for columns that the kernel changes.</summary>
    Value LoadNow(Source source, Leaf row, bool mayBeMissing)
    {
        if (source.Type is OptionalType { Of: RefType })
        {
            var reference = Load(source.Columns[0], row, Primitive.I32, mayBeMissing);
            return new(source.Type, [Op(BinaryKind.GreaterOrEqual, reference, Int(0)), reference]);
        }

        List<Leaf> leaves = [.. layouts.Leaves(source.Type).Select((kind, i) => Load(source.Columns[i], row, kind, mayBeMissing))];
        if (source.IsInverted) leaves[0] = Not(leaves[0]);
        return new(source.Type, leaves, source.Set);
    }

    /// <summary>A variable of the row being computed.</summary>
    public Value Read(Source source) => Load(source, Here, mayBeMissing: false);

    /// <summary>A value of the same kind at another row.</summary>
    public Value ReadAt(Source source, Leaf row) => Load(source, row, mayBeMissing: false);

    /// <summary>Whether a row has its bit.</summary>
    public Leaf Bit(int column, Leaf row) => Only(QuantityKind.HasBit, Primitive.Bool, column, Of(row));

    /// <summary>Whether a row is one of the few that are picked as if at random. It always is, or never.</summary>
    public Leaf IsSampled(Leaf row) => Only(QuantityKind.IsSampled, Primitive.Bool, 0, Of(row));

    /// <summary>A value as the leaves that are stored. A missing reference is -1.</summary>
    public IReadOnlyList<Leaf> Parts(Value value) =>
        value.Type is OptionalType { Of: RefType } ? [If(value.Leaves[0], value.Leaves[1], Int(-1))] : value.Leaves;

    /// <summary>The words that order a value. Equal values, and only those, have equal words.</summary>
    public IReadOnlyList<Leaf> Words(Value value, bool descending = false)
    {
        IReadOnlyList<Primitive> words = value.Type is OptionalType { Of: RefType } ? [Primitive.I32] : [.. value.Leaves.SelectMany(l => Enumerable.Repeat(Primitive.U32, Layouts.IsWide(l.Kind) ? 2 : 1))];
        var of = Of(value);
        return All(Add(QuantityKind.Words, words[0], descending ? 1 : 0, words.Count == 1 ? null : bodies.Shape(Grouped.Plain, words), words.Count, a: of), words);
    }

    /// <summary>The value that one word orders, from that word.</summary>
    public Value FromWord(PlanType type, Leaf word) => new(type, [Only(QuantityKind.FromWord, layouts.Leaves(type)[0], 0, Of(word))]);

    /// <summary>A piece of written bytes as a length and three words.</summary>
    public IReadOnlyList<Leaf> Piece(Piece piece)
    {
        switch (piece)
        {
            case LebPiece leb:
                IReadOnlyList<Primitive> kinds = [Primitive.I32, Primitive.U32, Primitive.U32, Primitive.U32];
                return All(Add(QuantityKind.Leb, Primitive.I32, leb.Signed ? 1 : 0, bodies.Shape(Grouped.Plain, kinds), 4, a: Of(Evaluate(leb.Value))), kinds);
            case RangePiece range:
                var bytes = Evaluate(range.Bytes);
                return [bytes.Leaves[1], bytes.Leaves[0], Int(0), Int(-1)];
            default:
                var number = (FixedPiece)piece;
                var value = Evaluate(number.Value).Only;
                return
                [
                    Int(number.Size), As(Primitive.U32, value),
                    number.Size > 4 ? As(Primitive.U32, Op(BinaryKind.ShiftRightUnsigned, As(Primitive.U64, value), Int(32))) : Int(0), Int(0),
                ];
        }
    }

    /// <summary>The bucket of a key by the hash of its words.</summary>
    public Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) => Only(QuantityKind.Bucket, Primitive.I32, -1, List(words), Of(buckets));

    /// <summary>The bucket of a key among those that some starts belong to.</summary>
    public Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets) => recorder.Indexes.Contains(start) ? Only(QuantityKind.Bucket, Primitive.I32, start, List(words)) : Bucket(words, buckets);

    // Searches.

    /// <summary>Finds the rows with some values among sorted ones, by halves.</summary>
    /// <param name="isOne">Whether there is at most one.</param>
    public (Leaf Start, Leaf Count) Among(Leaf start, Leaf count, IReadOnlyList<Source> columns, IReadOnlyList<Value> values, bool isOne)
    {
        IReadOnlyList<Leaf> wanted = [.. values.SelectMany(v => Words(v))];
        IReadOnlyList<Leaf> WordsAt(Leaf row) => [.. columns.SelectMany(c => Words(Load(c, row, mayBeMissing: true)))];
        var end = Op(BinaryKind.Add, start, count);
        var first = Search(start, end, row => ComesBefore(WordsAt(row), wanted));
        if (isOne)
        {
            var isThere = WordsAt(first).Zip(wanted, (a, b) => Op(BinaryKind.Equal, a, b)).Aggregate(Op(BinaryKind.Less, first, end), (a, b) => Op(BinaryKind.And, a, b));
            return (first, If(isThere, Int(1), Int(0)));
        }

        var last = Search(first, end, row => Not(ComesBefore(wanted, WordsAt(row))));
        return (first, Op(BinaryKind.Subtract, last, first));
    }

    /// <summary>The first of some rows that does not come before what is searched. All that do come first.</summary>
    Leaf Search(Leaf start, Leaf end, Func<Leaf, Leaf> isBefore)
    {
        var (low, high) = (Declare(start), Declare(end));
        Repeat(() => Op(BinaryKind.Less, low, high), () =>
        {
            var middle = Op(BinaryKind.Add, low, Op(BinaryKind.ShiftRight, Op(BinaryKind.Subtract, high, low), Int(1)));
            When(isBefore(middle), () => Assign(low, Op(BinaryKind.Add, middle, Int(1))), () => Assign(high, middle));
        });
        return Keep(low);
    }

    Leaf ComesBefore(IReadOnlyList<Leaf> a, IReadOnlyList<Leaf> b)
    {
        var result = Op(BinaryKind.Less, a[a.Count - 1], b[b.Count - 1]);
        for (var i = a.Count - 2; i >= 0; i--)
            result = If(Op(BinaryKind.Equal, a[i], b[i]), result, Op(BinaryKind.Less, a[i], b[i]));
        return result;
    }

    /// <summary>Whether a set has something among its members, which are sorted. An unknown one has everything.</summary>
    public Leaf IsAmong(Source members, Value set, Value member)
    {
        var end = Op(BinaryKind.Add, set.Leaves[0], set.Leaves[1]);
        var place = Search(set.Leaves[0], end, row => ComesBefore(Words(Load(members, row, mayBeMissing: true)), Words(member)));
        var isMember = Op(BinaryKind.And, Op(BinaryKind.Less, place, end), Only(QuantityKind.Binary, Primitive.Bool, (int)BinaryKind.Equal, Of(Load(members, place, mayBeMissing: true)), Of(member)));
        return Op(BinaryKind.Or, Op(BinaryKind.Less, set.Leaves[1], Int(0)), isMember);
    }

    // Expressions, and what their variables are.

    TableLayout Table(string name)
    {
        if (!Tables.ContainsKey(name)) Tables.Add(name, recorder.PlaceOf(name));
        return layouts.Tables[name];
    }

    static readonly System.Collections.Frozen.FrozenDictionary<string, QuantityKind> Forms = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(Enum.GetValues<QuantityKind>(), f => f.ToString());

    public Value Evaluate(Expr expr)
    {
        if (supposed.Count > 0 && supposed.TryGetValue(expr, out var known)) return known;
        switch (expr)
        {
            case Const number: return new(expr.Type, [Constant(layouts.Leaves(number.Type)[0], number.Value)]);
            case Local local: return Evaluate(local);
            case ColumnOf column: return ReadColumn(column);
            case FactOf fact: return ReadFact(fact);
            case NestingOf nesting: return new(expr.Type, [Load(Table(nesting.Fact).Nesting, Evaluate(nesting.Row).Only, Primitive.I32, mayBeMissing: !IsOwnRow(nesting.Row))]);
            case SetContains contains: return new(expr.Type, [Contains(Evaluate(contains.Set), Evaluate(contains.Member))]);
            case Call call:
                List<Value> arguments = [.. call.Arguments.Select(Evaluate)];
                return Called(recorder.Function(layouts.Function(call.Function), arguments), expr.Type, arguments);
            case Make make: return new(expr.Type, [.. make.Fields.SelectMany(f => Evaluate(f).Leaves)]);
        }

        // Everything else is the same with other parts.
        List<Value> parts = [.. Nodes.Children(expr).Select(c => Evaluate((Expr)c))];
        var leaves = layouts.Leaves(expr.Type);
        return Whole(
            expr.Type,
            Add(
                Forms[expr.GetType().Name], leaves[0],
                expr switch { Unary unary => (int)unary.Kind, Binary binary => (int)binary.Kind, SafeDivide divide => divide.Remainder ? 1 : 0, FieldOf field => FirstLeaf(field), _ => 0 },
                ShapeOf(expr.Type), leaves.Count, a: PartOf(0), b: PartOf(1), c: PartOf(2)),
            expr is Choose ? parts[1].Set == parts[2].Set ? parts[1].Set : throw new NotSupportedException("A choice between sets of two facts.") : null);

        Ref<Quantity>? PartOf(int place) => place < parts.Count ? Of(parts[place]) : null;
    }

    int FirstLeaf(FieldOf field) => layouts.Structure(field.Value.Type)!.Fields.TakeWhile(f => f.Name != field.Name).Sum(f => layouts.Leaves(f.Type).Count);

    Value Called(KernelWriter function, PlanType type, IReadOnlyList<Value> arguments)
    {
        foreach (var read in function.Tables) Tables.TryAdd(read.Key, read.Value);
        var leaves = layouts.Leaves(type);
        return Whole(type, Add(QuantityKind.Call, leaves[0], function.Number, leaves.Count == 1 ? null : ShapeOf(type), leaves.Count, a: List([.. arguments.SelectMany(a => a.Leaves)])));
    }

    Value Evaluate(Local local) =>
        variables.TryGetValue(local.Id, out var known) ? known
        : variables[local.Id] = later.TryGetValue(local.Id, out var definition) ? Evaluate(definition)
        : attached.TryGetValue(local.Id, out var other) ? Load(other.Source, other.Row, mayBeMissing: false)
        : Load(sources[local.Id], Here, mayBeMissing: false);

    /// <summary>Whether a row certainly exists, because the kernel goes over the rows of its table.</summary>
    bool IsOwnRow(Expr row) => row is Local local && (attached.TryGetValue(local.Id, out var other) ? other.Source.Columns.Count == 0 : sources.TryGetValue(local.Id, out var source) && source.Columns.Count == 0);

    Value ReadColumn(ColumnOf column)
    {
        var table = Table(column.Table);
        var position = table.Position(column.Name);
        var row = Evaluate(column.Row).Only;
        return table.Words >= 0 && position == ((FactTable)table.Table).Keys
            ? FromWord(column.Type, Load(table.Words, row, Primitive.U32, mayBeMissing: true))
            : Load(new Source(column.Type, table.Columns[position]), row, mayBeMissing: !IsOwnRow(column.Row));
    }

    Value ReadFact(FactOf read)
    {
        var layout = Table(read.Fact);
        var fact = (FactTable)layout.Table;
        var (row, mayBeMissing) = (Evaluate(read.Row).Only, !IsOwnRow(read.Row));
        if (fact.Combine == Combining.Union) return Load(new Source(read.Type, [layout.First, layout.Count], fact.Name), row, mayBeMissing);
        var place = layout.Words >= 0 || layout.Bits >= 0 ? new FactPlace(Telling.Bit, fact.Combine, layout.Bits, Primitive.I32, 0, false, layout.Words >= 0 ? KeptIn([layout.Words], Storing.Word) : null)
            : layout.Direct is { } direct ? new FactPlace(
                direct.IsThere switch { Direct.Always => Telling.Always, -1 => Telling.Value, _ => Telling.Column }, fact.Combine, direct.IsThere, Primitive.I32,
                direct.IsThere == Direct.Always ? Table(((RefType)fact.Columns[0].Type).Table).Rows : 0, direct.IsWord,
                !fact.HasValue ? null : KeptIn(direct.Columns, fact.Combine == Combining.Sum ? Storing.Total : direct.IsWord ? Storing.Word : StoredBy(fact.Columns[fact.Keys].Type)))
            : new(Telling.Place, fact.Combine, layout.Index, Primitive.I32, 0, false, fact.HasValue ? KeptIn(layout.Columns[fact.Keys], StoredBy(fact.Columns[fact.Keys].Type)) : null);
        var leaves = layouts.Leaves(read.Type);
        return Whole(read.Type, Add(QuantityKind.FactOf, leaves[0], mayBeMissing ? 1 : 0, ShapeOf(read.Type), leaves.Count, place: bodies.Place(place), a: Of(row)));
    }

    static Storing StoredBy(PlanType type) => type is OptionalType { Of: RefType } ? Storing.Reference : Storing.Leaves;

    Leaf Contains(Value set, Value member)
    {
        var layout = Table(set.Set!);
        var fact = (FactTable)layout.Table;
        if (layout.Grown < 0) return Called(recorder.Search(fact, layout.Columns[fact.Keys], set.Set!), new PrimitiveType(Primitive.Bool), [set, member]).Only;

        // Members are not in order yet. The first one says whose they are.
        recorder.Sets[layout.Grown] = layout;
        var owner = new Value(fact.Columns[0].Type, [ColumnAtOrNothing(layout.Owners, set.Leaves[0])]);
        return Only(QuantityKind.Contains, Primitive.Bool, layout.Grown, List([.. Words(owner), .. Words(member)]), Of(set));
    }

    /// <summary>The variables of the row being computed.</summary>
    public void Bind(IReadOnlyDictionary<int, Source> row) => sources = row;

    /// <summary>The variables of another row than the one being computed.</summary>
    public void Attach(IReadOnlyDictionary<int, Source> row, Leaf at)
    {
        foreach (var variable in row)
        {
            attached[variable.Key] = (variable.Value, at);
            variables.Remove(variable.Key);
        }
    }

    /// <summary>Gives a variable a value for the rest of the kernel.</summary>
    public void Define(int variable, Value value) => variables[variable] = value;

    /// <summary>Gives a variable a value that is computed where it is first needed.</summary>
    public void DefineLater(int variable, Expr value) => later[variable] = value;

    /// <summary>Takes an expression as true for the rest of the kernel.</summary>
    public void Suppose(Expr expr) => Suppose(expr, new(expr.Type, [Bool(true)]));

    /// <summary>Uses a value wherever an expression is asked for.</summary>
    public void Suppose(Expr expr, Value value) => supposed[expr] = value;

    /// <summary>Computes an expression as if some variables had certain values.</summary>
    public Value Assume(IReadOnlyList<(int Variable, Value Value)> values, Expr expr) => Within(() =>
    {
        foreach (var (variable, value) in values) variables[variable] = value;
        return Evaluate(expr);
    });

    /// <summary>The variables that get their value inside of something have none after it.</summary>
    T Within<T>(Func<T> body)
    {
        var outer = new HashSet<int>(variables.Keys);
        var result = body();
        foreach (var inner in variables.Keys.Where(v => !outer.Contains(v)).ToList()) variables.Remove(inner);
        return result;
    }

    // Variables that change, and arrays.

    /// <summary>A variable that later rows see changed.</summary>
    public Leaf Declare(Leaf value)
    {
        var leaf = Giving(Act.Vary, value.Kind, a: Of(value));
        changing.Add(leaf.Of);
        return leaf;
    }

    public void Assign(Leaf variable, Leaf value)
    {
        Do(Act.Set, value.Kind, operands: [variable.Of, Of(value)]);
        looked.Remove(variable.Of);
    }

    /// <summary>What a leaf is now, whatever becomes of it.</summary>
    public Leaf Keep(Leaf value) => changing.Contains(value.Of) ? new(Now(value), 0, value.Kind) : value;

    /// <summary>A place for so many numbers that only this row uses.</summary>
    public Leaf NewArray(int count) => Giving(Act.NewArray, Primitive.I32, x: count);

    public Leaf LoadArray(Leaf array, Leaf place) => Giving(Act.LoadArray, Primitive.I32, a: array.Of, b: Of(place));

    public void StoreArray(Leaf array, Leaf place, Leaf value) => Do(Act.SetArray, operands: [array.Of, Of(place), Of(value)]);

    // Where things happen.

    /// <summary>Whether the kernel may leave out some rows.</summary>
    public bool HasRequired { get; private set; }

    /// <summary>Whether the kernel goes over other rows for some.</summary>
    public bool GoesOver { get; private set; }

    /// <summary>Whether the kernel is inside a loop that it began.</summary>
    bool IsInLoop => loops.Count > 0;

    /// <summary>Goes on to the next row, of the innermost loop, unless a condition holds.</summary>
    public void Require(Leaf condition)
    {
        HasRequired = true;
        Do(Act.SkipUnless, x: IsInLoop || recorder.Target == Target.Cpu ? 1 : 0, operands: Of(condition));
    }

    /// <summary>Does something only if a condition holds. What is computed for that is computed only then.</summary>
    public void When(Leaf condition, Action then, Action? otherwise = null)
    {
        if (condition == Bool(true) || condition == Bool(false))
        {
            (condition == Bool(true) ? then : otherwise)?.Invoke();
            return;
        }

        var asked = Of(condition);
        var from = effects;
        Do(Act.If, operands: asked);
        Inside(then);
        if (otherwise is null) return;
        Do(Act.Else);
        Inside(otherwise);

        void Inside(Action body) => Within(() =>
        {
            Begin(from, isLoop: false);
            body();
            End();
            return true;
        });
    }

    /// <summary>Does something again and again for as long as a condition holds.</summary>
    public void Repeat(Func<Leaf> condition, Action body) => Within(() =>
    {
        Begin(effects, isLoop: true, Act.Forever);
        Do(Act.BreakUnless, operands: Of(condition()));
        body();
        End();
        return true;
    });

    Leaf Open(Act act, int x, int y, params Ref<Quantity>?[] operands)
    {
        GoesOver = true;
        var from = effects;
        var row = Giving(act, Primitive.I32, x: x, y: y, a: operands.ElementAtOrDefault(0), b: operands.ElementAtOrDefault(1), c: operands.ElementAtOrDefault(2));
        loops.Push(block);
        Begin(from, isLoop: true);
        return row;
    }

    /// <summary>Begins a loop over consecutive rows, which <see cref="CloseLoops"/> ends.</summary>
    public Leaf Over(Leaf start, Leaf count) => Open(Act.OverRows, 0, 0, Of(start), Of(Op(BinaryKind.Add, start, count)));

    /// <summary>Begins a loop over the rows that a chain has for a hash.</summary>
    public Leaf Along(int heads, int next, IReadOnlyList<Leaf> words) => Open(Act.OverChain, heads, next, List(words));

    /// <summary>Begins a loop over the members of a growing set, or over every row if it is unknown.</summary>
    public Leaf AlongSet(int next, Leaf first, Leaf isUnknown, Leaf everything) => Open(
        Act.OverSet, next, isUnknown == Bool(false) ? 0 : 1, Of(If(isUnknown, If(Op(BinaryKind.Greater, everything, Int(0)), Int(0), Int(-1)), first)), Of(isUnknown), Of(everything));

    public void CloseLoops()
    {
        for (; loops.Count > 0; loops.Pop()) End();
    }

    /// <summary>Whether the kernel can leave a row from within a loop.</summary>
    public bool CanStop { get; private set; }

    /// <summary>Ends what the kernel does for its row.</summary>
    public void StopRow()
    {
        CanStop = true;
        Do(Act.StopRow);
    }

    // What rows store.

    void StoreColumn(int column, Leaf place, Leaf value) => Do(Act.Store, value.Kind, x: column, y: recorder.IsWide(column) ? 1 : 0, operands: [Of(place), Of(value)]);

    public void Store(int column, Leaf value, int scale = 1, int piece = 0) =>
        StoreColumn(column, scale == 1 ? Current : Op(BinaryKind.Add, Op(BinaryKind.Multiply, Current, Int(scale)), Int(piece)), value);

    /// <summary>Stores a value as <see cref="Layouts.Storage(PlanType)"/> says.</summary>
    public void Store(IReadOnlyList<int> columns, Value value) => StoreAt(columns, Parts(value), Current);

    /// <summary>Stores a row of columns at a place.</summary>
    public void StoreAt(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values, Leaf place)
    {
        for (var i = 0; i < columns.Count; i++) StoreColumn(columns[i], place, values[i]);
    }

    /// <summary>Gives a row its bit if a condition holds, and lets those that wait for it know.</summary>
    public void SetBit(Leaf condition, int column, Leaf row) => Do(Act.Reach, x: column, y: spreads?[column].Fact ?? 0, operands: [Of(condition), Of(row)]);

    /// <summary>For facts that spread: gives a row a value, if the condition holds and the value is better than what it has.</summary>
    public void SetWord(Leaf condition, int bits, Leaf row, Leaf word) => Do(
        spreads is null || spreads[bits].Spreads.IsSmallest ? Act.SpreadLower : Act.SpreadRaise, x: bits, y: spreads?[bits].Fact ?? 0, z: spreads?[bits].Spreads.Words ?? 0,
        operands: [Of(condition), Of(row), Of(word)]);

    /// <summary>Counts a row for a part of the kernel if a condition holds.</summary>
    public void CountRow(Leaf condition, int column, int part) => Do(Act.CountRow, x: column, y: part, operands: Of(condition));

    /// <summary>A number that is negative until another thread has written it, or if that takes too long, or without a row.</summary>
    public Leaf Await(int column, Leaf row) => Giving(Act.Await, Primitive.I32, x: column, a: Of(row));

    /// <summary>Takes one from a number that other threads change too, and gives what it was.</summary>
    public Leaf TakeOne(int column, Leaf row) => Giving(Act.TakeOne, Primitive.I32, x: column, a: Of(row));

    /// <summary>Says that a row has something, which others may say too.</summary>
    public void Mark(int column, Leaf row) => Do(Act.Mark, x: column, operands: Of(row));

    /// <summary>Puts a word at a place if it is larger or, if that is asked for, smaller than what is there.</summary>
    public void Raise(int column, Leaf row, Leaf word, bool isSmallest) => Do(isSmallest ? Act.Lower : Act.Raise, x: column, operands: [Of(row), Of(word)]);

    /// <summary>Stores the one value that a row has. If it has another one already, the rules are wrong.</summary>
    /// <param name="isThere">Says which rows have one, or -1 if a value of zero or more does.</param>
    /// <param name="isOnce">Whether each row certainly gets one only once.</param>
    public void Claim(int isThere, IReadOnlyList<int> columns, Leaf row, IReadOnlyList<Leaf> parts, bool isOnce, string problem)
    {
        if (isOnce)
        {
            StoreAt(columns, parts, row);
            if (isThere >= 0) Do(Act.SetOne, x: isThere, operands: Of(row));
            return;
        }

        var (at, said, values) = (Of(row), Named(problem, default).Of, parts.Select(Of).ToList());
        if (isThere < 0)
        {
            Do(Act.ClaimOne, parts[0].Kind, x: columns[0], y: recorder.IsWide(columns[0]) ? 1 : 0, operands: [at, values[0], said]);
            return;
        }

        // All of it is one statement.
        var head = effects;
        Do(Act.Claim, x: isThere, operands: at);
        for (var i = 0; i < columns.Count; i++) Do(Act.ClaimColumn, parts[i].Kind, x: columns[i], y: recorder.IsWide(columns[i]) ? 1 : 0, head: head, operands: [at, values[i]]);
        Do(Act.EndOfClaim, x: isThere, head: head, operands: at);
        if (columns.Count == 0) return;
        Do(Act.ElseClaimed, head: head);
        for (var i = 0; i < columns.Count; i++) Do(i == 0 ? Act.Differs : Act.NextDiffers, parts[i].Kind, x: columns[i], y: recorder.IsWide(columns[i]) ? 1 : 0, head: head, operands: [at, values[i]]);
        Do(Act.EndOfDiffers, head: head, operands: said);
    }

    /// <summary>Adds to the 64-bit sum at a place.</summary>
    public void AddTo(int column, Leaf row, Leaf amount) => Do(Act.AddTo, x: column, operands: [Of(row), Of(amount)]);

    /// <summary>Stores the words of a key, and gives their hash.</summary>
    public Leaf StoreKey(IReadOnlyList<int> columns, IReadOnlyList<Leaf> words)
    {
        for (var i = 0; i < words.Count; i++) Store(columns[i], words[i]);
        return Giving(Act.HashedKey, Primitive.U32, a: List(words));
    }

    /// <summary>Counts one more row that the kernel makes.</summary>
    public void CountMade() => Do(Act.CountMade, x: -1);

    /// <summary>Stores a row that the kernel makes, after those it made before.</summary>
    public void StoreMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => StoreAt(columns, values, Named("made", Primitive.U32));

    /// <summary>Keeps what a row makes for later.</summary>
    public void KeepMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values)
    {
        for (var i = 0; i < values.Count; i++) Do(Act.KeepMade, values[i].Kind, x: i, y: recorder.IsWide(columns[i]) ? 1 : 0, operands: Of(values[i]));
        CountMade();
    }

    /// <summary>Adds a row to one result, or to the only one if that is -1.</summary>
    public void Make(int result, IReadOnlyList<Leaf> values, IReadOnlyList<int> writes)
    {
        List<Ref<Quantity>> made = [.. values.Select(Of)];
        var head = effects;
        Do(Act.Grow, x: result);
        for (var i = 0; i < writes.Count; i++) Do(Act.GrowColumn, from: recorder.StoredAs(writes[i]), x: result, y: i, head: head);
        Do(Act.EndOfGrow, head: head);
        for (var i = 0; i < writes.Count; i++) Do(Act.StoreMade, values[i].Kind, recorder.StoredAs(writes[i]), result, i, operands: made[i]);
        Do(Act.CountMade, x: result);
    }

    /// <summary>Writes pieces of bytes to one result of the general form.</summary>
    public void Write(int result, IEnumerable<Piece> pieces)
    {
        foreach (var piece in pieces)
            switch (piece)
            {
                case TextPiece text: Do(Act.WriteText, x: result, operands: Named(Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text.Text, true), default).Of); break;
                case CallPiece call:
                    List<Value> arguments = [.. call.Arguments.Select(Evaluate)];
                    var called = recorder.Written(layouts.Description(call.Description), arguments);
                    foreach (var read in called.Tables) Tables.TryAdd(read.Key, read.Value);
                    Do(Act.WriteCall, x: called.Number, y: result, operands: List([.. arguments.SelectMany(a => a.Leaves)]));
                    break;
                case FixedPiece number: Do(Act.WriteFixed, x: result, y: number.Size, operands: Of(Evaluate(number.Value))); break;
                case LebPiece leb: Do(leb.Signed ? Act.WriteSigned : Act.WriteUnsigned, x: result, operands: Of(Evaluate(leb.Value))); break;
                case RangePiece range:
                    var bytes = Evaluate(range.Bytes);
                    Do(Act.WriteRange, from: Results is null ? default : Primitive.U8, x: result, y: Table(Reading.Model.Bytes.Name).Columns[0][0], operands: [Of(bytes.Leaves[0]), Of(bytes.Leaves[1])]);
                    break;
                case ChoosePiece choose: When(Evaluate(choose.Condition).Only, () => Write(result, choose.IfTrue), () => Write(result, choose.IfFalse)); break;
                default: throw new NotSupportedException(piece.GetType().Name);
            }
    }

    /// <summary>What this gives to whoever has it written.</summary>
    public void Give(IReadOnlyList<Leaf> leaves)
    {
        // Before the loops end, which go on until then.
        for (var i = 0; i < leaves.Count; i++) Do(Act.Give, leaves[i].Kind, x: i, operands: Of(leaves[i]));
    }

    // Row functions.

    /// <summary>What a function gives.</summary>
    public void Return(IReadOnlyList<Leaf> leaves)
    {
        if (leaves.Count == 1) Do(Act.Return, leaves[0].Kind, operands: Of(leaves[0]));
        else Do(Act.ReturnAll, x: Number, operands: List(leaves));
    }

    public void Write(Function function, IReadOnlyList<Value> parameters)
    {
        // What is set only once is a name for its value.
        var set = Nodes.All(function).OfType<Assign>().GroupBy(a => a.Variable).ToDictionary(a => a.Key.Id, a => (a.Key.Type, Times: a.Count()));
        for (var i = 0; i < parameters.Count; i++)
            variables[function.Parameters[i].Id] = set.ContainsKey(function.Parameters[i].Id) ? parameters[i] with { Leaves = [.. parameters[i].Leaves.Select(Declare)] } : parameters[i];
        foreach (var (variable, (type, times)) in set)
            if (times > 1 && !variables.ContainsKey(variable))
                variables[variable] = new(type, [.. layouts.Leaves(type).Select(kind => Declare(Constant(kind, "0")))]);
        Write(function.Body, id => set[id].Times == 1 && function.Parameters.All(p => p.Id != id));
    }

    /// <summary>Writes statements, and says whether nothing after them is reached.</summary>
    bool Write(IEnumerable<Statement> body, Func<int, bool> isName)
    {
        foreach (var statement in body)
            switch (statement)
            {
                case Assign assign when isName(assign.Variable.Id): variables[assign.Variable.Id] = Evaluate(assign.Value) is var named ? named with { Leaves = [.. named.Leaves.Select(Keep)] } : named; break;

                case Assign assign:
                    var value = Evaluate(assign.Value);
                    var target = variables[assign.Variable.Id];
                    if (value.Set is not null) variables[assign.Variable.Id] = target with { Set = value.Set };

                    // All are looked at first, because a value may be made of what it replaces.
                    List<Leaf> values = [.. value.Leaves.Select(Keep)];
                    for (var i = 0; i < values.Count; i++) Assign(target.Leaves[i], values[i]);
                    break;

                case Return result:
                    Return(Evaluate(result.Value).Leaves);
                    return true;

                case Plan.Break: Do(Act.Break); return true;
                case Continue: Do(Act.Continue); return true;

                case If choice:
                    var (condition, ends, endsElse) = (Evaluate(choice.Condition).Only, false, false);
                    When(condition, () => ends = Write(choice.Then, isName), choice.Else.Count == 0 && condition != Bool(false) ? null : () => endsElse = Write(choice.Else, isName));
                    if (condition == Bool(true) ? ends : condition == Bool(false) ? endsElse : ends && endsElse) return true;
                    break;

                case Loop loop:
                    var kind = layouts.Leaves(loop.Variable.Type)[0];
                    var inner = Inner(effects, isLoop: true);
                    var effect = Do(Act.OverCount, Primitive.I32, x: loop.Count, opens: inner);
                    var counter = new Leaf(bodies.Add(new Quantity(Body, QuantityKind.Result, null, 1, Primitive.I32, 0, null, null, Range<byte>.Empty, effect, null, null, null)), 0, Primitive.I32);
                    block = inner;
                    looked.Clear();
                    variables[loop.Variable.Id] = new(loop.Variable.Type,
                    [
                        As(kind, Op(BinaryKind.Add, Constant(Primitive.I64, Text(loop.Start)), Op(BinaryKind.Multiply, As(Primitive.I64, counter), Constant(Primitive.I64, Text(loop.Step))))),
                    ]);
                    Within(() => Write(loop.Body, isName));
                    End();
                    break;
            }

        return false;

        static string Text(long number) => number.ToString(CultureInfo.InvariantCulture);
    }
}
