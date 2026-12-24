using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis.Operations;

namespace Canopy.Compiler.Reading;

/// <summary>
/// A part of a plan that an operation makes: an expression, a statement, a relation or an output. What it is made of is said by
/// <see cref="Holds"/>, so it is there as soon as its own type is known.
/// </summary>
/// <param name="By">The operation.</param>
/// <param name="Slot">Which of the things that it makes. See <see cref="Slots"/>.</param>
/// <param name="Table">The table it names. For <see cref="NodeKind.Parts"/> the one that a new row is for.</param>
/// <param name="Name">The column, field, function or constant it names. A constant without one is what its type begins with.</param>
/// <param name="Number">What else there is to say: the operator, or which one of several it is.</param>
/// <param name="In">For a part of a choice between several values: that choice.</param>
[Fact(Combine.Any, Nesting = 64)] public readonly partial record struct Made(
    Ref<Operation> By, int Slot, NodeKind Kind, Ref<Typed>? Type, Ref<Rules.Declared>? Table, Ref<Name>? Name, long Number, Ref<Made>? In);

/// <summary>That one thing is directly inside another.</summary>
/// <param name="Role">Which of its parts, or which list of them, in the order that its record in <see cref="Plan"/> has.</param>
/// <param name="Place">Where in that list. Only the order means something.</param>
/// <param name="As">The type that is wanted there, if a reference may stand for one that may be missing.</param>
/// <param name="At">What to point at if it does not fit.</param>
[Fact(Combine.Any)] public readonly partial record struct Holds(Ref<Made> Of, int Role, long Place, Ref<Made> Part, Ref<Typed>? As, Ref<Operation> At);

/// <summary>That a part of a thing is what a part of its operation stands for.</summary>
[Fact(Combine.Any)] public readonly partial record struct Takes(Ref<Made> Of, int Role, Ref<Operation> Part);

/// <summary>What an operation stands for.</summary>
[Fact(Combine.Only)] public readonly partial record struct Value(Ref<Operation> Operation, Ref<Made> Made);

/// <summary>The same before anyone asks whether the C# compiler has shown that it is present.</summary>
[Fact(Combine.Only)] public readonly partial record struct Raw(Ref<Operation> Operation, Ref<Made> Made);

/// <summary>What an operation makes besides its value, by its slot.</summary>
[Fact(Combine.Only)] public readonly partial record struct Known(Ref<Operation> Operation, int Slot, Ref<Made> Made);

/// <summary>What a variable of C# stands for.</summary>
[Fact(Combine.Only)] public readonly partial record struct Bound(Ref<Variable> Variable, Ref<Made> Made);

/// <summary>What has a name among several values.</summary>
[Fact(Combine.Any)] public readonly partial record struct MemberOf(Ref<Made> Parts, Ref<Name> Name, int Place, Ref<Made> Made);

/// <summary>What a pattern is asked about.</summary>
[Fact(Combine.Only)] public readonly partial record struct Subject(Ref<Operation> Pattern, Ref<Made> Made);

/// <summary>What is looked at more than once, so that a row function keeps it in a variable. Later assignments must not change it.</summary>
[Fact(Combine.Only)] public readonly partial record struct LooksAt(Ref<Operation> Operation, Ref<Made> Made);

/// <summary>That, or the variable.</summary>
[Fact(Combine.Only)] public readonly partial record struct Kept(Ref<Operation> Operation, Ref<Made> Made);

/// <summary>That an operation is true if both of two are, or if one is.</summary>
[Fact(Combine.Any)] public readonly partial record struct Joined(Ref<Operation> Operation, bool IsAnd, Ref<Made> First, Ref<Made> Second);

/// <summary>That an operation is one of two values.</summary>
[Fact(Combine.Any)] public readonly partial record struct Chosen(Ref<Operation> At, Ref<Made>? In, Ref<Name>? Name, int Place, Ref<Made> Condition, Ref<Made> IfTrue, Ref<Made> IfFalse);

/// <summary>The rows of a query after one of its steps.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowsOf(Ref<Operation> Step, Ref<Made> Relation);

/// <summary>The same before the variables of what the step goes on with.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowsBefore(Ref<Operation> Step, Ref<Made> Relation);

/// <summary>The rows before and after the variable of a part of what a step goes on with.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowsInto(Ref<Operation> Part, Ref<Made> Relation);

[Fact(Combine.Only)] public readonly partial record struct RowsOutOf(Ref<Operation> Part, Ref<Made> Relation);

/// <summary>What the variables of a query stand for after a step.</summary>
[Fact(Combine.Only)] public readonly partial record struct RowOf(Ref<Operation> Step, Ref<Made> Row);

/// <summary>What a second <c>from</c> gives each row.</summary>
[Fact(Combine.Only)] public readonly partial record struct Through(Ref<Operation> Step, Ref<Made> Row);

/// <summary>The last key of the order that rows are in.</summary>
[Fact(Combine.Only)] public readonly partial record struct LastKey(Ref<Operation> Step, Ref<Operation> Key);

/// <summary>That something is in an order that a key is part of.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOrderedBy(Ref<Made> Made, Ref<Operation> Key);

/// <summary>A part of a key that rows are matched or grouped by.</summary>
/// <param name="IsOther">Whether it is the key of the other rows of a join.</param>
/// <param name="Path">Where it is in the key, 1 for all of it.</param>
[Fact(Combine.Only)] public readonly partial record struct KeyPart(Ref<Operation> Step, bool IsOther, long Path, Ref<Made> Made);

/// <summary>What stands for a part of the key in the rows of a group.</summary>
[Fact(Combine.Only)] public readonly partial record struct GroupKey(Ref<Operation> Step, long Path, Ref<Made> Made);

/// <summary>The table whose rows a tree goes over.</summary>
[Fact(Combine.Only)] public readonly partial record struct TreeOver(Ref<Operation> Step, Ref<Rules.Declared> Table);

/// <summary>The type of the state that is carried along.</summary>
[Fact(Combine.Only)] public readonly partial record struct StateType(Ref<Operation> Step, Ref<Typed> Type);

/// <summary>The things that one operation can make.</summary>
static class Slots
{
    /// <summary>What it stands for.</summary>
    internal const int Itself = 0;

    /// <summary>The variable that it declares.</summary>
    internal const int Variable = 1;

    /// <summary>Whether something is present, and the present value.</summary>
    internal const int Has = 2, Present = 3;

    /// <summary>The statement that keeps a value in a variable.</summary>
    internal const int Keeps = 5;

    /// <summary>For a step of a query: its rows, those before variables are added, and what they stand for.</summary>
    internal const int Rows = 8, Base = 9, Row = 10;

