using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>
/// Records what a kernel does. It decides nothing: how an expression is computed, where and in what order is found out later, by what
/// <see cref="Play"/> gives the record to.
/// </summary>
sealed class KernelWriter
{
    readonly Layouts layouts;
    readonly Dictionary<(Primitive, string), Leaf> constants = [];
    readonly Dictionary<int, Value> variables = [];
    readonly Dictionary<int, Expr> later = [];
    readonly Dictionary<int, Source> attached = [];
    readonly Dictionary<Expr, Value> supposed = [];
    IReadOnlyDictionary<int, Source> sources = new Dictionary<int, Source>();
    List<Action<Played>> record = [];
    int names;
    int loops;

    public KernelWriter(Layouts layouts)
    {
        this.layouts = layouts;
        Current = One(Primitive.I32, p => p.On.Current);
    }

    /// <summary>What a record became.</summary>
    public sealed class Played(LineWriter on)
    {
        readonly Dictionary<string, string> names = [];

        public LineWriter On => on;

        public Leaf this[Leaf leaf] => leaf.Text[0] == '#' ? leaf with { Text = names[leaf.Text] } : leaf;

        public IReadOnlyList<Leaf> this[IEnumerable<Leaf> leaves] => [.. leaves.Select(l => this[l])];

        public Value this[Value value] => value with { Leaves = this[value.Leaves] };

        public string Name(string array) => names[array];

        public void Put(string recorded, string name) => names[recorded] = name;

        public void Put(IReadOnlyList<Leaf> recorded, IReadOnlyList<Leaf> leaves)
        {
            if (recorded.Count != leaves.Count) throw new InvalidOperationException("Something has another number of leaves than was recorded.");
            for (var i = 0; i < recorded.Count; i++)
            {
                if (recorded[i].Kind != leaves[i].Kind) throw new InvalidOperationException($"Something is recorded as {recorded[i].Kind} and is {leaves[i].Kind}.");
                Put(recorded[i].Text, leaves[i].Text);
            }
        }
    }

    /// <summary>Does what was recorded.</summary>
    public Played Play(LineWriter on)
    {
        var played = new Played(on);
        foreach (var step in record) step(played);
        return played;
    }

    // Recording.

    string NewName() => $"#{names++}";

    void Do(Action<Played> step) => record.Add(step);

    Leaf One(Primitive kind, Func<Played, Leaf> step)
    {
        var leaf = new Leaf(NewName(), kind);
        Do(p => p.Put([leaf], [step(p)]));
        return leaf;
    }

    IReadOnlyList<Leaf> Several(IEnumerable<Primitive> kinds, Func<Played, IReadOnlyList<Leaf>> step)
    {
        List<Leaf> leaves = [.. kinds.Select(k => new Leaf(NewName(), k))];
        Do(p => p.Put(leaves, step(p)));
        return leaves;
    }

    Value Known(PlanType type, string? set, Func<Played, Value> step) => new(type, Several(layouts.Leaves(type), p =>
    {
        var value = step(p);
        return value.Set == set ? value.Leaves : throw new InvalidOperationException($"A set of {set} is one of {value.Set}.");
    }), set);

    /// <summary>What is recorded inside of something else.</summary>
    Action<Played> Inside(Action body)
    {
        var outer = record;
        var inner = record = [];
        body();
        record = outer;
        return p =>
        {
            foreach (var step in inner) step(p);
        };
    }

    // What rules are made of.

    /// <summary>The number of the row being computed, wherever it came from.</summary>
    public Leaf Current { get; }

    /// <summary>
    /// The row whose variables are bound. It is the one being computed, unless the kernel goes over what rows expanded to.
    /// </summary>
    public Leaf Here => Origin ?? Current;

    /// <summary>The row that the one being computed came from, if it is another one.</summary>
    public Leaf? Origin
    {
        get;
        set
        {
            field = value;
            Do(p => p.On.Origin = value is { } row ? (Leaf?)p[row] : null);
        }
    }

