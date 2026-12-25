using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What two states of children are together, for each two that there are. Where a state can have only a few values, trying all of them says
// whether children may be combined in any order, which no other look at the code would. The row functions that an expression calls are run
// statement by statement. Where something cannot be computed here nothing follows from it, and so there is no answer.

/// <summary>A tree that takes the states of children together.</summary>
/// <param name="Start">What children are taken together with first.</param>
/// <param name="Combined">What the state so far and that of the next child are together.</param>
/// <param name="SoFar">The number of the variable for the state so far.</param>
/// <param name="Child">The number of the one for a child's.</param>
/// <param name="Leaves">How many numbers a state is.</param>
/// <param name="States">How many values a state can have.</param>
[Table] public readonly partial record struct WorkedTree(Ref<Owner> Start, Ref<Owner> Combined, Ref<Node>? Of, int SoFar, int Child, int Leaves, int States);

/// <summary>A case that is asked for by its number, where the values of what is in the expression are given.</summary>
[Table] public readonly partial record struct AskedCase(Ref<WorkedTree> Tree, int Number);

/// <summary>One of the numbers that a node is in a case.</summary>
[Table] public readonly partial record struct GivenValue(Ref<WorkedTree> Tree, int Case, Ref<Node> Node, int Leaf, long Is);

/// <summary>What an asked case comes to.</summary>
[Fact(Combine.Only)] public readonly partial record struct Gave(Ref<WorkedCase> Case, int Leaf, long Is);

/// <summary>One of the numbers of a value that a state can have. A bool is 0 or 1.</summary>
/// <param name="Number">Which value.</param>
[Table] public readonly partial record struct StateValue(Ref<WorkedTree> Of, int Number, int Leaf, long Is);

/// <summary>What a constant is.</summary>
[Table] public readonly partial record struct ConstantNumber(Ref<Node> Node, long Is);

/// <summary>What the variable of a loop is at first, and how much is added each time.</summary>
[Table] public readonly partial record struct LoopNumbers(Ref<Node> Loop, long Start, long Step, int Count);

[Fact(Combine.Only)] public readonly partial record struct IsConstant(Ref<Node> Node, long Is);

[Fact(Combine.Only)] public readonly partial record struct LoopsAs(Ref<Node> Loop, Ref<LoopNumbers> As);

/// <summary>How many numbers a value of a type is.</summary>
[Fact(Combine.Only)] public readonly partial record struct LeafCount(Ref<Typed> Type, int Leaves);

/// <summary>Where the numbers of a field begin. The place after the last field is where all end.</summary>
[Fact(Combine.Only)] public readonly partial record struct FieldStart(Ref<Typed> Struct, int Field, int Leaf);

/// <summary>A statement where it is. The same statement can be in several places.</summary>
[Fact(Combine.Any, Nesting = 64)] public readonly partial record struct StatementAt(Ref<Inside> Place, Ref<StatementAt>? In);

/// <summary>The statement after one that is with it.</summary>
[Fact(Combine.Only)] public readonly partial record struct NextStatement(Ref<StatementAt> Statement, Ref<StatementAt> Next);

/// <summary>The first of the statements that are directly inside another one, by the role that they have there.</summary>
[Fact(Combine.Only)] public readonly partial record struct FirstInside(Ref<StatementAt> Outer, int Role, Ref<StatementAt> First);

[Fact(Combine.Union)] public readonly partial record struct HasInside(Ref<StatementAt> Outer, int Role);

/// <summary>The loop that a statement is in, however deep.</summary>
[Fact(Combine.Only)] public readonly partial record struct LoopAround(Ref<StatementAt> Statement, Ref<StatementAt> Loop);

/// <summary>Two values that are taken together, or the start alone, which has -1 for both.</summary>
[Fact(Combine.Any)] public readonly partial record struct WorkedCase(Ref<WorkedTree> Tree, int One, int Other);

/// <summary>An expression that is computed for a case, or a row function that something in it calls at some time.</summary>
[Fact(Combine.Any, Nesting = 64)] public readonly partial record struct Working(Ref<WorkedCase> Case, Ref<Working>? Caller, int At, Ref<Node>? Call, Ref<Owner> Of);

/// <summary>That something must be computed. Time goes on with each statement.</summary>
[Fact(Combine.Any)] public readonly partial record struct WorkAsked(Ref<Working> In, int Time, Ref<Node> Node);

[Fact(Combine.Only)] public readonly partial record struct Amounts(Ref<Working> In, int Time, Ref<Node> Node, int Leaf, long Is);

/// <summary>What a variable is. For a loop itself: how often it has begun again.</summary>
[Fact(Combine.Only)] public readonly partial record struct HoldsNumber(Ref<Working> In, int Time, Ref<Node> Variable, int Leaf, long Is);

