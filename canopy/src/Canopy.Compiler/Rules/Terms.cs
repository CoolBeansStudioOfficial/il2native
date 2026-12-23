using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>A part of a rule as it was given, with parts of its own. Those that it does not have are <see cref="NodeKind.Absent"/>, which has none.</summary>
/// <param name="Name">The column, field, function or constant it names.</param>
/// <param name="Number">
/// What else there is to say, such as the operation or a variable's number. For a constant 1 is true, 2 is false and 3 a zero.
/// </param>
[Table] public readonly partial record struct Formula(
    NodeKind Kind, Ref<Typed>? Type, Ref<Declared>? Table, Ref<Name>? Name, int Number, Ref<Formula>? A, Ref<Formula>? B, Ref<Formula>? C);

/// <summary>What a variable stands for.</summary>
[Table] public readonly partial record struct Meaning(Ref<Formula> Variable, Ref<Formula> Value);

/// <summary>Several rules that go over the same rows together.</summary>
[Table] public readonly partial record struct Merged(int Number);

/// <summary>What one rule makes of the rows that meet its condition.</summary>
[Table] public readonly partial record struct Making(Ref<Merged> In, Ref<Formula> Condition, Ref<Formula> Output);

/// <summary>
/// An expression, or a part of what a rule makes. Each different one is there once. It has no variables that stand for others, so two that
/// say the same are the same.
/// </summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct Term(
    NodeKind Kind, Ref<Typed>? Type, Ref<Declared>? Table, Ref<Name>? Name, int Number, Ref<Term>? A, Ref<Term>? B, Ref<Term>? C);

/// <summary>What says the same as a term in the simplest way. Its parts are the simplest already.</summary>
[Fact(Combine.Only)] public readonly partial record struct Simplest(Ref<Term> Term, Ref<Term> Other);

[Fact(Combine.Only)] public readonly partial record struct StandsFor(Ref<Formula> Variable, Ref<Formula> Value);

/// <summary>What a formula says, in the simplest way.</summary>
[Fact(Combine.Only)] public readonly partial record struct Says(Ref<Formula> Formula, Ref<Term> Term);

/// <summary>A term that says the same as another one and may have to be made.</summary>
[Fact(Combine.Any)] public readonly partial record struct Rewritten(
    Ref<Term> Term, NodeKind Kind, Ref<Typed>? Type, Ref<Name>? Name, int Number, Ref<Term> A, Ref<Term> B, Ref<Term> C);

/// <summary>How a term becomes simpler.</summary>
public enum Simpler
{
    /// <summary>It is simple.</summary>
    None,

    /// <summary>One of its parts says the same, or a part of its first part.</summary>
    A, B, C, FirstOfA,

    /// <summary>It is a constant.</summary>
    True, False,

    /// <summary>Another term says the same.</summary>
    Other,

    /// <summary>It is made of what the same question gives for two parts of what is asked.</summary>
    Both,

    /// <summary>The rest of a list is found first.</summary>
    Rest,
}

/// <summary>Turns formulas into terms.</summary>
[Stage(Reads = [typeof(Formula), typeof(Meaning), typeof(Typed), typeof(Declared), typeof(Name), typeof(Field)], Rules = [typeof(Simplifying)])]
public static class TermMaking
{
    [Rule] static Facts<StandsFor> Known(Table<Meaning> meanings) => from one in meanings select new StandsFor(one.Variable, one.Value);

    static bool IsBool(Ref<Typed>? type) => type is { } known && known.Form == TypeForm.Primitive && known.Primitive == Primitive.Bool;

    static bool IsPrimitive(Ref<Typed>? type) => type is { } known && known.Form == TypeForm.Primitive;

    static bool IsTrue(Ref<Term> term) => term.Kind == NodeKind.Const && term.Number == 1;

    static bool IsFalse(Ref<Term> term) => term.Kind == NodeKind.Const && term.Number == 2;

