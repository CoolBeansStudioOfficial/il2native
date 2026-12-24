using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

/// <summary>That something cannot be part of a rule.</summary>
/// <param name="Word">A name that the message says, if it is not one of the operation itself.</param>
[Fact(Combine.Min)] public readonly partial record struct Refusal(Ref<Operation> At, Reason Reason, Ref<Name> Word);

/// <summary>The first refusal of a rule or a row function: when a walk through it came there, and why.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstRefusal(Ref<Body> Body, long When);

/// <summary>What is reported.</summary>
/// <param name="Problem">The number of the problem that it is one of.</param>
[Fact(Combine.Any)] public readonly partial record struct Refused(Ref<Operation> At, Reason Reason, Ref<Name> Word, int Problem);

/// <summary>A part of a message. Only one that lists columns has several.</summary>
[Fact(Combine.Any)] public readonly partial record struct MessagePart(Ref<Operation> At, Reason Reason, Ref<Name> Word, int Part, Ref<RangeColumn>? Column);

/// <summary>What the state of a tree can come from.</summary>
/// <param name="At">What to point at.</param>
[Fact(Combine.Any)] public readonly partial record struct CanBe(Ref<Operation> Tree, Ref<Operation> At, Ref<Made> Made);

/// <summary>How a loop goes.</summary>
public readonly record struct Course(long Start, long Step, int Times);

[Fact(Combine.Only)] public readonly partial record struct CourseOf(Ref<Operation> Loop, Course Course);

/// <summary>How many values the state of a tree has.</summary>
[Fact(Combine.Only)] public readonly partial record struct StatesIn(Ref<Operation> Tree, long Count);

/// <summary>Finds everything that cannot be part of a rule, and says why.</summary>
[Stage(
    Reads = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Rules.Declared), typeof(Words), typeof(Body), typeof(Variable), typeof(Referent), typeof(RangeColumn), typeof(Operation), typeof(byte), typeof(IsChanged),
        typeof(CallGroup), typeof(Sequences), typeof(FirstRange), typeof(HasFloat), typeof(NumbersOf), typeof(StatesOf), typeof(MadeOf), typeof(Made), typeof(Holds), typeof(Value), typeof(Bound),
        typeof(Subject), typeof(Kept), typeof(RowOf), typeof(KeyPart), typeof(StateType), typeof(TreeOver)],
    Rules = [typeof(Stateful)])]
public static class Refusing
{
    static bool IsRead(Ref<Operation> op) => Reasons.AtOnce(op) == Reason.None;

    [Rule] static Facts<Refusal> AtOnce(Table<Operation> all) => from op in all.Rows let why = Reasons.AtOnce(op) where why != Reason.None select new Refusal(op, why, op.In.Name);

    [Rule] static Facts<Refusal> Whole(Table<Body> bodies) => from body in bodies.Rows let why = Reasons.OfRule(body) where why != Reason.None select new Refusal(body.Root, why, body.Name);

    [Rule]
    static Facts<Refusal> NoBytes(Table<Body> bodies) =>
        from body in bodies.Rows
        where body.Kind == BodyKind.Rule && body.Returns == Shape.Bytes
        from result in body.Root.A
        where !Making.IsWriting(Making.MemberOf(result))
        select new Refusal(result, Reason.NotWriteBytes, body.Name);

    // What stands for nothing.

    [Rule]
    static Facts<Refusal> Alone(Table<Operation> all) =>
        from op in all.Rows where op.Value is null && !op.IsRows && IsRead(op) let why = Reasons.WhyNothing(op) where why != Reason.None select new Refusal(op, why, op.In.Name);

    [Rule]
    static Facts<Refusal> OfPart(Table<Operation> all) =>
        from op in all.Rows
        where op.Value is null && IsRead(op)
        from part in op.A from value in part.Value
        where Making.IsSingle(value)
        let why = Reasons.WhyNothingOf(op, value)
        where why != Reason.None
        select new Refusal(op, why, op.In.Name);

