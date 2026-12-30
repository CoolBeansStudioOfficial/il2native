using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Repeats whose facts only say that something is so of a row, or have one value that a word orders. A fact is one bit for each row that could
// have it, and the best word of each row so far. Before the first round every rule's rows are put together by the fact they wait for. Then a
// round visits only what waits for something new, so all rounds together look at each row about once, however many rounds there are.

/// <summary>A repeat of the plan whose facts spread.</summary>
/// <param name="Step">Its number among the steps of the plan, as <see cref="Time.Step"/> has it.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadRepeat(Ref<Partition> In, int Step, Ref<Together> Rules, Range<GrownFact> Grows);

/// <summary>That rules before the repeat have made some of a fact.</summary>
[Table] public readonly partial record struct MadeEarlier(Ref<GrownFact> Fact);

/// <summary>A rule of a repeat, and its place among them.</summary>
[Table] public readonly partial record struct RuleIn(Ref<Owner> Rule, int Number);

[Fact(Combine.Any)] public readonly partial record struct HasEarlier(Ref<GrownFact> Fact);

[Fact(Combine.Only)] public readonly partial record struct PlaceInRepeat(Ref<Owner> Rule, int Number);

/// <summary>That something depends on growing facts, if only by a variable.</summary>
[Fact(Combine.Any)] public readonly partial record struct StaysOpen(Ref<Node> Node);

/// <summary>That a condition is false as long as nothing is known.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsFalseAtFirst(Ref<Node> Condition);

/// <summary>That an expression is the value that its rule waits for, changed in one of the ways that can be put together.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsHandedOn(Ref<Node> Value);

/// <summary>A relation that a rule goes back through: those that do something to each row by itself and depend on growing facts, and what these begin with.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesBack(Ref<Owner> Rule, Ref<Node> Relation);

/// <summary>What a rule goes over: the rows of a relation that is known before, or those that could have a growing fact.</summary>
[Fact(Combine.Only)] public readonly partial record struct SpreadsFrom(Ref<Owner> Rule, Ref<Node> From);

/// <summary>That a rule gives nothing as long as nothing is known.</summary>
[Fact(Combine.Any)] public readonly partial record struct MustWait(Ref<Owner> Rule);

/// <summary>That what a rule does to a value is not that alone, because it asks for more than that there is one.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksForValue(Ref<Owner> Rule);

/// <summary>One place where a rule reads a growing fact: what reads it, or the scan of the facts themselves.</summary>
[Fact(Combine.Any)] public readonly partial record struct WaitsOn(Ref<Owner> Rule, Ref<Node> Read, Ref<GrownFact> Fact, Ref<GrownFact> Gives);

[Fact(Combine.Sum)] public readonly partial record struct WaitsIn(Ref<Owner> Rule, long Number);

/// <summary>That something waits for a fact.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAwaited(Ref<GrownFact> Fact);

[Fact(Combine.Sum)] public readonly partial record struct AwaitedIn(Ref<Together> Repeat, long Number);

/// <summary>That some fact of a repeat has values.</summary>
[Fact(Combine.Any)] public readonly partial record struct SpreadsValues(Ref<Together> Repeat);

/// <summary>
/// That a graphics card may let the fact of a repeat spread by going over the rows of all rules again and again. So it is where the repeat only says of rows
/// that something is so, and has one fact. See <see cref="Parallel.Mark.Swept"/>.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsSwept(Ref<SpreadRepeat> In);

/// <summary>That some rule of a repeat goes over the facts themselves.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsGoneOver(Ref<GrownFact> Fact);

/// <summary>That something is so from the start.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasStarts(Ref<Together> Repeat);

/// <summary>A column of a table that a rule reads of its own row.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReadsOwn(Ref<Owner> Rule, Ref<Node> Column);

[Fact(Combine.Sum)] public readonly partial record struct ReadsBefore(Ref<ReadsOwn> Read, long Number);

/// <summary>That something is laid out for a wait: not all that its rule reads of its own row is the number of the lists.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasLaid(Ref<WaitsOn> Wait);

/// <summary>For whoever records what kernels do: a column that is laid out for a rule, and its place among them.</summary>
[Fact(Combine.Any)] public readonly partial record struct LaidColumn(Ref<Owner> Rule, int Place, Ref<Node> Column);

/// <summary>What is known of one of these waits.</summary>
/// <param name="IsLast">Whether that is all the rule waits for and nothing has a value, so that what it marks is known before.</param>
/// <param name="IsOwn">Whether each row waits for the row with its own number.</param>
[Fact(Combine.Any)] public readonly partial record struct Awaiting(Ref<SpreadRepeat> In, Ref<WaitsOn> Wait, bool IsLast, bool IsOwn);

/// <summary>One of the commands of such a repeat.</summary>
/// <param name="What">What it does. See <see cref="Spread"/>.</param>
/// <param name="Of">The number of what it is for, by which what it makes is named.</param>
/// <param name="Rows">How many rows it goes over.</param>
[Fact(Combine.Any)] public readonly partial record struct SpreadCommand(
    Ref<SpreadRepeat> In, Time At, int What, int Of, CommandKind Do, Label Rows, Ref<GrownFact>? Fact, Ref<Awaiting>? Wait, Ref<Owner>? Rule);

/// <summary>That those who wait for a fact are links along which it reaches others.</summary>
/// <param name="IsPassing">Whether a kernel has to say what each does to a value.</param>
[Fact(Combine.Any)] public readonly partial record struct LinksFacts(Ref<Awaiting> Wait, bool IsPassing);

/// <summary>A rule of a repeat, to name it by.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstNode(Ref<Together> Repeat, Ref<Node> Rule);

/// <summary>What the commands of such a repeat do, and the names of what they make.</summary>
static class Spread
{
    // For each fact, before everything else: how many words its bits are, the bits, the rows as their own facts, and the values.
    public const int Words = 0, Known = 1, Itself = 2, Values = 3;

    // For each wait: what its rows wait for or mark, the lists of those that wait for the same row, how many wait at all, and what a kernel
    // reads of them, in the order in which it comes to them. They are made after what is so from the start, which may say that they are not needed.
    public const int Keys = 8, Lists = 9, Waiting = 10, Laid = 11;

    // After that: the bits that are new in a round, twice, whether anything changed, what is so from the start, and the rounds.
    public const int New = 16, Later = 17, Changed = 18, Earlier = 19, Starts = 20, Mark = 21;

    // Where the fact may spread without lists, what says whether they are needed, and then the times of the four commands that make them. See IsSwept.
    public const int Needed = 22, Late = 23;

    public const int Loop = 27, Push = 28, Break = 29;

    // At the end how much each rule made, and the facts as tables.
    public const int CountedRows = 30, Counts = 31, Unpack = 32, Given = 33;

    public const int All = 34;

    /// <summary>How many parts one kernel counts at most: a workgroup of WebGPU has 64 members to add up its numbers.</summary>
    public const int MostCounted = 64;