    // For a tree. The variable is that of the row whose parent is asked for.
    internal const int TreeRow = 2, Before = 3, After = 4, SoFar = 5, Child = 6, OwnerRow = 5, Range = 6, Byte = 7, StepRow = 11, State = 12, Step = 13;

    /// <summary>For a group: the variables of its key, the parts of the key that have parts, and what its rows stand for.</summary>
    internal const int Key = 14, KeyParts = 15, Group = 16;

    /// <summary>A part of a choice.</summary>
    internal const int Choice = 17;

    /// <summary>For a rule: what it makes of its rows, a column of that, and the order that they are in at the end.</summary>
    internal const int Output = 2, FinalOrder = 7, Column = 14;
}

/// <summary>What operations make, as far as it follows from them alone.</summary>
static class Making
{
    internal static bool IsNumber(Ref<Typed> type) => (type.Form == TypeForm.Primitive && type.Primitive != Primitive.Bool) || IsEnum(type);

    internal static bool IsEnum(Ref<Typed> type) => type.Form == TypeForm.Named && type.Fields.Count == 0;

    internal static bool IsInteger(Ref<Typed> type) => type.Form == TypeForm.Primitive && type.Primitive is not (Primitive.Bool or Primitive.F32 or Primitive.F64);

    internal static bool IsFloat(Ref<Typed> type) => type.Form == TypeForm.Primitive && type.Primitive is Primitive.F32 or Primitive.F64;

    internal static bool IsOptional(Ref<Typed>? type) => type is { } known && known.Form == TypeForm.Optional;

    internal static bool IsOptionalRow(Ref<Typed>? type) => type is { } known && known.Form == TypeForm.Optional && known.Of is { } inside && inside.Form == TypeForm.Ref;

    internal static bool IsOrdered(Ref<Typed> type) =>
        type.Form is TypeForm.Primitive or TypeForm.Ref ? !IsFloat(type) : IsEnum(type) || IsOptionalRow(type);

    internal static bool IsBytes(Ref<Typed>? type) => type is { } known && known.Declared is { } table && table.IsBytes;

    internal static Member MemberOf(Ref<Operation> op) => op.Target is { } target ? target.Member : Member.None;

    /// <summary>Whether something is a piece that is written, or several.</summary>
    internal static bool IsWritten(NodeKind kind) =>
        kind is NodeKind.Items or NodeKind.Append or NodeKind.FixedPiece or NodeKind.LebPiece or NodeKind.RangePiece or NodeKind.ChoosePiece or NodeKind.TextPiece or NodeKind.CallPiece;

    /// <summary>Whether it is one value of a type.</summary>
    internal static bool IsSingle(Ref<Made> made) => made.Kind <= NodeKind.SetIsUnknown || made.Kind == NodeKind.SizeOf;

    internal static bool IsTrue(Ref<Made> made) => made.Kind == NodeKind.Const && made.Number == 1 && made.Type is { } type && type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool;

    // What is known at once.

    static bool HasBody(Ref<Operation> op) => op.In.Kind == BodyKind.Function;

    /// <summary>What an operation is that needs to know nothing about its parts, or <see cref="NodeKind.Absent"/>.</summary>
    internal static NodeKind AtOnce(Ref<Operation> op) => op.Form switch
    {
        Form.Method => op.In.Kind == BodyKind.Rule ? NodeKind.Rule : op.In.Kind == BodyKind.Function ? NodeKind.Function : NodeKind.Description,
        Form.Constant => op.Type is null ? NodeKind.Absent : NodeKind.Const,
        Form.Null => op.Type is null ? NodeKind.Absent : NodeKind.None,
        Form.Default => op.Shape == Shape.Write ? NodeKind.Items
            : op.Type is not { } type || type.Form is TypeForm.Range or TypeForm.Set ? NodeKind.Absent
            : type.Form is TypeForm.Optional or TypeForm.Ref ? NodeKind.None : NodeKind.Const,
        Form.Any or Form.Otherwise => NodeKind.Const,
        Form.Declared => op.HasMore ? NodeKind.Const : NodeKind.Absent,
        Form.Property => MemberOf(op) == Member.WriteNothing ? NodeKind.Items : NodeKind.Absent,
        Form.Call => OfCall(op),
        Form.Create => OfCreation(op),
        Form.Anonymous or Form.Tuple => NodeKind.Parts,
        Form.Return => HasBody(op) ? NodeKind.Return : NodeKind.Absent,
        Form.Declare => HasBody(op) && op.A is not null ? NodeKind.Assign : NodeKind.Absent,
        Form.Set or Form.SetWith or Form.Count => HasBody(op) && op.Block is not null ? NodeKind.Assign : NodeKind.Absent,
        Form.If => HasBody(op) ? NodeKind.If : NodeKind.Absent,
        Form.Section => HasBody(op) ? NodeKind.If : NodeKind.Absent,
        Form.Loop => HasBody(op) ? NodeKind.Loop : NodeKind.Absent,
        Form.Break => op.HasMore && HasBody(op) ? NodeKind.Break : NodeKind.Absent,
        Form.Continue => HasBody(op) ? NodeKind.Continue : NodeKind.Absent,
        _ => NodeKind.Absent,
    };

    static NodeKind OfCall(Ref<Operation> op) =>
        op.Target is not { } target || op.On is not null || target.IsRule ? NodeKind.Absent
        : op.Shape == Shape.Write && target.Member != Member.None ? PieceOf(target.Member, op.A)
        : IsGivenByCanopy(op) ? KnownFunction(target.Member)
        : !target.IsOrdinary || (target.Body is null && !target.IsGiven) ? NodeKind.Absent
        : op.Shape == Shape.Write ? NodeKind.CallPiece
        : target.Result is null ? NodeKind.Absent : NodeKind.Call;

    /// <summary>Whether it is a function on integers that every back end has. Those on other numbers round differently.</summary>
    internal static bool IsGivenByCanopy(Ref<Operation> op) => KnownFunction(MemberOf(op)) != NodeKind.Absent && op.Type is { } type && type.Form == TypeForm.Primitive && !IsFloat(type);

    static NodeKind KnownFunction(Member member) => member switch
    {
        Member.ArithmeticDivide or Member.ArithmeticRemainder => NodeKind.SafeDivide,
        Member.ArithmeticAddSaturating or Member.ArithmeticSubtractSaturating or Member.MathMin or Member.MathMax or Member.BitOperationsRotateLeft or Member.BitOperationsRotateRight => NodeKind.Binary,
        Member.BitOperationsPopCount or Member.BitOperationsLeadingZeroCount or Member.BitOperationsTrailingZeroCount => NodeKind.Unary,
        _ => NodeKind.Absent,
    };

