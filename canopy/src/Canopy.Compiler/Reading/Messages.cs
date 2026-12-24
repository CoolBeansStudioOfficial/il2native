using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

/// <summary>The words of every refusal.</summary>
static class Messages
{
    /// <summary>The number of the problem that a reason is one of. See <see cref="Problems"/>.</summary>
    internal static int ProblemOf(Reason reason) => reason switch
    {
        Reason.RuleNotPlain or Reason.NotTable or Reason.NotFact or Reason.NoRule => 1,
        Reason.ByReference or Reason.NoResult or Reason.AssignsInside or Reason.Outside or Reason.OutsideMember or Reason.OutsideField or Reason.CannotSee or Reason.CannotSeeDescribed or Reason.RefVariable
            or Reason.ChangesOther or Reason.Useless => 4,
        Reason.Division => 6,
        Reason.CallsItself or Reason.Unlimited => 7,
        Reason.TooManyStates or Reason.NotState or Reason.StateNotDeclared => 9,
        _ => 3,
    };

    static Write Of(Ref<Name> name) => Write.Bytes(name.Text);

    static Write Named(Ref<Operation> at) => at.Target is { } target ? Of(target.Name) : at.Variable is { } variable ? Of(variable.Name) : Of(at.In.Short);

    static Write Shown(Ref<Operation> at) => at.Target is { } target ? Of(target.Shown) : Write.Nothing;

    static Write WithContainer(Ref<Operation> at) => at.Target is { } target ? Of(target.In) + Write.Text(".") + Of(target.Name) : Write.Nothing;

    static Write Text(Ref<Operation> at, Reason reason, Ref<Name> word) => reason < Reason.Operator ? First(at, reason) : reason < Reason.NotQuery ? Second(reason) : Third(at, reason, word);

    static Write First(Ref<Operation> at, Reason reason) => reason switch
    {
        Reason.RuleNotPlain => Write.Text("A rule is a static method without type parameters."),
        Reason.NotTable => Write.Text("A rule's parameters are tables."),
        Reason.NotOneQuery => Write.Text("A rule is a single query. Give its parts names with let, or put logic in row functions."),
        Reason.NotFact => Write.Text("Rules produce facts. Mark the type with [Fact]."),
        Reason.NoRule => Write.Text("A rule returns Facts<T> or Bytes."),
        Reason.NotWriteBytes => Write.Text("A rule that returns Bytes ends with WriteBytes, after orderby."),
        Reason.NotRowFunction => Named(at) + Write.Text(" is not a row function. Row functions are ordinary static methods."),
        Reason.ByReference => Write.Text("Row functions take their arguments by value."),
        Reason.NoResult => Named(at) + Write.Text(" returns nothing, so it could only have side effects."),
        Reason.Forced => Write.Text("Rules cannot assume that a value is present. Use a second from, ?? or an is { } pattern."),
        Reason.SeveralValues => Write.Text("This stands for several values. Use one of its parts."),
        Reason.MayBeMissing => Write.Text("The value may be missing. Use a second from, ?? or an is { } pattern."),
        Reason.WrongType => Write.Text("This value has the wrong type here."),
        Reason.AssignsInside => Write.Text("Assignments are allowed only as statements of a row function."),
        Reason.Throws => Write.Text("Rules cannot throw. A row function always has a result."),
        Reason.QueryAsValue => Write.Text("A query cannot be used as a value. Give its result to another rule as a fact."),
        Reason.NoObjects => Write.Text("Rules have no strings or null objects. Text is a Range<byte>."),
        Reason.CannotUse => Write.Text("Rules cannot use this (") + (at.Text is { } kind ? Of(kind) : Write.Nothing)
            + Write.Text("). They have arithmetic, conditions, switch expressions, row functions and references."),
        Reason.MakesRange => Write.Text("Only Canopy creates ranges, so that they always refer to real rows."),
        Reason.MakesReference => Write.Text("Only Canopy creates references, so that they always refer to real rows."),
        Reason.Outside or Reason.OutsideMember => Named(at) + Write.Text(" is outside this rule. A rule sees only its own parameters."),
        Reason.OutsideField => Named(at) + Write.Text(" is outside this rule. Use a const, or give it to the rule in a table."),
        Reason.ConvertsByMethod => Write.Text("Rules cannot use conversions that a type defines."),
        Reason.ConvertsOptional => Write.Text("This conversion of an optional value is not available."),
        Reason.CannotConvert => Write.Text("Rules cannot convert to ") + Shown(at) + Write.Text("."),
        Reason.CheckedConversion => Write.Text("A checked conversion may throw. A row function always has a result."),
        Reason.EveryColumn => Write.Text("Give every column in the constructor."),
        Reason.CannotCreate => Write.Text("Rules cannot create ") + Shown(at) + Write.Text(". They have no objects, and create only facts and small structs."),
        Reason.CannotUseProperty => Write.Text("Rules cannot use ") + WithContainer(at) + Write.Text(" here."),
        Reason.CannotCall => Write.Text("Rules cannot call ") + WithContainer(at) + Write.Text(" here."),
        Reason.CallsRule => Named(at) + Write.Text(" is a rule. Read the facts it produces instead of calling it."),
        Reason.NotOrdinary => Named(at) + Write.Text(" is not a row function. Row functions are ordinary static methods without type parameters."),
        Reason.CannotSee => Write.Text("Rules have no side effects, and Canopy cannot see what ") + Shown(at)
            + Write.Text(" does. Call only row functions, Arithmetic, BitOperations, and Math.Min and Math.Max of whole numbers."),
        Reason.CannotSeeDescribed => Write.Text("Canopy cannot see what ") + Shown(at) + Write.Text(" describes. A library carries the descriptions that its own rules use."),
        Reason.CallsItself => Named(at) + Write.Text(" calls itself. Row functions cannot recurse."),
        _ => Write.Nothing,
    };