    [Rule]
    static Facts<Refusal> OnPart(Table<Operation> all) =>
        from op in all.Rows
        where op.Value is null && IsRead(op)
        from part in op.On from value in part.Value
        let why = Reasons.WhyNothingOn(op, value)
        where why != Reason.None
        select new Refusal(op, why, op.In.Name);

    // Only a row has columns, and one that may be missing is none.
    [Rule]
    static Facts<Refusal> NoRow(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Property && Reasons.AsksRow(Making.MemberOf(op))
        from whose in op.On from value in whose.Value
        where Making.IsSingle(value) && !Making.IsRowOf(value)
        select new Refusal(whose, Reason.MayBeMissing, op.In.Name);

    [Rule]
    static Facts<Refusal> Binaries(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Binary && op.Value is null && op.Shape != Shape.Write
        from a in op.A from b in op.B from left in a.Value from right in b.Value
        where Making.IsSingle(left) && Making.IsSingle(right)
        let why = Making.WhyNotComputed(op, left, right)
        select new Refusal(op, why == Reason.None ? Reason.Type : why, op.In.Name);

    [Rule]
    static Facts<Refusal> Choices(Table<Operation> all) =>
        from op in all.Rows
        where op.Form is Form.Conditional or Form.Coalesce && op.Value is null
        from a in op.A from b in op.B
        where a.Value is not null && b.Value is not null && (op.C is not { } last || last.Value is not null)
        select new Refusal(op, Reason.DifferentParts, op.In.Name);

    [Rule]
    static Facts<Refusal> Arms(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Arm && op.Value is null
        from condition in op.A from result in op.C
        where condition.Value is not null && result.Value is not null && (op.Next is not { } next || next.Value is not null)
        from choice in op.Parent
        select new Refusal(choice, op.Next is null ? Reason.NothingMatches : Reason.DifferentParts, op.In.Name);

    [Rule]
    static Facts<Refusal> CallThemselves(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Call from target in op.Target from body in target.Body where body.CallGroup == op.In.CallGroup select new Refusal(op, Reason.CallsItself, op.In.Name);

    // What stands for something else than it must.

    [Rule]
    static Facts<Refusal> SeveralValues(Table<Operation> all) =>
        from op in all.Rows from value in op.Value where !Making.IsSingle(value) from whole in op.Parent where Reasons.MustBeSingle(op, whole) select new Refusal(op, Reason.SeveralValues, op.In.Name);

    static Reason WhyNotFit(Ref<Typed> type, Ref<Typed> wanted) =>
        type == wanted || (wanted.Form == TypeForm.Optional && wanted.Of == type) ? Reason.None : type.Form == TypeForm.Optional && type.Of == wanted ? Reason.MayBeMissing : Reason.WrongType;

    [Rule]
    static Facts<Refusal> Misfits(Table<Holds> all) =>
        from one in all
        from wanted in one.As from type in one.Part.Type
        let why = WhyNotFit(type, wanted)
        where why != Reason.None
        select new Refusal(one.At, why, one.At.In.Name);

    [Rule]
    static Facts<Refusal> Columns(Table<Holds> all) =>
        from one in all
        where one.Of.Kind == NodeKind.Emit && !Making.IsSingle(one.Part)
        from fact in one.Of.Table from column in fact.Columns.At((int)one.Place)
        select new Refusal(one.At, Reason.ColumnOfSeveral, column.Name);

    // Patterns.

    [Rule]
    static Facts<Refusal> Patterns(Table<Subject> subjects) =>
        from one in subjects where one.Pattern.Form is Form.Equal or Form.Compared && !Making.IsSingle(one.Made) select new Refusal(one.Pattern, Reason.PatternOfSeveral, one.Pattern.In.Name);

    [Rule]
    static Facts<Refusal> Items(Table<Operation> all) =>
        from item in all.Rows
        where item.Form == Form.Item
        from whole in item.Parent
        where whole.Kept is not null
        from pattern in item.A
        where pattern.Subject is null
        select new Refusal(item, Reason.CannotUsePattern, item.In.Name);

    // Statements.

    static bool IsOwn(Ref<Variable>? variable) => variable is { } known && known.Bound is { } made && made.Kind == NodeKind.Local;

    [Rule]
    static Facts<Refusal> Goals(Table<Operation> all) =>
        from op in all.Rows where Knowing.IsChange(op.Form) && op.In.Kind == BodyKind.Function from goal in op.A where !IsOwn(goal.Variable) select new Refusal(goal, Reason.ChangesOther, op.In.Name);

    static Reason OfChange(Ref<Operation> op, Ref<Typed> type, Ref<Made> right) => op.HasMethod || op.IsLifted || op.IsChecked ? Reason.Operator : Making.WhyNotOperator(op.Number, type, right);

    [Rule]
    static Facts<Refusal> Changes(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.SetWith
        from goal in op.A from variable in goal.Variable from bound in variable.Bound from type in bound.Type from b in op.B from right in b.Value
        let why = OfChange(op, type, right)
        where why != Reason.None
        select new Refusal(op, why, op.In.Name);

    // Which fact a set is of is known when kernels are written, so no variable takes a second one, and no function hands one on.

    [Rule]
    static Facts<Refusal> ChangedSets(Table<Operation> all) =>
        from op in all.Rows
        where Knowing.IsChange(op.Form)
        from goal in op.A from variable in goal.Variable from bound in variable.Bound from type in bound.Type
        where type.Form == TypeForm.Set
        select new Refusal(op, Reason.ChangesSet, op.In.Name);

    [Rule]
    static Facts<Refusal> ReturnedSets(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Return && op.In.Kind == BodyKind.Function
        from value in op.A from made in value.Value from type in made.Type
        where type.Form == TypeForm.Set
        select new Refusal(op, Reason.ReturnsSet, op.In.Name);

    [Rule]
    static Facts<Refusal> Counts(Table<Operation> all) =>
        from op in all.Rows
        where op.Form == Form.Count
        from goal in op.A from variable in goal.Variable from bound in variable.Bound from type in bound.Type
        where !Making.IsInteger(type)
        select new Refusal(op, Reason.CountsOther, op.In.Name);

    // Queries.

    [Rule]
    static Facts<Refusal> Rows(Table<Operation> all) =>
        from op in all.Rows
        where op.IsRows
        let why = Reasons.OfRows(op)
        where why != Reason.None
        select new Refusal(op, why, op.Variable is { } variable && variable.Table is { } table ? table.Name : op.In.Name);

    [Rule] static Facts<Refusal> Expanded(Table<Operation> all) => from op in all.Rows where op.IsExpanded let why = Reasons.OfExpanded(op) where why != Reason.None select new Refusal(op, why, op.In.Name);

    /// <summary>Whether a set may be unknown without saying which rows are in it.</summary>
    static bool IsUnknowable(Ref<Made> set, Ref<Typed> type) => set.Kind == NodeKind.FactOf && set.Table is { } fact && Reasons.IsLimited(fact) && type.Of is { } member && member.Form != TypeForm.Ref;

    static Reason OfExpansion(Ref<Made> value) =>
        !Making.IsSingle(value) ? Reason.SeveralValues : Making.Expansion(value.Type) == NodeKind.Absent ? Reason.NotExpandable
        : value.Type is { } type && type.Form == TypeForm.Set && IsUnknowable(value, type) ? Reason.UnknownMembers : Reason.None;

    [Rule]
    static Facts<Refusal> Expansions(Table<Operation> all) =>
        from op in all.Rows
        where op.IsExpanded && Reasons.OfExpanded(op) == Reason.None && Making.TreeOf(op) == NodeKind.Absent
        from value in Making.SourceOf(op).Value
        let why = OfExpansion(value)
        where why != Reason.None
        select new Refusal(op, why, op.In.Name);

    [Rule]
    static Facts<Refusal> Sorts(Table<Operation> all) =>
        from op in all.Rows
        where Making.IsSort(Making.MemberOf(op))
        from lambda in op.A from key in lambda.A from value in key.Value from type in value.Type
        where !Making.IsOrdered(type)
        select new Refusal(lambda, Reason.NotOrdered, op.In.Name);

    static bool CanBeKey(Ref<Made> made) => Making.IsSingle(made) && made.Type is { } type && type.Form != TypeForm.Set && !type.HasFloat;

    [Rule]
    static Facts<Refusal> Keys(Table<KeyPart> keys) =>
        from key in keys
        where key.Made.Kind != NodeKind.Parts && !CanBeKey(key.Made)
        from lambda in Making.MemberOf(key.Step) == Member.QueryGroupBy ? key.Step.A : key.IsOther ? key.Step.C : key.Step.B
        select new Refusal(lambda, Reason.NotKey, lambda.In.Name);

    [Rule]
    static Facts<Refusal> Totals(Table<Operation> all) =>
        from op in all.Rows
        where Making.CombiningOf(Making.MemberOf(op)) >= 0 && op.Value is null
        from whose in op.On from rows in whose.Value
        where rows.Kind == NodeKind.Grouped
        from lambda in op.A from body in lambda.A from value in body.Value
        where Making.IsSingle(value)
        select new Refusal(op, Reason.NotTotalled, op.In.Name);

    [Rule]
    static Facts<Refusal> Sequences(Table<TreeOver> trees) =>
        from one in trees
        where Making.MemberOf(one.Step) == Member.TableSolveSequence && one.Table.Sequences > 1
        from column in one.Table.FirstRange
        select new Refusal(one.Step, Reason.SeveralSequences, column.Rows);

    static bool IsSelected(Ref<Made> row, Ref<Rules.Declared> fact) => row.Kind == NodeKind.Parts ? row.Table == fact : Making.IsRowOf(row);

    [Rule]
    static Facts<Refusal> Results(Table<Body> bodies) =>
        from body in bodies.Rows
        where body.Kind == BodyKind.Rule && body.Returns == Shape.Facts
        from fact in body.Fact from result in body.Root.A from row in result.RowOf
        where !IsSelected(row, fact)
        select new Refusal(result, Reason.NotSelected, body.Name);

    // Trees.

    [Rule] static Facts<StatesIn> CountStates(Table<StateType> states) => from one in states from count in one.Type.StatesOf select new StatesIn(one.Step, count);

    /// <summary>Where the number of states is reported.</summary>
    static Ref<Operation>? CountedAt(Ref<Operation> tree) => Making.TreeOf(tree) == NodeKind.SolveUp ? tree.B : Stateful.StepOf(tree);

    [Rule]
    static Facts<Refusal> States(Table<StatesIn> states) =>
        from one in states
        where one.Count == 0 || one.Count > Reasons.StateLimit
        from at in CountedAt(one.Tree)
        select new Refusal(at, one.Count == 0 ? Reason.NotState : Reason.TooManyStates, at.In.Name);

    /// <summary>Whether a value of an enum can only be one of those that the enum declares. Every step is solved for exactly those.</summary>
    static bool IsDeclared(Ref<Made> made, Ref<Typed> type) => made.Kind == NodeKind.Const ? type.NumbersOf.Contains(made.Number) : made.Kind is NodeKind.Local or NodeKind.Choose or NodeKind.Call or NodeKind.FieldOf;

    [Rule]
    static Facts<Refusal> Undeclared(Table<CanBe> all) =>
        from one in all
        where Making.IsSingle(one.Made)
        from type in one.Made.Type
        where Making.IsEnum(type)
        from state in one.Tree.StateType
        where state.MadeOf.Contains(type) && !IsDeclared(one.Made, type)
        from name in type.Name
        select new Refusal(one.At, Reason.StateNotDeclared, name);

    // Loops.

    [Rule]
    static Facts<CourseOf> Loops(Table<Operation> all) =>
        from op in all.Rows where op.Form == Form.Loop let times = Reasons.TimesOf(op) where times >= 0 from first in op.A select new CourseOf(op, new Course(first.Number, Reasons.StepOf(op), times));

    // What is said of each rule or function is what is found first on a walk through it. What an operation says by itself comes before
    // anything about its parts.

    static long When(Ref<Refusal> one) => (Reasons.AtOnce(one.At) == one.Reason ? one.At.Enter : (long)one.At.Leave) * 256 + (int)one.Reason;

    [Rule] static Facts<FirstRefusal> First(Table<Refusal> all) => from one in all.Rows select new FirstRefusal(one.At.In, When(one));

    [Rule] static Facts<Refused> Reported(Table<Refusal> all) => from one in all.Rows where one.At.In.FirstRefusal == When(one) select new Refused(one.At, one.Reason, one.Word, Messages.ProblemOf(one.Reason));

    [Rule] static Facts<MessagePart> Beginnings(Table<Refused> all) => from one in all select new MessagePart(one.At, one.Reason, one.Word, 0, null);

    [Rule]
    static Facts<MessagePart> Listed(Table<Refused> all, Table<RangeColumn> columns) =>
        from one in all
        where one.Reason == Reason.SeveralSequences
        from table in one.At.TreeOver
        join column in columns.Rows on table equals column.Of
        select new MessagePart(one.At, one.Reason, one.Word, 1, column);

    [Rule] static Facts<MessagePart> Ends(Table<Refused> all) => from one in all select new MessagePart(one.At, one.Reason, one.Word, 2, null);

    [Rule]
    static Bytes Texts(Table<MessagePart> parts) =>
        (from part in parts.Rows orderby part.At, part.Reason, part.Part, part.Column, part select part).WriteBytes(part => Messages.PartOf(part.At, part.Reason, part.Word, part.Part, part.Column));
}

[Repeat(BoundedBy = "how deep expressions are and how row functions call each other")]
static class Stateful
{
    /// <summary>The lambda that says what one step does.</summary>
    internal static Ref<Operation>? StepOf(Ref<Operation> tree) => Making.TreeOf(tree) switch { NodeKind.SolveSequence => tree.B, NodeKind.SolveDown => tree.C, NodeKind.SolveUp => tree.D, _ => null };

    [Rule] static Facts<CanBe> Starts(Table<Operation> all) => from op in all.Rows from start in Making.StartOf(op) from value in start.Value from at in StepOf(op) select new CanBe(op, at, value);

    [Rule] static Facts<CanBe> Steps(Table<Operation> all) => from op in all.Rows from step in StepOf(op) from body in step.A from value in body.Value select new CanBe(op, step, value);

    [Rule]
    static Facts<CanBe> Combined(Table<Operation> all) =>
        from op in all.Rows where Making.TreeOf(op) == NodeKind.SolveUp from combine in op.C from body in combine.A from value in body.Value select new CanBe(op, combine, value);

    /// <summary>Whether something is so or not so. No value of an enum comes out of it, whatever it was found out from.</summary>
    static bool IsTruth(Ref<Made> made) => made.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool;

    [Rule]
    static Facts<CanBe> Parts(Table<CanBe> all, Table<Holds> holds) =>
        from one in all where !IsTruth(one.Made) join part in holds on one.Made equals part.Of select new CanBe(one.Tree, one.At, part.Part);

    [Rule]
    static Facts<CanBe> InFunctions(Table<CanBe> all) =>
        from one in all where one.Made.Kind == NodeKind.Call && !IsTruth(one.Made) from target in one.Made.By.Target from body in target.Body from whole in body.Root.Value select new CanBe(one.Tree, one.At, whole);
}

/// <summary>Reads rules and row functions: from what the C# compiler understood of them to the parts of a plan, or to why there is none.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Rules.Declared), typeof(EnumNumber), typeof(Words), typeof(Body), typeof(Variable), typeof(Referent), typeof(RangeColumn), typeof(Slot), typeof(Operation),
        typeof(byte)],
    Stages = [typeof(Knowing), typeof(Understanding), typeof(Refusing), typeof(Totalling), typeof(WritingShorter)],
    Outputs = [typeof(Made), typeof(Holds), typeof(CourseOf), typeof(StatesIn), typeof(Refused), typeof(FirstTotal), typeof(WrittenInstead), typeof(IsZeroField),
        typeof(IsAlways)])]
public static partial class RuleReading;