    /// <summary>For what waits for a fact: where the row is among all that wait.</summary>
    public Leaf Member => One(Primitive.I32, p => p.On.Member);

    public Leaf Constant(Primitive kind, string value) =>
        constants.TryGetValue((kind, value), out var known) ? known : constants[(kind, value)] = One(kind, p => p.On.Constant(kind, value));

    public Leaf Int(int value) => Constant(Primitive.I32, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public Leaf Bool(bool value) => Constant(Primitive.Bool, value ? "true" : "false");

    public Leaf Op(BinaryKind kind, Leaf left, Leaf right) => One(kind is >= BinaryKind.Equal and <= BinaryKind.GreaterOrEqual ? Primitive.Bool : left.Kind, p => p.On.Op(kind, p[left], p[right]));

    public Leaf Not(Leaf value) => One(Primitive.Bool, p => p.On.Not(p[value]));

    public Leaf If(Leaf condition, Leaf ifTrue, Leaf ifFalse) => One(ifTrue.Kind, p => p.On.If(p[condition], p[ifTrue], p[ifFalse]));

    public Leaf As(Primitive kind, Leaf value) => value.Kind == kind ? value : One(kind, p => p.On.As(kind, p[value]));

    public Leaf RowCount(int rows) => One(Primitive.I32, p => p.On.RowCount(rows));

    /// <summary>A column at a distance from the row being computed.</summary>
    public Leaf Column(int column, Primitive kind = Primitive.I32, int after = 0) => One(kind, p => p.On.Column(column, kind, after));

    /// <summary>A column at another row.</summary>
    public Leaf ColumnAt(int column, Leaf row, Primitive kind = Primitive.I32) => One(kind, p => p.On.ColumnAt(column, p[row], kind));

    /// <summary>A column at a row that may not exist. It then has no meaning.</summary>
    public Leaf ColumnAtOrNothing(int column, Leaf row) => One(Primitive.I32, p => p.On.ColumnAtOrNothing(column, p[row]));

    /// <summary>A variable of the row being computed.</summary>
    public Value Read(Source source) => Known(source.Type, source.Set, p => p.On.Read(source));

    /// <summary>A value of the same kind at another row.</summary>
    public Value ReadAt(Source source, Leaf row) => Known(source.Type, source.Set, p => p.On.ReadAt(source, p[row]));

    /// <summary>Whether a row has its bit.</summary>
    public Leaf Bit(int column, Leaf row) => One(Primitive.Bool, p => p.On.Bit(column, p[row]));

    /// <summary>Whether a row is one of the few that are picked as if at random. It always is, or never.</summary>
    public Leaf IsSampled(Leaf row) => One(Primitive.Bool, p => p.On.IsSampled(p[row]));

    /// <summary>A value as the leaves that are stored. A missing reference is -1.</summary>
    public IReadOnlyList<Leaf> Parts(Value value) =>
        value.Type is OptionalType { Of: RefType } ? [If(value.Leaves[0], value.Leaves[1], Int(-1))] : value.Leaves;

    /// <summary>The words that order a value. Equal values, and only those, have equal words.</summary>
    public IReadOnlyList<Leaf> Words(Value value, bool descending = false) => Several(
        value.Type is OptionalType { Of: RefType } ? [Primitive.I32] : value.Leaves.SelectMany(l => Enumerable.Repeat(Primitive.U32, Layouts.IsWide(l.Kind) ? 2 : 1)),
        p => p.On.Words(p[value], descending));

    /// <summary>The value that one word orders, from that word.</summary>
    public Value FromWord(PlanType type, Leaf word) => Known(type, null, p => p.On.FromWord(type, p[word]));

    /// <summary>A piece of written bytes as a length and three words.</summary>
    public IReadOnlyList<Leaf> Piece(Piece piece) => Several(
        piece switch { LebPiece => [Primitive.I32, Primitive.U32, Primitive.U32, Primitive.U32], FixedPiece { Size: > 4 } => [Primitive.I32, Primitive.U32, Primitive.U32, Primitive.I32], FixedPiece => [Primitive.I32, Primitive.U32, Primitive.I32, Primitive.I32], _ => Enumerable.Repeat(Primitive.I32, 4) },
        p => p.On.Piece(piece));

    /// <summary>The bucket of a key by the hash of its words.</summary>
    public Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) => One(Primitive.I32, p => p.On.Bucket(p[words], p[buckets]));