    static Write Second(Reason reason) => reason switch
    {
        Reason.Operator => Write.Text("This operator is not available in rules."),
        Reason.Checked => Write.Text("Checked arithmetic may throw. A row function always has a result."),
        Reason.ComputesWithMissing => Write.Text("A value may be missing. Use a second from, ?? or an is { } pattern before computing with it."),
        Reason.OperatorOfType => Write.Text("Rules cannot use operators that a type defines."),
        Reason.ComparesRows => Write.Text("Compare references to rows, not whole rows. Table.Rows gives references."),
        Reason.Division => Write.Text(
            "The divisor may be zero or -1. Use Arithmetic.Divide or Arithmetic.Remainder, which state the result for zero, or divide by a constant or by Math.Max(..., 1)."),
        Reason.CopiesOther => Write.Text("Only small structs can be copied with changes."),
        Reason.DifferentParts => Write.Text("Both sides must have the same parts."),
        Reason.NothingMatches => Write.Text("A switch expression throws when nothing matches. End it with _ => ..."),
        Reason.CannotUsePattern => Write.Text("Rules cannot use this pattern."),
        Reason.PatternOfSeveral => Write.Text("This pattern needs a single value."),
        Reason.RefVariable => Write.Text("Rules have no ref variables."),
        Reason.ChangesSet => Write.Text("A variable of a set keeps the set that it was given. Choose with ?: where it is declared, or return from each branch."),
        Reason.ReturnsSet => Write.Text("A row function cannot give back a set. Ask the set inside it, or choose the set where it is asked."),
        Reason.ChangesOther => Write.Text("Rules never change anything but their own variables."),
        Reason.CountsOther => Write.Text("Only integers can be counted up or down."),
        Reason.Unlimited => Write.Text("A loop needs a constant limit of at most ") + Texts.Decimal(Reasons.LoopLimit) + Write.Text(", as in for (var i = 0; i < 8; i++), and may not change its variable."),
        Reason.BreakInSwitch => Write.Text("Within a switch, break may only end a section."),
        Reason.Useless => Write.Text("This statement gives nothing back, so it could only have side effects."),
        Reason.OtherStatement => Write.Text("Row functions have locals, if, switch, return, and for loops with a constant limit."),
        Reason.DescribesOnly => Write.Text("A row function that describes bytes has variables that never change, if and return. Compute other values in a function of their own."),
        _ => Write.Nothing,
    };