    /// <summary>How something becomes simpler whose parts are simple.</summary>
    internal static Simpler WayOf(NodeKind kind, Ref<Typed>? type, int number, Ref<Term> a, Ref<Term> b, Ref<Term> c) => kind switch
    {
        NodeKind.HasValue => a.Kind == NodeKind.Some ? Simpler.True : a.Kind == NodeKind.None ? Simpler.False : a.Kind == NodeKind.Choose ? Simpler.Both : Simpler.None,
        NodeKind.ValueOf => a.Kind == NodeKind.Some ? Simpler.FirstOfA : a.Kind == NodeKind.Choose && (IsNone(a.B) || IsNone(a.C)) ? Simpler.Other : Simpler.None,
        NodeKind.Unary => (UnaryKind)number != UnaryKind.Not ? Simpler.None
            : IsTrue(a) ? Simpler.False : IsFalse(a) ? Simpler.True : a.Kind == NodeKind.Unary && (UnaryKind)a.Number == UnaryKind.Not ? Simpler.FirstOfA : Simpler.None,
        NodeKind.Binary => !IsBool(type) ? Simpler.None
            : (BinaryKind)number == BinaryKind.And ? (IsTrue(a) ? Simpler.B : IsTrue(b) || a == b ? Simpler.A : IsFalse(a) || IsFalse(b) ? Simpler.False : Simpler.None)
            : (BinaryKind)number == BinaryKind.Or ? (IsFalse(a) ? Simpler.B : IsFalse(b) || a == b ? Simpler.A : IsTrue(a) || IsTrue(b) ? Simpler.True : Simpler.None)
            : Simpler.None,
        NodeKind.Convert => IsPrimitive(type) && a.Kind == NodeKind.Const && a.Number == 3 && IsPrimitive(a.Type) ? Simpler.Other : Simpler.None,
        NodeKind.Choose => IsTrue(a) || b == c ? Simpler.B : IsFalse(a) ? Simpler.C : !IsBool(type) ? Simpler.None : IsTrue(b) && IsFalse(c) ? Simpler.A : IsFalse(c) || IsTrue(b) ? Simpler.Other : Simpler.None,

        // Choices between pieces that are none.
        NodeKind.Items => a.Kind == NodeKind.ChoosePiece && (IsConstant(a.A) || a.B == a.C) ? Simpler.Other : Simpler.None,
        NodeKind.Append => a.Kind == NodeKind.Absent ? Simpler.B : Simpler.Rest,
        _ => Simpler.None,
    };

    static bool IsNone(Ref<Term>? term) => term is { } known && known.Kind == NodeKind.None;

    static bool IsConstant(Ref<Term>? term) => term is { } known && known.Kind == NodeKind.Const;

    static bool IsNo(Ref<Term>? term) => term is { } known && IsFalse(known);

    // The term that says the same, for Simpler.Other.

    internal static NodeKind OtherKind(NodeKind kind) => kind switch { NodeKind.Convert => NodeKind.Const, NodeKind.Choose => NodeKind.Binary, NodeKind.Items => NodeKind.Append, _ => kind };

    internal static int OtherNumber(NodeKind kind, Ref<Term> b) => kind switch { NodeKind.Convert => 3, NodeKind.Choose => IsTrue(b) ? (int)BinaryKind.Or : (int)BinaryKind.And, _ => 0 };

    internal static Ref<Name>? OtherName(NodeKind kind, Ref<Term> a) => kind == NodeKind.Convert ? a.Name : null;

    internal static Ref<Term>? OtherA(NodeKind kind, Ref<Term> a) => kind switch
    {
        NodeKind.ValueOf => IsNone(a.C) ? a.B : a.C,
        NodeKind.Convert => a.A,
        NodeKind.Items => IsNo(a.A) ? a.C : a.B,
        _ => a,
    };

    internal static Ref<Term>? OtherB(NodeKind kind, Ref<Term> a, Ref<Term> b, Ref<Term> c) => kind switch
    {
        NodeKind.Convert => a.B,
        NodeKind.Choose => IsTrue(b) ? c : b,
        _ => b,
    };