    static NodeKind PieceOf(Member member, Ref<Operation>? text) => member switch
    {
        Member.WriteByte or Member.WriteUInt16 or Member.WriteUInt32 or Member.WriteUInt64 => NodeKind.FixedPiece,
        Member.WriteUnsigned or Member.WriteSigned => NodeKind.LebPiece,
        Member.WriteBytes => NodeKind.RangePiece,
        Member.WriteText => text is not { } known || known.Form != Form.Constant || known.Text is not { } words ? NodeKind.Absent : words.Text.Count == 0 ? NodeKind.Items : NodeKind.TextPiece,
        _ => NodeKind.Absent,
    };

    static int CountOf(Ref<Operation> op) => op.Last is { } last ? last.Place + 1 : 0;

    static NodeKind OfCreation(Ref<Operation> op) =>
        op.HasMore || op.Target is not { } target ? NodeKind.Absent
        : target.Table is { } table ? table.Columns.Count == CountOf(op) ? NodeKind.Parts : NodeKind.Absent
        : op.Type is { } type && type.Form == TypeForm.Named && type.Fields.Count > 0 && type.Fields.Count == CountOf(op) ? NodeKind.Make
        : NodeKind.Absent;

    internal static Ref<Typed>? TypeAtOnce(Ref<Operation> op) => op.Form switch
    {
        Form.Method => op.In.Result,
        Form.Constant or Form.Create => op.Type,
        Form.Null or Form.Default => op.Type is { } type && type.Form == TypeForm.Ref ? type.OptionalOf : op.Type,
        Form.Any or Form.Otherwise or Form.Declared => op.In.Bool,
        Form.Call => op.Shape == Shape.Write ? null : IsGivenByCanopy(op) ? op.Type : op.Target is { } target ? target.Result : null,
        _ => null,
    };

    internal static Ref<Name>? NameAtOnce(Ref<Operation> op) => op.Form switch
    {
        Form.Method => op.In.Name,
        Form.Constant => op.Text,
        Form.Call => op.Shape == Shape.Write && op.A is { } text && MemberOf(op) == Member.WriteText ? text.Text : NameOfCalled(op),
        _ => null,
    };

    static Ref<Name>? NameOfCalled(Ref<Operation> op) => op.Target is not { } target || target.Member != Member.None ? null : target.Body is { } body ? body.Name : target.Shown;

    internal static long NumberAtOnce(Ref<Operation> op) => op.Form switch
    {
        Form.Constant => op.Number,
        Form.Any or Form.Otherwise or Form.Declared => 1,
        Form.Call => MemberOf(op) switch
        {
            Member.WriteByte or Member.WriteSigned or Member.ArithmeticRemainder => 1,
            Member.WriteUInt16 => 2,
            Member.WriteUInt32 => 4,
            Member.WriteUInt64 => 8,
            Member.ArithmeticAddSaturating => (long)BinaryKind.AddSaturating,
            Member.ArithmeticSubtractSaturating => (long)BinaryKind.SubtractSaturating,
            Member.MathMin => (long)BinaryKind.Min,
            Member.MathMax => (long)BinaryKind.Max,
            Member.BitOperationsRotateLeft => (long)BinaryKind.RotateLeft,
            Member.BitOperationsRotateRight => (long)BinaryKind.RotateRight,
            Member.BitOperationsPopCount => (long)UnaryKind.PopCount,
            Member.BitOperationsLeadingZeroCount => (long)UnaryKind.LeadingZeros,
            Member.BitOperationsTrailingZeroCount => (long)UnaryKind.TrailingZeros,
            _ => 0,
        },
        _ => 0,
    };

    // Conversions.

    /// <summary>What a conversion makes of a value, or <see cref="NodeKind.Absent"/> for the value itself or nothing.</summary>
    internal static NodeKind Converted(Ref<Operation> op, Ref<Made> value) =>
        IsSameValue(op, value) || op.HasMethod || op.Type is not { } to || value.Type is not { } from ? NodeKind.Absent
        : to.Form == TypeForm.Optional ? to.Of is { } inside && (inside == from || (IsNumber(inside) && IsNumber(from))) ? NodeKind.Some : NodeKind.Absent
        : IsNumber(to) && IsNumber(from) && !op.IsChecked ? NodeKind.Convert : NodeKind.Absent;

    internal static bool IsSameValue(Ref<Operation> op, Ref<Made> value) =>
        !op.HasMethod && (!IsSingle(value) || op.IsIdentity || op.Shape is Shape.Ref or Shape.Range || (op.Type is { } to && to == value.Type));

    // Operators.

    internal static NodeKind OfUnary(Ref<Operation> op, Ref<Made> value) =>
        op.HasMethod || op.IsLifted || op.IsChecked || value.Type is not { } type || !IsSingle(value) ? NodeKind.Absent
        : (UnaryOperatorKind)op.Number switch
        {
            UnaryOperatorKind.Not => type == op.In.Bool ? NodeKind.Unary : NodeKind.Absent,
            UnaryOperatorKind.Minus or UnaryOperatorKind.BitwiseNegation => NodeKind.Unary,
            _ => NodeKind.Absent,
        };

    internal static long UnaryOf(long kind) => (UnaryOperatorKind)kind switch
    {
        UnaryOperatorKind.Not => (long)UnaryKind.Not,
        UnaryOperatorKind.Minus => (long)UnaryKind.Negate,
        _ => (long)UnaryKind.Complement,
    };

    static bool IsRelation(BinaryOperatorKind kind) => kind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual;

    internal static bool IsEquality(long kind) => (BinaryOperatorKind)kind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals;

    /// <summary>What an operator is in a plan, or -1.</summary>
    internal static long OperatorOf(long kind, bool isFloat) => (BinaryOperatorKind)kind switch
    {
        BinaryOperatorKind.Add => (long)BinaryKind.Add,
        BinaryOperatorKind.Subtract => (long)BinaryKind.Subtract,
        BinaryOperatorKind.Multiply => (long)BinaryKind.Multiply,
        BinaryOperatorKind.Divide => (long)BinaryKind.Divide,
        BinaryOperatorKind.Remainder => isFloat ? -1 : (long)BinaryKind.Remainder,
        BinaryOperatorKind.And or BinaryOperatorKind.ConditionalAnd => (long)BinaryKind.And,
        BinaryOperatorKind.Or or BinaryOperatorKind.ConditionalOr => (long)BinaryKind.Or,
        BinaryOperatorKind.ExclusiveOr => (long)BinaryKind.Xor,
        BinaryOperatorKind.LeftShift => (long)BinaryKind.ShiftLeft,
        BinaryOperatorKind.RightShift => (long)BinaryKind.ShiftRight,
        BinaryOperatorKind.UnsignedRightShift => (long)BinaryKind.ShiftRightUnsigned,
        BinaryOperatorKind.Equals => (long)BinaryKind.Equal,
        BinaryOperatorKind.NotEquals => (long)BinaryKind.NotEqual,
        BinaryOperatorKind.LessThan => (long)BinaryKind.Less,
        BinaryOperatorKind.LessThanOrEqual => (long)BinaryKind.LessOrEqual,
        BinaryOperatorKind.GreaterThan => (long)BinaryKind.Greater,
        BinaryOperatorKind.GreaterThanOrEqual => (long)BinaryKind.GreaterOrEqual,
        _ => -1,
    };