    static Write Third(Ref<Operation> at, Reason reason, Ref<Name> word) => reason switch
    {
        Reason.NotQuery => Write.Text("A rule is a query over the tables it is given."),
        Reason.UnknownRows => Write.Text("Some sets of ") + Of(word) + Write.Text(" may be unknown, which its rows cannot show. Read them through the property of the row they belong to."),
        Reason.CannotBegin => Named(at) + Write.Text(" cannot begin a query. Expand a range with a second from."),
        Reason.CannotUseHere => Write.Text("Rules cannot use ") + Named(at) + Write.Text(" here."),
        Reason.NotOrdered => Write.Text("Order by integers, enums, bools and references. Separate several keys with commas."),
        Reason.PairsAll => Write.Text("This pairs every row with every other. Use join ... on ... equals ... instead."),
        Reason.QueryInQuery => Write.Text("A query inside a query is not available. Let another rule produce it as facts."),
        Reason.UnknownMembers => Write.Text("This set may be unknown, and only an unknown set of references can be gone through. Test it with Contains."),
        Reason.NotExpandable => Write.Text("A second from goes through a range, a set or an optional value."),
        Reason.NotOverTable => Write.Text("Trees are solved over a table given to the rule."),
        Reason.SeveralSequences => Write.Text("Several columns are ranges of ") + Of(word) + Write.Text(": "),
        Reason.NotSelected => Write.Text("Select the new fact itself, as in select new Live(method)."),
        Reason.ColumnOfSeveral => Write.Text("The column ") + Of(word) + Write.Text(" needs a single value."),
        Reason.NotKey => Write.Text("Keys are integers, bools, enums, references, ranges and small structs of these."),
        Reason.NeedsLambda => Write.Text("Write a lambda here, so that Canopy can read it."),
        Reason.LambdaIsMore => Write.Text("A lambda in a rule is one expression. Put longer logic in a row function."),
        Reason.NotTotalled => Named(at) + Write.Text(" needs integers, enums or references."),
        Reason.NotDescribed => Write.Text("Describe a row's bytes with Write, + and conditions, or with a row function that does."),
        Reason.NotConstantText => Write.Text("Write.Text takes a constant text. Text of a table is Write.Bytes."),
        Reason.CannotWrite => Write.Text("Rules cannot use Write.") + Named(at) + Write.Text("."),
        Reason.TooManyStates => Write.Text("The state has ") + Texts.Decimal(StatesAt(at)) + Write.Text(" values, and each multiplies the work. At most ") + Texts.Decimal(Reasons.StateLimit)
            + Write.Text(" are allowed. Split it into independent facts."),
        Reason.NotState => Write.Text("A tree's state is an enum, a bool or a small struct of them. For a larger state, use Follow."),
        Reason.StateNotDeclared => Write.Text("The state could become a ") + Of(word) + Write.Text(" that is not declared. Name each result, as in condition ? ") + Of(word) + Write.Text(".A : ") + Of(word) + Write.Text(".B."),
        _ => Write.Nothing,
    };

    static int StatesAt(Ref<Operation> at) => at.Parent is { } tree ? (int)(tree.StatesIn ?? 0) : 0;

    /// <summary>What a part of a message says. A byte that no text has ends each message.</summary>
    internal static Write PartOf(Ref<Operation> at, Reason reason, Ref<Name> word, int part, Ref<RangeColumn>? column) => part switch
    {
        0 => Text(at, reason, word),
        1 => Column(column),
        _ => (reason == Reason.SeveralSequences ? Write.Text(". Expand the one you mean with a second from, and solve over that range.") : Write.Nothing) + Write.Byte(0),
    };

    static Write Column(Ref<RangeColumn>? column)
    {
        if (column is not { } known) return Write.Nothing;
        return (known.Of.FirstRange == known ? Write.Nothing : Write.Text(", ")) + Of(known.Short) + Write.Text(".") + Of(known.Column.Name);
    }
}
