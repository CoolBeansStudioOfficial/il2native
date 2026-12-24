using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis.Operations;

namespace Canopy.Compiler.Reading;

/// <summary>Why something cannot be part of a rule. <see cref="Messages"/> has the words. Where several hold at one place, the first is said.</summary>
public enum Reason
{
    None,

    /// <summary>The C# compiler reports it itself.</summary>
    NotCSharp,

    /// <summary>A plan has no such type. The model says why.</summary>
    Type,

    // Whole rules and functions.
    RuleNotPlain, NotTable, NotOneQuery, NotFact, NoRule, NotWriteBytes, NotRowFunction, ByReference, NoResult, Forced,

    // Values.
    SeveralValues, MayBeMissing, WrongType, AssignsInside, Throws, QueryAsValue, NoObjects, CannotUse, MakesRange, MakesReference, Outside, OutsideMember, OutsideField, ConvertsByMethod, ConvertsOptional,
    CannotConvert, CheckedConversion, EveryColumn, CannotCreate, CannotUseProperty, CannotCall, CallsRule, NotOrdinary, CannotSee, CannotSeeDescribed, CallsItself, Operator, Checked, ComputesWithMissing,
    OperatorOfType, ComparesRows, Division, CopiesOther, DifferentParts, NothingMatches,

    // Patterns.
    CannotUsePattern, PatternOfSeveral,

    // Statements.
    RefVariable, ChangesOther, CountsOther, Unlimited, BreakInSwitch, Useless, OtherStatement, DescribesOnly, ChangesSet, ReturnsSet,

    // Queries.
    NotQuery, UnknownRows, CannotBegin, CannotUseHere, NotOrdered, PairsAll, QueryInQuery, UnknownMembers, NotExpandable, NotOverTable, SeveralSequences, NotSelected, ColumnOfSeveral, NotKey, NeedsLambda,
    LambdaIsMore, NotTotalled,

    // Bytes.
    NotDescribed, NotConstantText, CannotWrite,

    // Trees.
    TooManyStates, NotState, StateNotDeclared,
}

/// <summary>Finds why an operation stands for nothing, or for something that it must not.</summary>
static class Reasons
{
    /// <summary>The most times a loop may run. It keeps a loop inside one row's share of the work.</summary>
    internal const int LoopLimit = 1024;

    /// <summary>The most values a tree's state may have.</summary>
    internal const int StateLimit = 64;

    internal static bool IsStatement(Form form) => form is >= Form.Block and <= Form.OtherStatement && form is not (Form.Goal or Form.Section or Form.Clause);

    // What an operation says by itself.

    static bool IsDescribing(Form form) => form is Form.Binary or Form.Conditional or Form.Property or Form.Call or Form.Switch or Form.Use or Form.Default or Form.Part or Form.Accessed;