/// <summary>That a statement begins.</summary>
[Fact(Combine.Any)] public readonly partial record struct Begins(Ref<Working> In, int Time, Ref<StatementAt> Statement);

/// <summary>That what comes after a statement begins.</summary>
[Fact(Combine.Any)] public readonly partial record struct Ends(Ref<Working> In, int Time, Ref<StatementAt> Statement);

/// <summary>That a loop goes on or ends.</summary>
[Fact(Combine.Any)] public readonly partial record struct GoesRound(Ref<Working> In, int Time, Ref<StatementAt> Loop);

/// <summary>That time goes on, and which variables may be something else then.</summary>
[Fact(Combine.Any)] public readonly partial record struct TimeGoesOn(Ref<Working> In, int Time, Ref<Node> Changes, Ref<Node>? Also);

/// <summary>That a loop is about to begin a turn, if it has one more.</summary>
[Fact(Combine.Any)] public readonly partial record struct LoopTurn(Ref<Working> In, int Time, Ref<StatementAt> Loop, long Turn);

[Fact(Combine.Only)] public readonly partial record struct GivesBack(Ref<Working> In, int Leaf, long Is);

/// <summary>That the first numbers of two values are the same: 1, or that one of them is not: 0.</summary>
[Fact(Combine.Only)] public readonly partial record struct SameSoFar(Ref<Working> In, int Time, Ref<Node> Node, int Leaves, int Are);

/// <summary>How many numbers of the result of a case are those of a value.</summary>
[Fact(Combine.Sum)] public readonly partial record struct MatchesValue(Ref<WorkedCase> Case, int Number, int Leaves);

/// <summary>Which value the result of a case is.</summary>
[Fact(Combine.Min)] public readonly partial record struct ComesTo(Ref<WorkedCase> Case, int Number);

[Stage(
    Reads = [
        typeof(Declared), typeof(Typed), typeof(Field), typeof(Name), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(WorkedTree), typeof(StateValue), typeof(ValuesGiven), typeof(ConstantNumber), typeof(LoopNumbers), typeof(AskedCase), typeof(GivenValue), typeof(IsValueGiven)],
    Rules = [typeof(CountingLeaves), typeof(FindingStatements), typeof(LookingAround), typeof(WorkingThrough)])]
public static class WorkingOut
{
    [Rule] static Facts<IsConstant> Numbers(Table<ConstantNumber> all) => from one in all select new IsConstant(one.Node, one.Is);

    [Rule] static Facts<LoopsAs> Loops(Table<LoopNumbers> all) => from one in all.Rows select new LoopsAs(one.Loop, one);

    // What children are together is only worked out where a state has few values, so that all pairs can be.
    [Rule]
    static Facts<WorkedCase> Starts(Table<WorkedTree> trees) =>
        from tree in trees.Rows where tree.States <= Tree.Few && tree.ValuesGiven == tree.States * tree.Leaves select new WorkedCase(tree, -1, -1);

    [Rule] static Facts<WorkedCase> Given(Table<AskedCase> all) => from one in all.Rows select new WorkedCase(one.Tree, one.Number, -2);

    [Rule]
    static Facts<Gave> Answers(Table<Amounts> all) =>
        from one in all where one.In.Caller is null && one.Time == 0 && one.In.Case.Other == -2 && one.Node == (one.In.Case.Tree.Of ?? one.In.Of.Root) select new Gave(one.In.Case, one.Leaf, one.Is);

    [Rule]
    static Facts<WorkedCase> Pairs(Table<StateValue> values, Table<StateValue> others) =>
        from one in values where one.Leaf == 0 join other in others on one.Of equals other.Of where other.Leaf == 0 select new WorkedCase(one.Of, one.Number, other.Number);

    [Rule]
    static Facts<MatchesValue> Matches(Table<Amounts> all, Table<StateValue> values) =>
        from one in all
        where one.In.Caller is null && one.Time == 0 && one.Node == one.In.Of.Root
        join value in values on new { Of = one.In.Case.Tree, one.Leaf, one.Is } equals new { value.Of, value.Leaf, value.Is }
        select new MatchesValue(one.In.Case, value.Number, 1);

    [Rule]
    static Facts<NextStatement> Next(Table<StatementAt> all, Table<StatementAt> others) =>
        from one in all.Rows
        join next in others.Rows on new { one.In, one.Place.Of, one.Place.Role, Place = one.Place.Place + 1 } equals new { next.In, next.Place.Of, next.Place.Role, next.Place.Place }
        select new NextStatement(one, next);

    [Rule] static Facts<FirstInside> First(Table<StatementAt> all) => from one in all.Rows where one.Place.Place == 0 from outer in one.In select new FirstInside(outer, one.Place.Role, one);

    [Rule] static Facts<HasInside> Any(Table<FirstInside> all) => from one in all select new HasInside(one.Outer, one.Role);

