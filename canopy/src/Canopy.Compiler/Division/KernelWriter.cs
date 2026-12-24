using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// Writes the expressions of a plan as the statements of one kernel. A back end supplies the operations on leaves in
/// its own language, and decides how each is done there.
/// </summary>
abstract class KernelWriter(Layouts layouts)
{
    readonly List<CodeLine> lines = [];
    readonly List<Dictionary<Expr, Value>> known = [[]];
    readonly Dictionary<int, Value> variables = [];
    IReadOnlyDictionary<int, Source> sources = new Dictionary<int, Source>();

    /// <summary>Variables of rows that loops inside the kernel go over.</summary>
    readonly Dictionary<int, (Source Source, Leaf Row)> attached = [];
    readonly Dictionary<int, Expr> later = [];

    /// <summary>In how many of the loops the kernel is that began before a variable got its value.</summary>
    readonly Dictionary<int, int> within = [];

    /// <summary>Places that something can still be put at: a line, and how many blocks that is in.</summary>
    readonly List<(int Line, int Depth)> places = [];

    /// <summary>Where each loop begins that the kernel is in.</summary>
    readonly List<int> begun = [];

    /// <summary>Variables that are remembered once they are computed, and where that is said.</summary>
    readonly Dictionary<int, int> remembered = [];

    /// <summary>Lines where something begins that is taken out again, the innermost last.</summary>
    readonly List<int> aside = [];

    /// <summary>What was computed where the kernel is now, and in the blocks around that, by how it was. The innermost block is last.</summary>
    readonly List<Dictionary<Computed, Leaf>> computed = [[]];

    /// <summary>What chose between two values, and these.</summary>
    readonly Dictionary<string, (string Condition, Leaf IfTrue, Leaf IfFalse)> chosen = [];

    /// <summary>Names of what can still change.</summary>
    readonly HashSet<string> changing = [];
    int names;
    int depth;
    bool isFunction;

    protected Layouts Layouts => layouts;

    /// <summary>What the kernel does.</summary>
    public IReadOnlyList<CodeLine> Code => lines;

    /// <summary>Adds a line where the kernel is.</summary>
    protected void Add(CodeLine line) => lines.Add(line with { Depth = line.Depth + depth });

    /// <summary>Does something that every back end has.</summary>
    protected void Do(Act act, params Leaf[] operands) => lines.Add(new(act, depth, "", operands));

    /// <summary>
    /// Computes a value, and gives it a name. What was computed already is there once. Drivers would find that too, but the time they take grows
    /// faster than the text does.
    /// </summary>
    protected Leaf Compute(Act act, Primitive kind, IReadOnlyList<Leaf> operands, Primitive from = default, int a = 0, int b = 0)
    {
        string Operand(int number) => number < operands.Count ? operands[number].Text : "";
        var how = new Computed(act, kind, from, a, b, Operand(0), Operand(1), Operand(2));
        var isSame = !isFunction && IsAlwaysSame(act) && operands.All(o => !changing.Contains(o.Text));
        if (isSame)
            for (var i = computed.Count - 1; i >= 0; i--)
                if (computed[i].TryGetValue(how, out var before)) return before;

        var name = NewName();
        lines.Add(new(act, depth, name, operands, kind, from, a, b));
        var result = new Leaf(name, kind);
        if (isSame) computed[computed.Count - 1].Add(how, result);
        return result;
    }

    /// <summary>How a value was computed.</summary>
    readonly record struct Computed(Act Act, Primitive Kind, Primitive From, int A, int B, string First, string Second, string Third);

    /// <summary>Whether something depends on nothing but its operands, of which it has no more than three.</summary>
    static bool IsAlwaysSame(Act act) => act is Act.RowCount or Act.Choose or Act.Unary or Act.Binary or Act.Convert or Act.Word or Act.Narrow
        or Act.VectorRowCount or Act.VectorChoose or Act.VectorUnary or Act.VectorBinary or Act.VectorConvert or Act.VectorWord;

    /// <summary>A name for something that can change.</summary>
    protected string Variable(string? value, Primitive kind)
    {
        var name = NewVariable(value, kind);
        changing.Add(name);
        return name;
    }

    protected void Do(Act act, IReadOnlyList<Leaf> operands, Primitive kind = default, Primitive from = default, int a = 0, int b = 0) =>
        lines.Add(new(act, depth, "", operands, kind, from, a, b));

    /// <summary>The columns read, by this kernel and the functions it calls.</summary>
    public SortedSet<int> Reads { get; } = [];

    /// <summary>The row counts this kernel looks at.</summary>
    public SortedSet<int> Counts { get; } = [];

    /// <summary>The number of the row being computed.</summary>
    protected abstract Leaf Row { get; }

    /// <summary>Whether a choice computes both of its sides, as it must where one kernel handles many rows at once.</summary>
    protected virtual bool ComputesBothSides => false;

    // Operations on leaves.

    protected abstract Leaf Literal(Primitive kind, string value);