    /// <summary>How many columns of its rows a kernel has laid out at most. Each is one more to read at once.</summary>
    public const int MostLaid = 6;

    /// <summary>The first phases after those for nodes are for amounts by which values change. See <see cref="Preferring"/>.</summary>
    const int AfterAmounts = 4;

    /// <summary>The place of a command. The number says which of several of its kind it is, if that is not said by what it is for.</summary>
    public static int PlaceOf(int what, int of, int number) =>
        what < Keys ? Times.BeforeNodes(what, of, 0) : Times.AfterNodes((what < New ? Late + what - Keys : what) - New + AfterAmounts, of, number);

    static Label Made(Parameter by, int what, int of, int part) => new(by, PlaceOf(what, of, 0), part);

    public static Label WordsOf(int fact) => Made(Parameter.QuotientResult, Words, fact, 0);

    public static Label BitsOf(int fact) => Made(Parameter.ScatterResult, Known, fact, 0);

    public static Label RowsAsFacts(int fact) => Made(Parameter.ScatterResult, Itself, fact, 0);

    // What the searches from many starts find, of the one fact that they are for: how many rows, and their parameters, rows and words.
    public static Label FoundIn(int fact) => Made(Parameter.PushFound, Push, fact, 0);

    public static Label ParametersOf(int fact) => Made(Parameter.PushParameters, Push, fact, 0);

    public static Label FoundRowsOf(int fact) => Made(Parameter.PushRows, Push, fact, 0);

    public static Label FoundWordsOf(int fact) => Made(Parameter.PushValues, Push, fact, 0);

    public static Label ValuesOf(int fact) => Made(Parameter.ScatterResult, Values, fact, 0);

    public static Label NewOf(int fact, bool isLater) => Made(Parameter.ScatterResult, isLater ? Later : New, fact, 0);

    /// <summary>The row that each row waits for, and what it marks.</summary>
    public static Label KeyOf(int read) => Made(Parameter.ApplyWrites, Keys, read, 1);

    public static Label MarkedBy(int read) => Made(Parameter.ApplyWrites, Keys, read, 2);

    public static Label StartOf(int read) => Made(Parameter.GatherStart, Lists, read, 0);

    public static Label MembersOf(int read) => Made(Parameter.GatherMembers, Lists, read, 0);

    public static Label HowManyWait(int read) => Made(Parameter.CountResults, Waiting, read, 1);

    /// <summary>
    /// Which of the commands that lay out for a wait holds a column. A card lays out all columns in one. The CPU has a command for each: a pass
    /// over one column finds much of it in the cache, and a pass that reads several columns at random places at once finds little of any. Measured
    /// over 16 M rows on 16 threads, three columns took 36 ms at once and 17 ms one after another, and over 100 M rows 338 and 328 ms.
    /// </summary>
    public static int LaidIn(Ref<SpreadRepeat> repeat, int column) => repeat.In.Target == Target.Cpu ? column : 0;

    public static bool Lays(Ref<SpreadCommand> one, int column) => one.At.At == PlaceOf(Laid, one.Of, LaidIn(one.In, column));

    /// <summary>A column that is laid out in the order of the lists.</summary>
    /// <param name="column">Its place among those that are.</param>
    /// <param name="command">Which of the commands that lay out holds it.</param>
    public static Label LaidOut(int read, int column, int leaf, int command) => new(Parameter.ApplyWrites, PlaceOf(Laid, read, command), Labels.PartOf(column, leaf));

    /// <summary>The rows of a rule for which lists are made: all of them, or none if the lists are not needed.</summary>
    public static Label NeededOf(int read) => Made(Parameter.EitherResult, Needed, read, 0);

    // For the repeat itself, with the number of its first fact.

    public static Label LeftOf(int repeat) => Made(Parameter.MarkLeft, Mark, repeat, 0);

    public static Label ChangedIn(int repeat) => Made(Parameter.ScatterResult, Changed, repeat, 0);

    public static Label NewsOf(int repeat) => Made(Parameter.PushNews, Push, repeat, 0);

    public static Label RoundsOf(int repeat) => Made(Parameter.PushRounds, Push, repeat, 0);

    public static Label AllStarts(int repeat) => Made(Parameter.Total, Mark, repeat, 0);

    /// <summary>The rows of the rules that wait, where a processor may go over them again and again. See <see cref="Parallel.Mark"/>.</summary>
    public static Label AllAgain(int repeat) => Made(Parameter.Total, Mark, repeat, 1);

    static int Chunk(int rule) => rule / MostCounted;

    public static Label AllCounted(int repeat, int rule) => new(Parameter.Total, PlaceOf(Counts, repeat, Chunk(rule)), 0);

    /// <summary>How many rows a rule made.</summary>
    /// <param name="rule">Its place among those of the repeat.</param>
    public static Label CountOf(int repeat, int rule) => new(Parameter.CountResults, PlaceOf(Counts, repeat, Chunk(rule)), rule + 1);

    public static Label KeptOf(int fact) => Made(Parameter.UnpackKept, Unpack, fact, 0);

    public static Label IndexOf(int fact) => Made(Parameter.UnpackIndex, Unpack, fact, 0);

    /// <summary>A leaf of the value of each fact in the table that is left.</summary>
    public static Label GivenValue(int fact, int leaf) => Made(Parameter.ApplyWrites, Given, fact, leaf + 1);
}

/// <summary>Finds out what rules wait for. All of this is about nodes, so it is the same for all back ends.</summary>
[Stage(
    Reads = [
        typeof(SpreadRepeat), typeof(MadeEarlier), typeof(RuleIn), typeof(GrownFact), typeof(GrownOf), typeof(StillGrows), typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed),
        typeof(Field), typeof(Declared), typeof(Name), typeof(byte), typeof(Slot), typeof(RowIs), typeof(IsPlain), typeof(KnownSide), typeof(KeyAt), typeof(JoinWait)],
    Rules = [typeof(OpeningUp), typeof(HandingValuesOn), typeof(GoingBack)])]
public static class WaitFinding
{
    /// <summary>Whether something is a rule of a repeat whose facts spread.</summary>
    internal static bool IsSpread(Ref<Owner> rule) => rule.PlaceInRepeat is not null;

    internal static bool IsStep(Ref<Node> relation) => relation.StillGrows && relation.Kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present;

    internal static bool HasValue(Ref<GrownFact> fact) => fact.Fact.Keys < fact.Fact.Columns.Count;

    /// <summary>Whether a fact that spreads is searched for from many starts: then its first column is a parameter. See <see cref="HasParameter"/>.</summary>
    internal static bool IsSearched(Ref<GrownFact> fact) => fact.Fact.Keys == 2;

    /// <summary>Whether a word orders the values of a fact and stands for a number that can be added to.</summary>
    internal static bool IsAdded(Ref<Node> node) => node.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive is Primitive.I32 or Primitive.U32;