    [Rule] static Facts<ComesTo> Results(Table<MatchesValue> all) => from one in all where one.Leaves == one.Case.Tree.Leaves select new ComesTo(one.Case, one.Number);
}

[Repeat(BoundedBy = "how deep structs are inside each other, and how many fields they have")]
static class CountingLeaves
{
    [Rule]
    static Facts<LeafCount> Numbers(Table<Typed> types) =>
        from type in types.Rows where type.Form == TypeForm.Primitive || (type.Form == TypeForm.Named && type.Fields.Count == 0) select new LeafCount(type, 1);

    [Rule] static Facts<FieldStart> First(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Named && type.Fields.Count > 0 select new FieldStart(type, 0, 0);

    [Rule] static Facts<FieldStart> Next(Table<FieldStart> all) => from one in all from field in one.Struct.Fields.At(one.Field) from leaves in field.Type.LeafCount select new FieldStart(one.Struct, one.Field + 1, one.Leaf + leaves);

    [Rule] static Facts<LeafCount> Structs(Table<FieldStart> all) => from one in all where one.Field == one.Struct.Fields.Count select new LeafCount(one.Struct, one.Leaf);
}

[Repeat(BoundedBy = "how deep statements are inside each other")]
static class FindingStatements
{
    internal static bool IsStatement(NodeKind kind) => kind is >= NodeKind.Assign and <= NodeKind.Return;

    [Rule] static Facts<StatementAt> Outer(Table<Inside> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Function && IsStatement(part.Part.Kind) select new StatementAt(part, null);

    [Rule]
    static Facts<StatementAt> Inner(Table<StatementAt> all, Table<Inside> parts) =>
        from one in all.Rows join part in parts.Rows on one.Place.Part equals part.Of where IsStatement(part.Part.Kind) select new StatementAt(part, one);
}

[Repeat(BoundedBy = "how deep statements are inside each other")]
static class LookingAround
{
    [Rule] static Facts<LoopAround> Directly(Table<StatementAt> all) => from one in all.Rows from outer in one.In where outer.Place.Part.Kind == NodeKind.Loop select new LoopAround(one, outer);

    [Rule] static Facts<LoopAround> Further(Table<StatementAt> all) => from one in all.Rows from outer in one.In where outer.Place.Part.Kind != NodeKind.Loop from loop in outer.LoopAround select new LoopAround(one, loop);
}

[Repeat(BoundedBy = "how many statements row functions run, which the constant limits of their loops bound")]
static class WorkingThrough
{
    // The roles of what is inside statements.
    const int ThenRole = 1, ElseRole = 2, BodyRole = 1;

    // The stated number of steps, of turns of a loop and of numbers in a value, which nothing that is worked out reaches.
    const int MostTime = 1 << 30, MostLeaves = 1 << 20;
    const long MostTurns = 1L << 40;

    [Rule] static Facts<Working> Cases(Table<WorkedCase> cases) => from one in cases.Rows select new Working(one, null, 0, null, one.One < 0 ? one.Tree.Start : one.Tree.Combined);

    [Rule] static Facts<WorkAsked> AskResult(Table<Working> all) => from one in all.Rows where one.Caller is null select new WorkAsked(one, 0, one.Case.Tree.Of ?? one.Of.Root);

    // What is given of a case: a variable holds it, and anything else is what it is.
    [Rule]
    static Facts<HoldsNumber> GivenVariables(Table<Working> all, Table<GivenValue> values) =>
        from one in all.Rows
        where one.Caller is null && one.Case.Other == -2
        join value in values on new { one.Case.Tree, Case = one.Case.One } equals new { value.Tree, value.Case }
        where value.Node.Kind == NodeKind.Local
        select new HoldsNumber(one, 0, value.Node, value.Leaf, value.Is);

    [Rule]
    static Facts<Amounts> GivenParts(Table<WorkAsked> all, Table<GivenValue> values) =>
        from one in all
        where one.In.Caller is null && one.In.Case.Other == -2 && one.Node.Kind != NodeKind.Local
        join value in values on new { one.In.Case.Tree, Case = one.In.Case.One, one.Node } equals new { value.Tree, value.Case, value.Node }
        select new Amounts(one.In, one.Time, one.Node, value.Leaf, value.Is);

    /// <summary>Which of the two values of a case a variable is, or -1.</summary>
    static int ValueFor(Ref<WorkedCase> of, Ref<Node> variable) => variable.Kind != NodeKind.Local ? -1 : variable.Operator == of.Tree.SoFar ? of.One : variable.Operator == of.Tree.Child ? of.Other : -1;