    /// <summary>Why an operation cannot be there, whatever its parts are.</summary>
    internal static Reason AtOnce(Ref<Operation> op)
    {
        if (op.In.Kind == BodyKind.Description && IsStatement(op.Form) && op.Form is not (Form.Block or Form.Return or Form.If or Form.Empty))
            return op.Form == Form.Declare && op.A is not null && !op.HasMethod ? Reason.None : Reason.DescribesOnly;
        if (op.Shape == Shape.Write && op.Form is > Form.Forced and < Form.Lambda && !IsDescribing(op.Form)) return Reason.NotDescribed;
        return op.Form switch
        {
            Form.Invalid => Reason.NotCSharp,
            Form.Method => OfWhole(op.In),
            Form.Parameter => OfParameter(op),
            Form.Forced => Reason.Forced,
            Form.Assignment => Reason.AssignsInside,
            Form.Throw or Form.ThrowStatement => Reason.Throws,
            Form.Query => Reason.QueryAsValue,
            Form.Nothing => Reason.NoObjects,
            Form.Other => op.Shape == Shape.Write ? Reason.NotDescribed : Reason.CannotUse,
            Form.NotLambda => Reason.NeedsLambda,
            Form.Lambda => op.A is null ? Reason.LambdaIsMore : Reason.None,
            Form.Convert => op.HasMethod ? Reason.ConvertsByMethod : Reason.None,
            Form.Default => op.Shape == Shape.Range ? Reason.MakesRange : Reason.None,
            Form.Unary => op.HasMethod || op.IsLifted ? Reason.Operator : op.IsChecked ? Reason.Checked : Reason.None,
            Form.Create => op.HasMore ? Reason.EveryColumn : Reason.None,
            Form.Property => op.On is not null || Making.MemberOf(op) == Member.WriteNothing ? Reason.None : op.Shape == Shape.Write ? Reason.NotDescribed : Reason.OutsideMember,
            Form.Field => op.On is null ? Reason.OutsideField : Reason.None,
            Form.Call => op.Target is { } target && op.On is null && target.IsRule ? Reason.CallsRule : Reason.None,
            Form.OtherPattern => Reason.CannotUsePattern,
            Form.OtherLoop => Reason.Unlimited,
            Form.Loop => TimesOf(op) < 0 || op.IsChanged ? Reason.Unlimited : Reason.None,
            Form.OtherStatement => Reason.OtherStatement,
            Form.Useless => Reason.Useless,
            Form.Declare => op.HasMethod ? Reason.RefVariable : op.Type is null && op.In.Kind == BodyKind.Function ? Reason.Type : Reason.None,
            Form.Count => op.IsChecked || op.IsLifted ? Reason.Operator : Reason.None,
            Form.Break => op.HasMore || (op.Next is null && op.Parent is { } section && section.Form == Form.Section) ? Reason.None : Reason.BreakInSwitch,
            _ => Reason.None,
        };
    }

    static Reason OfWhole(Ref<Body> body) =>
        body.Kind == BodyKind.Rule ? body.IsPlain ? Reason.None : Reason.RuleNotPlain
        : !body.IsPlain ? Reason.NotRowFunction : !body.HasResult ? Reason.NoResult : Reason.None;

    static Reason OfParameter(Ref<Operation> op) =>
        op.In.Kind == BodyKind.Rule ? op.Shape != Shape.Table || op.HasMethod ? Reason.NotTable : Reason.None
        : op.HasMethod ? Reason.ByReference : op.Type is null ? Reason.Type : Reason.None;

    /// <summary>What is missing in a rule once all of it has been seen.</summary>
    internal static Reason OfRule(Ref<Body> rule) =>
        rule.Kind != BodyKind.Rule ? Reason.None
        : rule.Root.A is null ? Reason.NotOneQuery
        : rule.IsUnknown ? Reason.NotCSharp
        : rule.Returns == Shape.Facts ? rule.Fact is null ? Reason.NotFact : Reason.None
        : rule.Returns == Shape.Bytes ? Reason.None : Reason.NoRule;

    // Loops.

    static bool Refers(Ref<Operation>? op, Ref<Variable> variable)
    {
        var at = op;
        for (var i = 0; i < 4; i++) at = at is { } known && known.Form == Form.Convert ? known.A : at;
        return at is { } found && found.Form == Form.Use && found.Variable == variable;
    }

    static bool IsWhole(Ref<Operation> op) => op.Form == Form.Constant && op.Type is { } type && (Making.IsInteger(type) || Making.IsEnum(type));

    /// <summary>What is added to the variable each time, or 0 if that is not known.</summary>
    internal static long StepOf(Ref<Operation> loop) =>
        loop.C is not { } step || step.A is not { } goal || goal.Variable != loop.Variable ? 0
        : step.Form == Form.Count ? step.Number
        : step.Form != Form.SetWith || step.B is not { } amount || !IsWhole(amount) ? 0
        : (BinaryOperatorKind)step.Number == BinaryOperatorKind.Add ? amount.Number
        : (BinaryOperatorKind)step.Number == BinaryOperatorKind.Subtract ? -amount.Number : 0;