    [Rule] static Facts<FirstNode> First(Table<Owner> owners) => from rule in owners.Rows where rule.Kind == OwnerKind.Rule && rule.In.IsRepeat select new FirstNode(rule.In, rule.Root);

    [Rule]
    static Facts<PlaceInRepeat> Places(Table<RuleIn> all, Table<SpreadRepeat> repeats) =>
        from one in all.Rows join repeat in repeats.Rows on one.Rule.In equals repeat.Rules select new PlaceInRepeat(one.Rule, one.Number);

    [Rule] static Facts<SpreadsFrom> From(Table<GoesBack> all) => from one in all.Rows where !IsStep(one.Relation) && one.Relation.KnownSide is null select new SpreadsFrom(one.Rule, one.Relation);

    // Rows that are found by several steps are stored.
    [Rule] static Facts<IsStored> Stored(Table<SpreadsFrom> all) => from one in all.Rows where Shaping.IsStep(one.From.Kind) && !one.From.IsPlain select new IsStored(one.From);

    [Rule]
    static Facts<WaitsOn> ForFacts(Table<Node> nodes) =>
        from node in nodes.Rows
        where IsSpread(node.Owner) && (node.Kind == NodeKind.FactOf || (node.Kind == NodeKind.Scan && node.Owner.SpreadsFrom == node))
        from fact in node.GrownOf
        from output in node.Owner.Root.Second
        from gives in output.GrownOf
        select new WaitsOn(node.Owner, node, fact, gives);

    [Rule]
    static Facts<WaitsOn> ForJoins(Table<JoinWait> all) =>
        from one in all.Rows
        where IsSpread(one.Rule)
        from fact in one.Scan.GrownOf
        from output in one.Rule.Root.Second
        from gives in output.GrownOf
        select new WaitsOn(one.Rule, one.Scan, fact, gives);

    [Rule] static Facts<MustWait> ByJoins(Table<JoinWait> all) => from one in all select new MustWait(one.Rule);

    [Rule] static Facts<WaitsIn> Number(Table<WaitsOn> all) => from one in all select new WaitsIn(one.Rule, 1);

    [Rule] static Facts<IsAwaited> Awaited(Table<WaitsOn> all) => from one in all select new IsAwaited(one.Fact);

    [Rule] static Facts<AwaitedIn> HowMany(Table<IsAwaited> all) => from one in all select new AwaitedIn(one.Fact.In, 1);

    [Rule] static Facts<IsGoneOver> GoneOver(Table<WaitsOn> all) => from one in all where one.Read.Kind == NodeKind.Scan select new IsGoneOver(one.Fact);

    [Rule] static Facts<SpreadsValues> WithValues(Table<GrownFact> facts) => from fact in facts.Rows where HasValue(fact) select new SpreadsValues(fact.In);

    [Rule] static Facts<HasEarlier> Earlier(Table<MadeEarlier> all) => from one in all select new HasEarlier(one.Fact);

    // What a rule asks of the facts that it waits for.
    [Rule]
    static Facts<MustWait> ByStep(Table<GoesBack> all) =>
        from one in all.Rows
        where IsStep(one.Relation) && one.Relation.Kind != NodeKind.Let
        from asked in one.Relation.Second
        where asked.IsFalseAtFirst || (one.Relation.Kind == NodeKind.Present && asked.Kind == NodeKind.FactOf && asked.GrownOf is not null)
        select new MustWait(one.Rule);

    [Rule] static Facts<MustWait> ByFacts(Table<SpreadsFrom> all) => from one in all.Rows where one.From.Kind == NodeKind.Scan && one.From.GrownOf is not null select new MustWait(one.Rule);

    [Rule]
    static Facts<AsksForValue> ByAsking(Table<GoesBack> all) =>
        from one in all.Rows
        where IsStep(one.Relation) && one.Relation.Kind != NodeKind.Let
        from asked in one.Relation.Second
        where asked.StaysOpen && !(one.Relation.Kind == NodeKind.Present && asked.Kind == NodeKind.FactOf)
        select new AsksForValue(one.Rule);

    [Rule] static Facts<HasStarts> ByRules(Table<SpreadsFrom> all) => from one in all.Rows where !one.Rule.MustWait select new HasStarts(one.Rule.In);

    [Rule] static Facts<HasStarts> ByEarlier(Table<MadeEarlier> all) => from one in all select new HasStarts(one.Fact.In);

    /// <summary>The variable that is the number of the row, if these are rows of a table.</summary>
    static Ref<Node>? OwnRowOf(Ref<Node>? from) => from is not { } relation || relation.Kind is NodeKind.Visit or NodeKind.SolveSequence ? null : relation.Kind == NodeKind.Scan ? relation.First : relation.RowIs;

    static bool IsOwnRow(Ref<Node> node) => node.First is { } row && row == OwnRowOf(node.Owner.SpreadsFrom);

    /// <summary>Whether a wait is of the rows that a join is with, and not of those that go over the facts.</summary>
    internal static bool IsJoined(Ref<WaitsOn> wait) => wait.Read.Kind == NodeKind.Scan && wait.Rule.JoinWait == wait.Read;

    /// <summary>
    /// Whether a column that a rule reads of its own row is the number of the lists in which the row waits: the rule waits for the row that the
    /// column names, and whoever goes through a list knows that number. So it is not laid out.
    /// </summary>
    internal static bool IsListsNumber(Ref<WaitsOn> wait, Ref<Node> column) =>
        wait.Read.KeyAt is { } key && key.Kind == NodeKind.ColumnOf && key.First == column.First && key.Name == column.Name && !IsSearched(wait.Fact) && !IsSearched(wait.Gives);

    static bool WaitsForOwn(Ref<WaitsOn> wait) => wait.Read.Kind != NodeKind.Scan && !IsJoined(wait) ? IsOwnRow(wait.Read) : !IsJoined(wait) || wait.Read.KeyAt == OwnRowOf(wait.Rule.SpreadsFrom);

    [Rule]
    static Facts<Awaiting> Waits(Table<SpreadRepeat> repeats, Table<WaitsOn> waits) =>
        from repeat in repeats.Rows
        join wait in waits.Rows on repeat.Rules equals wait.Rule.In
        select new Awaiting(repeat, wait, wait.Rule.WaitsIn == 1 && !HasValue(wait.Fact) && !HasValue(wait.Gives) && !IsJoined(wait) && !IsSearched(wait.Gives), WaitsForOwn(wait));

    // What a kernel reads of its rows is laid out in the order in which they are visited, so that it is read one after another.