    internal static bool IsShift(long kind) => (BinaryOperatorKind)kind is BinaryOperatorKind.LeftShift or BinaryOperatorKind.RightShift or BinaryOperatorKind.UnsignedRightShift;

    /// <summary>Why two values cannot be computed with, if they cannot.</summary>
    internal static Reason WhyNotComputed(Ref<Operation> op, Ref<Made> left, Ref<Made> right)
    {
        if (left.Type is not { } a || right.Type is not { } b) return Reason.None;
        var kind = (BinaryOperatorKind)op.Number;
        var isEquality = IsEquality(op.Number);
        if (isEquality && (left.Kind == NodeKind.None || right.Kind == NodeKind.None)) return Reason.None;
        if (op.IsLifted && IsRelation(kind)) return Reason.None;
        if (op.IsLifted && !isEquality) return Reason.ComputesWithMissing;
        if (op.HasMethod && !(isEquality && a.Form is TypeForm.Ref or TypeForm.Range or TypeForm.Optional or TypeForm.Named)) return Reason.OperatorOfType;
        if (isEquality && a.Form == TypeForm.Ref && op.A is { } row && row.IsRow) return Reason.ComparesRows;
        if (op.IsChecked) return Reason.Checked;
        return WhyNotOperator(op.Number, a, right);
    }

    internal static Reason WhyNotOperator(long kind, Ref<Typed> type, Ref<Made> right) =>
        (BinaryOperatorKind)kind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder && !IsFloat(type) && !CannotFail(right) ? Reason.Division
        : OperatorOf(kind, IsFloat(type)) < 0 ? Reason.Operator : Reason.None;

    /// <summary>Whether a divisor is certainly neither zero nor -1.</summary>
    static bool CannotFail(Ref<Made> divisor)
    {
        if (divisor.Kind == NodeKind.Const) return divisor.Number != 0 && divisor.Number != -1;
        if (divisor.Kind != NodeKind.Binary || divisor.By.A is not { } a || divisor.By.B is not { } b || divisor.Type is not { } type) return false;
        var isEnough = (BinaryKind)divisor.Number == BinaryKind.Max || ((BinaryKind)divisor.Number == BinaryKind.Or && IsUnsigned(type));
        return isEnough && (IsPositive(a, type) || IsPositive(b, type));
    }

    static bool IsUnsigned(Ref<Typed> type) => type.Form == TypeForm.Primitive && type.Primitive is Primitive.U32 or Primitive.U64;

    static bool IsPositive(Ref<Operation> op, Ref<Typed> type) => op.Form == Form.Constant && (op.Number > 0 || (op.Number != 0 && IsUnsigned(type)));

    /// <summary>What an operator with two sides makes in a slot. Comparing with a missing value is false, and comparing with null asks whether there is one.</summary>
    internal static NodeKind OfBinary(Ref<Operation> op, Ref<Made> left, Ref<Made> right, int slot)
    {
        if (op.Shape == Shape.Write) return slot == Slots.Itself && (BinaryOperatorKind)op.Number == BinaryOperatorKind.Add && IsWritten(left.Kind) && IsWritten(right.Kind) ? NodeKind.Append : NodeKind.Absent;
        if (!IsSingle(left) || !IsSingle(right) || WhyNotComputed(op, left, right) != Reason.None) return NodeKind.Absent;
        if (IsEquality(op.Number) && (left.Kind == NodeKind.None || right.Kind == NodeKind.None))
        {
            var isAsked = (BinaryOperatorKind)op.Number == BinaryOperatorKind.NotEquals;
            return slot == Slots.Itself ? isAsked ? NodeKind.HasValue : NodeKind.Unary : slot == Slots.Has && !isAsked ? NodeKind.HasValue : NodeKind.Absent;
        }

        if (op.IsLifted && !IsEquality(op.Number))
            return slot switch { 0 or 2 or 3 => NodeKind.Binary, 4 or 5 => NodeKind.HasValue, 6 or 7 => NodeKind.ValueOf, _ => NodeKind.Absent };
        return slot == Slots.Itself && op.Type is not null ? NodeKind.Binary : NodeKind.Absent;
    }

    internal static Ref<Typed>? TypeOfBinary(Ref<Operation> op, Ref<Made> left, Ref<Made> right, NodeKind kind, int slot) => kind switch
    {
        NodeKind.Append => null,
        NodeKind.Binary => op.IsLifted ? op.In.Bool : op.Type,
        NodeKind.ValueOf => InsideOf(slot == 6 ? left.Type : right.Type),
        _ => op.In.Bool,
    };

    internal static Ref<Typed>? InsideOf(Ref<Typed>? type) => type is { } known ? known.Of : null;

    /// <summary>The operator in a slot. Asking whether there is a value it says which side is asked, 1 for the second.</summary>
    internal static long NumberOfBinary(Ref<Operation> op, Ref<Made> left, NodeKind kind, int slot) => kind switch
    {
        NodeKind.HasValue => slot is 4 or 5 ? 0 : left.Kind == NodeKind.None ? 1 : 0,
        NodeKind.Unary => (long)UnaryKind.Not,
        NodeKind.Binary => op.IsLifted && !IsEquality(op.Number) && slot != 3 ? (long)BinaryKind.And : OperatorOf(op.Number, left.Type is { } type && IsFloat(type)),
        _ => 0,
    };

    // Properties.