    [Rule]
    static Facts<HoldsNumber> States(Table<Working> all, Table<Node> nodes, Table<StateValue> values) =>
        from one in all.Rows
        where one.Caller is null
        join variable in nodes.Rows on one.Of equals variable.Owner
        join value in values on new { Of = one.Case.Tree, Number = ValueFor(one.Case, variable) } equals new { value.Of, value.Number }
        select new HoldsNumber(one, 0, variable, value.Leaf, value.Is);

    // Expressions.

    [Rule] static Facts<Amounts> Constants(Table<WorkAsked> all) => from one in all from number in one.Node.IsConstant select new Amounts(one.In, one.Time, one.Node, 0, number);

    [Rule]
    static Facts<Amounts> Variables(Table<WorkAsked> all, Table<HoldsNumber> held) =>
        from one in all
        where one.Node.Kind == NodeKind.Local
        join variable in held on new { one.In, one.Time, Variable = one.Node } equals new { variable.In, variable.Time, variable.Variable }
        select new Amounts(one.In, one.Time, one.Node, variable.Leaf, variable.Is);

    /// <summary>Whether all parts of an expression are computed. Of a choice that is only one side, and arguments are too.</summary>
    static bool NeedsAll(NodeKind kind) => kind is NodeKind.Make or NodeKind.FieldOf or NodeKind.Unary or NodeKind.Convert or NodeKind.Binary or NodeKind.SafeDivide or NodeKind.Call;

    [Rule]
    static Facts<WorkAsked> AskParts(Table<WorkAsked> all, Table<Inside> parts) =>
        from one in all where NeedsAll(one.Node.Kind) join part in parts.Rows on one.Node equals part.Of select new WorkAsked(one.In, one.Time, part.Part);

    [Rule]
    static Facts<Amounts> Structs(Table<WorkAsked> all, Table<Inside> parts, Table<Amounts> known, Table<FieldStart> starts) =>
        from one in all
        where one.Node.Kind == NodeKind.Make && !one.Node.IsValueGiven
        from type in one.Node.Type
        join part in parts.Rows on one.Node equals part.Of
        join start in starts on new { Struct = type, Field = part.Place } equals new { start.Struct, start.Field }
        join value in known on new { one.In, one.Time, Node = part.Part } equals new { value.In, value.Time, value.Node }
        let leaf = start.Leaf + value.Leaf
        where leaf >= 0 && leaf < MostLeaves
        select new Amounts(one.In, one.Time, one.Node, leaf, value.Is);

    [Rule]
    static Facts<Amounts> OfFields(Table<WorkAsked> all, Table<Amounts> known, Table<FieldStart> starts) =>
        from one in all
        where one.Node.Kind == NodeKind.FieldOf && !one.Node.IsValueGiven
        from of in one.Node.First
        from type in of.Type
        from field in type.Fields.Rows
        where field.Name == one.Node.Name
        from leaves in field.Type.LeafCount
        join start in starts on new { Struct = type, Field = type.Fields.IndexOf(field) ?? -1 } equals new { start.Struct, start.Field }
        join value in known on new { one.In, one.Time, Node = of } equals new { value.In, value.Time, value.Node }
        where value.Leaf >= start.Leaf && value.Leaf < start.Leaf + leaves
        select new Amounts(one.In, one.Time, one.Node, value.Leaf - start.Leaf, value.Is);

    [Rule] static Facts<WorkAsked> AskCondition(Table<WorkAsked> all) => from one in all where one.Node.Kind == NodeKind.Choose from condition in one.Node.First select new WorkAsked(one.In, one.Time, condition);

    [Rule]
    static Facts<WorkAsked> AskSide(Table<WorkAsked> all, Table<Amounts> known) =>
        from one in all
        where one.Node.Kind == NodeKind.Choose
        from condition in one.Node.First
        join value in known on new { one.In, one.Time, Node = condition } equals new { value.In, value.Time, value.Node }
        from side in value.Is != 0 ? one.Node.Second : one.Node.Third
        select new WorkAsked(one.In, one.Time, side);

    [Rule]
    static Facts<Amounts> Choices(Table<WorkAsked> all, Table<Amounts> known, Table<Amounts> sides) =>
        from one in all
        where one.Node.Kind == NodeKind.Choose && !one.Node.IsValueGiven
        from condition in one.Node.First
        join value in known on new { one.In, one.Time, Node = condition } equals new { value.In, value.Time, value.Node }
        from side in value.Is != 0 ? one.Node.Second : one.Node.Third
        join given in sides on new { one.In, one.Time, Node = side } equals new { given.In, given.Time, given.Node }
        select new Amounts(one.In, one.Time, one.Node, given.Leaf, given.Is);

    static bool IsBool(Ref<Typed>? type) => type is { } known && known.Form == TypeForm.Primitive && known.Primitive == Primitive.Bool;