    /// <summary>How often a loop runs, or -1 if that is not known or too often.</summary>
    internal static int TimesOf(Ref<Operation> loop)
    {
        if (loop.Variable is not { } variable || loop.Type is not { } type || !Making.IsInteger(type) || loop.A is not { } first || !IsWhole(first)) return -1;
        if (loop.B is not { } condition || condition.Form != Form.Binary || !Refers(condition.A, variable) || condition.B is not { } last || !IsWhole(last)) return -1;
        var step = StepOf(loop);
        if (step == 0) return -1;
        var kind = (BinaryOperatorKind)condition.Number;
        var isUp = step > 0;

        // How far it is to the limit in the direction of the steps.
        var far = isUp ? Arithmetic.SubtractSaturating(last.Number, first.Number) : Arithmetic.SubtractSaturating(first.Number, last.Number);
        var size = Math.Max(isUp ? step : Arithmetic.SubtractSaturating(0, step), 1);
        if (kind == BinaryOperatorKind.NotEquals) return far >= 0 && Arithmetic.Remainder(far, size, 0) == 0 ? Limited(Arithmetic.Divide(far, size, 0)) : -1;
        var hasLast = kind is BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThanOrEqual;
        var isBelow = kind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual;
        if (!hasLast && kind is not (BinaryOperatorKind.LessThan or BinaryOperatorKind.GreaterThan)) return -1;

        // Going away from the limit, it never begins or never ends.
        if (isBelow != isUp) return far < 0 || (hasLast && far == 0) ? -1 : 0;
        if (far < 0 || (!hasLast && far == 0)) return 0;
        return Limited(Arithmetic.AddSaturating(Arithmetic.Divide(hasLast ? far : far - 1, size, 0), 1));
    }

    static int Limited(long times) => times > LoopLimit ? -1 : (int)times;

    // Why there is no value though all parts have one.

    /// <summary>What is wrong with an operation that stands for nothing, whatever its parts stand for.</summary>
    internal static Reason WhyNothing(Ref<Operation> op) => op.Form switch
    {
        Form.Constant => op.Parent is { } text && Making.MemberOf(text) == Member.WriteText ? Reason.None : Reason.Type,
        Form.Null => op.Parent is { } pattern && pattern.Form == Form.Equal ? Reason.None : Reason.NoObjects,
        Form.Default => op.Type is null ? Reason.Type : Reason.MakesReference,
        Form.Use => op.Variable is { } variable && variable.By is null ? Reason.Outside : Reason.None,
        Form.Create => op.Target is not { } target ? Reason.None : target.Table is not null ? Reason.EveryColumn : target.IsStatic && op.Type is null ? Reason.Type : Reason.CannotCreate,
        Form.Call => op.On is null ? OfStaticCall(op) : Reason.None,
        _ => Reason.None,
    };

    static Reason OfStaticCall(Ref<Operation> op) =>
        op.Target is not { } target ? Reason.None
        : op.Shape == Shape.Write && target.Of == Shape.Write ? target.Member == Member.WriteText ? Reason.NotConstantText : Reason.CannotWrite
        : !target.IsOrdinary ? Reason.NotOrdinary
        : op.Shape == Shape.Write ? Reason.CannotSeeDescribed
        : target.Result is null && op.Type is null ? Reason.Type : Reason.CannotSee;

    /// <summary>The same for an operation with one part that matters.</summary>
    internal static Reason WhyNothingOf(Ref<Operation> op, Ref<Made> value) => op.Form switch
    {
        Form.Convert => op.Type is not { } to ? Reason.Type : value.Type is not { } from ? Reason.None
            : to.Form == TypeForm.Optional ? Reason.ConvertsOptional
            : from.Form == TypeForm.Optional ? Reason.MayBeMissing
            : !Making.IsNumber(to) || !Making.IsNumber(from) ? Reason.CannotConvert : Reason.CheckedConversion,
        Form.Unary => Reason.Operator,
        Form.With => Reason.CopiesOther,
        _ => Reason.None,
    };

    internal static Reason WhyNothingOn(Ref<Operation> op, Ref<Made> on) => op.Form switch
    {
        Form.Field => Reason.OutsideField,
        Form.Property => op.IsRows || op.IsExpanded || AsksRow(Making.MemberOf(op)) ? Reason.None : Making.MemberOf(op) == Member.NullableValue ? Reason.MayBeMissing : Reason.CannotUseProperty,
        Form.Call => op.IsRows || (op.IsExpanded && Making.TreeOf(op) != NodeKind.Absent) ? Reason.None
            : on.Kind != NodeKind.Grouped ? Reason.CannotCall
            : Making.CombiningOf(Making.MemberOf(op)) < 0 ? Reason.CannotUseHere : Reason.None,
        _ => Reason.None,
    };