    internal static NodeKind OfProperty(Member member, Ref<Made> on) => member switch
    {
        Member.ColumnOfRow or Member.ByteOfRow => IsRowOf(on) ? NodeKind.ColumnOf : NodeKind.Absent,
        Member.NestingOfRow => IsRowOf(on) ? NodeKind.NestingOf : NodeKind.Absent,
        Member.FactOfRow => IsRowOf(on) ? NodeKind.FactOf : NodeKind.Absent,
        Member.Column => !IsSingle(on) || on.Type is not { } type ? NodeKind.Absent : type.Form == TypeForm.Ref ? NodeKind.ColumnOf : type.Form == TypeForm.Named ? NodeKind.FieldOf : NodeKind.Absent,
        Member.NullableHasValue => IsSingle(on) ? NodeKind.HasValue : NodeKind.Absent,
        Member.RangeCount => IsSingle(on) ? NodeKind.RangeCount : NodeKind.Absent,
        Member.SetIsUnknown => IsSingle(on) ? NodeKind.SetIsUnknown : NodeKind.Absent,
        Member.WriteSize => IsWritten(on.Kind) ? NodeKind.SizeOf : NodeKind.Absent,
        _ => NodeKind.Absent,
    };

    internal static bool IsRowOf(Ref<Made> made) => IsSingle(made) && made.Type is { } type && type.Form == TypeForm.Ref;

    /// <summary>The column that a property gives. The rows of bytes have only one.</summary>
    internal static Ref<Field>? ColumnOf(Ref<Referent> target, Ref<Made> on) => target.Member == Member.ByteOfRow ? FirstColumn(on.Type) : target.Field;

    internal static Ref<Field>? FirstColumn(Ref<Typed>? type) => type is { } known && known.Declared is { } table ? table.Columns.At(0) : null;

    internal static Ref<Typed>? TypeOfProperty(Ref<Operation> op, NodeKind kind, Ref<Referent> target, Ref<Made> on) => kind switch
    {
        NodeKind.ColumnOf or NodeKind.FieldOf => ColumnOf(target, on) is { } column ? column.Type : null,
        NodeKind.FactOf => target.Table is { } fact ? fact.GivenAs : null,
        NodeKind.HasValue or NodeKind.SetIsUnknown => op.In.Bool,
        _ => op.In.Int32,
    };

    internal static Ref<Rules.Declared>? TableOfProperty(NodeKind kind, Ref<Referent> target, Ref<Made> on) => kind switch
    {
        NodeKind.ColumnOf => on.Type is { } type ? type.Declared : null,
        NodeKind.FactOf or NodeKind.NestingOf => target.Table,
        _ => null,
    };

    /// <summary>For a column: whether it is one of a variable, which costs nothing to ask for again.</summary>
    internal static long IsDirect(NodeKind kind, Ref<Made> row) => kind == NodeKind.ColumnOf && row.Kind == NodeKind.Local ? 1 : 0;

    internal static bool IsUnwrapped(Ref<Operation> op, Ref<Made> made) => op.IsPresent && IsOptionalRow(made.Type);

    // Calls of what a value has.

    internal static NodeKind OfCallOn(Member member, Ref<Made> on) => !IsSingle(on) ? NodeKind.Absent : member switch
    {
        Member.RangeAt => NodeKind.RangeAt,
        Member.RangeContains => NodeKind.RangeContains,
        Member.RangeIndexOf => NodeKind.RangeIndex,
        Member.RangePart => NodeKind.RangePart,
        Member.SetContains => NodeKind.SetContains,
        _ => NodeKind.Absent,
    };

    internal static Ref<Typed>? TypeOfCallOn(Ref<Operation> op, NodeKind kind, Ref<Made> on) => kind switch
    {
        NodeKind.RangeAt => MemberType(on.Type) is { } row ? row.OptionalOf : null,
        NodeKind.RangeIndex => op.In.Int32.OptionalOf,
        NodeKind.RangePart => on.Type,
        _ => op.In.Bool,
    };

    /// <summary>The type of what is in a range or a set.</summary>
    internal static Ref<Typed>? MemberType(Ref<Typed>? type) => type is not { } known ? null : known.Form == TypeForm.Range ? known.Declared is { } table ? table.ReferenceTo : null : known.Of;

    internal static long CombiningOf(Member member) => member switch
    {
        Member.GroupingCount or Member.GroupingSum => (long)Combining.Sum,
        Member.GroupingMin => (long)Combining.Min,
        Member.GroupingMax => (long)Combining.Max,
        Member.GroupingAny => (long)Combining.Any,
        Member.GroupingAll => (long)Combining.All,
        _ => -1,
    };

    internal static bool CanTotal(Member member, Ref<Made> value) =>
        CombiningOf(member) >= 0 && IsSingle(value) && value.Type is { } type && (member is not (Member.GroupingMin or Member.GroupingMax) || (type.Form != TypeForm.Optional && IsOrdered(type)));

    // Patterns.

    internal static bool AsksForNull(Ref<Operation> pattern) => pattern.Form == Form.Equal && pattern.A is { } constant && constant.Form == Form.Null;

    static bool IsComparison(Ref<Operation> pattern) => pattern.Form is Form.Equal or Form.Compared;

    /// <summary>What a pattern makes in a slot of what it is asked about.</summary>
    internal static NodeKind OfPattern(Ref<Operation> op, Ref<Made> subject, int slot)
    {
        var isOptional = IsSingle(subject) && IsOptional(subject.Type);
        if (AsksForNull(op)) return !IsSingle(subject) ? NodeKind.Absent : slot == Slots.Itself ? isOptional ? NodeKind.Unary : NodeKind.Const : slot == Slots.Has && isOptional ? NodeKind.HasValue : NodeKind.Absent;
        if (IsComparison(op))
            return !IsSingle(subject) ? NodeKind.Absent
                : slot == Slots.Itself ? NodeKind.Binary
                : !isOptional ? NodeKind.Absent
                : slot switch { Slots.Has => NodeKind.HasValue, Slots.Present => NodeKind.ValueOf, 4 => NodeKind.Binary, _ => NodeKind.Absent };
        if (op.Form == Form.Declared && op.HasMore) return NodeKind.Absent;
        if (op.Form is Form.Declared or Form.Parts)
        {
            var asks = op.Form == Form.Declared ? Slots.Itself : Slots.Has;
            return slot == asks ? isOptional ? NodeKind.HasValue : NodeKind.Const : slot == Slots.Present && isOptional ? NodeKind.ValueOf : NodeKind.Absent;
        }

        return NodeKind.Absent;
    }

    internal static long NumberOfPattern(Ref<Operation> op, Ref<Made> subject, NodeKind kind, int slot) => kind switch
    {
        NodeKind.Unary => (long)UnaryKind.Not,

        // What is always present always matches, and is never null.
        NodeKind.Const => AsksForNull(op) ? 0 : 1,
        NodeKind.Binary => slot == Slots.Itself && IsOptional(subject.Type) ? (long)BinaryKind.And : op.Form == Form.Equal ? (long)BinaryKind.Equal : OperatorOf(op.Number, false),
        _ => 0,
    };