    [Rule]
    static Facts<ReadsOwn> OwnReads(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.ColumnOf && IsSpread(node.Owner) && node.GrownOf is null && IsOwnRow(node) select new ReadsOwn(node.Owner, node);

    [Rule]
    static Facts<ReadsBefore> InTurn(Table<ReadsOwn> all, Table<ReadsOwn> others) =>
        from one in all.Rows join other in others.Rows on one.Rule equals other.Rule where other.Column.Number < one.Column.Number select new ReadsBefore(one, 1);

    [Rule] static Facts<LaidColumn> Laid(Table<ReadsOwn> all) => from one in all.Rows where one.ReadsBefore < Spread.MostLaid select new LaidColumn(one.Rule, (int)one.ReadsBefore, one.Column);

    [Rule]
    static Facts<HasLaid> Any(Table<Awaiting> waits, Table<LaidColumn> laid) =>
        from wait in waits.Rows
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        where !IsListsNumber(wait.Wait, column.Column)
        select new HasLaid(wait.Wait);
}

[Repeat(BoundedBy = "how deep rules are")]
static class GoingBack
{
    [Rule] static Facts<GoesBack> Rows(Table<Owner> owners) => from rule in owners.Rows where WaitFinding.IsSpread(rule) from rows in rule.Root.First select new GoesBack(rule, rows);

    [Rule] static Facts<GoesBack> Inputs(Table<GoesBack> all) => from one in all.Rows where WaitFinding.IsStep(one.Relation) from input in one.Relation.First select new GoesBack(one.Rule, input);

    [Rule] static Facts<GoesBack> Beside(Table<GoesBack> all) => from one in all.Rows from known in one.Relation.KnownSide select new GoesBack(one.Rule, known);
}

[Repeat(BoundedBy = "how deep rules are")]
static class OpeningUp
{
    [Rule] static Facts<StaysOpen> Reads(Table<Node> nodes) => from node in nodes.Rows where WaitFinding.IsSpread(node.Owner) && node.Kind is NodeKind.FactOf or NodeKind.ColumnOf && node.GrownOf is not null select new StaysOpen(node);

    [Rule] static Facts<StaysOpen> InParts(Table<Inside> parts) => from part in parts.Rows where !Shaping.IsRelation(part.Of.Kind) && part.Part.StaysOpen select new StaysOpen(part.Of);