    /// <summary>Whether a property is one that a reference to a row has.</summary>
    internal static bool AsksRow(Member member) => member is Member.ColumnOfRow or Member.FactOfRow or Member.NestingOfRow or Member.ByteOfRow;

    // Queries.

    static bool IsQuery(Shape shape) => shape is Shape.Query or Shape.Ordered or Shape.InOrder;

    /// <summary>What is wrong with something that a query goes on from, or with a step of it.</summary>
    internal static Reason OfRows(Ref<Operation> op)
    {
        if (op.Form == Form.Invalid) return Reason.None;
        var member = Making.MemberOf(op);
        if (op.Form == Form.Use) return op.Variable is not { } variable || variable.Table is not { } table ? Reason.NotQuery : IsLimited(table) && !IsBeforeRows(op) ? Reason.UnknownRows : Reason.None;
        if (op.Form == Form.Property) return member == Member.TableRows && op.On is { } on && on.Form == Form.Use ? Reason.None : Reason.NotQuery;
        if (op.Form != Form.Call || op.On is not { } before || op.Target is not { } target) return Reason.NotQuery;
        if (target.Of == Shape.Table) return before.Form != Form.Use ? Reason.NotOverTable : Making.TreeOf(op) == NodeKind.Absent ? Reason.CannotUseHere : Reason.None;
        if (!IsQuery(target.Of)) return Reason.CannotBegin;
        return IsStep(member) || (Making.IsWriting(member) && op.In.Returns == Shape.Bytes && op.In.Root.A == op) ? Reason.None : Reason.CannotUseHere;
    }

    static bool IsStep(Member member) =>
        Making.IsSort(member) || Making.IsNumbering(member) || member is Member.QueryWhere or Member.QuerySelect or Member.OrderedSelect or Member.QuerySelectMany or Member.QueryJoin or Member.QueryGroupBy;

    static bool IsBeforeRows(Ref<Operation> op) => op.Parent is { } parent && Making.MemberOf(parent) == Member.TableRows;

    internal static bool IsLimited(Ref<Rules.Declared> table) => table.IsFact && table.Limit > 0;

    /// <summary>What is wrong with what a second <c>from</c> goes through, whatever it stands for.</summary>
    internal static Reason OfExpanded(Ref<Operation> op) =>
        op.Shape == Shape.Table || Making.MemberOf(op) == Member.TableRows ? Reason.PairsAll
        : IsQuery(op.Shape) && Making.MemberOf(op) is not (Member.RangeRows or Member.RangeSolveSequence) ? Reason.QueryInQuery : Reason.None;

    // Parts that must be one value.

    static bool IsSingleInQuery(Ref<Operation> step) =>
        Making.MemberOf(step) == Member.QueryWhere || Making.IsSort(Making.MemberOf(step)) || Making.IsNumbering(Making.MemberOf(step)) || Making.TreeOf(step) != NodeKind.Absent
        || Making.CombiningOf(Making.MemberOf(step)) >= 0;

    /// <summary>Whether what an operation is in needs it to be one value.</summary>
    internal static bool MustBeSingle(Ref<Operation> op, Ref<Operation> whole) => whole.Form switch
    {
        Form.Unary or Form.Access or Form.With or Form.Equal or Form.Compared or Form.Set or Form.SetWith or Form.If or Form.Case => op.Form != Form.Block,
        Form.Return or Form.Declare => op.In.Kind == BodyKind.Function,
        Form.Binary => whole.Shape != Shape.Write,
        Form.Conditional or Form.Coalesce => whole.A == op,
        Form.Part => whole.Parent is { } copy && copy.Form == Form.With,
        Form.Create => whole.Target is { } made && made.Table is null,
        Form.Lambda => whole.Parent is { } step && IsSingleInQuery(step),
        Form.Call => whole.On != op && !op.IsRows && op.Form is not (Form.Lambda or Form.NotLambda),
        _ => false,
    };
}