    // Trees.

    internal static bool IsTree(Member member) =>
        member is Member.RangeSolveSequence or Member.TableSolveSequence or Member.TableSolveUp or Member.TableSolveDown or Member.TableFollow or Member.TableCollapse;

    /// <summary>What a tree is. The second way to follow references gives each row that is passed.</summary>
    internal static NodeKind TreeOf(Ref<Operation> op) => MemberOf(op) switch
    {
        Member.RangeSolveSequence or Member.TableSolveSequence => NodeKind.SolveSequence,
        Member.TableSolveUp => NodeKind.SolveUp,
        Member.TableSolveDown => NodeKind.SolveDown,
        Member.TableFollow => op.B is null ? NodeKind.Follow : NodeKind.Visit,
        Member.TableCollapse => NodeKind.Collapse,
        _ => NodeKind.Absent,
    };

    internal static bool HasState(NodeKind tree) => tree is NodeKind.SolveSequence or NodeKind.SolveUp or NodeKind.SolveDown;

    internal static Ref<Operation>? StartOf(Ref<Operation> op) => TreeOf(op) switch { NodeKind.SolveSequence => op.A, NodeKind.SolveUp or NodeKind.SolveDown => op.B, _ => null };

    /// <summary>The type of a variable of a tree, if it has one in that slot.</summary>
    internal static Ref<Typed>? TypeInTree(Ref<Operation> op, Ref<Rules.Declared> table, int slot)
    {
        var tree = TreeOf(op);
        return slot switch
        {
            Slots.Variable => tree == NodeKind.SolveSequence ? null : table.ReferenceTo,
            Slots.TreeRow => tree == NodeKind.Collapse ? op.Type : table.ReferenceTo,
            Slots.Before => tree == NodeKind.Collapse ? op.Type : tree == NodeKind.Follow ? table.ReferenceTo : null,
            Slots.After => tree == NodeKind.Follow ? op.In.Int32 : null,
            Slots.StepRow => HasState(tree) ? table.ReferenceTo : null,
            _ => null,
        };
    }

    internal static bool IsStateIn(Ref<Operation> op, int slot) => slot switch
    {
        Slots.Before or Slots.After or Slots.State => HasState(TreeOf(op)),
        Slots.SoFar or Slots.Child => TreeOf(op) == NodeKind.SolveUp,
        _ => false,
    };

    /// <summary>What the variable in a slot is called in the rows of a tree.</summary>
    internal static Ref<Name>? NameInTree(Ref<Operation> op, int slot)
    {
        var tree = TreeOf(op);
        return tree is NodeKind.Absent or NodeKind.Visit ? null : slot switch
        {
            Slots.TreeRow => op.In.Words.Row,
            Slots.Before => tree == NodeKind.Collapse ? op.In.Words.Group : tree == NodeKind.Follow ? op.In.Words.End : op.In.Words.Before,
            Slots.After => tree == NodeKind.Follow ? op.In.Words.Steps : HasState(tree) ? op.In.Words.After : null,
            _ => null,
        };
    }

    // The parameters of lambdas.

    /// <summary>Whether a parameter of a lambda stands for a row of the query before the step.</summary>
    internal static bool IsRowBefore(Ref<Operation> step, Ref<Operation> lambda, int place) => place == 0 && MemberOf(step) switch
    {
        Member.QueryJoin => lambda.Place != 2,
        Member.QueryWhere or Member.QuerySelect or Member.OrderedSelect or Member.QuerySelectMany or Member.QueryGroupBy or Member.QueryOrderBy or Member.QueryOrderByDescending or Member.OrderedThenBy
            or Member.OrderedThenByDescending or Member.OrderedRunningTotal or Member.InOrderRunningTotal or Member.OrderedWriteBytes or Member.InOrderWriteBytes => true,
        _ => false,
    };

    internal static bool IsOtherRow(Ref<Operation> step, Ref<Operation> lambda, int place) => MemberOf(step) == Member.QueryJoin && (lambda.Place == 2 ? place == 0 : lambda.Place == 3 && place == 1);

    internal static bool IsRowThrough(Ref<Operation> step, Ref<Operation> lambda, int place) => MemberOf(step) == Member.QuerySelectMany && lambda.Place == 1 && place == 1;

    /// <summary>The slot of a tree that a parameter stands for, or -1. A byte is its own value.</summary>
    internal static int SlotOfParameter(Ref<Operation> step, Ref<Operation> lambda, Ref<Variable> parameter, Ref<Rules.Declared> table)
    {
        var tree = TreeOf(step);
        var isStep = lambda.Place == (tree == NodeKind.SolveSequence ? 1 : tree == NodeKind.SolveDown ? 2 : tree == NodeKind.SolveUp ? 3 : -1);
        return isStep ? parameter.Place == 1 ? Slots.State : !parameter.IsRef && table.IsBytes ? Slots.Byte : Slots.StepRow
            : tree == NodeKind.SolveUp && lambda.Place == 2 ? parameter.Place == 0 ? Slots.SoFar : Slots.Child
            : parameter.Place == 0 ? Slots.Variable : -1;
    }

    // Queries.

    internal static bool IsSort(Member member) => member is Member.QueryOrderBy or Member.QueryOrderByDescending or Member.OrderedThenBy or Member.OrderedThenByDescending;

    internal static bool IsLaterSort(Member member) => member is Member.OrderedThenBy or Member.OrderedThenByDescending;

    internal static long IsDescending(Member member) => member is Member.QueryOrderByDescending or Member.OrderedThenByDescending ? 1 : 0;

    internal static bool IsNumbering(Member member) => member is Member.OrderedNumber or Member.InOrderNumber or Member.OrderedRunningTotal or Member.InOrderRunningTotal;

    internal static bool IsRunning(Member member) => member is Member.OrderedRunningTotal or Member.InOrderRunningTotal;

    internal static bool IsWriting(Member member) => member is Member.OrderedWriteBytes or Member.InOrderWriteBytes;

    /// <summary>The relation that a step makes of the rows before it in a slot, other than a tree.</summary>
    internal static NodeKind OfStep(Member member, int slot) => slot switch
    {
        Slots.Rows => member == Member.QueryWhere ? NodeKind.Filter : member == Member.QueryGroupBy ? NodeKind.Group : IsNumbering(member) ? IsRunning(member) ? NodeKind.RunningTotal : NodeKind.Number : NodeKind.Absent,
        Slots.Base => member == Member.QueryJoin ? NodeKind.Join : NodeKind.Absent,
        _ => NodeKind.Absent,
    };