    /// <summary>The bucket of a key among those that some starts belong to.</summary>
    public Leaf BucketIn(int start, IReadOnlyList<Leaf> words, Leaf buckets) => One(Primitive.I32, p => p.On.BucketIn(start, p[words], p[buckets]));

    /// <summary>Finds the rows with some values among sorted ones, by halves.</summary>
    /// <param name="isOne">Whether there is at most one.</param>
    public (Leaf Start, Leaf Count) Among(Leaf start, Leaf count, IReadOnlyList<Source> columns, IReadOnlyList<Value> values, bool isOne) =>
        Several([Primitive.I32, Primitive.I32], p => p.On.Among(p[start], p[count], columns, [.. values.Select(v => p[v])], isOne) is var (first, found) ? [first, found] : []) is var both ? (both[0], both[1]) : default;

    // Expressions, and what their variables are.

    public Value Evaluate(Expr expr) =>
        expr is Const number ? new(expr.Type, [Constant(layouts.Leaves(number.Type)[0], number.Value)])
        : expr is Local local && variables.TryGetValue(local.Id, out var known) ? known
        : Known(expr.Type, SetOf(expr), p => p.On.Evaluate(expr));

    /// <summary>The fact that an expression's set belongs to, if it is one.</summary>
    string? SetOf(Expr expr) => supposed.TryGetValue(expr, out var known) ? known.Set : expr switch
    {
        FactOf fact => ((FactTable)layouts.Tables[fact.Fact].Table).Combine == Combining.Union ? ((FactTable)layouts.Tables[fact.Fact].Table).Name : null,
        Choose choose => SetOf(choose.IfTrue),
        Local local => variables.TryGetValue(local.Id, out var value) ? value.Set : later.TryGetValue(local.Id, out var definition) ? SetOf(definition) : (attached.TryGetValue(local.Id, out var other) ? other : sources[local.Id]).Set,
        _ => null,
    };

    /// <summary>The variables of the row being computed.</summary>
    public void Bind(IReadOnlyDictionary<int, Source> row)
    {
        sources = row;
        Do(p => p.On.Bind(row));
    }

    /// <summary>The variables of another row than the one being computed.</summary>
    public void Attach(IReadOnlyDictionary<int, Source> row, Leaf at)
    {
        foreach (var variable in row)
        {
            attached[variable.Key] = variable.Value;
            variables.Remove(variable.Key);
        }

        Do(p => p.On.Attach(row, p[at]));
    }

    /// <summary>Gives a variable a value for the rest of the kernel.</summary>
    public void Define(int variable, Value value)
    {
        variables[variable] = value;
        Do(p => p.On.Define(variable, p[value]));
    }

    /// <summary>Gives a variable a value that is computed where it is first needed.</summary>
    public void DefineLater(int variable, Expr value)
    {
        later[variable] = value;
        Do(p => p.On.DefineLater(variable, value));
    }

    /// <summary>
    /// Has variables that take long computed where one is first needed, and remembered for all of the kernel that follows. What is needed
    /// in several places that not every row comes to is then computed at most once, and not at all for the other rows.
    /// </summary>
    public void Remember(IEnumerable<int> variables)
    {
        List<int> all = [.. variables];
        Do(p => p.On.Remember(all));
    }

    /// <summary>Takes an expression as true for the rest of the kernel.</summary>
    public void Suppose(Expr expr) => Suppose(expr, new(expr.Type, [Bool(true)]));

    /// <summary>Uses a value wherever an expression is asked for.</summary>
    public void Suppose(Expr expr, Value value)
    {
        supposed[expr] = value;
        Do(p => p.On.Suppose(expr, p[value]));
    }