    /// <summary>Whether 64 bits with a sign hold every value.</summary>
    static bool IsWhole(Ref<Typed>? type) =>
        type is { } known && ((known.Form == TypeForm.Named && known.Fields.Count == 0) || (known.Form == TypeForm.Primitive && known.Primitive is not (Primitive.Bool or Primitive.U64 or Primitive.F32 or Primitive.F64)));

    static long Fit(long value, Ref<Typed>? type) => type is not { } known || known.Form != TypeForm.Primitive ? value : known.Primitive switch
    {
        Primitive.I8 => (sbyte)value,
        Primitive.U8 => (byte)value,
        Primitive.I16 => (short)value,
        Primitive.U16 => (ushort)value,
        Primitive.I32 => (int)value,
        Primitive.U32 => (uint)value,
        _ => value,
    };

    /// <summary>Whether something with one part can be computed from it.</summary>
    static bool CanComputeOne(Ref<Node> node, Ref<Typed>? part) =>
        node.Kind == NodeKind.Convert ? IsWhole(node.Type) && IsWhole(part)
        : node.Kind == NodeKind.Unary && ((UnaryKind)node.Operator == UnaryKind.Not ? IsBool(part) : (UnaryKind)node.Operator is UnaryKind.Negate or UnaryKind.Complement && IsWhole(part));

    static long ComputeOne(Ref<Node> node, long value) =>
        node.Kind == NodeKind.Convert ? Fit(value, node.Type) : (UnaryKind)node.Operator switch { UnaryKind.Not => 1 - value, UnaryKind.Negate => Fit(-value, node.Type), _ => Fit(~value, node.Type) };

    [Rule]
    static Facts<Amounts> Unaries(Table<WorkAsked> all, Table<Amounts> known) =>
        from one in all
        from part in one.Node.First
        where CanComputeOne(one.Node, part.Type) && !one.Node.IsValueGiven
        join value in known on new { one.In, one.Time, Node = part } equals new { value.In, value.Time, value.Node }
        select new Amounts(one.In, one.Time, one.Node, 0, ComputeOne(one.Node, value.Is));

    [Rule]
    static Facts<Amounts> Divisions(Table<WorkAsked> all, Table<Amounts> values, Table<Amounts> divisors, Table<Amounts> others) =>
        from one in all
        where one.Node.Kind == NodeKind.SafeDivide && IsWhole(one.Node.Type) && !one.Node.IsValueGiven
        from first in one.Node.First
        from second in one.Node.Second
        from third in one.Node.Third
        join value in values on new { one.In, one.Time, Node = first } equals new { value.In, value.Time, value.Node }
        join divisor in divisors on new { one.In, one.Time, Node = second } equals new { divisor.In, divisor.Time, divisor.Node }
        join ifZero in others on new { one.In, one.Time, Node = third } equals new { ifZero.In, ifZero.Time, ifZero.Node }
        select new Amounts(one.In, one.Time, one.Node, 0, Fit(one.Node.Operator == 1 ? Arithmetic.Remainder(value.Is, divisor.Is, ifZero.Is) : Arithmetic.Divide(value.Is, divisor.Is, ifZero.Is), one.Node.Type));

    static bool IsComparison(BinaryKind kind) => kind is BinaryKind.Equal or BinaryKind.NotEqual;

    static bool IsBitwise(BinaryKind kind) => kind is BinaryKind.And or BinaryKind.Or or BinaryKind.Xor;

    static bool IsShift(BinaryKind kind) => kind is BinaryKind.ShiftLeft or BinaryKind.ShiftRight or BinaryKind.ShiftRightUnsigned;

    static bool CanCompute(BinaryKind kind) =>
        IsBitwise(kind) || IsShift(kind) || kind is BinaryKind.Add or BinaryKind.Subtract or BinaryKind.Multiply or BinaryKind.Divide or BinaryKind.Remainder or BinaryKind.Min or BinaryKind.Max or BinaryKind.Less or BinaryKind.LessOrEqual or BinaryKind.Greater or BinaryKind.GreaterOrEqual;

    /// <summary>A number as 32 or 64 bits without a sign.</summary>
    static ulong BitsOf(long value, bool isLong) => isLong ? (ulong)value : (uint)value;

    static long Compute(BinaryKind kind, long a, long b, bool isLong) => kind switch
    {
        BinaryKind.Divide => Arithmetic.Divide(a, b, 0),
        BinaryKind.Remainder => Arithmetic.Remainder(a, b, 0),
        BinaryKind.ShiftLeft => a << (int)(b & (isLong ? 63 : 31)),
        BinaryKind.ShiftRight => a >> (int)(b & (isLong ? 63 : 31)),
        BinaryKind.ShiftRightUnsigned => (long)(BitsOf(a, isLong) >> (int)(b & (isLong ? 63 : 31))),
        BinaryKind.Add => a + b,
        BinaryKind.Subtract => a - b,
        BinaryKind.Multiply => a * b,
        BinaryKind.And => a & b,
        BinaryKind.Or => a | b,
        BinaryKind.Xor => a ^ b,
        BinaryKind.Min => Math.Min(a, b),
        BinaryKind.Max => Math.Max(a, b),
        BinaryKind.Less => a < b ? 1 : 0,
        BinaryKind.LessOrEqual => a <= b ? 1 : 0,
        BinaryKind.Greater => a > b ? 1 : 0,
        _ => a >= b ? 1 : 0,
    };