    /// <summary>The part, or part of a part, that says the same.</summary>
    internal static Ref<Term>? Part(Simpler way, Ref<Term> a, Ref<Term> b, Ref<Term> c) => way switch { Simpler.A => a, Simpler.B => b, Simpler.C => c, Simpler.FirstOfA => a.A, _ => null };
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Simplifying
{
    // Formulas.

    [Rule]
    static Facts<Term> Nothing(Table<Formula> formulas) =>
        from f in formulas.Rows where f.Kind == NodeKind.Absent select new Term(f.Kind, null, null, null, 0, null, null, null);

    [Rule]
    static Facts<Term> Said(Table<Formula> formulas) =>
        from f in formulas.Rows
        where f.StandsFor is null
        from a in f.A from b in f.B from c in f.C
        from x in a.Says from y in b.Says from z in c.Says
        select new Term(f.Kind, f.Type, f.Table, f.Name, f.Number, x, y, z);

    [Rule]
    static Facts<Says> SaysNothing(Table<Formula> formulas, Table<Term> terms) =>
        from t in terms.Rows where t.Kind == NodeKind.Absent join f in formulas.Rows on t.Kind equals f.Kind select new Says(f, t);

    [Rule] static Facts<Says> ByMeaning(Table<Formula> formulas) => from f in formulas.Rows from value in f.StandsFor from term in value.Says select new Says(f, term);

    [Rule]
    static Facts<Says> ByParts(Table<Formula> formulas, Table<Term> terms) =>
        from f in formulas.Rows
        where f.StandsFor is null
        from a in f.A from b in f.B from c in f.C
        from x in a.Says from y in b.Says from z in c.Says
        join t in terms.Rows on new { f.Kind, f.Type, f.Table, f.Name, f.Number, A = (Ref<Term>?)x, B = (Ref<Term>?)y, C = (Ref<Term>?)z } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        from simple in t.Simplest
        select new Says(f, simple);

    // Terms.

    [Rule] static Facts<Simplest> NothingItself(Table<Term> terms) => from t in terms.Rows where t.Kind == NodeKind.Absent select new Simplest(t, t);

    [Rule]
    static Facts<Simplest> Itself(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.None select new Simplest(t, t);

    [Rule]
    static Facts<Simplest> ItsPart(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        from part in TermMaking.Part(TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c), a, b, c)
        select new Simplest(t, part);

    [Rule]
    static Facts<Simplest> Constant(Table<Term> terms, Table<Term> others) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        let way = TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c)
        where way is Simpler.True or Simpler.False
        join known in others.Rows on new { Kind = NodeKind.Const, Number = way == Simpler.True ? 1 : 2 } equals new { known.Kind, known.Number }
        select new Simplest(t, known);

    // What a term becomes that is not there yet.

    [Rule]
    static Facts<Rewritten> Others(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Other
        from x in TermMaking.OtherA(t.Kind, a) from y in TermMaking.OtherB(t.Kind, a, b, c)
        join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind
        select new Rewritten(t, TermMaking.OtherKind(t.Kind), t.Type, TermMaking.OtherName(t.Kind, a), TermMaking.OtherNumber(t.Kind, b), x, y, nothing);

    // Whether there is a value in one of two is whether there is one in either, by the same condition.
    [Rule]
    static Facts<Term> AskFirst(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Both
        from x in a.B
        select new Term(t.Kind, t.Type, null, null, 0, x, b, c);

    [Rule]
    static Facts<Term> AskSecond(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Both
        from x in a.C
        select new Term(t.Kind, t.Type, null, null, 0, x, b, c);

    [Rule]
    static Facts<Rewritten> OfBoth(Table<Term> terms, Table<Term> firsts, Table<Term> seconds) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Both
        from condition in a.A from x in a.B from y in a.C
        join first in firsts.Rows on new { t.Kind, A = (Ref<Term>?)x } equals new { first.Kind, first.A }
        join second in seconds.Rows on new { t.Kind, A = (Ref<Term>?)y } equals new { second.Kind, second.A }
        from one in first.Simplest from other in second.Simplest
        select new Rewritten(t, NodeKind.Choose, t.Type, null, 0, condition, one, other);

    // Lists that are put together.
    [Rule]
    static Facts<Term> AskRest(Table<Term> terms) =>
        from t in terms.Rows where t.Kind == NodeKind.Append from a in t.A where a.Kind == NodeKind.Items from rest in a.B select new Term(t.Kind, null, null, null, 0, rest, t.B, t.C);

    [Rule]
    static Facts<Rewritten> OfRest(Table<Term> terms, Table<Term> others) =>
        from t in terms.Rows
        where t.Kind == NodeKind.Append
        from a in t.A
        where a.Kind == NodeKind.Items
        from first in a.A from rest in a.B from nothing in t.C
        join other in others.Rows on new { t.Kind, A = (Ref<Term>?)rest, t.B } equals new { other.Kind, other.A, other.B }
        from simple in other.Simplest
        select new Rewritten(t, NodeKind.Items, null, null, 0, first, simple, nothing);

    [Rule]
    static Facts<Term> Made(Table<Rewritten> all) => from one in all select new Term(one.Kind, one.Type, null, one.Name, one.Number, one.A, one.B, one.C);

    [Rule]
    static Facts<Simplest> ByOther(Table<Rewritten> all, Table<Term> terms) =>
        from one in all
        join t in terms.Rows on new { one.Kind, one.Type, Table = (Ref<Declared>?)null, one.Name, one.Number, A = (Ref<Term>?)one.A, B = (Ref<Term>?)one.B, C = (Ref<Term>?)one.C } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        from simple in t.Simplest
        select new Simplest(one.Term, simple);
}

/// <summary>A term of a pass, and what it is directly inside of. What a rule makes is inside of nothing.</summary>
/// <param name="Place">Which of its parts, or for what a rule makes twice the rule's number, and one more for the output.</param>
[Fact(Combine.Any)] public readonly partial record struct UsedIn(Ref<Merged> In, Ref<Term>? Of, int Place, Ref<Term> Part);

/// <summary>That something is part of a pass.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUsed(Ref<Merged> In, Ref<Term> Term);

/// <summary>In how many places of a pass a term is.</summary>
[Fact(Combine.Sum)] public readonly partial record struct Uses(Ref<Merged> In, Ref<Term> Term, long Times);

/// <summary>That a term uses the state that it is inside of, so that it means nothing elsewhere.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOpen(Ref<Term> Term);

/// <summary>One of the conditions that all must hold for a term to be true.</summary>
[Fact(Combine.Union)] public readonly partial record struct Asked(Ref<Term> Term, Ref<Term> Condition);

/// <summary>What a rule makes directly: a column of a fact, or something it writes.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMade(Ref<Making> Making, Ref<Term> Term);

/// <summary>That a value of what a rule makes is certainly in an optional value that the pass has.</summary>
[Fact(Combine.Min)] public readonly partial record struct IsIn(Ref<Making> Making, Ref<Term> Value, Ref<Term> Optional);

/// <summary>That an optional value has something that a rule does not ask for, so that it may be empty where the rule makes something.</summary>
[Fact(Combine.Union)] public readonly partial record struct MayBeEmpty(Ref<Making> Making, Ref<Term> Optional);

/// <summary>What is computed once and has a name.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNamed(Ref<Merged> In, Ref<Term> Term);

/// <summary>Finds what the rules of a pass share.</summary>
[Stage(Reads = [typeof(Formula), typeof(Merged), typeof(Making), typeof(Typed), typeof(Declared), typeof(Name), typeof(Field), typeof(Term), typeof(Says)], Rules = [typeof(Using), typeof(Opening), typeof(Asking), typeof(MakingDirectly)])]
public static class Sharing
{
    // What is made.

    [Rule]
    static Facts<UsedIn> OfUsed(Table<IsUsed> used) =>
        from one in used from part in one.Term.A where part.Kind != NodeKind.Absent select new UsedIn(one.In, one.Term, 0, part);

    [Rule]
    static Facts<UsedIn> OfUsedSecond(Table<IsUsed> used) =>
        from one in used from part in one.Term.B where part.Kind != NodeKind.Absent select new UsedIn(one.In, one.Term, 1, part);

    [Rule]
    static Facts<UsedIn> OfUsedThird(Table<IsUsed> used) =>
        from one in used from part in one.Term.C where part.Kind != NodeKind.Absent select new UsedIn(one.In, one.Term, 2, part);

    [Rule] static Facts<UsedIn> OfConditions(Table<Making> makings) => from making in makings.Rows from term in making.Condition.Says select new UsedIn(making.In, null, 0, term);

    [Rule]
    static Facts<Uses> Counted(Table<UsedIn> all) =>
        from one in all group one by new { one.In, one.Part } into places select new Uses(places.Key.In, places.Key.Part, places.Count());

    // Optional values that a rule finds what it makes in.

    /// <summary>What an optional value has where its condition holds, if it has nothing otherwise.</summary>
    static Ref<Term>? ValueIn(Ref<Term> term) =>
        term.Kind == NodeKind.Choose && term.B is { } some && some.Kind == NodeKind.Some && term.C is { } none && none.Kind == NodeKind.None && some.A is { } value && value.Kind is not (NodeKind.Local or NodeKind.Const) ? value : null;

    [Rule]
    static Facts<MayBeEmpty> Empty(Table<Making> makings, Table<IsUsed> used) =>
        from making in makings.Rows
        join one in used on making.In equals one.In
        where ValueIn(one.Term) is not null
        from condition in one.Term.A
        from asked in condition.Asked
        from own in making.Condition.Says
        where !own.Asked.Contains(asked)
        select new MayBeEmpty(making, one.Term);

    [Rule]
    static Facts<IsIn> Found(Table<IsUsed> used, Table<IsMade> made) =>
        from one in made
        join other in used on one.Making.In equals other.In
        where ValueIn(other.Term) == one.Term && !one.Making.MayBeEmpty.Contains(other.Term)
        select new IsIn(one.Making, one.Term, other.Term);

    // Names.

    /// <summary>Whether something is a value of its own that takes more than looking at it.</summary>
    static bool IsValue(NodeKind kind) => kind is not (NodeKind.Const or NodeKind.Local or NodeKind.None) && kind <= NodeKind.SetIsUnknown;

    [Rule]
    static Facts<IsNamed> Shared(Table<Uses> uses) => from one in uses where one.Times > 1 && IsValue(one.Term.Kind) && !one.Term.IsOpen select new IsNamed(one.In, one.Term);

    [Rule] static Facts<IsNamed> Optional(Table<IsIn> all) => from one in all select new IsNamed(one.Making.In, one.Optional);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Using
{
    [Rule] static Facts<IsUsed> Conditions(Table<Making> makings) => from making in makings.Rows from term in making.Condition.Says select new IsUsed(making.In, term);

    [Rule] static Facts<IsUsed> Outputs(Table<Making> makings) => from making in makings.Rows from term in making.Output.Says select new IsUsed(making.In, term);

    [Rule] static Facts<IsUsed> First(Table<IsUsed> used) => from one in used from part in one.Term.A where part.Kind != NodeKind.Absent select new IsUsed(one.In, part);

    [Rule] static Facts<IsUsed> Second(Table<IsUsed> used) => from one in used from part in one.Term.B where part.Kind != NodeKind.Absent select new IsUsed(one.In, part);

    [Rule] static Facts<IsUsed> Third(Table<IsUsed> used) => from one in used from part in one.Term.C where part.Kind != NodeKind.Absent select new IsUsed(one.In, part);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Opening
{
    /// <summary>The number of the variable that is the state before a row, inside what says the state after it.</summary>
    internal const int Here = -1;

    [Rule] static Facts<IsOpen> Itself(Table<Term> terms) => from t in terms.Rows where t.Kind == NodeKind.Local && t.Number == Here select new IsOpen(t);

    // What a state becomes has its own state before.
    static bool Closes(NodeKind kind) => kind is NodeKind.StateBefore or NodeKind.StateAfter;

    [Rule] static Facts<IsOpen> First(Table<Term> terms) => from t in terms.Rows from part in t.A where part.IsOpen select new IsOpen(t);

    [Rule] static Facts<IsOpen> Second(Table<Term> terms) => from t in terms.Rows where !Closes(t.Kind) from part in t.B where part.IsOpen select new IsOpen(t);

    [Rule] static Facts<IsOpen> Third(Table<Term> terms) => from t in terms.Rows from part in t.C where part.IsOpen select new IsOpen(t);
}

[Repeat(BoundedBy = "how many conditions there are")]
static class Asking
{
    static bool IsAnd(Ref<Term> term) => term.Kind == NodeKind.Binary && (BinaryKind)term.Number == BinaryKind.And;

    [Rule] static Facts<Asked> Itself(Table<Term> terms) => from t in terms.Rows where !IsAnd(t) select new Asked(t, t);

    [Rule] static Facts<Asked> First(Table<Term> terms) => from t in terms.Rows where IsAnd(t) from part in t.A from condition in part.Asked select new Asked(t, condition);

    [Rule] static Facts<Asked> Second(Table<Term> terms) => from t in terms.Rows where IsAnd(t) from part in t.B from condition in part.Asked select new Asked(t, condition);
}

[Repeat(BoundedBy = "how much a rule makes")]
static class MakingDirectly
{
    /// <summary>Whether something is made of what is in it, and not a value.</summary>
    static bool Holds(NodeKind kind) => kind is NodeKind.Emit or NodeKind.Items or NodeKind.WriteBytes or NodeKind.FixedPiece or NodeKind.LebPiece or NodeKind.RangePiece;

    [Rule] static Facts<IsMade> All(Table<Making> makings) => from making in makings.Rows from term in making.Output.Says select new IsMade(making, term);

    [Rule] static Facts<IsMade> First(Table<IsMade> made) => from one in made where Holds(one.Term.Kind) from part in one.Term.A select new IsMade(one.Making, part);

    [Rule] static Facts<IsMade> Second(Table<IsMade> made) => from one in made where Holds(one.Term.Kind) from part in one.Term.B select new IsMade(one.Making, part);
}

/// <summary>Puts the rules of each pass together, with what they share once.</summary>
[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Formula), typeof(Meaning), typeof(Merged), typeof(Making), typeof(byte)],
    Stages = [typeof(TermMaking), typeof(Sharing)],
    Outputs = [typeof(Term), typeof(Says), typeof(IsUsed), typeof(IsNamed), typeof(IsIn)])]
public static partial class RuleMerging;