    /// <summary>Computes an expression as if some variables had certain values.</summary>
    public Value Assume(IReadOnlyList<(int Variable, Value Value)> values, Expr expr) =>
        Known(expr.Type, null, p => p.On.Assume([.. values.Select(v => (v.Variable, p[v.Value]))], expr));

    // Variables that change, and arrays.

    /// <summary>A variable that later rows see changed.</summary>
    public Leaf Declare(Leaf value) => One(value.Kind, p => p.On.Declare(p[value]));

    public void Assign(Leaf variable, Leaf value) => Do(p => p.On.Assign(p[variable], p[value]));

    /// <summary>Gives a leaf a name of its own that keeps what it is now.</summary>
    public Leaf Keep(Leaf value) => One(value.Kind, p => p.On.Keep(p[value]));

    /// <summary>A place for so many numbers that only this row uses.</summary>
    public string NewArray(int count)
    {
        var name = NewName();
        Do(p => p.Put(name, p.On.NewArray(count)));
        return name;
    }

    public Leaf LoadArray(string array, Leaf place) => One(Primitive.I32, p => p.On.LoadArray(p.Name(array), p[place]));

    public void StoreArray(string array, Leaf place, Leaf value) => Do(p => p.On.StoreArray(p.Name(array), p[place], p[value]));

    // Where things happen.

    /// <summary>Whether the kernel may leave out some rows.</summary>
    public bool HasRequired { get; private set; }

    /// <summary>Whether the kernel is inside a loop that it began.</summary>
    public bool IsInLoop => loops > 0;

    /// <summary>Goes on to the next row, of the innermost loop, unless a condition holds.</summary>
    public void Require(Leaf condition)
    {
        HasRequired = true;
        Do(p => p.On.Require(p[condition]));
    }

    /// <summary>Does something only if a condition holds. What is computed for that is computed only then.</summary>
    public void When(Leaf condition, Action then, Action? otherwise = null)
    {
        var (first, second) = (Within(then), otherwise is null ? null : Within(otherwise));
        Do(p => p.On.When(p[condition], () => first(p), second is null ? null : () => second(p)));
    }

    /// <summary>What is recorded in a block. The variables that get their value there have none after it.</summary>
    Action<Played> Within(Action body)
    {
        var outer = new HashSet<int>(variables.Keys);
        var inside = Inside(body);
        foreach (var inner in variables.Keys.Where(v => !outer.Contains(v)).ToList()) variables.Remove(inner);
        return inside;
    }

    /// <summary>Does something again and again for as long as a condition holds.</summary>
    public void Repeat(Func<Leaf> condition, Action body)
    {
        Leaf holds = default;
        var (first, second) = (Inside(() => holds = condition()), Within(body));
        Do(p => p.On.Repeat(
            () =>
            {
                first(p);
                return p[holds];
            },
            () => second(p)));
    }

    /// <summary>Begins a loop over consecutive rows, which <see cref="CloseLoops"/> ends.</summary>
    public Leaf Over(Leaf start, Leaf count)
    {
        loops++;
        return One(Primitive.I32, p => p.On.Over(p[start], p[count]));
    }

    /// <summary>Begins a loop over the rows that a chain has for a hash.</summary>
    public Leaf Along(int heads, int next, IReadOnlyList<Leaf> words)
    {
        loops++;
        return One(Primitive.I32, p => p.On.Along(heads, next, p[words]));
    }

    /// <summary>Begins a loop over the members of a growing set, or over every row if it is unknown.</summary>
    public Leaf AlongSet(int next, Leaf first, Leaf isUnknown, Leaf everything)
    {
        loops++;
        return One(Primitive.I32, p => p.On.AlongSet(next, p[first], p[isUnknown], p[everything]));
    }

    public void CloseLoops()
    {
        loops = 0;
        Do(p => p.On.CloseLoops());
    }

    /// <summary>Ends what the kernel does for its row.</summary>
    public void StopRow() => Do(p => p.On.StopRow());