    /// <summary>What a second <c>from</c> goes through, without what only says that it goes through rows.</summary>
    internal static Ref<Operation> SourceOf(Ref<Operation> expanded) => MemberOf(expanded) == Member.RangeRows && expanded.On is { } range ? range : expanded;

    internal static NodeKind Expansion(Ref<Typed>? type) => type is not { } known ? NodeKind.Absent
        : known.Form switch { TypeForm.Range => NodeKind.Expand, TypeForm.Optional => NodeKind.Present, TypeForm.Set => NodeKind.Members, _ => NodeKind.Absent };

    /// <summary>Whether a value takes more than looking at it, so that a query keeps it in a variable.</summary>
    internal static bool IsComputed(Ref<Made> value) => IsSingle(value) && value.Kind is not (NodeKind.Const or NodeKind.Local) && !(value.Kind == NodeKind.ColumnOf && value.Number == 1);

    // Statements.

    internal static bool IsStatement(NodeKind kind) => kind is NodeKind.Assign or NodeKind.If or NodeKind.Loop or NodeKind.Break or NodeKind.Continue or NodeKind.Return;

    /// <summary>What has the list that a statement is in.</summary>
    internal static Ref<Operation>? HolderOf(Ref<Made> statement) =>
        statement.By.Form == Form.Section && statement.Slot == Slots.Itself ? statement.By.Before is { } before ? before : statement.By.Parent is { } choice ? HolderOfList(choice.Block) : null
        : HolderOfList(statement.By.Block);

    static Ref<Operation>? HolderOfList(Ref<Operation>? list) => list is not { } known ? null : known.Form is Form.Method or Form.Section ? known : known.Parent;

    internal static int RoleOf(Ref<Made> statement) =>
        statement.By.Form == Form.Section && statement.Slot == Slots.Itself ? statement.By.Before is not null ? 2 : statement.By.Parent is { } choice ? RoleOfList(choice.Block) : 1
        : RoleOfList(statement.By.Block);

    static int RoleOfList(Ref<Operation>? list) => list is { } known && known.Parent is { } parent && parent.Form == Form.If && parent.C == known ? 2 : 1;

    /// <summary>When a statement runs. What is kept in a variable is computed as soon as it is known.</summary>
    internal static long PlaceOf(Ref<Made> statement) =>
        statement.By.Form == Form.Section ? statement.By.Parent is { } choice ? choice.Leave : 0
        : statement.Slot != Slots.Keeps ? statement.By.Leave
        : statement.By.Form is Form.Switch or Form.Choose && statement.By.A is { } value ? value.Leave : statement.By.Enter;

    // What things are made of.

    /// <summary>The part of an operation that is a part of something it makes.</summary>
    internal static Ref<Operation>? PartOf(Ref<Made> made, int role)
    {
        var op = made.By;
        return op.Form switch
        {
            Form.Convert => role == 0 && made.Kind == NodeKind.Convert ? op.A : null,
            Form.Unary or Form.Return or Form.If or Form.Section => role == 0 ? op.A : null,
            Form.Binary => PartOfBinary(made, op, role),
            Form.Property => role == 0 && made.Slot == Slots.Has ? op.On : null,
            Form.Call => PartOfCall(made, op, role),
            Form.Access => made.Kind is NodeKind.HasValue or NodeKind.ValueOf ? role == 0 ? op.A : null : made.Kind == NodeKind.Choose && role == 1 ? op.B : null,
            Form.Coalesce => made.Slot is Slots.Has or Slots.Present && role == 0 ? op.A : null,
            Form.With => made.Kind == NodeKind.FieldOf && role == 0 ? op.A : null,
            Form.Equal or Form.Compared => made.Kind == NodeKind.Binary && role == 1 && (BinaryKind)made.Number != BinaryKind.And ? op.A : null,
            Form.Not => role == 0 ? op.A : null,
            Form.Declare => made.Kind == NodeKind.Assign && role == 1 ? op.A : null,
            Form.SetWith => made.Slot == Slots.Present && role == 1 ? op.B : null,
            Form.Method => PartOfWhole(made, op, role),
            _ => null,
        };
    }

    static Ref<Operation>? PartOfBinary(Ref<Made> made, Ref<Operation> op, int role) => made.Kind switch
    {
        NodeKind.HasValue => role != 0 ? null : made.Slot == 5 || made.Number == 1 ? op.B : op.A,
        NodeKind.ValueOf => role != 0 ? null : made.Slot == 7 ? op.B : op.A,
        NodeKind.Append => role == 0 ? op.A : role == 1 ? op.B : null,

        // Where one side may be missing the other is one that is present, so both sides are looked at together.
        NodeKind.Binary => op.IsLifted || IsEquality(op.Number) ? null : role == 0 ? op.A : role == 1 ? op.B : null,
        _ => null,
    };

    static Ref<Operation>? InLambda(Ref<Operation>? lambda) => lambda is { } known ? known.A : null;

    static Ref<Operation>? PartOfCall(Ref<Made> made, Ref<Operation> op, int role) => made.Kind switch
    {
        NodeKind.RangeAt or NodeKind.RangeContains or NodeKind.RangeIndex or NodeKind.RangePart or NodeKind.SetContains => role switch { 0 => op.On, 1 => op.A, 2 => op.B, _ => null },
        NodeKind.Binary or NodeKind.Unary or NodeKind.SafeDivide or NodeKind.FixedPiece or NodeKind.LebPiece or NodeKind.RangePiece => role switch { 0 => op.A, 1 => op.B, 2 => op.C, _ => null },
        NodeKind.Filter or NodeKind.Total => role == 1 ? InLambda(op.A) : null,
        NodeKind.SortKey => role == 0 ? InLambda(op.A) : null,
        NodeKind.RunningTotal => role == 2 ? InLambda(op.A) : null,
        NodeKind.SolveSequence => role == 1 && MemberOf(op) == Member.RangeSolveSequence ? op.On : role == 2 ? op.A : null,
        NodeKind.SolveDown => role switch { 1 => InLambda(op.A), 2 => op.B, _ => null },
        NodeKind.SolveUp => role switch { 1 => InLambda(op.A), 2 => op.B, 5 => InLambda(op.C), _ => null },
        NodeKind.Follow => role == 1 ? InLambda(op.A) : null,
        NodeKind.Visit or NodeKind.Collapse => role switch { 1 => InLambda(op.A), 2 => InLambda(op.B), _ => null },
        NodeKind.Transition => role != 2 ? null : InLambda(TreeOf(op) switch { NodeKind.SolveSequence => op.B, NodeKind.SolveDown => op.C, _ => op.D }),
        _ => null,
    };