    [Rule] static Facts<StaysOpen> Names(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let && node.Third is { } value && value.StaysOpen from variable in node.Second select new StaysOpen(variable);

    [Rule] static Facts<StaysOpen> Insides(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Present && node.Second is { } optional && optional.StaysOpen from variable in node.Third select new StaysOpen(variable);

    [Rule]
    static Facts<IsFalseAtFirst> Unknown(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.FactOf && WaitFinding.IsSpread(node.Owner) && node.GrownOf is not null select new IsFalseAtFirst(node);

    [Rule]
    static Facts<IsFalseAtFirst> Both(Table<Inside> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.Binary && (BinaryKind)part.Of.Operator == BinaryKind.And && part.Part.IsFalseAtFirst select new IsFalseAtFirst(part.Of);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class HandingValuesOn
{
    // What can become of a value on its way. A smaller or larger of two, and what is more or less by something, are what can be put together.

    [Rule]
    static Facts<IsHandedOn> Itself(Table<Node> nodes) =>
        from node in nodes.Rows where WaitFinding.IsSpread(node.Owner) && (node.Kind == NodeKind.FactOf || (node.Kind == NodeKind.ColumnOf)) && node.GrownOf is not null select new IsHandedOn(node);

    [Rule] static Facts<IsHandedOn> ByName(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Let && node.Third is { } value && value.IsHandedOn from variable in node.Second select new IsHandedOn(variable);

    [Rule] static Facts<IsHandedOn> Inside(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Present && node.Second is { } optional && optional.IsHandedOn from variable in node.Third select new IsHandedOn(variable);

    [Rule] static Facts<IsHandedOn> Wrapped(Table<Node> nodes) => from node in nodes.Rows where node.Kind is NodeKind.ValueOf or NodeKind.Some && node.First is { } value && value.IsHandedOn select new IsHandedOn(node);

    static bool IsKnown(Ref<Node>? node) => node is { } other && !other.StaysOpen;

    static bool Changes(Ref<Node> node, bool isSecond) => (BinaryKind)node.Operator switch
    {
        BinaryKind.Min or BinaryKind.Max => true,
        BinaryKind.AddSaturating => WaitFinding.IsAdded(node),
        BinaryKind.SubtractSaturating => !isSecond && WaitFinding.IsAdded(node),
        _ => false,
    };

    [Rule]
    static Facts<IsHandedOn> Changed(Table<Inside> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Binary && part.Part.IsHandedOn && Changes(part.Of, part.Role == 1) && IsKnown(part.Role == 0 ? part.Of.Second : part.Of.First)
        select new IsHandedOn(part.Of);
}

/// <summary>Divides repeats whose facts spread.</summary>
[Stage(
    Reads = [
        typeof(SpreadRepeat), typeof(GrownFact), typeof(GrownOf), typeof(Partition), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name),
        typeof(byte), typeof(Slot), typeof(TypeColumn), typeof(TableColumn), typeof(Awaiting), typeof(WaitsOn), typeof(WaitsIn), typeof(IsAwaited), typeof(AwaitedIn), typeof(SpreadsValues), typeof(IsGoneOver),
        typeof(HasEarlier), typeof(HasStarts), typeof(MustWait), typeof(AsksForValue), typeof(StaysOpen), typeof(IsHandedOn), typeof(SpreadsFrom), typeof(PlaceInRepeat), typeof(ReadsOwn), typeof(ReadsBefore),
        typeof(HasLaid), typeof(LaidColumn), typeof(FirstNode), typeof(PrefersLargest), typeof(PrefersSmallest), typeof(HasNoPreference), typeof(KeyAt)])]
public static class SpreadDividing
{
    internal static int FirstOf(Ref<SpreadRepeat> repeat) => repeat.Grows.At(0) is { } fact ? fact.Number : 0;

    static bool IsCpu(Ref<SpreadRepeat> repeat) => repeat.In.Target == Target.Cpu;

    /// <summary>The rows that could have a fact.</summary>
    static Label RowsFor(Ref<GrownFact> fact) => fact.Fact.Columns.At(fact.Fact.Keys - 1) is { } key && key.Type.Declared is { } table ? new(Parameter.TableRows, table.Number, 0) : Labels.Never();

    static Label ParameterRows(Ref<GrownFact> fact) => fact.Fact.Columns.At(0) is { } key && key.Type.Declared is { } table ? new(Parameter.TableRows, table.Number, 0) : Labels.Never();

    /// <summary>The rows that a rule goes over.</summary>
    internal static Label RowsOf(Ref<Owner> rule) => rule.SpreadsFrom is not { } from ? Labels.Never() : from.GrownOf is { } fact ? RowsFor(fact) : Labels.RowsOf(from);

    // Commands.

    /// <summary>On a graphics card each round is one turn of a loop. A processor goes on until nothing is left.</summary>
    static Time At(Ref<SpreadRepeat> repeat, int what, int of, int number) =>
        what is Spread.Push or Spread.Break && !IsCpu(repeat) ? new(repeat.Step, Spread.PlaceOf(Spread.Loop, of, 0), Spread.PlaceOf(what, of, 0))
        : new(repeat.Step, Spread.PlaceOf(what, of, number), 0);

    static CommandKind ForFact(Ref<SpreadRepeat> repeat, Ref<GrownFact> fact, int what) => what switch
    {
        Spread.Words => CommandKind.Quotient,
        Spread.Known => CommandKind.Scatter,
        Spread.Itself => fact.IsGoneOver ? CommandKind.Scatter : CommandKind.Unsupported,
        Spread.Values => WaitFinding.HasValue(fact) ? CommandKind.Scatter : CommandKind.Unsupported,
        Spread.New or Spread.Later => fact.IsAwaited && !IsCpu(repeat) ? CommandKind.Scatter : CommandKind.Unsupported,
        Spread.Earlier => fact.HasEarlier ? CommandKind.Tally : CommandKind.Unsupported,
        Spread.Unpack => WaitFinding.IsSearched(fact) ? CommandKind.Unsupported : CommandKind.Unpack,
        Spread.Given => WaitFinding.HasValue(fact) ? CommandKind.Apply : CommandKind.Unsupported,
        _ => CommandKind.Unsupported,
    };

    [Rule]
    static Facts<SpreadCommand> OfFacts(Table<SpreadRepeat> repeats) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        from slot in repeat.In.Slots.Part(0, Spread.All).Rows
        let kind = ForFact(repeat, fact, slot.Number)
        where kind != CommandKind.Unsupported
        select new SpreadCommand(
            repeat, At(repeat, slot.Number, fact.Number, 0), slot.Number, fact.Number, kind, slot.Number == Spread.Given ? CountOfLeft(fact) : RowsFor(fact), fact, null, null);

    /// <summary>How many rows the table has that is left of a fact.</summary>
    static Label CountOfLeft(Ref<GrownFact> fact) => WaitFinding.IsSearched(fact) ? Spread.FoundIn(fact.Number) : Spread.KeptOf(fact.Number);

    static CommandKind ForWait(Ref<Awaiting> wait, int what) => what switch
    {
        Spread.Keys => wait.IsOwn && !wait.IsLast ? CommandKind.Unsupported : CommandKind.Apply,
        Spread.Lists => wait.IsOwn ? CommandKind.Unsupported : CommandKind.Gather,
        _ => wait.IsOwn || wait.IsLast || !wait.Wait.HasLaid ? CommandKind.Unsupported : what == Spread.Waiting ? CommandKind.Count : CommandKind.Apply,
    };

    [Rule]
    static Facts<SpreadCommand> OfWaits(Table<Awaiting> waits) =>
        from wait in waits.Rows
        from slot in wait.In.In.Slots.Part(Spread.Keys, 4).Rows
        let kind = ForWait(wait, slot.Number)
        where kind != CommandKind.Unsupported && !(slot.Number == Spread.Laid && IsCpu(wait.In))
        select new SpreadCommand(
            wait.In, At(wait.In, slot.Number, wait.Wait.Read.Number, 0), slot.Number, wait.Wait.Read.Number, kind,
            slot.Number == Spread.Laid ? Spread.HowManyWait(wait.Wait.Read.Number) : ListedRows(wait), null, wait, null);

    [Rule]
    static Facts<SpreadCommand> LayingOneByOne(Table<Awaiting> waits, Table<LaidColumn> laid) =>
        from wait in waits.Rows
        where IsCpu(wait.In) && !wait.IsOwn && !wait.IsLast
        join column in laid.Rows on wait.Wait.Rule equals column.Rule
        where !WaitFinding.IsListsNumber(wait.Wait, column.Column)
        let read = wait.Wait.Read.Number
        select new SpreadCommand(wait.In, At(wait.In, Spread.Laid, read, column.Place), Spread.Laid, read, CommandKind.Apply, Spread.HowManyWait(read), null, wait, null);

    // What a rule's lists are made of. The rows that wait for their own number mark at once what they have, so that is made anyway.
    static Label ListedRows(Ref<Awaiting> wait) => wait.In.IsSwept && !wait.IsOwn ? Spread.NeededOf(wait.Wait.Read.Number) : RowsOf(wait.Wait.Rule);

    [Rule]
    static Facts<SpreadCommand> Needing(Table<Awaiting> waits) =>
        from wait in waits.Rows
        where wait.In.IsSwept && !wait.IsOwn
        select new SpreadCommand(
            wait.In, At(wait.In, Spread.Needed, wait.Wait.Read.Number, 0), Spread.Needed, wait.Wait.Read.Number, CommandKind.Either, RowsOf(wait.Wait.Rule), null, wait, null);

    // What rules find without knowing anything, and in the end how much each has made. Counting that means looking at all rows again, so only a
    // program that is not solved does it.

    [Rule]
    static Facts<IsSwept> Sweeping(Table<SpreadRepeat> repeats) =>
        from repeat in repeats.Rows
        where !repeat.Rules.SpreadsValues && repeat.Rules.AwaitedIn > 0 && repeat.Rules.HasStarts && repeat.Grows.At(1) == null
        select new IsSwept(repeat);

    // A rule that waits for something gives nothing before anything is known, unless the rows are gone over again.
    static CommandKind ForRule(Ref<SpreadRepeat> repeat, Ref<Owner> rule, int what) => what switch
    {
        Spread.Starts => rule.MustWait && !repeat.IsSwept ? CommandKind.Unsupported : CommandKind.Tally,
        Spread.CountedRows => repeat.In.IsSolved ? CommandKind.Unsupported : CommandKind.Tally,
        Spread.Counts => repeat.In.IsSolved ? CommandKind.Unsupported : CommandKind.Count,
        _ => CommandKind.Unsupported,
    };

    static int NumberOf(Ref<Owner> rule) => rule.PlaceInRepeat ?? 0;

    [Rule]
    static Facts<SpreadCommand> OfRules(Table<SpreadRepeat> repeats, Table<SpreadsFrom> rules) =>
        from repeat in repeats.Rows
        join rule in rules.Rows on repeat.Rules equals rule.Rule.In
        from slot in repeat.In.Slots.Part(Spread.Starts, Spread.Counts - Spread.Starts + 1).Rows
        let kind = ForRule(repeat, rule.Rule, slot.Number)
        where kind == CommandKind.Tally
        select new SpreadCommand(repeat, At(repeat, slot.Number, rule.Rule.Root.Number, 0), slot.Number, rule.Rule.Root.Number, kind, RowsOf(rule.Rule), null, null, rule.Rule);

    // One kernel counts for up to so many rules.
    [Rule]
    static Facts<SpreadCommand> Counting(Table<SpreadRepeat> repeats, Table<SpreadsFrom> rules) =>
        from repeat in repeats.Rows
        join rule in rules.Rows on repeat.Rules equals rule.Rule.In
        where !repeat.In.IsSolved && NumberOf(rule.Rule) % Spread.MostCounted == 0
        select new SpreadCommand(
            repeat, At(repeat, Spread.Counts, FirstOf(repeat), NumberOf(rule.Rule) / Spread.MostCounted), Spread.Counts, FirstOf(repeat), CommandKind.Count, Spread.AllCounted(FirstOf(repeat), NumberOf(rule.Rule)), null,
            null, rule.Rule);

    static CommandKind ForAll(Ref<SpreadRepeat> repeat, int what) => what switch
    {
        Spread.Changed => CommandKind.Scatter,
        Spread.Mark => repeat.Rules.HasStarts ? CommandKind.Mark : CommandKind.Unsupported,
        Spread.Loop => IsCpu(repeat) || repeat.Rules.AwaitedIn == 0 ? CommandKind.Unsupported : CommandKind.Loop,
        Spread.Push => repeat.Rules.AwaitedIn == 0 ? CommandKind.Unsupported : CommandKind.Push,
        Spread.Break => IsCpu(repeat) || repeat.Rules.AwaitedIn == 0 ? CommandKind.Unsupported : CommandKind.Break,
        _ => CommandKind.Unsupported,
    };

    [Rule]
    static Facts<SpreadCommand> OfRepeats(Table<SpreadRepeat> repeats) =>
        from repeat in repeats.Rows
        from slot in repeat.In.Slots.Part(Spread.Changed, Spread.Break - Spread.Changed + 1).Rows
        let kind = ForAll(repeat, slot.Number)
        where kind != CommandKind.Unsupported
        select new SpreadCommand(repeat, At(repeat, slot.Number, FirstOf(repeat), 0), slot.Number, FirstOf(repeat), kind, Spread.AllStarts(FirstOf(repeat)), null, null, null);

    [Rule] static Facts<Command> Commands(Table<SpreadCommand> all) => from one in all.Rows select new Command(one.In.In, one.At, one.Do, null);

    // Arguments that are one thing.

    /// <summary>How many places a command fills with one value, and that value.</summary>
    static Handed Filled(Ref<SpreadCommand> one, int number) => number switch
    {
        0 or 1 => Hand.Column(Labels.RowNumber()),
        2 => Hand.Count(one.What == Spread.Itself ? one.Rows : Labels.Never()),
        3 => Hand.Count(one.What is Spread.Itself or Spread.Values ? one.Rows : one.What == Spread.Changed ? Labels.One() : Spread.WordsOf(one.Of)),
        4 => Hand.NewColumn(Stored.Narrow),
        5 => Hand.Number(one.What == Spread.Values && one.Fact is { } fact && fact.Fact.Combine == Combining.Min ? -1 : 0),
        _ => Hand.Nothing(),
    };

    static bool HasKernel(CommandKind kind) => kind is CommandKind.Apply or CommandKind.Count or CommandKind.Mark;

    internal static Label BodyOf(Ref<SpreadCommand> one) => new(Parameter.ApplyKernel, one.At.Inside > 0 ? one.At.Inside : one.At.At, 0);

    static Handed WithKernel(Ref<SpreadCommand> one, int number) => (number - (one.Do == CommandKind.Apply && number > 2 ? 1 : 0)) switch
    {
        0 => Hand.Kernel(one.Do switch { CommandKind.Count => KernelForm.SpreadCount, CommandKind.Mark => KernelForm.SpreadFirst, _ => KernelForm.Each }, BodyOf(one)),
        1 => Hand.Count(one.Rows),
        2 => one.Do == CommandKind.Apply && number == 2 ? Hand.Number(1) : Hand.ColumnsRead(),
        3 => Hand.CountsRead(),
        4 => one.Do == CommandKind.Count ? Hand.NewColumn(Stored.Narrow) : Hand.Nothing(),
        5 => one.Do == CommandKind.Mark ? Hand.Column(Spread.ChangedIn(one.Of)) : Hand.Nothing(),
        6 => one.Do != CommandKind.Mark ? Hand.Nothing() : one.In.IsSwept ? Hand.Column(Spread.BitsOf(one.Of)) : Hand.Number(-1),
        7 => one.Do != CommandKind.Mark ? Hand.Nothing() : one.In.IsSwept && one.In.Grows.At(0) is { } fact ? Hand.Count(RowsFor(fact)) : Hand.Number(-1),
        8 => one.Do != CommandKind.Mark ? Hand.Nothing() : one.In.IsSwept && !IsCpu(one.In) ? Hand.Column(Spread.NewOf(one.Of, false)) : Hand.Number(-1),
        9 => one.Do != CommandKind.Mark ? Hand.Nothing() : one.In.IsSwept ? Hand.NewCount() : Hand.Number(-1),
        10 => one.Do != CommandKind.Mark ? Hand.Nothing() : one.In.IsSwept && IsCpu(one.In) ? Hand.Count(Spread.AllAgain(FirstOf(one.In))) : Hand.Number(-1),
        _ => Hand.Nothing(),
    };

    /// <summary>On a processor the best values are gone on with first, if none can lead to a better one.</summary>
    static bool HasPreference(Ref<SpreadRepeat> repeat) => IsCpu(repeat) && !repeat.Rules.HasNoPreference && repeat.Rules.PrefersLargest != repeat.Rules.PrefersSmallest;

    /// <summary>The fact of a repeat that is searched for from many starts, which is then its only one.</summary>
    static Ref<GrownFact>? SearchedFact(Ref<SpreadRepeat> repeat) => repeat.Grows.At(0) is { } fact && WaitFinding.IsSearched(fact) ? fact : null;

    /// <summary>Whether rows count as those of rules that wait, which a processor leaves out where it builds lists.</summary>
    static bool IsAgain(Ref<SpreadCommand> one) => one.What == Spread.Starts && IsCpu(one.In) && one.Rule is { } rule && rule.MustWait;

    static Handed WithoutKernel(Ref<SpreadCommand> one, int number) => one.Do switch
    {
        CommandKind.Quotient => number switch { 0 => Hand.Count(one.Rows), 1 => Hand.Number(32), 2 => Hand.NewCount(), _ => Hand.Nothing() },
        CommandKind.Scatter => Filled(one, number),
        CommandKind.Either => number switch { 0 => Hand.Count(one.Rows), 1 => Hand.Count(Spread.LeftOf(FirstOf(one.In))), 2 => Hand.NewCount(), _ => Hand.Nothing() },
        CommandKind.Gather => number switch
        {
            0 => Hand.Column(Spread.KeyOf(one.Of)), 1 => Hand.Column(one.Wait is { } wait && wait.IsLast ? Spread.MarkedBy(one.Of) : Labels.RowNumber()), 2 => Hand.Count(one.Rows),
            3 => Hand.Count(one.Wait is { } of ? RowsFor(of.Wait.Fact) : one.Rows), 4 or 5 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing(),
        },
        CommandKind.Tally => number switch
        {
            0 => Hand.Count(one.What == Spread.CountedRows && one.Rule is { } rule ? Spread.AllCounted(FirstOf(one.In), NumberOf(rule)) : IsAgain(one) ? Spread.AllAgain(FirstOf(one.In)) : Spread.AllStarts(FirstOf(one.In))),
            1 => one.What == Spread.Earlier ? Hand.Said(Giving.Earlier) : Hand.Count(one.Rows), _ => Hand.Nothing(),
        },
        CommandKind.Loop => number switch { 0 => Hand.Number(0), 1 => Hand.Rounds(Parallel.Rounds.Waits), _ => Hand.Nothing() },
        CommandKind.Unpack => number switch { 0 => Hand.Column(Spread.BitsOf(one.Of)), 1 => Hand.Count(Spread.WordsOf(one.Of)), 2 => Hand.NewCount(), 3 => Hand.NewColumn(Stored.Narrow), _ => Hand.Nothing() },
        CommandKind.Push => (Parameter.PushKernel + number) switch
        {
            Parameter.PushKernel => Hand.Kernel(PushForm(one.In), BodyOf(one)),
            Parameter.PushReads => Hand.ColumnsRead(),
            Parameter.PushCounts => Hand.CountsRead(),
            Parameter.PushChanged => Hand.Column(Spread.ChangedIn(one.Of)),
            Parameter.PushNews or Parameter.PushRounds => Hand.NewCount(),
            Parameter.PushTimes => Hand.Number(4),
            Parameter.PushImproving => HasPreference(one.In) ? Hand.Count(Preferring.Improving(one.Of)) : Hand.Number(-1),
            Parameter.PushSearches => SearchedFact(one.In) is { } fact ? Hand.Count(ParameterRows(fact)) : Hand.Number(-1),
            Parameter.PushFound => SearchedFact(one.In) is not null ? Hand.NewCount() : Hand.Number(-1),
            Parameter.PushParameters or Parameter.PushRows or Parameter.PushValues => SearchedFact(one.In) is not null ? Hand.NewColumn(Stored.Narrow) : Hand.Number(-1),
            _ => Hand.Nothing(),
        },
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Single(Table<SpreadCommand> all) =>
        from one in all.Rows
        from slot in one.In.In.Slots.Part(0, 17).Rows
        let value = HasKernel(one.Do) ? WithKernel(one, slot.Number) : WithoutKernel(one, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(one.In.In, one.At, (Parameter)(32 * (int)one.Do) + slot.Number, 0, 0, 0, value, one.Fact is { } fact ? fact.Fact : null);

    // Arguments that are lists.

    static bool IsWritten(Ref<SpreadCommand> one, int part) => one.Wait is { } wait && (part == 1 ? !wait.IsOwn : wait.IsLast);

    [Rule]
    static Facts<Argument> KeysWritten(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Keys
        from slot in one.In.In.Slots.Part(1, 2).Rows
        where IsWritten(one, slot.Number)
        select new Argument(one.In.In, one.At, Parameter.ApplyWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> LaidOut(Table<SpreadCommand> all, Table<ReadsOwn> reads, Table<TypeColumn> columns) =>
        from one in all.Rows
        where one.What == Spread.Laid
        from wait in one.Wait
        join read in reads.Rows on wait.Wait.Rule equals read.Rule
        where read.ReadsBefore < Spread.MostLaid && !WaitFinding.IsListsNumber(wait.Wait, read.Column) && Spread.Lays(one, (int)read.ReadsBefore)
        from type in read.Column.Type
        join column in columns.Rows on type equals column.Type
        select new Argument(one.In.In, one.At, Parameter.ApplyWrites, 0, 0, Labels.PartOf((int)read.ReadsBefore, column.Leaf), Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> ValuesGiven(Table<SpreadCommand> all, Table<TableColumn> columns) =>
        from one in all.Rows
        where one.What == Spread.Given
        from fact in one.Fact
        join column in columns.Rows on new { Table = fact.Fact, Column = fact.Fact.Keys } equals new { column.Table, column.Column }
        select new Argument(one.In.In, one.At, Parameter.ApplyWrites, 0, 0, column.Leaf + 1, Hand.NewColumn(column.As), null);

    [Rule]
    static Facts<Argument> RowsCounted(Table<SpreadCommand> all, Table<SpreadsFrom> rules) =>
        from one in all.Rows
        where one.What == Spread.Counts
        from first in one.Rule
        join rule in rules.Rows on one.In.Rules equals rule.Rule.In
        where NumberOf(rule.Rule) / Spread.MostCounted == NumberOf(first) / Spread.MostCounted
        select new Argument(one.In.In, one.At, Parameter.CountResults, 0, 0, NumberOf(rule.Rule) + 1, Hand.NewCount(), null);

    [Rule]
    static Facts<Argument> OneCount(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What is Spread.Waiting or Spread.Break
        select new Argument(
            one.In.In, one.At, one.What == Spread.Waiting ? Parameter.CountResults : Parameter.BreakCounts, 0, 0, 1, one.What == Spread.Waiting ? Hand.NewCount() : Hand.Count(Spread.NewsOf(one.Of)), null);

    /// <summary>What marks and values of a fact are in: its bits, those that are new in a round and in the last, and its values.</summary>
    static Label MarkOf(Ref<GrownFact> fact, int number) =>
        number == 0 ? Spread.BitsOf(fact.Number) : number == 3 ? Spread.ValuesOf(fact.Number) : Spread.NewOf(fact.Number, number == 2);

    static bool HasMark(Ref<SpreadRepeat> repeat, Ref<GrownFact> fact, int number) => number == 0 || (number == 3 ? WaitFinding.HasValue(fact) : fact.IsAwaited && !IsCpu(repeat));

    [Rule]
    static Facts<Argument> Marks(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What is Spread.Mark or Spread.Push
        from fact in one.In.Grows.Rows
        from slot in one.In.In.Slots.Part(0, 4).Rows
        where HasMark(one.In, fact, slot.Number)
        select new Argument(one.In.In, one.At, one.What == Spread.Mark ? Parameter.MarkMarks : Parameter.PushMarks, 0, 0, 4 * fact.Number + slot.Number + 1, Hand.Column(MarkOf(fact, slot.Number)), null);

    // What spreads.

    [Rule]
    static Facts<Argument> FactRows(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Push
        from fact in one.In.Grows.Rows
        where fact.IsAwaited
        select new Argument(one.In.In, one.At, Parameter.PushFacts, 0, 0, fact.Number + 1, Hand.Count(RowsFor(fact)), null);

    static Handed SpreadOf(Ref<SpreadRepeat> repeat, Ref<GrownFact> fact, int field) => field switch
    {
        0 => new Handed(Giving.Record, Labels.One(), Stored.Narrow, 0),
        1 => WaitFinding.HasValue(fact) ? Hand.Column(Spread.ValuesOf(fact.Number)) : Hand.Number(-1),
        2 => Hand.Flag(fact.Fact.Combine == Combining.Min),
        3 => Hand.Count(RowsFor(fact)),
        4 => Hand.Column(Spread.BitsOf(fact.Number)),
        _ => HasMark(repeat, fact, 1) ? Hand.Column(Spread.NewOf(fact.Number, field == 6)) : Hand.Number(-1),
    };

    [Rule]
    static Facts<Argument> Spreads(Table<SpreadCommand> all) =>
        from one in all.Rows
        where one.What == Spread.Push
        from fact in one.In.Grows.Rows
        from slot in one.In.In.Slots.Part(0, 7).Rows
        select new Argument(one.In.In, one.At, Parameter.PushSpreads, fact.Number, slot.Number, 0, SpreadOf(one.In, fact, slot.Number), null);

    // Links between facts that others wait for, along which a row can learn from one far away. If only whether something is so spreads, the
    // lists of those that wait are such links. Values may change on their way, and what each link does to one has to be written down.

    /// <summary>For how many facts that others wait for a kernel on CUDA goes on without rounds, so that shortcuts help it.</summary>
    const int MostWithoutRounds = Canopy.Cuda.CudaLibrary.MostSpread;

    static KernelForm PushForm(Ref<SpreadRepeat> repeat) =>
        repeat.In.Target == Target.Cuda && repeat.Rules.AwaitedIn > MostWithoutRounds ? KernelForm.SpreadInRounds : KernelForm.Spread;

    static bool HasShortcuts(Ref<SpreadRepeat> repeat) => repeat.In.Target != Target.Cpu && repeat.Rules.SpreadsValues && (repeat.In.Target != Target.Cuda || repeat.Rules.AwaitedIn <= MostWithoutRounds);

    /// <summary>The value that a rule makes, if its fact has one.</summary>
    static bool PassesValue(Ref<WaitsOn> wait, Ref<Node>? made) =>
        !(WaitFinding.HasValue(wait.Fact) && wait.Rule.AsksForValue) && (!WaitFinding.HasValue(wait.Gives) || (made is { } value && (!value.StaysOpen || value.IsHandedOn)));

    [Rule]
    static Facts<LinksFacts> Marking(Table<Awaiting> waits) =>
        from wait in waits.Rows where wait.In.In.Target != Target.Cpu && !wait.In.Rules.SpreadsValues && wait.IsLast && wait.Wait.Gives.IsAwaited select new LinksFacts(wait, false);

    [Rule]
    static Facts<LinksFacts> Passing(Table<Awaiting> waits, Table<Inside> parts) =>
        from wait in waits.Rows
        where HasShortcuts(wait.In) && wait.Wait.Rule.WaitsIn == 1 && wait.Wait.Gives.IsAwaited
        from output in wait.Wait.Rule.Root.Second
        join part in parts.Rows on output equals part.Of
        where part.Place == (WaitFinding.HasValue(wait.Wait.Gives) ? 1 : 0) && PassesValue(wait.Wait, part.Part)
        select new LinksFacts(wait, true);

    static int IndexIn(Ref<SpreadRepeat> repeat, Ref<GrownFact> fact) => fact.Number - FirstOf(repeat);

    static Handed LinkOf(Ref<LinksFacts> link, int field) => field switch
    {
        0 => new Handed(Giving.Record, Labels.One(), Stored.Narrow, 0),
        1 => Hand.Number(IndexIn(link.Wait.In, link.Wait.Wait.Fact)),
        2 => link.Wait.IsOwn ? Hand.Number(-1) : Hand.Column(Spread.StartOf(link.Wait.Wait.Read.Number)),
        3 => !link.Wait.IsOwn ? Hand.Column(Spread.MembersOf(link.Wait.Wait.Read.Number)) : link.Wait.IsLast ? Hand.Column(Spread.MarkedBy(link.Wait.Wait.Read.Number)) : Hand.Number(-1),
        4 => Hand.Number(IndexIn(link.Wait.In, link.Wait.Wait.Gives)),
        5 => link.IsPassing ? Hand.Kernel(KernelForm.Link, new Label(Parameter.PushLinks, Spread.PlaceOf(Spread.Keys, link.Wait.Wait.Read.Number, 0), 0)) : Hand.Number(-1),
        _ => link.IsPassing ? Hand.Count(RowsOf(link.Wait.Wait.Rule)) : Hand.Number(-1),
    };

    [Rule]
    static Facts<Argument> Links(Table<SpreadCommand> all, Table<LinksFacts> links) =>
        from one in all.Rows
        where one.What == Spread.Push
        join link in links.Rows on one.In equals link.Wait.In
        from slot in one.In.In.Slots.Part(0, 7).Rows
        select new Argument(one.In.In, one.At, Parameter.PushLinks, link.Wait.Wait.Read.Number, slot.Number, 0, LinkOf(link, slot.Number), null);

    // What kernels do.

    [Rule]
    static Facts<Doing> Bodies(Table<SpreadCommand> all) =>
        from one in all.Rows
        where HasKernel(one.Do) || one.Do == CommandKind.Push
        from first in one.In.Rules.FirstNode
        select new Doing(one.In.In, BodyOf(one), 0, Task.Spread, one.Wait is { } wait ? wait.Wait.Read : one.Rule is { } rule ? rule.Root : first, one.What);

    [Rule]
    static Facts<Doing> LinkBodies(Table<LinksFacts> links) =>
        from link in links.Rows
        where link.IsPassing
        select new Doing(link.Wait.In.In, new Label(Parameter.PushLinks, Spread.PlaceOf(Spread.Keys, link.Wait.Wait.Read.Number, 0), 0), 0, Task.Spread, link.Wait.Wait.Read, Spread.Push);

    // What is left.

    [Rule]
    static Facts<MadeTable> Left(Table<SpreadRepeat> repeats) =>
        from repeat in repeats.Rows from fact in repeat.Grows.Rows select new MadeTable(repeat.In, repeat.Step, fact, CountOfLeft(fact), new Label(Parameter.Left, fact.Number, 0), true);

    [Rule]
    static Facts<AlsoCalled> LeftColumns(Table<SpreadRepeat> repeats, Table<TableColumn> columns) =>
        from repeat in repeats.Rows
        from fact in repeat.Grows.Rows
        join column in columns.Rows on fact.Fact equals column.Table
        select new AlsoCalled(
            repeat.In, new Label(Parameter.Left, fact.Number, Labels.PartOf(column.Column, column.Leaf)), LeftColumn(fact, column.Column, column.Leaf));

    static Label LeftColumn(Ref<GrownFact> fact, int column, int leaf) =>
        column >= fact.Fact.Keys ? Spread.GivenValue(fact.Number, leaf)
        : !WaitFinding.IsSearched(fact) ? Spread.IndexOf(fact.Number)
        : column == 0 ? Spread.ParametersOf(fact.Number) : Spread.FoundRowsOf(fact.Number);
}