    // What rows store.

    public void Store(int column, Leaf value, int scale = 1, int piece = 0) => Do(p => p.On.Store(column, p[value], scale, piece));

    /// <summary>Stores a value as <see cref="Layouts.Storage(PlanType)"/> says.</summary>
    public void Store(IReadOnlyList<int> columns, Value value) => Do(p => p.On.Store(columns, p[value]));

    /// <summary>Stores a row of columns at a place.</summary>
    public void StoreAt(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values, Leaf place) => Do(p => p.On.StoreAt(columns, p[values], p[place]));

    /// <summary>Gives a row its bit if a condition holds, and lets those that wait for it know.</summary>
    public void SetBit(Leaf condition, int column, Leaf row) => Do(p => p.On.SetBit(p[condition], column, p[row]));

    /// <summary>For facts that spread: gives a row a value, if the condition holds and the value is better than what it has.</summary>
    public void SetWord(Leaf condition, int bits, Leaf row, Leaf word) => Do(p => p.On.SetWord(p[condition], bits, p[row], p[word]));

    /// <summary>Counts a row for a part of the kernel if a condition holds.</summary>
    public void CountRow(Leaf condition, int column, int part) => Do(p => p.On.CountRow(p[condition], column, part));

    /// <summary>A number that is negative until another thread has written it, or if that takes too long, or without a row.</summary>
    public Leaf Await(int column, Leaf row) => One(Primitive.I32, p => p.On.Await(column, p[row]));

    /// <summary>Takes one from a number that other threads change too, and gives what it was.</summary>
    public Leaf TakeOne(int column, Leaf row) => One(Primitive.I32, p => p.On.TakeOne(column, p[row]));

    /// <summary>Says that a row has something, which others may say too.</summary>
    public void Mark(int column, Leaf row) => Do(p => p.On.Mark(column, p[row]));

    /// <summary>Puts a word at a place if it is larger or, if that is asked for, smaller than what is there.</summary>
    public void Raise(int column, Leaf row, Leaf word, bool isSmallest) => Do(p => p.On.Raise(column, p[row], p[word], isSmallest));

    /// <summary>Stores the one value that a row has. If it has another one already, the rules are wrong.</summary>
    /// <param name="isThere">Says which rows have one, or -1 if a value of zero or more does.</param>
    /// <param name="isOnce">Whether each row certainly gets one only once.</param>
    public void Claim(int isThere, IReadOnlyList<int> columns, Leaf row, IReadOnlyList<Leaf> parts, bool isOnce, string problem) =>
        Do(p => p.On.Claim(isThere, columns, p[row], p[parts], isOnce, problem));

    /// <summary>Adds to the 64-bit sum at a place.</summary>
    public void AddTo(int column, Leaf row, Leaf amount) => Do(p => p.On.AddTo(column, p[row], p[amount]));

    /// <summary>Counts one more row that the kernel makes.</summary>
    public void CountMade() => Do(p => p.On.CountMade());

    /// <summary>Stores a row that the kernel makes, after those it made before.</summary>
    public void StoreMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => Do(p => p.On.StoreMade(columns, p[values]));

    /// <summary>Stores the words of a key, and gives their hash.</summary>
    public Leaf StoreKey(IReadOnlyList<int> columns, IReadOnlyList<Leaf> words) => One(Primitive.U32, p => p.On.StoreKey(columns, p[words]));

    /// <summary>Keeps what a row makes for later.</summary>
    public void KeepMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => Do(p => p.On.KeepMade(columns, p[values]));

    /// <summary>Adds a row to one result, or to the only one if that is -1.</summary>
    public void Make(int result, IReadOnlyList<Leaf> values, IReadOnlyList<int> writes) => Do(p => p.On.Make(result, p[values], writes));

    /// <summary>Writes pieces of bytes to one result of the general form.</summary>
    public void Write(int result, IReadOnlyList<Piece> pieces) => Do(p => p.On.Write(result, pieces));
}
