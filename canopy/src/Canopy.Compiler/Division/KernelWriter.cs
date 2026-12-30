using System.Globalization;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>One number, bool or reference inside a kernel: a leaf of something that the kernel computes.</summary>
readonly record struct Leaf(Ref<Recorded> Of, int Number, Primitive Kind);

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
    readonly Dictionary<Known, Ref<Recorded>> quantities = [];
    Dictionary<int, Value> variables = [];
    readonly Dictionary<int, Expr> later = [];

    /// <summary>Variables of rows that loops inside the kernel go over.</summary>
    Dictionary<int, (Source Source, Leaf Row)> attached = [];
    Dictionary<Expr, Value> supposed = [];
    IReadOnlyDictionary<int, Source> sources = new Dictionary<int, Source>();

    /// <summary>What changes while the kernel runs, and what each was when it was last looked at.</summary>
    readonly HashSet<Ref<Recorded>> changing = [];
    readonly Dictionary<Ref<Recorded>, Ref<Recorded>> looked = [];
    readonly Stack<Ref<SaidBlock>> loops = new();

    /// <summary>The conditions of what the kernel does now.</summary>
    readonly Stack<Ref<Recorded>> holding = new();

    /// <summary>The blocks that end with what they are in.</summary>
    readonly HashSet<Ref<SaidBlock>> rests = [];
    Ref<SaidBlock> block;
    int effects;

    /// <param name="results">What a function gives. A kernel has none.</param>
    public KernelWriter(KernelRecorder recorder, IEnumerable<int>? changes, BodyKind of, bool isPlain, IReadOnlyDictionary<int, (int Fact, Spreading Spreads)>? spreads, IReadOnlyList<Primitive>? results = null)
    {
        (this.recorder, bodies, layouts, this.changes, this.spreads, Results) = (recorder, recorder.Bodies, recorder.Layouts, [.. changes ?? []], spreads, results);
        (Body, Number) = bodies.Add(this, recorder.Target, results is not null, of, isPlain);
        block = bodies.Blocks.Add(new(Body, bodies.Blocks.Count, null, 0, 0, 0));
        Current = Only(QuantityKind.Row, Primitive.I32);
    }

    public Ref<SaidBody> Body { get; }

    /// <summary>What the names of this part of a kernel begin with, if other parts share its scope.</summary>
    public string Prefix { get; set; } = "t";

    /// <summary>The number of the body.</summary>
    public int Number { get; }

    public KernelRecorder Recorder => recorder;

    /// <summary>For a function: its number among those of the same division. Those that it calls come before it.</summary>
    public int Rank { get; set; }

    /// <summary>For a function: what it gives, and what its parameters are called.</summary>
    public IReadOnlyList<Primitive>? Results { get; }

    public IReadOnlyList<Spelled> Parameters { get; set; } = [];

    /// <summary>The tables that it reads, and where each is, with those of the functions it calls.</summary>
    public Dictionary<string, KernelRecorder.TablePlace> Tables { get; } = [];

    /// <summary>The lines, once they are found.</summary>
    public Lines Lines { get; set; } = Lines.None;

    // Quantities.

    Ref<Recorded> Add(
        QuantityKind form, Primitive kind, int number = 0, Ref<Shape>? shape = null, int size = 1, Ref<Kept>? kept = null, Ref<FactPlace>? place = null, string text = "",
        Ref<Recorded>? a = null, Ref<Recorded>? b = null, Ref<Recorded>? c = null)
    {
        var key = new Known(form, shape?.Index ?? -1, size, kind, number, kept?.Index ?? -1, place?.Index ?? -1, text, a?.Index ?? -1, b?.Index ?? -1, c?.Index ?? -1);
        if (quantities.TryGetValue(key, out var known)) return known;
        return quantities[key] = bodies.Add(new Recorded(Body, 0, form, shape, size, kind, number, kept, place, null, null, a, b, c, null, null), text);
    }

    Leaf Only(QuantityKind form, Primitive kind, int number = 0, Ref<Recorded>? a = null, Ref<Recorded>? b = null, Ref<Recorded>? c = null) => new(Add(form, kind, number, a: a, b: b, c: c), 0, kind);

    static IReadOnlyList<Leaf> All(Ref<Recorded> of, IReadOnlyList<Primitive> kinds) => [.. kinds.Select((kind, i) => new Leaf(of, i, kind))];

    Value Whole(PlanType type, Ref<Recorded> of, string? set = null) => new(type, All(of, layouts.Leaves(type)), set);

    Ref<Shape>? ShapeOf(PlanType type) => bodies.ShapeOf(type, layouts);

    /// <summary>A leaf as something of its own. One that changes is what it is now.</summary>
    Ref<Recorded> Of(Leaf leaf)
    {
        if (changing.Contains(leaf.Of)) return Now(leaf);
        return bodies[leaf.Of].Size == 1 ? leaf.Of : Add(QuantityKind.Part, leaf.Kind, leaf.Number, a: leaf.Of);
    }

    Ref<Recorded> Now(Leaf leaf) => looked.TryGetValue(leaf.Of, out var known) ? known : looked[leaf.Of] = Giving(Act.Copy, leaf.Kind, a: leaf.Of).Of;

    /// <summary>Some leaves as a list, in which those that belong together are one part.</summary>
    Ref<Recorded> List(IReadOnlyList<Leaf> leaves)
    {
        var parts = new List<Ref<Recorded>>();
        for (var i = 0; i < leaves.Count;)
        {
            var (first, count) = (leaves[i], 1);
            while (i + count < leaves.Count && leaves[i + count].Of == first.Of && leaves[i + count].Number == first.Number + count) count++;
            if (changing.Contains(first.Of)) parts.Add(Now(first));
            else if (first.Number == 0 && count == bodies[first.Of].Size) parts.Add(first.Of);
            else parts.Add(Add(QuantityKind.Part, first.Kind, first.Number, bodies.Shape([.. leaves.Skip(i).Take(count).Select(l => l.Kind)]), count, a: first.Of));
            i += count;
        }

        while (parts.Count > 1)
        {
            var next = new List<Ref<Recorded>>();
            for (var i = 0; i < parts.Count; i += 2)
                next.Add(i + 1 == parts.Count ? parts[i] : Add(QuantityKind.Both, default, size: bodies[parts[i]].Size + bodies[parts[i + 1]].Size, a: parts[i], b: parts[i + 1]));
            parts = next;
        }

        return parts.Count == 0 ? Add(QuantityKind.None, default, size: 0) : parts[0];
    }

    /// <summary>A value as one thing with all its leaves.</summary>
    Ref<Recorded> Of(Value value)
    {
        var shape = ShapeOf(value.Type);
        if (shape is null) return Of(value.Only);
        if (value.Leaves[0] is { Number: 0, Of: var whole } && bodies[whole] is var known && known.Shape == shape && value.Leaves.Select((l, i) => l.Of == whole && l.Number == i).All(isIt => isIt)) return whole;
        return Add(QuantityKind.Make, value.Leaves[0].Kind, shape: shape, size: value.Leaves.Count, a: List(value.Leaves));
    }

    // Effects.

    Ref<SaidEffect> Do(Act act, Primitive kind = default, Primitive from = default, int x = 0, int y = 0, int z = 0, Ref<SaidBlock>? opens = null, int head = -1, params Ref<Recorded>?[] operands)
    {
        var number = effects++;
        if (act != Act.Store) recorder.Read.UnionWith([x, y, z]);
        return bodies.Add(new SaidEffect(
            block, number, head < 0 ? number : head, act, kind, from, x, y, z, opens, operands.ElementAtOrDefault(0), operands.ElementAtOrDefault(1), operands.ElementAtOrDefault(2), operands.ElementAtOrDefault(3)));
    }

    Leaf Giving(Act act, Primitive kind, Primitive from = default, int x = 0, int y = 0, Ref<Recorded>? a = null, Ref<Recorded>? b = null, Ref<Recorded>? c = null)
    {
        var effect = Do(act, kind, from, x, y, operands: [a, b, c]);
        return new(bodies.Add(new Recorded(Body, 0, QuantityKind.Result, null, 1, kind, 0, null, null, null, effect, null, null, null, null, null)), 0, kind);
    }

    /// <summary>Adds a block after an effect that begins it.</summary>
    /// <param name="from">The number of the effect before which everything comes that is computed for the block and is there before it.</param>
    Ref<SaidBlock> Inner(int from, bool isLoop) => bodies.Blocks[block] is var outer ? bodies.Blocks.Add(new(Body, bodies.Blocks.Count, block, from, outer.Loops + (isLoop ? 1 : 0), outer.Depth + 1)) : throw new InvalidOperationException();

    void Begin(int from, bool isLoop, Act act = Act.Begin)
    {
        var inner = Inner(from, isLoop);
        Do(act, opens: inner);
        block = inner;
        looked.Clear();
    }

    void End()
    {
        while (rests.Contains(block)) block = bodies.Blocks[block].Outer!;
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

    /// <summary>The row whose list the kernel around this goes through.</summary>
    public Leaf Walked => Only(QuantityKind.Walked, Primitive.I32);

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

    /// <summary>Which owner a row belongs to, where the column says where each owner's rows begin, and has one more entry than there are owners.</summary>
    public Leaf OwnerAt(int column, Leaf row) => new(Add(QuantityKind.Load, Primitive.I32, 3, kept: KeptIn([column]), a: Of(row)), 0, Primitive.I32);

    /// <summary>A column at a row that may not exist. It then has no meaning.</summary>
    public Leaf ColumnAtOrNothing(int column, Leaf row) => Load(column, row, Primitive.I32, mayBeMissing: true);

    /// <summary>The columns that bodies before this one have stored at the row at hand, for a kernel of several.</summary>
    readonly HashSet<int> before = [];

    /// <summary>
    /// For a kernel of several bodies: what they give the row at hand whatever is so of it. The next body takes it from here, and it is only stored if anything
    /// else reads it.
    /// </summary>
    Dictionary<int, Leaf>? passed;

    /// <summary>Whether a body asks for something that one before it stores at other rows, so that all rows have to be through with that first.</summary>
    public bool IsApart { get; private set; }

    /// <summary>Begins a kernel of several bodies.</summary>
    public void BeginSeveral() => passed = [];

    /// <summary>Goes on with the next body of the same rows. It reads what those before it have given these columns.</summary>
    public void Follow(IEnumerable<int> stored)
    {
        before.UnionWith(stored);
        changes.UnionWith(before);
    }

    /// <summary>Stores what the bodies have given a column, if that has not happened yet.</summary>
    void StorePassed(int column)
    {
        if (passed is not null && passed.Remove(column, out var value)) StoreColumn(column, Current, value);
    }

    /// <summary>Ends a kernel of several bodies, once it is known of every column whether anything reads it.</summary>
    /// <returns>The columns that are not stored.</returns>
    public IReadOnlyList<int> EndSeveral(Func<int, bool> isRead)
    {
        foreach (var column in passed!.Keys.Where(isRead).ToList()) StorePassed(column);
        IReadOnlyList<int> needless = [.. passed.Keys];
        passed = null;
        return needless;
    }

    /// <summary>What was given to a column, as a number of the kind that is asked for, if it is the same number that memory would give back.</summary>
    Leaf? PassedOn(int column, Leaf row, Primitive kind)
    {
        if (passed is null || !passed.TryGetValue(column, out var value) || !row.Equals(Current)) return null;
        if (value.Kind == kind) return value;
        var isExact = value.Kind is not (Primitive.F32 or Primitive.F64) && kind is not (Primitive.F32 or Primitive.F64) && recorder.StoredAs(column) != Primitive.U8;
        if (isExact && value.Kind == Primitive.Bool) return If(value, Constant(kind, "1"), Constant(kind, "0"));
        if (isExact && kind != Primitive.Bool) return As(kind, value);
        StorePassed(column);
        return null;
    }

    Ref<Kept> KeptIn(IReadOnlyList<int> columns, Storing form = Storing.Leaves)
    {
        IsApart |= columns.Any(before.Contains);
        recorder.Read.UnionWith(columns);
        return KeptAs(columns, form);
    }

    Ref<Kept> KeptAs(IReadOnlyList<int> columns, Storing form) => bodies.Kept(form, [.. columns.Select(c => new KeptColumn(c, recorder.StoredAs(c), recorder.IsText(c)))]);

    /// <summary>
    /// The columns of bits and of values of the fact whose row a kernel for searches has taken, if it has the value at hand. That row has its bit, or it would not
    /// have been taken, and its value was read once, before the links of the row.
    /// </summary>
    public (int Known, int Words)? Taken { get; set; }

    Leaf Load(int column, Leaf row, Primitive kind, bool mayBeMissing)
    {
        IsApart |= before.Contains(column) && !row.Equals(Current);
        if (PassedOn(column, row, kind) is { } value) return value;
        recorder.Read.Add(column);
        LooksElsewhere |= !row.Equals(Current);
        return LoadAny(column, row, kind, mayBeMissing);
    }

    Leaf LoadAny(int column, Leaf row, Primitive kind, bool mayBeMissing) =>
        changes.Contains(column) ? Giving(Act.Load, kind, recorder.StoredAs(column), column, mayBeMissing || recorder.IsText(column) ? 1 : 0, Of(row))
        : new(Add(QuantityKind.Load, kind, mayBeMissing ? 1 : 0, kept: KeptIn([column]), a: Of(row)), 0, kind);

    /// <summary>The columns it reads at the place of a row among those that wait.</summary>
    public SortedSet<int> Listed { get; } = [];

    Value Load(Source source, Leaf row, bool mayBeMissing)
    {
        if (source.Columns.Count == 0) return new(source.Type, [row]);
        if (row == Member) Listed.UnionWith(source.Columns);
        LooksElsewhere |= !row.Equals(Current);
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

    /// <summary>The same at a row that may not exist. It then has no meaning.</summary>
    public Value ReadAtOrNothing(Source source, Leaf row) => Load(source, row, mayBeMissing: true);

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
        var words = layouts.Words(value.Type);
        var of = Of(value);
        return All(Add(QuantityKind.Words, words[0], descending ? 1 : 0, words.Count == 1 ? null : bodies.Shape(words), words.Count, a: of), words);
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
                return All(Add(QuantityKind.Leb, Primitive.I32, leb.Signed ? 1 : 0, bodies.Shape(kinds), 4, a: Of(Evaluate(leb.Value))), kinds);
            case RangePiece range:
                var bytes = Evaluate(range.Bytes);
                return [bytes.Leaves[1], bytes.Leaves[0], Int(0), Int(-1)];
            default:
                var number = (FixedPiece)piece;
                var value = Evaluate(number.Value).Only;
                return
                [
                    // A number with a sign has ones above its bytes.
                    Int(number.Size), number.Size < 4 ? Op(BinaryKind.And, As(Primitive.U32, value), As(Primitive.U32, Int((1 << 8 * number.Size) - 1))) : As(Primitive.U32, value),
                    number.Size > 4 ? As(Primitive.U32, Op(BinaryKind.ShiftRightUnsigned, As(Primitive.U64, value), Int(32))) : Int(0), Int(0),
                ];
        }
    }

    /// <summary>The bucket of a key by the hash of its words.</summary>
    public Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) => Only(QuantityKind.Bucket, Primitive.I32, -1, List(words), Of(buckets));

    /// <summary>The bucket of a key among those that some starts belong to.</summary>
    public Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets) => recorder.Indexes.Contains(start) ? Only(QuantityKind.Bucket, Primitive.I32, start, List(words)) : Bucket(words, buckets);

    /// <summary>Whether a row in the bucket of a key has that key, where buckets have the words of keys too.</summary>
    /// <param name="at">Its place among the rows of all buckets.</param>
    public Leaf HasKey(int start, int members, Leaf at, IReadOnlyList<Leaf> words) => new(Add(QuantityKind.HasKey, Primitive.Bool, start, kept: KeptIn([members]), a: List([at, .. words])), 0, Primitive.Bool);

    /// <summary>Whether any row in the bucket of a key has that key, on a processor.</summary>
    public Leaf HasAny(int start, int members, Leaf bucket, IReadOnlyList<Leaf> words) =>
        new(Add(QuantityKind.HasAny, Primitive.Bool, start, kept: KeptIn([members]), a: List([bucket, .. words])), 0, Primitive.Bool);

    /// <summary>Whether a lookup of the processor finds what is at a start, which knows by itself how its rows are found.</summary>
    public bool IsLookup(int start) => recorder.Indexes.Contains(start);

    /// <summary>The row at a place among those of all buckets.</summary>
    /// <summary>Where the rows of a key begin, or end, among the rows from start to before end of those in buckets, which are in the order of their keys.</summary>
    public Leaf KeyBound(int start, int members, Leaf from, Leaf to, IReadOnlyList<Leaf> words, bool isEnd) =>
        new(Add(isEnd ? QuantityKind.AfterKey : QuantityKind.FirstKey, Primitive.I32, start, kept: KeptIn([members]), a: List([from, to, .. words])), 0, Primitive.I32);

    /// <summary>Lists that are met, so many of them, which are used for one row after another.</summary>
    public Leaf NewMeeting(int sides) => Giving(Act.MeetNew, Primitive.I32, x: sides);

    public void MeetSide(Leaf meeting, int side, int values, Leaf from, Leaf to) => Do(Act.MeetSide, x: side, y: values, operands: [meeting.Of, Of(from), Of(to)]);

    /// <summary>Begins a loop over the values that all lists have, which <see cref="CloseLoops"/> ends.</summary>
    public void OverMeet(Leaf meeting) => Open(Act.OverMeet, 0, 0, meeting.Of);

    /// <summary>How many rows of each list there are with each other, over all values that all lists have. No loop is gone over in the kernel.</summary>
    public Leaf MeetCount(Leaf meeting)
    {
        GoesOver = true;
        return Giving(Act.MeetCount, Primitive.I64, a: meeting.Of);
    }

    /// <summary>Gives a list that stays while the rows of an inner loop change another one.</summary>
    public void MeetKeep(Leaf meeting, int side, int values, Leaf from, Leaf to) => Do(Act.MeetKeep, x: side, y: values, operands: [meeting.Of, Of(from), Of(to)]);

    /// <summary>The count of the lists that are kept and this one.</summary>
    public Leaf MeetLook(Leaf meeting, int side, int values, Leaf from, Leaf to)
    {
        GoesOver = true;
        var effect = Do(Act.MeetLook, Primitive.I64, x: side, y: values, operands: [meeting.Of, Of(from), Of(to)]);
        return new(bodies.Add(new Recorded(Body, 0, QuantityKind.Result, null, 1, Primitive.I64, 0, null, null, null, effect, null, null, null, null, null)), 0, Primitive.I64);
    }

    public Leaf MeetFrom(Leaf meeting, int side) => Giving(Act.MeetFrom, Primitive.I32, x: side, a: meeting.Of);

    public Leaf MeetTo(Leaf meeting, int side) => Giving(Act.MeetTo, Primitive.I32, x: side, a: meeting.Of);

    public Leaf RowOf(int start, int members, Leaf at) =>
        recorder.Indexes.Contains(start) ? new(Add(QuantityKind.RowOf, Primitive.I32, start, kept: KeptIn([members]), a: Of(at)), 0, Primitive.I32) : ColumnAt(members, at);

    /// <summary>Whether a growing table has a fact, which is found by the hash of its words.</summary>
    /// <param name="ofLimited">For sets that become unknown if they have too many members: the row that this one is about.</param>
    public Leaf IsThere(string fact, IReadOnlyList<Leaf> words, Leaf? ofLimited)
    {
        var layout = Table(fact);
        recorder.Sets[layout.Grown] = layout;
        return new(
            Add(
                QuantityKind.Contains, Primitive.Bool, layout.Grown, kept: KeptIn([.. layout.Held.Where(h => h >= 0), layout.Slots]), a: List(words),
                b: List([Int(1), ofLimited is { } row ? ColumnAt(layout.Count, row) : Int(1)])),
            0, Primitive.Bool);
    }

    /// <summary>Whether two values of one type are equal.</summary>
    public Leaf AreEqual(Value left, Value right) => Only(QuantityKind.Binary, Primitive.Bool, (int)BinaryKind.Equal, Of(left), Of(right));

    // Expressions, and what their variables are.

    TableLayout Table(string name)
    {
        if (!Tables.ContainsKey(name)) Tables.Add(name, recorder.PlaceOf(name));
        return layouts.Tables[name];
    }

    /// <summary>The value of an expression. Rules find it, from what is around the expression here.</summary>
    public Value Evaluate(Expr expr)
    {
        if (supposed.Count > 0 && supposed.TryGetValue(expr, out var known)) return known;
        if (expr is Local local) return Evaluate(local);
        var (leaves, set) = (layouts.Leaves(expr.Type), SetOf(expr));
        if (expr is Const number) return new(expr.Type, [Constant(leaves[0], number.Value)]);
        var around = new Around();
        Describe(expr, around);
        var asked = bodies.Ask(Body, around, bodies.Expressions.NumberOf(expr, layouts, bodies), ShapeOf(expr.Type), leaves.Count, leaves[0]);
        if (leaves.Count == 1 && expr is ColumnOf { Row: Local row } of && Evaluate(row).Leaves is [var at] && at.Equals(Current)
            && Table(of.Table) is var from && from.Columns[from.Position(of.Name)] is [var only])
            columnsAsked[asked] = only;
        return Whole(expr.Type, asked, set);
    }

    /// <summary>Says what the variables of an expression are now, where its tables are and which functions its calls go to.</summary>
    void Describe(Expr expr, Around around)
    {
        var node = bodies.Expressions.NumberOf(expr, layouts, bodies);
        if (!around.Seen.Add(node)) return;
        if (supposed.Count > 0 && supposed.TryGetValue(expr, out var known))
        {
            around.Standing.Add((node, Of(known)));
            return;
        }

        LooksElsewhere |= expr switch
        {
            ColumnOf column => !IsOwnRow(column.Row),
            FactOf fact => !IsOwnRow(fact.Row),
            NestingOf nesting => !IsOwnRow(nesting.Row),
            Call call => call.Arguments.Any(a => a.Type is RefType && !IsOwnRow(a)),
            SetContains => true,
            _ => false,
        };
        switch (expr)
        {
            case Local local:
                if (IsOwnRow(local)) around.Own.Add(node);
                if (!variables.ContainsKey(local.Id) && later.TryGetValue(local.Id, out var definition))
                {
                    Describe(definition, around);
                    around.Defined.Add((node, bodies.Expressions.NumberOf(definition, layouts, bodies)));
                }
                else
                {
                    around.Standing.Add((node, Of(Evaluate(local))));
                }

                return;

            // What the kernel changes is read now.
            case ColumnOf column when changes.Count > 0 && Table(column.Table) is var table && table.Columns[table.Position(column.Name)].Any(changes.Contains):
                around.Standing.Add((node, Of(LoadNow(new(column.Type, table.Columns[table.Position(column.Name)]), Evaluate(column.Row).Only, mayBeMissing: !IsOwnRow(column.Row)))));
                return;

            case ColumnOf column: around.Places.Add(PlaceOf(column.Table)); break;
            case FactOf fact when AtHand(fact) is { } held:
                around.Standing.Add((node, Of(held)));
                return;

            case FactOf fact: around.Places.Add(PlaceOf(fact.Fact)); break;
            case NestingOf nesting: around.Places.Add(PlaceOf(nesting.Fact)); break;

            case Call call when recorder.InPlace.Contains(call.Function):
                around.Standing.Add((node, Of(InPlace(layouts.Function(call.Function), [.. call.Arguments.Select(Evaluate)]))));
                return;

            case Call call:
                var function = recorder.Function(layouts.Function(call.Function), [.. call.Arguments.Select(a => new Value(a.Type, [], SetOf(a)))]);
                Learn(function);
                around.Calls.Add((node, function.Number));
                break;

            // There is one way to look, which the layout says: a set that still grows has its members only in slots, in no order, and a finished
            // one has them sorted and no slots.
            case SetContains contains:
                var name = SetOf(contains.Set)!;
                var layout = Table(name);
                if (layout.Grown < 0)
                {
                    var search = recorder.Search((FactTable)layout.Table, layout.Columns[((FactTable)layout.Table).Keys], name);
                    Learn(search);
                    around.Calls.Add((node, search.Number));
                    break;
                }

                recorder.Sets[layout.Grown] = layout;
                around.Looks.Add((node, PlaceOf(name)));
                break;
        }

        foreach (var part in Nodes.Children(expr)) Describe((Expr)part, around);

        void Learn(KernelWriter function)
        {
            foreach (var read in function.Tables) Tables.TryAdd(read.Key, read.Value);
        }
    }

    /// <summary>What a row function gives, computed here and not called. Its variables have numbers of their own, so none of the kernel's is seen meanwhile.</summary>
    Value InPlace(Function function, IReadOnlyList<Value> given)
    {
        var around = (variables, attached, supposed, sources);
        (variables, attached, supposed, sources) = ([], [], [], new Dictionary<int, Source>());
        for (var i = 0; i < given.Count; i++) variables[function.Parameters[i].Id] = given[i];
        var result = Through([.. function.Body]) ?? throw new InvalidOperationException($"{function.Name} does not always return.");
        (variables, attached, supposed, sources) = around;
        return result;

        // What statements return, or nothing if they only set variables.
        Value? Through(IReadOnlyList<Statement> body)
        {
            for (var i = 0; i < body.Count; i++)
                switch (body[i])
                {
                    case Assign assign: variables[assign.Variable.Id] = Evaluate(assign.Value); break;
                    case Return end: return Evaluate(end.Value);
                    case If choice:
                        var holds = Evaluate(choice.Condition).Only;
                        IReadOnlyList<Statement> rest = [.. body.Skip(i + 1)];
                        if (holds == Bool(true) || holds == Bool(false)) return Through([.. holds == Bool(true) ? choice.Then : choice.Else, .. rest]);
                        if (Returns(choice))
                        {
                            var ((one, _), (other, _)) = (Side([.. choice.Then, .. rest]), Side([.. choice.Else, .. rest]));
                            return Either(holds, one!, other!);
                        }

                        var ((_, first), (_, second)) = (Side([.. choice.Then]), Side([.. choice.Else]));
                        foreach (var (id, value) in first)
                            if (second.TryGetValue(id, out var otherwise)) variables[id] = Either(holds, value, otherwise);
                        break;

                    // Each round on its own: what counts them is a constant there.
                    case Loop loop:
                        for (var round = 0; round < loop.Count; round++)
                        {
                            variables[loop.Variable.Id] = new(loop.Variable.Type, [Constant(layouts.Leaves(loop.Variable.Type)[0], In(layouts.Leaves(loop.Variable.Type)[0], loop.Start + round * loop.Step).ToString(CultureInfo.InvariantCulture))]);
                            if (Through(loop.Body) is { } given) return given;
                        }

                        break;

                    default: throw new NotSupportedException(body[i].GetType().Name);
                }

            return null;
        }

        (Value? Gives, Dictionary<int, Value> Sets) Side(IReadOnlyList<Statement> body)
        {
            var before = variables;
            variables = new(before);
            var side = (Through(body), variables);
            variables = before;
            return side;
        }

        // A number as a type has it, which wraps.
        static long In(Primitive kind, long number) => kind switch
        {
            Primitive.I8 => (sbyte)number, Primitive.U8 => (byte)number, Primitive.I16 => (short)number, Primitive.U16 => (ushort)number, Primitive.I32 => (int)number, Primitive.U32 => (uint)number, _ => number,
        };

        static bool Returns(Statement one) => one is Return || (one is If choice && (choice.Then.Any(Returns) || choice.Else.Any(Returns)));

        Value Either(Leaf holds, Value one, Value other) => one with { Leaves = [.. one.Leaves.Zip(other.Leaves, (a, b) => a == b ? a : If(holds, a, b))] };
    }

    /// <summary>The fact that has the members of a set.</summary>
    string? SetOf(Expr expr) => expr.Type is not SetType ? null : supposed.TryGetValue(expr, out var known) ? known.Set : expr switch
    {
        FactOf fact => fact.Fact,
        Local local when !variables.ContainsKey(local.Id) && later.TryGetValue(local.Id, out var definition) => SetOf(definition),
        Local local => Evaluate(local).Set,
        // Nothing asks a choice between the sets of two facts: see SetChoices.
        Choose choose => SetOf(choose.IfTrue) is var set && set == SetOf(choose.IfFalse) ? set : null,
        _ => null,
    };

    /// <summary>The fact of the row that the kernel has taken, if it is asked for.</summary>
    Value? AtHand(FactOf fact)
    {
        if (Taken is not { } taken || Table(fact.Fact) is var layout && layout.Bits != taken.Known || Evaluate(fact.Row) is not { Leaves: [var row] } || row != Walked) return null;
        return fact.Type is OptionalType { Of: var type } ? new(fact.Type, [Bool(true), .. FromWord(type, Named("(uint)held", Primitive.U32)).Leaves]) : taken.Words < 0 ? new(fact.Type, [Bool(true)]) : null;
    }

    /// <summary>Where a table is now, by its number.</summary>
    int PlaceOf(string name)
    {
        var layout = Table(name);
        return recorder.NumberOf(Tables[name], () =>
        {
            var fact = layout.Table as FactTable;
            var isSet = fact is { Combine: Combining.Union };
            return new(
                layout.Table, fact is null || isSet ? null : FactOf(layout, fact), isSet && layout.First >= 0 ? KeptIn([layout.First, layout.Count]) : null, layout.Nesting < 0 ? null : KeptIn([layout.Nesting]),
                layout.Grown, layout.Owners < 0 ? null : KeptIn([layout.Owners]), layout.Owners < 0 ? null : fact!.Columns[0].Type, layout.Slots < 0 ? null : KeptIn([.. layout.Held.Where(h => h >= 0), layout.Slots]),
                [.. layout.Table.Columns.Select((column, i) => (column.Name,
                    fact is not null && layout.Words >= 0 && i == fact.Keys ? KeptIn([layout.Words]) : i < layout.Columns.Count && layout.Columns[i].Count > 0 ? KeptIn(layout.Columns[i], StoredBy(column.Type)) : null,
                    fact is not null && layout.Words >= 0 && i == fact.Keys))]);
        });
    }

    /// <summary>
    /// Where the facts of rows are, if there is a place for each row. Nothing is chosen here: which columns the layout has says how a fact is
    /// told to be there and read, and how the fact is combined says what its value's column holds.
    /// </summary>
    Ref<FactPlace>? FactOf(TableLayout layout, FactTable fact)
    {
        if (layout.Words >= 0 || layout.Bits >= 0)
            return bodies.Place(new(Telling.Bit, fact.Combine, layout.Bits, Primitive.I32, 0, false, layout.Words >= 0 ? KeptIn([layout.Words], Storing.Word) : null));
        if (layout.Direct is { } direct)
            return bodies.Place(new(
                direct.IsThere switch { Direct.Always => Telling.Always, -1 => Telling.Value, _ => Telling.Column }, fact.Combine, direct.IsThere, Primitive.I32,
                direct.IsThere == Direct.Always ? Table(((RefType)fact.Columns[0].Type).Table).Rows : 0, direct.IsWord,
                !fact.HasValue ? null : KeptIn(direct.Columns, fact.Combine == Combining.Sum ? Storing.Total : direct.IsWord ? Storing.Word : StoredBy(fact.Columns[fact.Keys].Type))));
        return layout.Index < 0 ? null
            : bodies.Place(new(Telling.Place, fact.Combine, layout.Index, Primitive.I32, 0, false, fact.HasValue ? KeptIn(layout.Columns[fact.Keys], StoredBy(fact.Columns[fact.Keys].Type)) : null));
    }

    static Storing StoredBy(PlanType type) => type is OptionalType { Of: RefType } ? Storing.Reference : Storing.Leaves;

    Value Evaluate(Local local) =>
        variables.TryGetValue(local.Id, out var known) ? known
        : variables[local.Id] = later.TryGetValue(local.Id, out var definition) ? Evaluate(definition)
        : attached.TryGetValue(local.Id, out var other) ? Load(other.Source, other.Row, mayBeMissing: false)
        : Load(sources[local.Id], Here, mayBeMissing: false);

    /// <summary>Whether a row certainly exists, because the kernel goes over the rows of its table.</summary>
    bool IsOwnRow(Expr row) => row is Local local && (attached.TryGetValue(local.Id, out var other) ? other.Source.Columns.Count == 0 : sources.TryGetValue(local.Id, out var source) && source.Columns.Count == 0);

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

    /// <summary>Whether it reads anything at another row than the one at hand, for which each thread waits.</summary>
    public bool LooksElsewhere { get; private set; }

    /// <summary>Whether the kernel is inside a loop that it began.</summary>
    bool IsInLoop => loops.Count > 0;

    /// <summary>Goes on to the next row, of the innermost loop, unless a condition holds.</summary>
    public void Require(Leaf condition)
    {
        HasRequired = true;
        var asked = Of(condition);

        // What follows is a block of its own, because not every row comes there. Something may mean nothing for the others.
        var rest = Inner(effects, isLoop: false);
        Do(Act.SkipUnless, x: IsInLoop ? 1 : 0, opens: rest, operands: asked);
        rests.Add(rest);
        block = rest;
    }

    /// <summary>Does something only if a condition holds. What is computed for that is computed only then.</summary>
    public void When(Leaf condition, Action then, Action? otherwise = null)
    {
        if (condition == Bool(true) || condition == Bool(false))
        {
            (condition == Bool(true) ? then : otherwise)?.Invoke();
            return;
        }

        // What is asked again inside is known.
        var asked = Of(condition);
        if (holding.Contains(asked))
        {
            then();
            return;
        }

        var from = effects;
        Do(Act.If, operands: asked);
        holding.Push(asked);
        Inside(then);
        holding.Pop();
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

    Leaf Open(Act act, int x, int y, params Ref<Recorded>?[] operands)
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

    // What is stored in a block of its own is not there for every row, and what is stored for the second time is another number.
    void StoreOrPass(int column, Leaf place, Leaf value)
    {
        if (passed is null || !place.Equals(Current)) StoreColumn(column, place, value);
        else if (bodies.Blocks[block].Outer is null && !before.Contains(column) && !given.Contains(column)) passed[column] = Keep(value);
        else
        {
            StorePassed(column);
            StoreColumn(column, place, value);
        }

        given.Add(column);
    }

    /// <summary>The columns that bodies of a kernel of several have given something.</summary>
    readonly HashSet<int> given = [];

    /// <summary>What the body has stored at the row at hand, or null where it did so only under a condition or at another place.</summary>
    readonly Dictionary<int, Leaf?> stored = [];

    /// <summary>
    /// Which column has at each row what the body gives this one there, or <see cref="Parallel.Schedule.RowNumber"/> if that is the number of the row. It is null
    /// where the body computes something, or changes what it reads.
    /// </summary>
    public int? CopiedInto(int column)
    {
        if (stored.GetValueOrDefault(column) is not { } value) return null;
        return value.Equals(Current) ? Parallel.Schedule.RowNumber : ReadAsItIs(value.Of, recorder.StoredAs(column));
    }

    /// <summary>
    /// Which column has at each row a number that the word is of that the body gives this one there, which bits are turned around in it for that, and which half
    /// of the column it is, as in <see cref="Parallel.Sort"/>. It is null where the body computes something.
    /// </summary>
    public (int Column, int Turn, int Half)? WordOf(int column)
    {
        if (stored.GetValueOrDefault(column) is not { } value || bodies[value.Of] is not { Form: QuantityKind.Words, A: { } of } words) return null;
        var (kind, isWide) = (bodies[of].Kind, words.Size == 2);
        int? sign = kind switch { Primitive.I32 or Primitive.F32 when !isWide => int.MinValue, Primitive.U32 when !isWide => 0, Primitive.I64 or Primitive.F64 when isWide => int.MinValue, Primitive.U64 when isWide => 0, _ => null };
        if (sign is not { } known || ReadAsItIs(of, isWide ? Primitive.I64 : Primitive.I32) is not { } other) return null;

        // Of two halves the upper one comes first, and has the sign.
        return (other, (value.Number == 0 ? known : 0) ^ (words.Number == 1 ? -1 : 0), isWide ? 2 - value.Number : 0);
    }

    /// <summary>The columns that rules read for an expression that is what a column has at the row at hand.</summary>
    readonly Dictionary<Ref<Recorded>, int> columnsAsked = [];

    int? ReadAsItIs(Ref<Recorded> of, Primitive stored)
    {
        int? column = columnsAsked.TryGetValue(of, out var asked) ? asked
            : bodies[of] is { Form: QuantityKind.Load, Size: 1, Number: 0, Kept: { } kept, A: { } row } && row == Current.Of && bodies.ColumnsOf(kept) is [var loaded] ? loaded : null;
        return column is { } known && !changes.Contains(known) && recorder.StoredAs(known) == stored ? known : null;
    }

    void StoreColumn(int column, Leaf place, Leaf value)
    {
        stored[column] = !stored.ContainsKey(column) && place.Equals(Current) && bodies.Blocks[block].Outer is null ? value : null;
        StoreIn(column, place, value);
    }

    void StoreIn(int column, Leaf place, Leaf value) => Do(Act.Store, value.Kind, x: column, y: recorder.IsWide(column) ? 1 : recorder.StoredAs(column) == Primitive.U8 ? 2 : 0, operands: [Of(place), Of(value)]);

    public void Store(int column, Leaf value, int scale = 1, int piece = 0) =>
        StoreOrPass(column, scale == 1 ? Current : Op(BinaryKind.Add, Op(BinaryKind.Multiply, Current, Int(scale)), Int(piece)), value);

    /// <summary>Stores a value as <see cref="Layouts.Storage(PlanType)"/> says.</summary>
    public void Store(IReadOnlyList<int> columns, Value value) => StoreAt(columns, Parts(value), Current);

    /// <summary>
    /// If there is such, columns may have less room than there are places, and what has no room is not stored. Gets the columns whose rooms, called
    /// n and the number of the column, the kernel needs for that.
    /// </summary>
    public ISet<int>? Bounded { get; set; }

    /// <summary>If there is such, what would be stored waits in registers instead. It gets the columns, in their order, and the places.</summary>
    public IList<(int Column, Leaf Place)>? Delayed { get; set; }

    /// <summary>Which of those columns get the number of the row that they are of, so that it need not wait anywhere.</summary>
    public HashSet<int> DelayedRows { get; } = [];

    /// <summary>
    /// If there is such, nothing is stored, and what would be stored at this place is put on the list, for whoever keeps it with <see cref="KeepWords"/>.
    /// </summary>
    public (Leaf Place, IList<(int Column, Leaf Value)> Stored)? OnlyAt { get; set; }

    /// <summary>Stores a row of columns at a place.</summary>
    public void StoreAt(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values, Leaf place)
    {
        if (OnlyAt is { } only)
        {
            if (!place.Equals(only.Place)) return;
            foreach (var (column, value) in columns.Zip(values)) only.Stored.Add((column, value));
            return;
        }

        if (Delayed is { } delayed)
        {
            foreach (var (column, value) in columns.Zip(values))
            {
                Do(Act.KeepMade, value.Kind, x: delayed.Count, y: recorder.IsWide(column) ? 1 : 0, operands: Of(value));
                delayed.Add((column, place));
                if (value.Equals(Current) && !recorder.IsWide(column)) DelayedRows.Add(column);
            }

            return;
        }

        if (Bounded is null || columns.Count == 0)
        {
            StoreAll();
            return;
        }

        Bounded.Add(columns[0]);
        When(Op(BinaryKind.Less, place, Named($"n{columns[0]}", Primitive.I32)), StoreAll);

        void StoreAll()
        {
            for (var i = 0; i < columns.Count; i++) StoreOrPass(columns[i], place, values[i]);
        }
    }

    /// <summary>Gives a row its bit if a condition holds, and lets those that wait for it know.</summary>
    public void SetBit(Leaf condition, int column, Leaf row) => Do(Act.Reach, x: column, y: spreads?[column].Fact ?? 0, operands: [Of(condition), Of(row)]);

    /// <summary>For facts that spread: gives a row a value, if the condition holds and the value is better than what it has.</summary>
    public void SetWord(Leaf condition, int bits, Leaf row, Leaf word) => Do(
        spreads is null || spreads[bits].Spreads.IsSmallest ? Act.SpreadLower : Act.SpreadRaise, x: bits, y: spreads?[bits].Fact ?? 0, z: spreads?[bits].Spreads.Words ?? 0,
        operands: [Of(condition), Of(row), Of(word)]);

    /// <summary>For searches from many starts: says that the search of a parameter begins with a row, if a condition holds.</summary>
    public void Start(Leaf condition, Leaf parameter, Leaf row, Leaf word) => Do(Act.Start, operands: [Of(condition), Of(parameter), Of(row), Of(word)]);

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

    /// <summary>Adds bits to those that a place has.</summary>
    public void Unite(int column, Leaf row, Leaf bits) => Do(Act.Unite, x: column, operands: [Of(row), Of(bits)]);

    /// <summary>Adds to the number at a place, and gives what it was. It may come after what this thread wrote, and before what it reads next.</summary>
    public Leaf Gain(int column, Leaf row, Leaf amount, bool isOrdered) => Giving(Act.Gain, Primitive.I32, x: column, y: isOrdered ? 1 : 0, a: Of(row), b: Of(amount));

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

    /// <summary>The same, one word after another, for a kernel that keeps the words of all columns in one array.</summary>
    public void KeepWords(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values)
    {
        for (int i = 0, at = 0; i < values.Count; at += recorder.IsWide(columns[i]) ? 2 : 1, i++)
            Do(Act.KeepRow, values[i].Kind, x: at, y: recorder.IsWide(columns[i]) ? 1 : 0, operands: Of(values[i]));
        CountMade();
    }

    // What a part of a rule ends with, in the kernels for repeats that do everything together.

    /// <summary>Says which rows, next to each other, the next part is for.</summary>
    public void Go(Leaf start, Leaf count) => Do(Act.Go, operands: [Of(start), Of(count)]);

    /// <summary>The same for rows of which each leads to the next one.</summary>
    public void Follow(Leaf first) => Do(Act.Follow, operands: Of(first));

    /// <summary>Has a fact put into its table, by its number, the columns of its row, and the words that tell facts apart.</summary>
    public void Insert(int fact, IReadOnlyList<Leaf> values, IReadOnlyList<Leaf> words)
    {
        var record = recorder.Records[fact];
        for (var i = 0; i < values.Count; i++) Do(Act.KeepMade, values[i].Kind, x: record.Values[i], y: recorder.IsWide(record.Columns[i]) ? 1 : 0, operands: Of(values[i]));
        for (var i = 0; i < words.Count; i++) Do(Act.KeepMade, words[i].Kind, x: record.Words[i], operands: Of(words[i]));
        Do(Act.Insert, x: fact);
        if (record.Most > 0) Do(Act.TooDeep, x: record.Depth, y: record.Most);
    }

    /// <summary>Says for which rule what is put there counts.</summary>
    public void CountFor(int number) => Do(Act.CountFor, x: number);

    /// <summary>The columns whose size it needs besides those that its lines say.</summary>
    public SortedSet<int> Sizes { get; } = [];

    /// <summary>The first row that a chain has for a hash, or a negative number.</summary>
    public Leaf FirstOf(int heads, IReadOnlyList<Leaf> words)
    {
        Sizes.Add(heads);
        return ColumnAt(heads, Bucket(words, Named($"n{heads}", Primitive.U32)));
    }

    /// <summary>Adds a row to one result, or to the only one if that is -1.</summary>
    public void Make(int result, IReadOnlyList<Leaf> values, IReadOnlyList<int> writes)
    {
        List<Ref<Recorded>> made = [.. values.Select(Of)];
        var head = effects;
        Do(Act.Grow, x: result);
        for (var i = 0; i < writes.Count; i++) Do(Act.GrowColumn, from: recorder.StoredAs(writes[i]), x: result, y: i, head: head);
        Do(Act.EndOfGrow, head: head);
        for (var i = 0; i < writes.Count; i++) Do(Act.StoreMade, values[i].Kind, recorder.StoredAs(writes[i]), result, i, operands: made[i]);
        Do(Act.CountMade, x: result);
    }

    /// <summary>Puts a row together with all others that the kernel makes, whose key is the same. The last value is what is put together.</summary>
    /// <param name="how">As <see cref="Parallel.Produce"/> numbers it.</param>
    /// <param name="isOfRow">Only with those that the same row leads to.</param>
    public void PutTogether(int how, IReadOnlyList<Leaf> values, bool isOfRow) => Do(Act.PutTogether, values[^1].Kind, x: how, y: isOfRow ? 1 : 0, operands: [Of(values[^1]), .. values.Take(values.Count - 1).Select(Of)]);

    /// <summary>Puts a row together with all others that a pass makes for one of its results, if a condition holds. That is a choice and no branch, because whether it holds cannot be foreseen.</summary>
    public void PutTogether(int how, int result, Leaf condition, IReadOnlyList<Leaf> values) =>
        Do(Act.PutTogether, values[^1].Kind, x: how, y: 2 + result, operands: [Of(values[^1]), .. values.Take(values.Count - 1).Select(Of), Of(condition)]);

    /// <summary>
    /// The same if a condition holds. The row is stored in any case, and the next one over it if it does not, because whether it does cannot
    /// be foreseen. Only for values that are quick to compute.
    /// </summary>
    public void MakeIf(Leaf condition, int result, IReadOnlyList<Leaf> values, IReadOnlyList<int> writes)
    {
        List<Ref<Recorded>> made = [.. values.Select(Of)];
        var (kept, head) = (Of(condition), effects);
        Do(Act.Grow, x: result);
        for (var i = 0; i < writes.Count; i++) Do(Act.GrowColumn, from: recorder.StoredAs(writes[i]), x: result, y: i, head: head);
        Do(Act.EndOfGrow, head: head);
        for (var i = 0; i < writes.Count; i++) Do(Act.StoreMade, values[i].Kind, recorder.StoredAs(writes[i]), result, i, operands: [made[i], kept]);
        Do(Act.CountMade, x: result, operands: kept);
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
        for (var i = 0; i < leaves.Count; i++) Do(Act.Give, leaves[i].Kind, x: i, operands: Of(leaves[i]));
    }

    // Row functions.

    /// <summary>What a function gives.</summary>
    public void Return(IReadOnlyList<Leaf> leaves)
    {
        if (leaves.Count == 1) Do(Act.Return, leaves[0].Kind, operands: Of(leaves[0]));
        else Do(Act.ReturnAll, x: Number, operands: List(leaves));
    }

    /// <summary>A row function. What is done with its variables, and which statements nothing comes after, rules say: see <see cref="StatementLowering"/>.</summary>
    public void Write(Function function, IReadOnlyList<Value> parameters)
    {
        var said = Statements.Of(function);
        for (var i = 0; i < parameters.Count; i++)
        {
            var id = function.Parameters[i].Id;
            variables[id] = said.How(id) == Treatment.Copied ? parameters[i] with { Leaves = [.. parameters[i].Leaves.Select(Declare)] } : parameters[i];
        }

        foreach (var variable in said.Assigned)
            if (said.How(variable.Id) == Treatment.Zeroed)
                variables[variable.Id] = new(variable.Type, [.. layouts.Leaves(variable.Type).Select(kind => Declare(Constant(kind, "0")))]);
        Write(function.Body, said);
    }

    /// <summary>Writes statements, up to one that nothing comes after.</summary>
    void Write(IEnumerable<Statement> body, Statements said)
    {
        foreach (var statement in body)
        {
            switch (statement)
            {
                case Assign assign when said.How(assign.Variable.Id) == Treatment.Name:
                    variables[assign.Variable.Id] = Evaluate(assign.Value) is var named ? named with { Leaves = [.. named.Leaves.Select(Keep)] } : named;
                    break;

                case Assign assign:
                    var value = Evaluate(assign.Value);
                    var target = variables[assign.Variable.Id];
                    if (value.Set is not null) variables[assign.Variable.Id] = target with { Set = value.Set };

                    // All are looked at first, because a value may be made of what it replaces.
                    List<Leaf> values = [.. value.Leaves.Select(Keep)];
                    for (var i = 0; i < values.Count; i++) Assign(target.Leaves[i], values[i]);
                    break;

                case Return result: Return(Evaluate(result.Value).Leaves); break;
                case Plan.Break: Do(Act.Break); break;
                case Continue: Do(Act.Continue); break;
                case If choice: When(Evaluate(choice.Condition).Only, () => Write(choice.Then, said), choice.Else.Count == 0 ? null : () => Write(choice.Else, said)); break;

                case Loop loop:
                    var kind = layouts.Leaves(loop.Variable.Type)[0];
                    var inner = Inner(effects, isLoop: true);
                    var effect = Do(Act.OverCount, Primitive.I32, x: loop.Count, opens: inner);
                    var counter = new Leaf(bodies.Add(new Recorded(Body, 0, QuantityKind.Result, null, 1, Primitive.I32, 0, null, null, null, effect, null, null, null, null, null)), 0, Primitive.I32);
                    block = inner;
                    looked.Clear();
                    variables[loop.Variable.Id] = new(loop.Variable.Type,
                    [
                        As(kind, Op(BinaryKind.Add, Constant(Primitive.I64, Text(loop.Start)), Op(BinaryKind.Multiply, As(Primitive.I64, counter), Constant(Primitive.I64, Text(loop.Step))))),
                    ]);
                    Within(() =>
                    {
                        Write(loop.Body, said);
                        return true;
                    });
                    End();
                    break;
            }

            if (said.EndsBody(statement)) return;
        }

        static string Text(long number) => number.ToString(CultureInfo.InvariantCulture);
    }
}