    static Ref<Operation>? PartOfWhole(Ref<Made> made, Ref<Operation> op, int role) => made.Kind switch
    {
        NodeKind.Description => role == 1 ? op.First : null,
        NodeKind.WriteBytes => role == 1 && op.A is { } call ? InLambda(call.A) : null,
        _ => null,
    };

    /// <summary>The slot of the same operation whose thing is a part of something it makes, or -1.</summary>
    internal static int SlotOf(Ref<Made> made, int role) => made.Kind switch
    {
        NodeKind.Unary => (made.By.Form is Form.Binary or Form.Equal) && role == 0 ? Slots.Has : -1,
        NodeKind.Some => role == 0 ? Slots.Has : -1,
        NodeKind.Binary => SlotOfBinary(made, role),
        NodeKind.Choose => made.By.Form != Form.Access ? -1 : role == 0 ? Slots.Has : role == 2 ? 4 : -1,
        NodeKind.Assign => made.Slot == Slots.Keeps || made.By.Form == Form.Declare ? role == 0 ? Slots.Variable : -1 : made.By.Form is Form.SetWith or Form.Count && role == 1 ? Slots.Has : -1,
        NodeKind.Convert => made.By.Form is Form.SetWith or Form.Count && made.Slot == Slots.Has && role == 0 ? Slots.Present : -1,
        NodeKind.Loop or NodeKind.Scan => role == 0 ? made.Slot == Slots.Base ? Slots.OwnerRow : Slots.Variable : -1,
        NodeKind.ColumnOf => role != 0 ? -1 : made.By.Form == Form.Use ? Slots.Variable : made.By.Form != Form.Call ? -1
            : made.Slot switch { Slots.Range => Slots.OwnerRow, Slots.Byte => Slots.StepRow, Slots.Row => Slots.Variable, _ => -1 },
        NodeKind.Total => role == 1 && MemberOf(made.By) == Member.GroupingCount ? Slots.Has : -1,
        NodeKind.Let => role == 1 ? Slots.Variable : -1,
        NodeKind.Expand or NodeKind.Present or NodeKind.Members or NodeKind.Number => role == 2 && made.By.Form == Form.Call ? Slots.Variable : -1,
        NodeKind.RunningTotal => role == 3 ? Slots.Variable : -1,
        NodeKind.Rule => role == 1 ? Slots.Output : -1,
        NodeKind.Transition => role switch { 0 => Slots.StepRow, 1 => Slots.State, _ => -1 },
        NodeKind.SolveSequence => role switch { 0 => MemberOf(made.By) == Member.TableSolveSequence ? Slots.Base : -1, 1 => Slots.Range, 3 => Slots.Step, 4 => Slots.TreeRow, 5 => Slots.Before, 6 => Slots.After, _ => -1 },
        NodeKind.SolveDown => role switch { 0 => Slots.Variable, 3 => Slots.Step, 4 => Slots.TreeRow, 5 => Slots.Before, 6 => Slots.After, _ => -1 },
        NodeKind.SolveUp => role switch { 0 => Slots.Variable, 3 => Slots.SoFar, 4 => Slots.Child, 6 => Slots.Step, 7 => Slots.TreeRow, 8 => Slots.Before, 9 => Slots.After, _ => -1 },
        NodeKind.Follow => role switch { 0 => Slots.Variable, 2 => Slots.TreeRow, 3 => Slots.Before, 4 => Slots.After, _ => -1 },
        NodeKind.Visit => role switch { 0 => Slots.Variable, 3 => Slots.TreeRow, _ => -1 },
        NodeKind.Collapse => role switch { 0 => Slots.Variable, 3 => Slots.TreeRow, 4 => Slots.Before, _ => -1 },
        _ => -1,
    };

    static int SlotOfBinary(Ref<Made> made, int role)
    {
        var op = made.By;
        if (role > 1) return -1;
        return op.Form switch
        {
            Form.Binary => !op.IsLifted || IsEquality(op.Number) ? -1 : made.Slot switch { 0 => 2 + role, 2 => 4 + role, 3 => 6 + role, _ => -1 },
            Form.Equal or Form.Compared => (BinaryKind)made.Number == BinaryKind.And ? role == 0 ? Slots.Has : 4 : made.Slot == 4 && role == 0 ? Slots.Present : -1,
            Form.SetWith or Form.Count => role == 0 ? 4 : op.Form == Form.Count ? 6 : -1,
            _ => -1,
        };
    }

    /// <summary>Whether a part of something is what a pattern is asked about.</summary>
    internal static bool IsOfSubject(Ref<Made> made) =>
        (made.Kind is NodeKind.HasValue or NodeKind.ValueOf && made.By.Form is Form.Equal or Form.Compared or Form.Declared or Form.Parts)
        || (made.Kind == NodeKind.Binary && made.Slot == Slots.Itself && (made.By.Form is Form.Equal or Form.Compared) && (BinaryKind)made.Number != BinaryKind.And);

    /// <summary>The type that is wanted for a part.</summary>
    internal static Ref<Typed>? WantedFor(Ref<Made> made, int role) => made.Kind switch
    {
        NodeKind.Return => made.By.In.Result,
        NodeKind.Assign => made.By.Type,
        NodeKind.Choose => role == 0 ? null : made.Type,
        NodeKind.SolveDown or NodeKind.SolveUp or NodeKind.Follow => role == 1 ? OptionalRow(made.Table) : null,
        NodeKind.Visit => role == 2 ? OptionalRow(made.Table) : null,
        NodeKind.Collapse => role is 1 or 2 && made.By.Type is { } type ? type.OptionalOf : null,
        _ => null,
    };

    static Ref<Typed>? OptionalRow(Ref<Rules.Declared>? table) => table is { } known && known.ReferenceTo is { } row ? row.OptionalOf : null;

    /// <summary>What stands for the same as an operation that adds nothing.</summary>
    internal static Ref<Operation>? SameAs(Ref<Operation> op) => op.Form switch
    {
        Form.Clause => op.Before is null ? op.A : null,
        Form.Parts => op.Last,
        Form.Case => op.B is null ? op.A : null,
        Form.Test => op.B,
        Form.Switch => op.First,
        Form.Return => op.In.Kind == BodyKind.Description ? op.A : null,
        Form.Block => op.In.Kind != BodyKind.Description ? null : op.First is { } first ? first : op.Follower,
        Form.Declare or Form.Empty => op.In.Kind == BodyKind.Description ? op.Follower : null,
        _ => null,
    };

    /// <summary>Whether what a pattern is asked about is also what its parts are.</summary>
    internal static bool PassesOn(Form form) => form is Form.Case or Form.Not or Form.Both;
}