    [Rule]
    static Facts<Amounts> Binaries(Table<WorkAsked> all, Table<Amounts> known, Table<Amounts> others) =>
        from one in all
        where one.Node.Kind == NodeKind.Binary && CanCompute((BinaryKind)one.Node.Operator) && !one.Node.IsValueGiven
        from first in one.Node.First
        from second in one.Node.Second
        where (IsWhole(first.Type) && IsWhole(second.Type)) || (IsBool(first.Type) && IsBool(second.Type) && IsBitwise((BinaryKind)one.Node.Operator))
        join a in known on new { one.In, one.Time, Node = first } equals new { a.In, a.Time, a.Node }
        join b in others on new { one.In, one.Time, Node = second } equals new { b.In, b.Time, b.Node }
        select new Amounts(one.In, one.Time, one.Node, 0, Fit(Compute((BinaryKind)one.Node.Operator, a.Is, b.Is, one.Node.Type is { } type && type.Primitive == Primitive.I64), one.Node.Type));

    [Rule]
    static Facts<SameSoFar> Nothing(Table<WorkAsked> all) => from one in all where one.Node.Kind == NodeKind.Binary && IsComparison((BinaryKind)one.Node.Operator) select new SameSoFar(one.In, one.Time, one.Node, 0, 1);

    [Rule]
    static Facts<SameSoFar> Compared(Table<SameSoFar> all, Table<Amounts> known, Table<Amounts> others) =>
        from one in all
        from first in one.Node.First
        from second in one.Node.Second
        join a in known on new { one.In, one.Time, Node = first, Leaf = one.Leaves } equals new { a.In, a.Time, a.Node, a.Leaf }
        join b in others on new { one.In, one.Time, Node = second, Leaf = one.Leaves } equals new { b.In, b.Time, b.Node, b.Leaf }
        where one.Leaves < MostLeaves
        select new SameSoFar(one.In, one.Time, one.Node, one.Leaves + 1, a.Is == b.Is ? one.Are : 0);

    [Rule]
    static Facts<Amounts> Comparisons(Table<SameSoFar> all) =>
        from one in all
        from first in one.Node.First
        from type in first.Type
        where type.LeafCount == one.Leaves && !one.Node.IsValueGiven
        select new Amounts(one.In, one.Time, one.Node, 0, (BinaryKind)one.Node.Operator == BinaryKind.Equal ? one.Are : 1 - one.Are);

    // Calls.

    [Rule]
    static Facts<Working> Calls(Table<WorkAsked> all, Table<Owner> owners) =>
        from one in all
        where one.Node.Kind == NodeKind.Call && !one.Node.IsValueGiven
        join function in owners.Rows on new { one.Node.Name, one.Node.Owner.In, Kind = OwnerKind.Function } equals new { function.Name, function.In, function.Kind }
        select new Working(one.In.Case, one.In, one.Time, one.Node, function);

    [Rule]
    static Facts<HoldsNumber> Parameters(Table<Working> all, Table<Inside> arguments, Table<Inside> parameters, Table<Amounts> known) =>
        from one in all.Rows
        from caller in one.Caller
        from call in one.Call
        join argument in arguments.Rows on call equals argument.Of
        join parameter in parameters.Rows on new { Of = one.Of.Root, argument.Place, Kind = NodeKind.Local } equals new { parameter.Of, parameter.Place, parameter.Part.Kind }
        join value in known on new { In = caller, Time = one.At, Node = argument.Part } equals new { value.In, value.Time, value.Node }
        select new HoldsNumber(one, 0, parameter.Part, value.Leaf, value.Is);

    [Rule] static Facts<Amounts> Returned(Table<GivesBack> all) => from one in all from caller in one.In.Caller from call in one.In.Call select new Amounts(caller, one.In.At, call, one.Leaf, one.Is);

    // Statements.

    [Rule]
    static Facts<Begins> FirstOfAll(Table<Working> all, Table<StatementAt> statements) =>
        from one in all.Rows
        where one.Caller is not null
        join first in statements.Rows on new { Of = one.Of.Root, Place = 0, In = (Ref<StatementAt>?)null } equals new { first.Place.Of, first.Place.Place, first.In }
        select new Begins(one, 0, first);