    /// <param name="mayBeMissing">Whether the row may not exist. The result then has no meaning.</param>
    protected abstract Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing);

    protected abstract Leaf LoadRowCount(int rows);

    protected abstract void StoreColumn(int column, string place, Leaf value);

    /// <summary>Whether a growing set has a member, by the words of its key and the member.</summary>
    protected abstract Leaf Has(int grown, IReadOnlyList<Leaf> words);

    /// <summary>Whether a row has its bit. One that does not exist has none.</summary>
    protected abstract Leaf LoadBit(int column, Leaf row);

    /// <summary>Gives a row its bit if a condition holds, and lets those that wait for it know.</summary>
    public abstract void SetBit(Leaf condition, int column, Leaf row);

    /// <summary>Counts a row for a part of the kernel if a condition holds.</summary>
    public abstract void CountRow(Leaf condition, int column, int part);

    protected abstract Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse);

    protected abstract Leaf Unary(UnaryKind kind, Leaf value, Primitive result);

    protected abstract Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result);

    protected abstract Leaf Convert(Leaf value, Primitive to);

    /// <summary>The words that order a leaf, the most important first.</summary>
    protected abstract IReadOnlyList<Leaf> WordsOf(Leaf value);

    /// <summary>A length and three words of bytes.</summary>
    protected abstract IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned);

    protected abstract string Let(string value, Primitive kind);

    protected abstract string NewVariable(string? value, Primitive kind);

    protected abstract Value Call(Function function, IReadOnlyList<Value> arguments);

    protected abstract void ReturnLeaves(IReadOnlyList<Leaf> leaves);

    // What rules are made of.

    public Leaf Int(int value) => Literal(Primitive.I32, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// The row whose variables are bound. It is the one being computed, unless the kernel goes over what rows expanded to.
    /// </summary>
    public Leaf Here => Origin ?? Row;

    /// <summary>The row that the one being computed came from, if it is another one.</summary>
    public Leaf? Origin { get; set; }

    /// <summary>The number of the row being computed, wherever it came from.</summary>
    public Leaf Current => Row;

    public Leaf Constant(Primitive kind, string value) => Literal(kind, value);

    /// <summary>Computes an expression as if some variables had certain values.</summary>
    public Value Assume(IReadOnlyList<(int Variable, Value Value)> values, Expr expr)
    {
        known.Add([]);
        foreach (var (variable, value) in values) Define(variable, value);
        var result = Evaluate(expr);
        foreach (var (variable, _) in values) variables.Remove(variable);
        known.RemoveAt(known.Count - 1);
        return result;
    }

    public Leaf Bool(bool value) => Literal(Primitive.Bool, value ? "true" : "false");

    public Leaf Op(BinaryKind kind, Leaf left, Leaf right) =>
        Named(Binary(kind, left, right, IsComparison(kind) ? Primitive.Bool : left.Kind));

    public Leaf Not(Leaf value) => Named(Unary(UnaryKind.Not, value, Primitive.Bool));

    public Leaf If(Leaf condition, Leaf ifTrue, Leaf ifFalse)
    {
        // What the same condition chose before is known on each side.
        if (chosen.TryGetValue(ifTrue.Text, out var yes) && yes.Condition == condition.Text) ifTrue = yes.IfTrue;
        if (chosen.TryGetValue(ifFalse.Text, out var no) && no.Condition == condition.Text) ifFalse = no.IfFalse;
        if (ifTrue == ifFalse || condition.Text == Bool(true).Text) return ifTrue;
        if (condition.Text == Bool(false).Text) return ifFalse;
        var result = Named(Select(condition, ifTrue, ifFalse));
        if (!isFunction && !new[] { condition, ifTrue, ifFalse }.Any(o => changing.Contains(o.Text))) chosen[result.Text] = (condition.Text, ifTrue, ifFalse);
        return result;
    }

    public Leaf As(Primitive kind, Leaf value) => value.Kind == kind ? value : Named(Convert(value, kind));

    public Leaf RowCount(int rows)
    {
        Counts.Add(rows);
        return Named(LoadRowCount(rows));
    }

    /// <summary>A column at a distance from the row being computed.</summary>
    public Leaf Column(int column, Primitive kind = Primitive.I32, int after = 0) =>
        Load(column, after == 0 ? Here : Op(BinaryKind.Add, Here, Int(after)), kind, mayBeMissing: false);

    /// <summary>A column at another row.</summary>
    public Leaf ColumnAt(int column, Leaf row, Primitive kind = Primitive.I32) => Load(column, row, kind, mayBeMissing: false);

    /// <summary>A column at a row that may not exist. It then has no meaning.</summary>
    public Leaf ColumnAtOrNothing(int column, Leaf row) => Load(column, row, Primitive.I32, mayBeMissing: true);

    /// <summary>A variable of the row being computed.</summary>
    public Value Read(Source source) => Load(source);

    /// <summary>A value of the same kind at another row.</summary>
    public Value ReadAt(Source source, Leaf row) => Load(source, row, mayBeMissing: false);

    public void Store(int column, Leaf value, int scale = 1, int piece = 0)
    {
        var place = scale == 1 ? Row : Op(BinaryKind.Add, Op(BinaryKind.Multiply, Row, Int(scale)), Int(piece));
        StoreColumn(column, place.Text, value);
    }

    /// <summary>Gives a variable a value that is computed where it is first needed.</summary>
    public void DefineLater(int variable, Expr value) => later[variable] = value;

    /// <summary>A value as the leaves that are stored. A missing reference is -1.</summary>
    public IReadOnlyList<Leaf> Parts(Value value) =>
        value.Type is OptionalType { Of: RefType } ? [If(value.Leaves[0], value.Leaves[1], Int(-1))] : value.Leaves;

    /// <summary>Whether a row has its bit.</summary>
    public Leaf Bit(int column, Leaf row)
    {
        Reads.Add(column);
        return Named(LoadBit(column, row));
    }

    /// <summary>Takes an expression as true for the rest of the kernel.</summary>
    public void Suppose(Expr expr) => Suppose(expr, new(expr.Type, [Bool(true)]));

    /// <summary>Uses a value wherever an expression is asked for.</summary>
    public void Suppose(Expr expr, Value value) => known[0][expr] = value;

    /// <summary>For what waits for a fact: where the row is among all that wait.</summary>
    public virtual Leaf Member => throw new NotSupportedException();

    /// <summary>Gives a variable a value for the rest of the kernel.</summary>
    public void Define(int variable, Value value) => (variables[variable], within[variable]) = (value, loops);

    /// <summary>Stores a value as <see cref="Layouts.Storage(PlanType)"/> says.</summary>
    public void Store(IReadOnlyList<int> columns, Value value)
    {
        if (value.Type is OptionalType { Of: RefType })
        {
            Store(columns[0], If(value.Leaves[0], value.Leaves[1], Int(-1)));
            return;
        }

        for (var i = 0; i < columns.Count; i++) Store(columns[i], value.Leaves[i]);
    }

    /// <summary>The variables of the row being computed.</summary>
    public void Bind(IReadOnlyDictionary<int, Source> row) => sources = row;

    /// <summary>Stores a row of columns at a place.</summary>
    public void StoreAt(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values, Leaf place)
    {
        for (var i = 0; i < columns.Count; i++) StoreColumn(columns[i], place.Text, values[i]);
    }

    /// <summary>Does something again and again for as long as a condition holds.</summary>
    public void Repeat(Func<Leaf> condition, Action body)
    {
        var outer = new HashSet<int>(variables.Keys);
        Do(Act.Forever);
        Enter();
        Do(Act.BreakUnless, condition().Text);
        body();
        Leave();
        Do(Act.End);
        foreach (var inner in variables.Keys.Where(v => !outer.Contains(v)).ToList()) variables.Remove(inner);
    }

    /// <summary>A place for so many numbers that only this row uses.</summary>
    public virtual string NewArray(int count) => throw new NotSupportedException();

    public Leaf LoadArray(string array, Leaf place) => Compute(Act.LoadArray, Primitive.I32, [array, place]);

    public void StoreArray(string array, Leaf place, Leaf value) => Do(Act.SetArray, array, place.Text, value.Text);

    /// <summary>Ends what the kernel does for its row.</summary>
    public virtual void StopRow() => throw new NotSupportedException();

    /// <summary>A number that is negative until another thread has written it, or if that takes too long, or without a row.</summary>
    public virtual Leaf Await(int column, Leaf row) => throw new NotSupportedException();

    /// <summary>Takes one from a number that other threads change too, and gives what it was.</summary>
    public virtual Leaf TakeOne(int column, Leaf row) => throw new NotSupportedException();

    /// <summary>For facts that spread: gives a row a value, if the condition holds and the value is better than what it has.</summary>
    public virtual void SetWord(Leaf condition, int bits, Leaf row, Leaf word) => throw new NotSupportedException();

    /// <summary>Says that a row has something, which others may say too.</summary>
    public virtual void Mark(int column, Leaf row) => throw new NotSupportedException();

    /// <summary>Puts a word at a place if it is larger or, if that is asked for, smaller than what is there.</summary>
    public virtual void Raise(int column, Leaf row, Leaf word, bool isSmallest) => throw new NotSupportedException();

    /// <summary>Stores the one value that a row has. If it has another one already, the rules are wrong.</summary>
    /// <param name="isThere">Says which rows have one, or -1 if a value of zero or more does.</param>
    /// <param name="isOnce">Whether each row certainly gets one only once.</param>
    public virtual void Claim(int isThere, IReadOnlyList<int> columns, Leaf row, IReadOnlyList<Leaf> parts, bool isOnce, string problem) => throw new NotSupportedException();

    /// <summary>Adds to the 64-bit sum at a place.</summary>
    public virtual void AddTo(int column, Leaf row, Leaf amount) => throw new NotSupportedException();

    /// <summary>Whether a row is one of the few that are picked as if at random. It always is, or never.</summary>
    public virtual Leaf IsSampled(Leaf row) => throw new NotSupportedException();

    /// <summary>Counts one more row that the kernel makes.</summary>
    public virtual void CountMade() => throw new NotSupportedException();

    /// <summary>Stores a row that the kernel makes, after those it made before.</summary>
    public virtual void StoreMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => throw new NotSupportedException();

    /// <summary>A variable that later rows see changed.</summary>
    public Leaf Declare(Leaf value) => new(Variable(value.Text, value.Kind), value.Kind);

    public void Assign(Leaf variable, Leaf value) => Do(Act.Set, variable.Text, value.Text);

    /// <summary>Gives a leaf a name of its own that keeps what it is now.</summary>
    public Leaf Keep(Leaf value) => new(Let(value.Text, value.Kind), value.Kind);

    /// <summary>Does something only if a condition holds. What is computed for that is computed only then.</summary>
    public void When(Leaf condition, Action then, Action? otherwise = null)
    {
        if (condition.Text == "true")
        {
            then();
            return;
        }

        if (condition.Text == "false")
        {
            otherwise?.Invoke();
            return;
        }

        Do(Act.If, condition.Text);
        Block(then);
        if (otherwise is null) return;
        Do(Act.Else);
        Block(otherwise);

        void Block(Action body)
        {
            var outer = new HashSet<int>(variables.Keys);
            Do(Act.Begin);
            Enter();
            body();
            Leave();
            Do(Act.End);
            foreach (var inner in variables.Keys.Where(v => !outer.Contains(v)).ToList()) variables.Remove(inner);
        }
    }

    /// <summary>The variables of another row than the one being computed.</summary>
    public void Attach(IReadOnlyDictionary<int, Source> row, Leaf at)
    {
        foreach (var variable in row)
        {
            attached[variable.Key] = (variable.Value, at);
            within[variable.Key] = loops;
            variables.Remove(variable.Key);
        }
    }

    /// <summary>Goes on to the next row, of the innermost loop, unless a condition holds.</summary>
    public void Require(Leaf condition)
    {
        HasRequired = true;
        Do(Act.SkipUnless, condition.Text, SkipText(loops > 0));
    }

    /// <summary>Whether the kernel may leave out some rows.</summary>
    public bool HasRequired { get; private set; }

    /// <summary>Whether the kernel is inside a loop that it began.</summary>
    public bool IsInLoop => loops > 0;

    /// <summary>The statement that goes on to the next row.</summary>
    protected virtual string SkipText(bool isInLoop) => "continue;";

    /// <summary>Begins a loop over the members of a growing set, or over every row if it is unknown.</summary>
    public Leaf AlongSet(int next, Leaf first, Leaf isUnknown, Leaf everything)
    {
        Reads.Add(next);
        var row = NewName();
        var start = If(isUnknown, If(Op(BinaryKind.Greater, everything, Int(0)), Int(0), Int(-1)), first);
        BeginLoop();
        BeginAlongSet(row, next, start, isUnknown, everything);
        return Open(row);
    }

    /// <summary>Begins a loop over consecutive rows, which <see cref="CloseLoops"/> ends.</summary>
    public Leaf Over(Leaf start, Leaf count)
    {
        var (row, end) = (NewName(), Named(Binary(BinaryKind.Add, start, count, Primitive.I32)));
        BeginLoop();
        Do(Act.OverRows, row, start.Text, end.Text);
        return Open(row);
    }

    /// <summary>Begins a loop over the rows that a <see cref="Canopy.Compiler.Division"/> chain has for a hash.</summary>
    public Leaf Along(int heads, int next, IReadOnlyList<Leaf> words)
    {
        Reads.Add(heads);
        Reads.Add(next);
        var row = NewName();
        BeginLoop();
        BeginAlong(row, heads, next, words);
        return Open(row);
    }

    // What a part of a rule ends with, in the kernels for repeats that do everything together.

    /// <summary>Says which rows, next to each other, the next part is for.</summary>
    public virtual void Go(Leaf start, Leaf count) => throw new NotSupportedException();

    /// <summary>The same for rows of which each leads to the next one.</summary>
    public virtual void Follow(Leaf first) => throw new NotSupportedException();

    /// <summary>Has a fact put into its table, by its number, the columns of its row, and the words that tell facts apart.</summary>
    public virtual void Insert(int fact, IReadOnlyList<Leaf> values, IReadOnlyList<Leaf> words) => throw new NotSupportedException();

    /// <summary>Says for which rule what is put there counts.</summary>
    public virtual void CountFor(int number) => throw new NotSupportedException();

    /// <summary>The first row that a chain has for a hash, or a negative number.</summary>
    public virtual Leaf FirstOf(int heads, IReadOnlyList<Leaf> words) => throw new NotSupportedException();

    /// <summary>Begins a loop over the rows that have a hash.</summary>
    protected virtual void BeginAlong(string row, int heads, int next, IReadOnlyList<Leaf> words) => throw new NotSupportedException();

    protected virtual void BeginAlongSet(string row, int next, Leaf start, Leaf isUnknown, Leaf everything) => throw new NotSupportedException();

    /// <summary>The bucket of a key by the hash of its words.</summary>
    public virtual Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) => throw new NotSupportedException();

    /// <summary>The bucket of a key among those that some starts belong to.</summary>
    public virtual Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets) => Bucket(words, buckets);

    int loops;

    void BeginLoop() => begun.Add(NewPlace());

    int NewPlace()
    {
        places.Add((lines.Count, depth));
        return places.Count - 1;
    }

    /// <summary>
    /// Has variables that take long computed where one is first needed, and remembered for all of the kernel that follows. What is needed
    /// in several places that not every row comes to is then computed at most once, and not at all for the other rows.
    /// </summary>
    public void Remember(IEnumerable<int> variables)
    {
        var place = NewPlace();
        foreach (var variable in variables)
            if (later.TryGetValue(variable, out var value) && TakesLong(value)) remembered.TryAdd(variable, place);
    }

    Leaf Open(string row)
    {
        Do(Act.Begin);
        Enter();
        loops++;
        return new(row, Primitive.I32);
    }

    public void CloseLoops()
    {
        for (; loops > 0; loops--)
        {
            Leave();
            Do(Act.End);
            begun.RemoveAt(begun.Count - 1);
        }
    }

    /// <summary>The words that order a value. Equal values, and only those, have equal words.</summary>
    public IReadOnlyList<Leaf> Words(Value value, bool descending = false)
    {
        IEnumerable<Leaf> words;
        if (value.Type is OptionalType { Of: RefType })
            words = [If(value.Leaves[0], Op(BinaryKind.Add, value.Leaves[1], Int(1)), Int(0))];
        else if (value.Type is OptionalType)
            words = WordsOf(value.Leaves[0]).Concat(value.Leaves.Skip(1).SelectMany(WordsOf).Select(w => If(value.Leaves[0], w, As(w.Kind, Int(0)))));
        else
            words = value.Leaves.SelectMany(WordsOf);
        return [.. words.Select(w => descending ? Named(Unary(UnaryKind.Complement, w, w.Kind)) : w)];
    }

    /// <summary>The value that one word orders, from that word.</summary>
    public Value FromWord(PlanType type, Leaf word)
    {
        var kind = layouts.Leaves(type)[0];
        return new(type,
        [
            kind switch
            {
                Primitive.Bool => Op(BinaryKind.NotEqual, word, Constant(Primitive.U32, "0")),
                Primitive.I8 or Primitive.I16 or Primitive.I32 => As(kind, As(Primitive.I32, Op(BinaryKind.Xor, word, Constant(Primitive.U32, "2147483648")))),
                _ => As(kind, word),
            },
        ]);
    }

    /// <summary>A piece of written bytes as a length and three words.</summary>
    public IReadOnlyList<Leaf> Piece(Piece piece)
    {
        switch (piece)
        {
            case LebPiece leb: return Leb(Evaluate(leb.Value).Only, leb.Signed);
            case RangePiece range:
                var bytes = Evaluate(range.Bytes);
                return [bytes.Leaves[1], bytes.Leaves[0], Int(0), Int(-1)];
            default:
                var number = (FixedPiece)piece;
                var value = Evaluate(number.Value).Only;
                var low = As(Primitive.U32, value);
                var high = number.Size > 4
                    ? As(Primitive.U32, Op(BinaryKind.ShiftRightUnsigned, As(Primitive.U64, value), Int(32)))
                    : Int(0);
                return [Int(number.Size), low, high, Int(0)];
        }
    }

    /// <summary>Whether the values of two rows of one type are equal.</summary>
    public Leaf AreEqual(Value left, Value right)
    {
        if (left.Type is OptionalType optional)
        {
            var (first, second) = (left.Part(1, optional.Of, left.Leaves.Count - 1), right.Part(1, optional.Of, right.Leaves.Count - 1));
            var same = Op(BinaryKind.Equal, left.Leaves[0], right.Leaves[0]);
            return Op(BinaryKind.And, same, Op(BinaryKind.Or, Not(left.Leaves[0]), AreEqual(first, second)));
        }

        var inStruct = layouts.Structure(left.Type) is not null;
        return left.Leaves.Zip(right.Leaves, (a, b) =>
        {
            var equal = Op(BinaryKind.Equal, a, b);
            if (!inStruct || a.Kind is not (Primitive.F32 or Primitive.F64)) return equal;

            // Records compare fields with Equals, for which NaN equals NaN.
            var bothMissing = Op(BinaryKind.And, Op(BinaryKind.NotEqual, a, a), Op(BinaryKind.NotEqual, b, b));
            return Op(BinaryKind.Or, equal, bothMissing);
        }).Aggregate((a, b) => Op(BinaryKind.And, a, b));
    }

    public Value Evaluate(Expr expr)
    {
        if (isFunction || expr is Local or Const) return Compute(expr);
        for (var i = known.Count - 1; i >= 0; i--)
            if (known[i].TryGetValue(expr, out var before))
                return before;
        return known[known.Count - 1][expr] = loops > 0 && !ComputesBothSides && TakesLong(expr) && LoopsOf(expr) is var outer && outer < loops ? ComputeOnce(expr, begun[outer]) : Compute(expr);
    }

    /// <summary>Whether something is worth remembering rather than computing it again.</summary>
    static bool TakesLong(Expr expr) => Nodes.All(expr).Any(n => n is Plan.Call or SetContains);

    /// <summary>In how many loops an expression must be, because of what it uses.</summary>
    int LoopsOf(Expr expr) => Nodes.All(expr).OfType<Local>().Select(l => within.TryGetValue(l.Id, out var known) ? known : later.TryGetValue(l.Id, out var value) ? within[l.Id] = LoopsOf(value) : 0).Append(0).Max();

    /// <summary>
    /// Computes something that is the same from a place on where it is first needed, and remembers it. For a loop that is at most once for
    /// each time it runs, and not at all if no row needs it.
    /// </summary>
    Value ComputeOnce(Expr expr, int place)
    {
        var (value, body) = Aside(() => Compute(expr));

        // What is remembered is there before the loop begins.
        var at = lines.Count;
        var (line, blocks) = places[place];
        var (inside, results) = (depth, new List<Leaf>());
        depth = blocks;
        var isKnown = new Leaf(Variable(Bool(false).Text, Primitive.Bool), Primitive.Bool);
        foreach (var leaf in value.Leaves) results.Add(new(Variable(Literal(leaf.Kind, leaf.Kind == Primitive.Bool ? "false" : "0").Text, leaf.Kind), leaf.Kind));
        depth = inside;
        var before = lines.GetRange(at, lines.Count - at);
        lines.RemoveRange(at, before.Count);
        lines.InsertRange(line, before);
        for (var i = 0; i < places.Count; i++)
            if (places[i].Line >= line) places[i] = (places[i].Line + before.Count, places[i].Depth);
        for (var i = 0; i < aside.Count; i++)
            if (aside[i] >= line) aside[i] += before.Count;

        Do(Act.IfBegin, Unary(UnaryKind.Not, isKnown, Primitive.Bool).Text);
        lines.AddRange(body);
        depth++;
        for (var i = 0; i < results.Count; i++) Do(Act.Set, results[i].Text, value.Leaves[i].Text);
        changing.ExceptWith(results.Select(r => r.Text));
        Do(Act.Set, isKnown.Text, Bool(true).Text);
        depth--;
        Do(Act.End);
        return value with { Leaves = results };
    }

    Value Compute(Expr expr)
    {
        switch (expr)
        {
            case Local local:
                if (variables.TryGetValue(local.Id, out var variable)) return variable;
                if (later.TryGetValue(local.Id, out var definition)) return variables[local.Id] = remembered.TryGetValue(local.Id, out var place) && depth > places[place].Depth ? ComputeOnce(definition, place) : Evaluate(definition);
                var loaded = attached.TryGetValue(local.Id, out var other)
                    ? other.Source.Columns.Count == 0 ? new(other.Source.Type, [other.Row]) : Load(other.Source, other.Row, mayBeMissing: false)
                    : Load(sources[local.Id]);
                return isFunction ? loaded : variables[local.Id] = loaded;

            case Const number: return new(expr.Type, [Literal(layouts.Leaves(number.Type)[0], number.Value)]);
            case ColumnOf column: return ReadColumn(column);
            case FactOf fact: return ReadFact(fact);
            case NestingOf nesting: return new(expr.Type, [Load(layouts.Tables[nesting.Fact].Nesting, Evaluate(nesting.Row).Only, Primitive.I32, mayBeMissing: !IsOwnRow(nesting.Row))]);

            case FieldOf field:
                var whole = Evaluate(field.Value);
                var start = 0;
                foreach (var f in layouts.Structure(field.Value.Type)!.Fields)
                {
                    var count = layouts.Leaves(f.Type).Count;
                    if (f.Name == field.Name) return whole.Part(start, f.Type, count);
                    start += count;
                }

                break;

            case Make make: return new(expr.Type, [.. make.Fields.SelectMany(f => Evaluate(f).Leaves)]);
            case None: return Nothing(expr.Type);
            case Some some: return new(expr.Type, [Literal(Primitive.Bool, "true"), .. Evaluate(some.Value).Leaves]);
            case HasValue has: return new(expr.Type, [Evaluate(has.Optional).Leaves[0]]);
            case ValueOf value: return Evaluate(value.Optional) is var from ? from.Part(1, expr.Type, from.Leaves.Count - 1) : from;
            case RangeCount count: return new(expr.Type, [Evaluate(count.Range).Leaves[1]]);

            case RangeAt at:
            {
                var range = Evaluate(at.Range);
                var position = Evaluate(at.Position).Only;
                var exists = Op(BinaryKind.And,
                    Op(BinaryKind.GreaterOrEqual, position, Int(0)), Op(BinaryKind.Less, position, range.Leaves[1]));
                return new(expr.Type, [exists, Op(BinaryKind.Add, range.Leaves[0], position)]);
            }

            case RangeContains contains:
            {
                var range = Evaluate(contains.Range);
                var from0 = Op(BinaryKind.Subtract, Evaluate(contains.Row).Only, range.Leaves[0]);
                return new(expr.Type, [Op(BinaryKind.And,
                    Op(BinaryKind.GreaterOrEqual, from0, Int(0)), Op(BinaryKind.Less, from0, range.Leaves[1]))]);
            }

            case RangeIndex index:
            {
                var range = Evaluate(index.Range);
                var from0 = Op(BinaryKind.Subtract, Evaluate(index.Row).Only, range.Leaves[0]);
                return new(expr.Type, [Op(BinaryKind.And, Op(BinaryKind.GreaterOrEqual, from0, Int(0)), Op(BinaryKind.Less, from0, range.Leaves[1])), from0]);
            }

            case RangePart part:
            {
                var range = Evaluate(part.Range);
                var from0 = Op(BinaryKind.Min, Op(BinaryKind.Max, Evaluate(part.From).Only, Int(0)), range.Leaves[1]);
                var left = Op(BinaryKind.Subtract, range.Leaves[1], from0);
                return new(expr.Type, [Op(BinaryKind.Add, range.Leaves[0], from0), Op(BinaryKind.Min, Op(BinaryKind.Max, Evaluate(part.Count).Only, Int(0)), left)]);
            }

            case SetIsUnknown unknown: return new(expr.Type, [Op(BinaryKind.Less, Evaluate(unknown.Set).Leaves[1], Int(0))]);
            case SetContains contains: return new(expr.Type, [Contains(Evaluate(contains.Set), Evaluate(contains.Member))]);
            case Choose choose: return Choice(choose);
            case Plan.Convert convert: return new(expr.Type, [As(layouts.Leaves(expr.Type)[0], Evaluate(convert.Value).Only)]);

            case SafeDivide divide:
            {
                var (value, divisor) = (Evaluate(divide.Value).Only, Evaluate(divide.Divisor).Only);
                var ifZero = Evaluate(divide.IfZero).Only;
                var kind = divide.Remainder ? BinaryKind.Remainder : BinaryKind.Divide;
                var zero = Literal(value.Kind, "0");
                var one = Literal(value.Kind, "1");
                var isZero = Op(BinaryKind.Equal, divisor, zero);
                if (value.Kind is not (Primitive.I32 or Primitive.I64))
                    return new(expr.Type, [If(isZero, ifZero, Op(kind, value, If(isZero, one, divisor)))]);
                var isMinusOne = Op(BinaryKind.Equal, divisor, Literal(value.Kind, "-1"));
                var usual = Op(kind, value, If(Op(BinaryKind.Or, isZero, isMinusOne), one, divisor));
                var ofMinusOne = divide.Remainder ? zero : Named(Unary(UnaryKind.Negate, value, value.Kind));
                return new(expr.Type, [If(isZero, ifZero, If(isMinusOne, ofMinusOne, usual))]);
            }

            case Unary unary:
                return new(expr.Type, [Named(Unary(unary.Kind, Evaluate(unary.Value).Only, layouts.Leaves(expr.Type)[0]))]);

            case Binary { Kind: BinaryKind.Equal or BinaryKind.NotEqual } equality:
                var equal = AreEqual(Evaluate(equality.Left), Evaluate(equality.Right));
                return new(expr.Type, [equality.Kind == BinaryKind.Equal ? equal : Not(equal)]);

            case Binary binary:
                return new(expr.Type,
                    [Named(Binary(binary.Kind, Evaluate(binary.Left).Only, Evaluate(binary.Right).Only, layouts.Leaves(expr.Type)[0]))]);

            case Call call: return Call(layouts.Function(call.Function), [.. call.Arguments.Select(Evaluate)]);
        }

        throw new NotSupportedException(expr.GetType().Name);
    }

    Value ReadColumn(ColumnOf column)
    {
        var table = layouts.Tables[column.Table];
        var position = table.Position(column.Name);
        if (table.Words >= 0 && position == ((FactTable)table.Table).Keys) return FromWord(column.Type, Load(table.Words, Evaluate(column.Row).Only, Primitive.U32, mayBeMissing: true));
        return Load(new Source(column.Type, table.Columns[position]), Evaluate(column.Row).Only, mayBeMissing: !IsOwnRow(column.Row));
    }

    /// <summary>Whether a row certainly exists, because the kernel goes over the rows of its table.</summary>
    bool IsOwnRow(Expr row) => !isFunction && row is Local local
        && (attached.TryGetValue(local.Id, out var other) ? other.Source.Columns.Count == 0 : sources.TryGetValue(local.Id, out var source) && source.Columns.Count == 0);

    Value ReadFact(FactOf read)
    {
        var layout = layouts.Tables[read.Fact];
        var fact = (FactTable)layout.Table;
        var row = Evaluate(read.Row).Only;
        if (layout.Words >= 0) return new(read.Type, [Bit(layout.Bits, row), .. FromWord(fact.Columns[fact.Keys].Type, Load(layout.Words, row, Primitive.U32, mayBeMissing: true)).Leaves]);
        if (layout.Bits >= 0) return new(read.Type, [Bit(layout.Bits, row)]);
        var mayBeMissing = !IsOwnRow(read.Row);
        if (fact.Combine == Combining.Union)
            return new(read.Type, [Load(layout.First, row, Primitive.I32, mayBeMissing), Load(layout.Count, row, Primitive.I32, mayBeMissing)], fact.Name);

        if (layout.Direct is { } direct) return ReadDirect(read.Type, fact, direct, row, mayBeMissing);
        var place = Load(layout.Index, row, Primitive.I32, mayBeMissing);
        var exists = Op(BinaryKind.GreaterOrEqual, place, Int(0));
        if (!fact.HasValue) return new(read.Type, [exists]);
        var value = Load(new Source(fact.Columns[fact.Keys].Type, layout.Columns[fact.Keys]), place, mayBeMissing: true);
        return fact.Combine switch
        {
            Combining.Any => new(read.Type, [Op(BinaryKind.And, exists, value.Only)]),
            Combining.All => new(read.Type, [Op(BinaryKind.Or, Not(exists), value.Only)]),
            Combining.Sum => new(read.Type, [If(exists, value.Only, Literal(value.Only.Kind, "0"))]),
            _ => new(read.Type, [exists, .. value.Leaves]),
        };
    }

    /// <summary>What a row has at its own place.</summary>
    Value ReadDirect(PlanType type, FactTable fact, Direct direct, Leaf row, bool mayBeMissing)
    {
        if (!fact.HasValue) return new(type, [IsThere()]);
        var own = fact.Columns[fact.Keys].Type;
        if (fact.Combine == Combining.Sum)
        {
            var sum = As(layouts.Leaves(own)[0], Load(direct.Columns[0], row, Primitive.I64, mayBeMissing));
            return new(type, [direct.IsWord ? sum : If(IsThere(), sum, Literal(sum.Kind, "0"))]);
        }

        var value = direct.IsWord ? FromWord(own, Load(direct.Columns[0], row, Primitive.U32, mayBeMissing)) : Load(new Source(own, direct.Columns), row, mayBeMissing);
        return fact.Combine switch
        {
            Combining.Any => new(type, [direct.IsWord ? value.Only : Op(BinaryKind.And, IsThere(), value.Only)]),
            Combining.All => new(type, [direct.IsWord && !mayBeMissing ? value.Only : Op(BinaryKind.Or, Not(IsThere()), value.Only)]),
            _ => new(type, [IsThere(), .. value.Leaves]),
        };

        Leaf IsThere() => direct.IsThere switch
        {
            Direct.Always => mayBeMissing ? IsRow(row, layouts.Tables[((RefType)fact.Columns[0].Type).Table].Rows) : Bool(true),
            -1 => Op(BinaryKind.GreaterOrEqual, Load(direct.Columns[0], row, Primitive.I32, mayBeMissing), Int(0)),
            var column => Op(BinaryKind.NotEqual, Load(column, row, Primitive.I32, mayBeMissing), Int(0)),
        };
    }

    Leaf IsRow(Leaf row, int rows) => Op(BinaryKind.And, Op(BinaryKind.GreaterOrEqual, row, Int(0)), Op(BinaryKind.Less, row, RowCount(rows)));

    /// <summary>Finds a member among the sorted members of a set.</summary>
    Leaf Contains(Value set, Value member)
    {
        var layout = layouts.Tables[set.Set!];
        var fact = (FactTable)layout.Table;
        if (layout.Grown >= 0)
        {
            // Members are not in order yet. The first one says whose they are.
            Reads.Add(layout.Owners);
            var owner = new Value(fact.Columns[0].Type, [ColumnAtOrNothing(layout.Owners, set.Leaves[0])]);
            var isThere = Named(Has(layout.Grown, [.. Words(owner), .. Words(member)]));
            return Op(BinaryKind.Or, Op(BinaryKind.Less, set.Leaves[1], Int(0)), Op(BinaryKind.And, Op(BinaryKind.Greater, set.Leaves[1], Int(0)), isThere));
        }

        var members = new Source(fact.Columns[fact.Keys].Type, layout.Columns[fact.Keys]);
        var end = Op(BinaryKind.Add, set.Leaves[0], set.Leaves[1]);
        var low = new Leaf(Variable(set.Leaves[0].Text, Primitive.I32), Primitive.I32);
        var high = new Leaf(Variable(end.Text, Primitive.I32), Primitive.I32);
        Do(Act.While, $"{low.Text} < {high.Text}");
        Enter();
        var middle = Op(BinaryKind.Add, low, Op(BinaryKind.ShiftRight, Op(BinaryKind.Subtract, high, low), Int(1)));
        var isBefore = ComesBefore(Load(members, middle, mayBeMissing: true), member);
        Do(Act.Halve, isBefore.Text, low.Text, Op(BinaryKind.Add, middle, Int(1)).Text, high.Text, middle.Text);
        Leave();
        Do(Act.End);
        var isMember = Op(BinaryKind.And, Op(BinaryKind.Less, low, end), AreEqual(Load(members, low, mayBeMissing: true), member));
        return Op(BinaryKind.Or, Op(BinaryKind.Less, set.Leaves[1], Int(0)), isMember);
    }

    /// <summary>Finds the rows with some values among sorted ones, by halves.</summary>
    /// <param name="isOne">Whether there is at most one.</param>
    public (Leaf Start, Leaf Count) Among(Leaf start, Leaf count, IReadOnlyList<Source> columns, IReadOnlyList<Value> values, bool isOne)
    {
        IReadOnlyList<Leaf> wanted = [.. values.SelectMany(v => Words(v))];
        IReadOnlyList<Leaf> WordsAt(Leaf row) => [.. columns.SelectMany(c => Words(Load(c, row, mayBeMissing: true)))];
        var end = Op(BinaryKind.Add, start, count);
        var first = Search(start, (held, given) => ComesBefore(held, given));
        if (isOne)
        {
            var isThere = WordsAt(first).Zip(wanted, (a, b) => Op(BinaryKind.Equal, a, b)).Aggregate(Op(BinaryKind.Less, first, end), (a, b) => Op(BinaryKind.And, a, b));
            return (first, If(isThere, Int(1), Int(0)));
        }

        var last = Search(first, (held, given) => Not(ComesBefore(given, held)));
        return (first, Op(BinaryKind.Subtract, last, first));

        Leaf Search(Leaf from, Func<IReadOnlyList<Leaf>, IReadOnlyList<Leaf>, Leaf> isBefore)
        {
            var low = new Leaf(Variable(from.Text, Primitive.I32), Primitive.I32);
            var high = new Leaf(Variable(end.Text, Primitive.I32), Primitive.I32);
            Do(Act.While, $"{low.Text} < {high.Text}");
            Enter();
            var middle = Op(BinaryKind.Add, low, Op(BinaryKind.ShiftRight, Op(BinaryKind.Subtract, high, low), Int(1)));
            var isLower = isBefore(WordsAt(middle), wanted);
            Do(Act.Halve, isLower.Text, low.Text, Op(BinaryKind.Add, middle, Int(1)).Text, high.Text, middle.Text);
            Leave();
            Do(Act.End);
            return low;
        }
    }

    Leaf ComesBefore(Value left, Value right) => ComesBefore(Words(left), Words(right));

    Leaf ComesBefore(IReadOnlyList<Leaf> a, IReadOnlyList<Leaf> b)
    {
        var result = Op(BinaryKind.Less, a[a.Count - 1], b[b.Count - 1]);
        for (var i = a.Count - 2; i >= 0; i--)
            result = If(Op(BinaryKind.Equal, a[i], b[i]), result, Op(BinaryKind.Less, a[i], b[i]));
        return result;
    }

    /// <summary>Computes only the side that is chosen, unless both are at hand.</summary>
    Value Choice(Choose choose)
    {
        var condition = Evaluate(choose.Condition).Only;
        if (ComputesBothSides)
        {
            var (yes, no) = (Evaluate(choose.IfTrue), Evaluate(choose.IfFalse));
            return new(choose.Type, [.. yes.Leaves.Zip(no.Leaves, (a, b) => If(condition, a, b))], yes.Set);
        }

        var (ifTrue, before) = Aside(() => Evaluate(choose.IfTrue));
        var (ifFalse, after) = Aside(() => Evaluate(choose.IfFalse));
        if (ifTrue.Set != ifFalse.Set) throw new NotSupportedException("A choice between sets of two facts.");
        if (before.Count == 0 && after.Count == 0)
            return new(choose.Type, [.. ifTrue.Leaves.Zip(ifFalse.Leaves, (a, b) => If(condition, a, b))], ifTrue.Set);

        var results = ifTrue.Leaves.Select(leaf => new Leaf(Variable(null, leaf.Kind), leaf.Kind)).ToList();
        Do(Act.IfBegin, condition.Text);
        Finish(before, ifTrue);
        Do(Act.ElseBegin);
        Finish(after, ifFalse);
        Do(Act.End);
        changing.ExceptWith(results.Select(r => r.Text));
        return new(choose.Type, results, ifTrue.Set);

        void Finish(List<CodeLine> body, Value value)
        {
            lines.AddRange(body);
            depth++;
            for (var i = 0; i < results.Count; i++) Do(Act.Set, results[i].Text, value.Leaves[i].Text);
            depth--;
        }
    }

    /// <summary>Evaluates apart from the statements so far.</summary>
    (Value, List<CodeLine>) Aside(Func<Value> evaluate)
    {
        aside.Add(lines.Count);
        var outer = new Dictionary<int, Value>(variables);
        Enter();
        var value = evaluate();
        Leave();
        if (!isFunction)
            foreach (var loaded in variables.Keys.Except(outer.Keys).ToList()) variables.Remove(loaded);
        var start = aside[^1];
        aside.RemoveAt(aside.Count - 1);
        var body = lines.GetRange(start, lines.Count - start);
        lines.RemoveRange(start, body.Count);
        return (value, body);
    }

    void Enter()
    {
        known.Add([]);
        computed.Add([]);
        depth++;
    }

    void Leave()
    {
        known.RemoveAt(known.Count - 1);
        computed.RemoveAt(computed.Count - 1);
        depth--;
    }

    Value Nothing(PlanType type) => new(type, [.. layouts.Leaves(type).Select(k => Literal(k, k == Primitive.Bool ? "false" : "0"))]);

    Value Load(Source source) => source.Columns.Count == 0 ? new(source.Type, [Here]) : Load(source, Here, mayBeMissing: false);

    Value Load(Source source, Leaf row, bool mayBeMissing)
    {
        if (source.Type is OptionalType { Of: RefType })
        {
            var reference = Load(source.Columns[0], row, Primitive.I32, mayBeMissing);
            return new(source.Type, [Op(BinaryKind.GreaterOrEqual, reference, Int(0)), reference]);
        }

        var leaves = layouts.Leaves(source.Type).Select((kind, i) => Load(source.Columns[i], row, kind, mayBeMissing)).ToList();
        if (source.IsInverted) leaves[0] = Not(leaves[0]);
        return new(source.Type, leaves, source.Set);
    }

    Leaf Load(int column, Leaf row, Primitive kind, bool mayBeMissing)
    {
        Reads.Add(column);
        return Named(LoadColumn(column, row.Text, kind, mayBeMissing));
    }

    /// <summary>Gives a computed leaf a name, so that it is computed once.</summary>
    Leaf Named(Leaf leaf) => IsName(leaf.Text) ? leaf : new(Let(leaf.Text, leaf.Kind), leaf.Kind);

    static bool IsName(string text) => text.All(c => char.IsLetterOrDigit(c) || c == '_') || (text[0] == '(' && char.IsDigit(text[text.Length - 2]) && text.All(c => char.IsDigit(c) || c is '(' or ')' or '-'));

    /// <summary>What the names of this part of a kernel begin with, if other parts share its scope.</summary>
    public string Prefix { get; init; } = "t";

    protected string NewName() => $"{Prefix}{names++}";

    static bool IsComparison(BinaryKind kind) => kind is BinaryKind.Equal or BinaryKind.NotEqual or BinaryKind.Less
        or BinaryKind.LessOrEqual or BinaryKind.Greater or BinaryKind.GreaterOrEqual;

    // Row functions.

    protected void WriteFunction(Function function, IReadOnlyList<Value> parameters)
    {
        isFunction = true;
        for (var i = 0; i < parameters.Count; i++) variables[function.Parameters[i].Id] = Changeable(parameters[i]);
        foreach (var local in Nodes.All(function).OfType<Assign>().Select(a => a.Variable))
            if (!variables.ContainsKey(local.Id))
                variables[local.Id] = Changeable(Nothing(local.Type));
        Write(function.Body);

        Value Changeable(Value value) =>
            value with { Leaves = [.. value.Leaves.Select(leaf => new Leaf(Variable(leaf.Text, leaf.Kind), leaf.Kind))] };
    }

    void Write(IEnumerable<Statement> body)
    {
        foreach (var statement in body)
        {
            switch (statement)
            {
                case Assign assign:
                    var value = Evaluate(assign.Value);
                    var target = variables[assign.Variable.Id];
                    if (value.Set is not null) variables[assign.Variable.Id] = target with { Set = value.Set };

                    // Copied first, because a value may be made of what it replaces.
                    var copies = value.Leaves.Select(leaf => value.Leaves.Count == 1 ? leaf.Text : Let(leaf.Text, leaf.Kind)).ToList();
                    for (var i = 0; i < copies.Count; i++) Do(Act.Set, target.Leaves[i].Text, copies[i]);
                    break;

                case Return result:
                    ReturnLeaves(Evaluate(result.Value).Leaves);
                    return;

                case Plan.Break: Do(Act.Break); return;
                case Continue: Do(Act.Continue); return;

                case If choice:
                    Do(Act.IfBegin, Evaluate(choice.Condition).Only.Text);
                    depth++;
                    Write(choice.Then);
                    depth--;
                    if (choice.Else.Count > 0)
                    {
                        Do(Act.ElseBegin);
                        depth++;
                        Write(choice.Else);
                        depth--;
                    }

                    Do(Act.End);
                    if (Ends(statement)) return;
                    break;

                case Loop loop:
                    var kind = layouts.Leaves(loop.Variable.Type)[0];
                    var counter = NewName();
                    var values = Variable(Literal(kind, "0").Text, kind);
                    variables[loop.Variable.Id] = new(loop.Variable.Type, [new Leaf(values, kind)]);
                    Do(Act.OverCount, counter, loop.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    depth++;
                    var step = Binary(BinaryKind.Multiply, As(Primitive.I64, new Leaf(counter, Primitive.I32)), Literal(Primitive.I64, Text(loop.Step)), Primitive.I64);
                    var at = Binary(BinaryKind.Add, Literal(Primitive.I64, Text(loop.Start)), Named(step), Primitive.I64);
                    Do(Act.Set, values, As(kind, Named(at)).Text);
                    Write(loop.Body);
                    depth--;
                    Do(Act.End);
                    break;
            }
        }

        static string Text(long number) => number.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Whether nothing after a statement is reached.</summary>
    protected static bool Ends(Statement statement) => statement switch
    {
        Return or Plan.Break or Continue => true,
        If choice => choice.Then.Any(Ends) && choice.Else.Any(Ends),
        _ => false,
    };
}