    [Rule] static Facts<Begins> Following(Table<Ends> all) => from one in all from next in one.Statement.NextStatement select new Begins(one.In, one.Time, next);

    [Rule]
    static Facts<Ends> OfChoice(Table<Ends> all) =>
        from one in all where one.Statement.NextStatement is null from outer in one.Statement.In where outer.Place.Part.Kind == NodeKind.If select new Ends(one.In, one.Time, outer);

    [Rule]
    static Facts<GoesRound> OfLoop(Table<Ends> all) =>
        from one in all where one.Statement.NextStatement is null from outer in one.Statement.In where outer.Place.Part.Kind == NodeKind.Loop select new GoesRound(one.In, one.Time, outer);

    static NodeKind KindOf(Ref<StatementAt> statement) => statement.Place.Part.Kind;

    // The variables of the next time. Those that nothing changes are what they were.
    [Rule]
    static Facts<HoldsNumber> Same(Table<TimeGoesOn> all, Table<HoldsNumber> held) =>
        from one in all
        join variable in held on new { one.In, one.Time } equals new { variable.In, variable.Time }
        where variable.Variable != one.Changes && (Ref<Node>?)variable.Variable != one.Also && one.Time < MostTime
        select new HoldsNumber(one.In, one.Time + 1, variable.Variable, variable.Leaf, variable.Is);

    [Rule] static Facts<WorkAsked> AskAssigned(Table<Begins> all) => from one in all where KindOf(one.Statement) == NodeKind.Assign from value in one.Statement.Place.Part.Second select new WorkAsked(one.In, one.Time, value);

    [Rule] static Facts<TimeGoesOn> Assigns(Table<Begins> all) => from one in all where KindOf(one.Statement) == NodeKind.Assign from variable in one.Statement.Place.Part.First select new TimeGoesOn(one.In, one.Time, variable, null);

    [Rule] static Facts<Ends> Assigned(Table<Begins> all) => from one in all where KindOf(one.Statement) == NodeKind.Assign && one.Time < MostTime select new Ends(one.In, one.Time + 1, one.Statement);

    [Rule]
    static Facts<HoldsNumber> NewValue(Table<Begins> all, Table<Amounts> known) =>
        from one in all
        where KindOf(one.Statement) == NodeKind.Assign && one.Time < MostTime
        from variable in one.Statement.Place.Part.First
        from given in one.Statement.Place.Part.Second
        join value in known on new { one.In, one.Time, Node = given } equals new { value.In, value.Time, value.Node }
        select new HoldsNumber(one.In, one.Time + 1, variable, value.Leaf, value.Is);

    [Rule] static Facts<WorkAsked> AskQuestion(Table<Begins> all) => from one in all where KindOf(one.Statement) is NodeKind.If or NodeKind.Return from asked in one.Statement.Place.Part.First select new WorkAsked(one.In, one.Time, asked);

    [Rule]
    static Facts<Begins> GoesInto(Table<Begins> all, Table<Amounts> known, Table<FirstInside> firsts) =>
        from one in all
        where KindOf(one.Statement) == NodeKind.If
        from condition in one.Statement.Place.Part.First
        join value in known on new { one.In, one.Time, Node = condition } equals new { value.In, value.Time, value.Node }
        join first in firsts on new { Outer = one.Statement, Role = value.Is != 0 ? ThenRole : ElseRole } equals new { first.Outer, first.Role }
        select new Begins(one.In, one.Time, first.First);

    [Rule]
    static Facts<Ends> GoesPast(Table<Begins> all, Table<Amounts> known) =>
        from one in all
        where KindOf(one.Statement) == NodeKind.If
        from condition in one.Statement.Place.Part.First
        join value in known on new { one.In, one.Time, Node = condition } equals new { value.In, value.Time, value.Node }
        where !one.Statement.HasInside.Contains(value.Is != 0 ? ThenRole : ElseRole)
        select new Ends(one.In, one.Time, one.Statement);

    [Rule]
    static Facts<GivesBack> Returns(Table<Begins> all, Table<Amounts> known) =>
        from one in all
        where KindOf(one.Statement) == NodeKind.Return
        from given in one.Statement.Place.Part.First
        join value in known on new { one.In, one.Time, Node = given } equals new { value.In, value.Time, value.Node }
        select new GivesBack(one.In, value.Leaf, value.Is);

    // Loops. How often one has begun again is kept like a variable, under the loop itself.

    [Rule] static Facts<LoopTurn> Enters(Table<Begins> all) => from one in all where KindOf(one.Statement) == NodeKind.Loop select new LoopTurn(one.In, one.Time, one.Statement, 0);

    [Rule]
    static Facts<LoopTurn> Again(Table<GoesRound> all, Table<HoldsNumber> held) =>
        from one in all join turn in held on new { one.In, one.Time, Variable = one.Loop.Place.Part } equals new { turn.In, turn.Time, turn.Variable } where turn.Is >= 0 && turn.Is < MostTurns select new LoopTurn(one.In, one.Time, one.Loop, turn.Is + 1);

    static bool GoesAgain(Ref<StatementAt> loop, long turn) => loop.Place.Part.LoopsAs is { } numbers && turn < numbers.Count && loop.HasInside.Contains(BodyRole);

    [Rule] static Facts<Ends> Leaves(Table<LoopTurn> all) => from one in all where !GoesAgain(one.Loop, one.Turn) select new Ends(one.In, one.Time, one.Loop);

    [Rule] static Facts<TimeGoesOn> Turns(Table<LoopTurn> all) => from one in all where GoesAgain(one.Loop, one.Turn) from variable in one.Loop.Place.Part.First select new TimeGoesOn(one.In, one.Time, variable, one.Loop.Place.Part);

    [Rule] static Facts<HoldsNumber> CountsTurn(Table<LoopTurn> all) => from one in all where GoesAgain(one.Loop, one.Turn) && one.Time < MostTime select new HoldsNumber(one.In, one.Time + 1, one.Loop.Place.Part, 0, one.Turn);

    [Rule]
    static Facts<HoldsNumber> SetsVariable(Table<LoopTurn> all) =>
        from one in all
        where GoesAgain(one.Loop, one.Turn) && one.Time < MostTime
        from variable in one.Loop.Place.Part.First
        from numbers in one.Loop.Place.Part.LoopsAs
        select new HoldsNumber(one.In, one.Time + 1, variable, 0, numbers.Start + one.Turn * numbers.Step);

    [Rule]
    static Facts<Begins> Body(Table<LoopTurn> all, Table<FirstInside> firsts) =>
        from one in all where GoesAgain(one.Loop, one.Turn) && one.Time < MostTime join first in firsts on new { Outer = one.Loop, Role = BodyRole } equals new { first.Outer, first.Role } select new Begins(one.In, one.Time + 1, first.First);

    [Rule] static Facts<Ends> Breaks(Table<Begins> all) => from one in all where KindOf(one.Statement) == NodeKind.Break from loop in one.Statement.LoopAround select new Ends(one.In, one.Time, loop);

    [Rule] static Facts<GoesRound> Continues(Table<Begins> all) => from one in all where KindOf(one.Statement) == NodeKind.Continue from loop in one.Statement.LoopAround select new GoesRound(one.In, one.Time, loop);
}

/// <summary>How many leaves of values of a tree's state are given. One is left out if no number here can hold it.</summary>
[Fact(Combine.Sum)] public readonly partial record struct ValuesGiven(Ref<WorkedTree> Tree, long Number);

/// <summary>How many of the start and the pairs of states what comes of them is worked out for.</summary>
[Fact(Combine.Sum)] public readonly partial record struct CasesDone(Ref<WorkedTree> Tree, long Number);

/// <summary>That this is so for all of them.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAllKnown(Ref<WorkedTree> Tree);

/// <summary>That some case gives the value of a node, which is not computed then.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsValueGiven(Ref<Node> Node);

[Stage(Reads = [typeof(WorkedTree), typeof(StateValue), typeof(GivenValue), typeof(Node), typeof(Owner), typeof(Together)])]
public static class CountingValues
{
    [Rule] static Facts<IsValueGiven> Given(Table<GivenValue> all) => from one in all.Rows select new IsValueGiven(one.Node);

    [Rule] static Facts<ValuesGiven> Values(Table<StateValue> all) => from one in all.Rows select new ValuesGiven(one.Of, 1);
}

[Stage(Reads = [typeof(WorkedTree), typeof(ComesTo), typeof(WorkedCase), typeof(Owner), typeof(Together)])]
public static class CountingCases
{
    [Rule] static Facts<CasesDone> Done(Table<ComesTo> all) => from one in all.Rows select new CasesDone(one.Case.Tree, 1);
}

[Stage(Reads = [typeof(WorkedTree), typeof(CasesDone), typeof(Owner), typeof(Together)])]
public static class CountingAll
{
    [Rule] static Facts<IsAllKnown> All(Table<CasesDone> all) => from one in all.Rows where one.Number == (long)one.Tree.States * one.Tree.States + 1 select new IsAllKnown(one.Tree);
}

/// <summary>Finds what the states of children are together.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(WorkedTree), typeof(StateValue), typeof(ConstantNumber), typeof(LoopNumbers),
        typeof(AskedCase), typeof(GivenValue), typeof(byte)],
    Stages = [typeof(CountingValues), typeof(WorkingOut), typeof(CountingCases), typeof(CountingAll)],
    Outputs = [typeof(ComesTo), typeof(WorkedCase), typeof(IsAllKnown), typeof(Gave)])]
public static partial class StateWorking;
