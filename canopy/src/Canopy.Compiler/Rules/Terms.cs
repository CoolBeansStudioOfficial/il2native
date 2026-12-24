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
/// <param name="Of">The rule, if it is one whose facts may be replaced. Otherwise the condition and the output are given.</param>
[Table] public readonly partial record struct Making(Ref<Merged> In, Ref<Law>? Of, Ref<Formula>? Condition, Ref<Formula>? Output);

/// <summary>
/// An expression, or a part of what a rule makes. Each different one is there once. It has no variables that stand for others, so two that
/// say the same are the same.
/// </summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct Term(
    NodeKind Kind, Ref<Typed>? Type, Ref<Declared>? Table, Ref<Name>? Name, int Number, Ref<Term>? A, Ref<Term>? B, Ref<Term>? C);

/// <summary>What says the same as a term in the simplest way. Its parts are the simplest already.</summary>
[Fact(Combine.Only)] public readonly partial record struct Simplest(Ref<Term> Term, Ref<Term> Other);

/// <summary>What a formula says where it is, in the simplest way.</summary>
[Fact(Combine.Only)] public readonly partial record struct Says(Ref<Meant> Formula, Ref<Term> Term);

/// <summary>That a formula says what its parts say together. A fact that is replaced does not.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBuilt(Ref<Meant> Formula);

/// <summary>Whether a fact is no longer made, because everyone who reads it computes it.</summary>
[Fact(Combine.Only)] public readonly partial record struct IsDissolved(Ref<Declared> Fact, bool Is);

/// <summary>What the value of a fact is put together from. A step of it is there under its number and <see cref="GatheredPart.Step"/>.</summary>
public enum GatheredPart
{
    /// <summary>There is no such part.</summary>
    Nothing,

    /// <summary>The condition under which a rule makes the fact, and the value that it gives then.</summary>
    Exists, Value,

    /// <summary>What the rules before it make of it together.</summary>
    Before,

    Step = 16,
}

/// <summary>The type of what a step gives.</summary>
public enum GatheredType { Truth, Value, Optional, Long }

/// <summary>How a step puts something together. If its kind is absent, there is no such step.</summary>
public readonly record struct Recipe(NodeKind Kind, GatheredType Type, int Number, GatheredPart A, GatheredPart B, GatheredPart C);

/// <summary>What a rule has for the value of its fact.</summary>
[Fact(Combine.Only)] public readonly partial record struct GatheredIs(Ref<Law> Law, GatheredPart What, Ref<Term> Term);

/// <summary>The parts of a step, which may have to be made and may become simpler.</summary>
[Fact(Combine.Any)] public readonly partial record struct GatheredParts(Ref<Law> Law, int Step, NodeKind Kind, Ref<Typed> Type, Ref<Name>? Name, int Number, Ref<Term> A, Ref<Term> B, Ref<Term> C);

/// <summary>What reading a fact gives, by its rules.</summary>
[Fact(Combine.Only)] public readonly partial record struct ValueSays(Ref<Declared> Fact, Ref<Term> Term);

/// <summary>That it matters how much a term is.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsWeighed(Ref<Term> Term);

/// <summary>How much a term is, written out.</summary>
/// <param name="HasMore">Whether it reads more than two different things.</param>
/// <param name="HasOuter">Whether it uses the outer one of the rows' variables.</param>
/// <param name="Carries">Whether it uses anything that other rows give.</param>
public readonly record struct Weight(int Size, bool HasMore, bool HasOuter, bool Carries);

[Fact(Combine.Only)] public readonly partial record struct WeightOf(Ref<Term> Term, Weight Weight);

/// <summary>The first and the second of the different columns and facts that a term reads, or what is absent.</summary>
[Fact(Combine.Only)] public readonly partial record struct ReadsFirst(Ref<Term> Term, Ref<Term> Read);

[Fact(Combine.Only)] public readonly partial record struct ReadsSecond(Ref<Term> Term, Ref<Term> Read);

/// <summary>That another value is wanted in place of a variable of a term.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsPut(Ref<Term> Term, int Variable, Ref<Term> Value);

/// <summary>The term with that value.</summary>
[Fact(Combine.Only)] public readonly partial record struct Put(Ref<Term> Term, int Variable, Ref<Term> Value, Ref<Term> Is);

/// <summary>The parts of that term, which may have to be made and may become simpler.</summary>
[Fact(Combine.Any)] public readonly partial record struct PutParts(
    Ref<Term> Term, int Variable, Ref<Term> Value, NodeKind Kind, Ref<Typed>? Type, Ref<Declared>? Table, Ref<Name>? Name, int Number, Ref<Term> A, Ref<Term> B, Ref<Term> C);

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
[Stage(
    Reads = [
        typeof(Formula), typeof(Typed), typeof(Declared), typeof(Name), typeof(Field), typeof(Law), typeof(Route), typeof(Removable), typeof(Placeholder), typeof(Meant), typeof(MeantA), typeof(MeantB),
        typeof(MeantC), typeof(MeantBy), typeof(ReadHow), typeof(IsNeeded), typeof(IsReadElsewhere), typeof(CanBeSaid), typeof(MakerPlace), typeof(FirstLaw), typeof(LastLaw), typeof(ValueStep), typeof(AsRemovable), typeof(StandsFor), typeof(HoldsPlaceOf)],
    Rules = [typeof(Simplifying)])]
public static class TermMaking
{
    /// <summary>From which number on variables are the outer ones of rows that are gone over in the ranges of others.</summary>
    internal const int OuterVariables = 1 << 28;

    /// <summary>The most that a definition may be to be computed again wherever it is read.</summary>
    const int Small = 48;

    internal static bool IsSmall(Weight weight) => weight.Size <= Small && !weight.HasMore && !weight.HasOuter && !weight.Carries;

    static bool Reads(NodeKind kind) => kind is NodeKind.ColumnOf or NodeKind.FactOf;

    /// <summary>What a term weighs with its parts. A call stands for a function that no one has looked into.</summary>
    internal static Weight WeightWith(Ref<Term> term, Weight a, Weight b, Weight c, bool hasMore) => new(
        Math.Min(1 << 20, a.Size + b.Size + c.Size + (term.Kind <= NodeKind.SetIsUnknown ? 1 : 0) + (term.Kind == NodeKind.Call ? Small : 0)),
        hasMore || a.HasMore || b.HasMore || c.HasMore,
        a.HasOuter || b.HasOuter || c.HasOuter || (term.Kind == NodeKind.Local && term.Number >= OuterVariables),
        a.Carries || b.Carries || c.Carries || term.Kind is NodeKind.CarriedTotal or NodeKind.StateBefore or NodeKind.StateAfter or NodeKind.Climbed);

    static bool Is(Ref<Term> read) => read.Kind != NodeKind.Absent;

    /// <summary>The first thing that is read, of the term itself and of what its parts read.</summary>
    internal static Ref<Term> FirstOf(Ref<Term> term, Ref<Term> a, Ref<Term> b, Ref<Term> c) => Reads(term.Kind) ? term : Is(a) ? a : Is(b) ? b : c;

    static bool IsNew(Ref<Term> read, Ref<Term> first) => Is(read) && read != first;

    /// <summary>The next one that is different.</summary>
    internal static Ref<Term> SecondOf(Ref<Term> first, Ref<Term> a, Ref<Term> a2, Ref<Term> b, Ref<Term> b2, Ref<Term> c, Ref<Term> c2) =>
        IsNew(a, first) ? a : IsNew(a2, first) ? a2 : IsNew(b, first) ? b : IsNew(b2, first) ? b2 : IsNew(c, first) ? c : IsNew(c2, first) ? c2 : c.Kind == NodeKind.Absent ? c : Nothing(c2, first);

    static Ref<Term> Nothing(Ref<Term> one, Ref<Term> other) => one.Kind == NodeKind.Absent ? one : other;

    static bool IsThird(Ref<Term> read, Ref<Term> first, Ref<Term> second) => IsNew(read, first) && read != second;

    internal static bool HasThird(Ref<Term> first, Ref<Term> second, Ref<Term> a, Ref<Term> a2, Ref<Term> b, Ref<Term> b2, Ref<Term> c, Ref<Term> c2) =>
        IsThird(a, first, second) || IsThird(a2, first, second) || IsThird(b, first, second) || IsThird(b2, first, second) || IsThird(c, first, second) || IsThird(c2, first, second);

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

    // What reading a fact gives. Each of its rules adds to what those before it give: a flag that is true for one of them, a flag that all
    // agree on, a total, or a value that may not be there.

    static Recipe Of(NodeKind kind, GatheredType type, int number, GatheredPart a, GatheredPart b, GatheredPart c) => new(kind, type, number, a, b, c);

    static Recipe Join(BinaryKind kind, GatheredType type, GatheredPart a, GatheredPart b) => Of(NodeKind.Binary, type, (int)kind, a, b, GatheredPart.Nothing);

    static Recipe One(NodeKind kind, GatheredType type, GatheredPart a) => Of(kind, type, 0, a, GatheredPart.Nothing, GatheredPart.Nothing);

    static GatheredPart At(int step) => GatheredPart.Step + step;

    static Recipe None() => One(NodeKind.Absent, GatheredType.Truth, GatheredPart.Nothing);

    internal static Recipe RecipeOf(Combining combine, bool isFirst, int step) => combine switch
    {
        Combining.Any => step == 0 ? Join(BinaryKind.And, GatheredType.Truth, GatheredPart.Exists, GatheredPart.Value) : step == 1 && !isFirst ? Join(BinaryKind.Or, GatheredType.Truth, GatheredPart.Before, At(0)) : None(),
        Combining.All => step switch
        {
            0 => Of(NodeKind.Unary, GatheredType.Truth, (int)UnaryKind.Not, GatheredPart.Exists, GatheredPart.Nothing, GatheredPart.Nothing),
            1 => Join(BinaryKind.Or, GatheredType.Truth, At(0), GatheredPart.Value),
            2 when !isFirst => Join(BinaryKind.And, GatheredType.Truth, GatheredPart.Before, At(1)),
            _ => None(),
        },
        Combining.Sum => step switch
        {
            0 => One(NodeKind.Convert, GatheredType.Long, GatheredPart.Value),
            1 => Of(NodeKind.Const, GatheredType.Long, 3, GatheredPart.Nothing, GatheredPart.Nothing, GatheredPart.Nothing),
            2 => Of(NodeKind.Choose, GatheredType.Long, 0, GatheredPart.Exists, At(0), At(1)),
            3 when !isFirst => Join(BinaryKind.Add, GatheredType.Long, GatheredPart.Before, At(2)),
            4 => One(NodeKind.Convert, GatheredType.Value, isFirst ? At(2) : At(3)),
            _ => None(),
        },
        _ => step switch
        {
            0 => One(NodeKind.Some, GatheredType.Optional, GatheredPart.Value),
            1 => One(NodeKind.None, GatheredType.Optional, GatheredPart.Nothing),
            2 => Of(NodeKind.Choose, GatheredType.Optional, 0, GatheredPart.Exists, At(0), At(1)),
            3 when !isFirst => One(NodeKind.HasValue, GatheredType.Truth, GatheredPart.Before),
            4 when !isFirst => One(NodeKind.HasValue, GatheredType.Truth, At(2)),
            5 when !isFirst => One(NodeKind.ValueOf, GatheredType.Value, GatheredPart.Before),
            6 when !isFirst => One(NodeKind.ValueOf, GatheredType.Value, At(2)),
            7 when !isFirst => Join(combine == Combining.Min ? BinaryKind.Min : BinaryKind.Max, GatheredType.Value, At(5), At(6)),
            8 when !isFirst => One(NodeKind.Some, GatheredType.Optional, At(7)),
            9 when !isFirst => Of(NodeKind.Choose, GatheredType.Optional, 0, At(4), At(8), GatheredPart.Before),
            10 when !isFirst => Of(NodeKind.Choose, GatheredType.Optional, 0, At(3), At(9), At(2)),
            _ => None(),
        },
    };

    /// <summary>The step that has what a rule and those before it give together.</summary>
    internal static GatheredPart SumOf(Combining combine, bool isFirst) => At(combine switch { Combining.Any => isFirst ? 0 : 1, Combining.All => isFirst ? 1 : 2, Combining.Sum => isFirst ? 2 : 3, _ => isFirst ? 2 : 10 });

    /// <summary>The step that has what reading the fact gives, for its last rule.</summary>
    internal static GatheredPart ResultOf(Combining combine, bool isFirst) => combine == Combining.Sum ? At(4) : SumOf(combine, isFirst);

    internal static Ref<Typed> TypeOf(Ref<Removable> fact, GatheredType type) => type switch { GatheredType.Truth => fact.Truth, GatheredType.Value => fact.Value, GatheredType.Optional => fact.Optional, _ => fact.Long };

    /// <summary>The part, or part of a part, that says the same.</summary>
    internal static Ref<Term>? Part(Simpler way, Ref<Term> a, Ref<Term> b, Ref<Term> c) => way switch { Simpler.A => a, Simpler.B => b, Simpler.C => c, Simpler.FirstOfA => a.A, _ => null };
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Simplifying
{
    // Formulas.

    [Rule] static Facts<Term> Nothing(Table<Meant> all) => from one in all.Rows where one.Formula.Kind == NodeKind.Absent select new Term(NodeKind.Absent, null, null, null, 0, null, null, null);

    [Rule]
    static Facts<Says> SaysNothing(Table<Meant> all, Table<Term> terms) =>
        from t in terms.Rows where t.Kind == NodeKind.Absent join one in all.Rows on t.Kind equals one.Formula.Kind select new Says(one, t);

    [Rule]
    static Facts<IsBuilt> Built(Table<Meant> all) =>
        from one in all.Rows
        where Weighing.IsMadeOfParts(one.Formula) && one.Formula.Kind != NodeKind.Absent && (one.ReadHow is null || one.ReadHow == WayToFact.Reads)
        select new IsBuilt(one);

    [Rule]
    static Facts<Term> Said(Table<Meant> all) =>
        from one in all.Rows
        where one.IsBuilt
        from a in one.MeantA from b in one.MeantB from c in one.MeantC
        from x in a.Says from y in b.Says from z in c.Says
        select new Term(one.Formula.Kind, one.Formula.Type, one.Formula.Table, one.Formula.Name, one.Formula.Number, x, y, z);

    [Rule]
    static Facts<Says> ByParts(Table<Meant> all, Table<Term> terms) =>
        from one in all.Rows
        where one.IsBuilt
        let f = one.Formula
        from a in one.MeantA from b in one.MeantB from c in one.MeantC
        from x in a.Says from y in b.Says from z in c.Says
        join t in terms.Rows on new { f.Kind, f.Type, f.Table, f.Name, f.Number, A = (Ref<Term>?)x, B = (Ref<Term>?)y, C = (Ref<Term>?)z } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        from simple in t.Simplest
        select new Says(one, simple);

    [Rule] static Facts<Says> ByMeaning(Table<Meant> all) => from one in all.Rows from value in one.MeantBy from term in value.Says select new Says(one, term);

    // What reading a fact gives.

    [Rule]
    static Facts<GatheredIs> Conditions(Table<Meant> all) =>
        from one in all.Rows
        from place in one.Formula.HoldsPlaceOf
        from fact in place.Of.Fact
        where fact.CanBeSaid && Weighing.IsOfValue(place, fact)
        from term in one.Says
        select new GatheredIs(place.Of, place.Place == Weighing.OfCondition ? GatheredPart.Exists : GatheredPart.Value, term);

    /// <summary>A fact without a value is one that is so.</summary>
    [Rule]
    static Facts<GatheredIs> Truths(Table<Law> laws, Table<Term> terms) =>
        from law in laws.Rows
        from fact in law.Fact
        where fact.CanBeSaid && fact.Keys == fact.Columns.Count
        join truth in terms.Rows on new { Kind = NodeKind.Const, Number = 1 } equals new { truth.Kind, truth.Number }
        select new GatheredIs(law, GatheredPart.Value, truth);

    [Rule]
    static Facts<GatheredIs> Nothings(Table<Law> laws, Table<Term> terms) =>
        from law in laws.Rows from fact in law.Fact where fact.CanBeSaid join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind select new GatheredIs(law, GatheredPart.Nothing, nothing);

    [Rule]
    static Facts<GatheredIs> Befores(Table<Law> laws, Table<MakerPlace> places, Table<GatheredIs> all) =>
        from law in laws.Rows
        from fact in law.Fact
        where fact.CanBeSaid && fact.FirstLaw != law
        from place in law.MakerPlace
        join before in places on place - 1 equals before.Place
        join one in all on new { before.Law, What = TermMaking.SumOf(fact.Combine, before.Law == fact.FirstLaw) } equals new { one.Law, one.What }
        select new GatheredIs(law, GatheredPart.Before, one.Term);

    [Rule]
    static Facts<GatheredParts> Steps(Table<Law> laws, Table<GatheredIs> firsts, Table<GatheredIs> seconds, Table<GatheredIs> thirds) =>
        from law in laws.Rows
        from fact in law.Fact
        where fact.CanBeSaid
        from known in fact.AsRemovable
        from step in known.Steps.Rows
        let recipe = TermMaking.RecipeOf(fact.Combine, law == fact.FirstLaw, step.Number)
        where recipe.Kind != NodeKind.Absent
        join a in firsts on new { Law = law, What = recipe.A } equals new { a.Law, a.What }
        join b in seconds on new { Law = law, What = recipe.B } equals new { b.Law, b.What }
        join c in thirds on new { Law = law, What = recipe.C } equals new { c.Law, c.What }
        select new GatheredParts(law, step.Number, recipe.Kind, TermMaking.TypeOf(known, recipe.Type), recipe.Kind == NodeKind.Const ? known.Zero : null, recipe.Number, a.Term, b.Term, c.Term);

    [Rule] static Facts<Term> StepMade(Table<GatheredParts> all) => from one in all select new Term(one.Kind, one.Type, null, one.Name, one.Number, one.A, one.B, one.C);

    [Rule]
    static Facts<GatheredIs> StepDone(Table<GatheredParts> all, Table<Term> terms) =>
        from one in all
        join t in terms.Rows on new { one.Kind, Type = (Ref<Typed>?)one.Type, Table = (Ref<Declared>?)null, one.Name, one.Number, A = (Ref<Term>?)one.A, B = (Ref<Term>?)one.B, C = (Ref<Term>?)one.C } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        from simple in t.Simplest
        select new GatheredIs(one.Law, GatheredPart.Step + one.Step, simple);

    [Rule]
    static Facts<ValueSays> Results(Table<GatheredIs> all) =>
        from one in all from fact in one.Law.Fact where fact.LastLaw == one.Law && one.What == TermMaking.ResultOf(fact.Combine, fact.FirstLaw == one.Law) select new ValueSays(fact, one.Term);

    // Facts that are replaced by what they are made from.

    [Rule]
    static Facts<Says> OfOwnRow(Table<ReadHow> all) =>
        from one in all where one.How == WayToFact.IsOwn from fact in one.Read.Formula.Table from term in fact.ValueSays select new Says(one.Read, term);

    [Rule] static Facts<IsDissolved> Stays(Table<Removable> all) => from one in all where one.Fact.IsNeeded select new IsDissolved(one.Fact, false);

    [Rule] static Facts<IsDissolved> Goes(Table<Removable> all) => from one in all where !one.Fact.IsNeeded && !one.Fact.IsReadElsewhere select new IsDissolved(one.Fact, true);

    [Rule]
    static Facts<IsDissolved> GoesIfSmall(Table<Removable> all) =>
        from one in all
        where !one.Fact.IsNeeded && one.Fact.IsReadElsewhere
        from term in one.Fact.ValueSays from weight in term.WeightOf
        select new IsDissolved(one.Fact, TermMaking.IsSmall(weight));

    [Rule]
    static Facts<IsBuilt> ReadAfterAll(Table<ReadHow> all) =>
        from one in all where one.How == WayToFact.Elsewhere from fact in one.Read.Formula.Table from isGone in fact.IsDissolved where !isGone select new IsBuilt(one.Read);

    [Rule]
    static Facts<IsPut> AskElsewhere(Table<ReadHow> all) =>
        from one in all
        where one.How == WayToFact.Elsewhere
        from fact in one.Read.Formula.Table from isGone in fact.IsDissolved
        where isGone
        from known in fact.AsRemovable from variable in known.Row
        from term in fact.ValueSays from part in one.Read.MeantA from row in part.Says
        select new IsPut(term, variable.Number, row);

    [Rule]
    static Facts<Says> OfOtherRow(Table<ReadHow> all, Table<Put> put) =>
        from one in all
        where one.How == WayToFact.Elsewhere
        from fact in one.Read.Formula.Table from isGone in fact.IsDissolved
        where isGone
        from known in fact.AsRemovable from variable in known.Row
        from term in fact.ValueSays from part in one.Read.MeantA from row in part.Says
        join made in put on new { Term = term, Variable = variable.Number, Value = row } equals new { made.Term, made.Variable, made.Value }
        select new Says(one.Read, made.Is);

    // How much definitions are.

    [Rule]
    static Facts<IsWeighed> Weighed(Table<ReadHow> all) =>
        from one in all where one.How != WayToFact.Reads from fact in one.Read.Formula.Table from term in fact.ValueSays select new IsWeighed(term);

    [Rule] static Facts<IsWeighed> WeighedA(Table<IsWeighed> all) => from one in all from part in one.Term.A select new IsWeighed(part);

    [Rule] static Facts<IsWeighed> WeighedB(Table<IsWeighed> all) => from one in all from part in one.Term.B select new IsWeighed(part);

    [Rule] static Facts<IsWeighed> WeighedC(Table<IsWeighed> all) => from one in all from part in one.Term.C select new IsWeighed(part);

    [Rule] static Facts<ReadsFirst> NothingFirst(Table<IsWeighed> all) => from one in all where one.Term.Kind == NodeKind.Absent select new ReadsFirst(one.Term, one.Term);

    [Rule] static Facts<ReadsSecond> NothingSecond(Table<IsWeighed> all) => from one in all where one.Term.Kind == NodeKind.Absent select new ReadsSecond(one.Term, one.Term);

    [Rule] static Facts<WeightOf> NothingWeighs(Table<IsWeighed> all) => from one in all where one.Term.Kind == NodeKind.Absent select new WeightOf(one.Term, new Weight(0, false, false, false));

    [Rule]
    static Facts<ReadsFirst> FirstRead(Table<IsWeighed> all) =>
        from one in all from a in one.Term.A from b in one.Term.B from c in one.Term.C
        from x in a.ReadsFirst from y in b.ReadsFirst from z in c.ReadsFirst
        select new ReadsFirst(one.Term, TermMaking.FirstOf(one.Term, x, y, z));

    [Rule]
    static Facts<ReadsSecond> SecondRead(Table<IsWeighed> all) =>
        from one in all from a in one.Term.A from b in one.Term.B from c in one.Term.C
        from first in one.Term.ReadsFirst
        from x in a.ReadsFirst from x2 in a.ReadsSecond from y in b.ReadsFirst from y2 in b.ReadsSecond from z in c.ReadsFirst from z2 in c.ReadsSecond
        select new ReadsSecond(one.Term, TermMaking.SecondOf(first, x, x2, y, y2, z, z2));

    [Rule]
    static Facts<WeightOf> Weighs(Table<IsWeighed> all) =>
        from one in all from a in one.Term.A from b in one.Term.B from c in one.Term.C
        from first in one.Term.ReadsFirst from second in one.Term.ReadsSecond
        from x in a.ReadsFirst from x2 in a.ReadsSecond from y in b.ReadsFirst from y2 in b.ReadsSecond from z in c.ReadsFirst from z2 in c.ReadsSecond
        from u in a.WeightOf from v in b.WeightOf from w in c.WeightOf
        select new WeightOf(one.Term, TermMaking.WeightWith(one.Term, u, v, w, TermMaking.HasThird(first, second, x, x2, y, y2, z, z2)));

    // Another value in place of a variable.

    static bool IsIt(Ref<Term> term, int variable) => term.Kind == NodeKind.Local && term.Number == variable;

    [Rule] static Facts<Put> PutHere(Table<IsPut> all) => from one in all where IsIt(one.Term, one.Variable) select new Put(one.Term, one.Variable, one.Value, one.Value);

    [Rule] static Facts<Put> PutNowhere(Table<IsPut> all) => from one in all where one.Term.Kind == NodeKind.Absent select new Put(one.Term, one.Variable, one.Value, one.Term);

    [Rule] static Facts<IsPut> PutInA(Table<IsPut> all) => from one in all where !IsIt(one.Term, one.Variable) from part in one.Term.A select new IsPut(part, one.Variable, one.Value);

    [Rule] static Facts<IsPut> PutInB(Table<IsPut> all) => from one in all where !IsIt(one.Term, one.Variable) from part in one.Term.B select new IsPut(part, one.Variable, one.Value);

    [Rule] static Facts<IsPut> PutInC(Table<IsPut> all) => from one in all where !IsIt(one.Term, one.Variable) from part in one.Term.C select new IsPut(part, one.Variable, one.Value);

    [Rule]
    static Facts<PutParts> PutInAll(Table<IsPut> all, Table<Put> firsts, Table<Put> seconds, Table<Put> thirds) =>
        from one in all
        where !IsIt(one.Term, one.Variable)
        from a in one.Term.A from b in one.Term.B from c in one.Term.C
        join x in firsts on new { Term = a, one.Variable, one.Value } equals new { x.Term, x.Variable, x.Value }
        join y in seconds on new { Term = b, one.Variable, one.Value } equals new { y.Term, y.Variable, y.Value }
        join z in thirds on new { Term = c, one.Variable, one.Value } equals new { z.Term, z.Variable, z.Value }
        select new PutParts(one.Term, one.Variable, one.Value, one.Term.Kind, one.Term.Type, one.Term.Table, one.Term.Name, one.Term.Number, x.Is, y.Is, z.Is);

    [Rule] static Facts<Term> PutMade(Table<PutParts> all) => from one in all select new Term(one.Kind, one.Type, one.Table, one.Name, one.Number, one.A, one.B, one.C);

    [Rule]
    static Facts<Put> PutDone(Table<PutParts> all, Table<Term> terms) =>
        from one in all
        join t in terms.Rows on new { one.Kind, one.Type, one.Table, one.Name, one.Number, A = (Ref<Term>?)one.A, B = (Ref<Term>?)one.B, C = (Ref<Term>?)one.C } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        from simple in t.Simplest
        select new Put(one.Term, one.Variable, one.Value, simple);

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

/// <summary>What a rule asks of its rows, and what it makes of them.</summary>
[Fact(Combine.Only)] public readonly partial record struct ConditionIs(Ref<Making> Making, Ref<Term> Term);

[Fact(Combine.Only)] public readonly partial record struct OutputIs(Ref<Making> Making, Ref<Term> Term);

/// <summary>That a rule computes a fact, which looks at several columns or facts to do that.</summary>
[Fact(Combine.Any)] public readonly partial record struct ComputesOften(Ref<Law> Reader, Ref<Declared> Fact);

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

/// <summary>What a term of a pass is written as in a plan.</summary>
public enum WrittenAs { Total, StateBefore, StateAfter, Tree, Named }

/// <summary>The first term of a pass that says of the same state what it says of.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstState(Ref<Merged> In, Ref<Term> Start, Ref<Term> Next, int Number, Ref<Term> Term);

/// <summary>The first term of a pass that is a value of the same tree or graph.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstValue(Ref<Merged> In, int Tree, Ref<Term> Term);

/// <summary>What a term is written as, and with which other it is written as one part.</summary>
/// <param name="States">For a state: what it may be, and whether it begins anew in each range.</param>
/// <param name="Tree">For a tree or a graph: which, and which of its values.</param>
[Fact(Combine.Only)] public readonly partial record struct WritesAs(Ref<Merged> In, Ref<Term> Term, WrittenAs As, Ref<Term> First, int States, bool Restarts, int Tree, int Value);

/// <summary>Finds what the rules of a pass share.</summary>
[Stage(
    Reads = [
        typeof(Formula), typeof(Merged), typeof(Making), typeof(Typed), typeof(Declared), typeof(Name), typeof(Field), typeof(Term), typeof(Says), typeof(Law), typeof(Route), typeof(Meant), typeof(GoesThrough),
        typeof(AsksForFact), typeof(ReadHow), typeof(IsDissolved), typeof(ValueSays), typeof(ReadsSecond)],
    Rules = [typeof(Using), typeof(Opening), typeof(Asking), typeof(MakingDirectly)])]
public static class Sharing
{
    [Rule]
    static Facts<ConditionIs> GivenConditions(Table<Making> makings, Table<Meant> all) =>
        from making in makings.Rows from formula in making.Condition
        join one in all.Rows on new { In = (Ref<Law>?)null, IsCarried = false, Formula = formula } equals new { one.In, one.IsCarried, one.Formula }
        from term in one.Says
        select new ConditionIs(making, term);

    [Rule]
    static Facts<OutputIs> GivenOutputs(Table<Making> makings, Table<Meant> all) =>
        from making in makings.Rows from formula in making.Output
        join one in all.Rows on new { In = (Ref<Law>?)null, IsCarried = false, Formula = formula } equals new { one.In, one.IsCarried, one.Formula }
        from term in one.Says
        select new OutputIs(making, term);

    [Rule]
    static Facts<ConditionIs> ConditionsOfLaws(Table<Making> makings, Table<Meant> all) =>
        from making in makings.Rows from law in making.Of from formula in Weighing.InTheEnd(law, law.Condition, law.DirectCondition)
        join one in all.Rows on new { In = Weighing.InFor(law, formula), IsCarried = false, Formula = formula } equals new { one.In, one.IsCarried, one.Formula }
        from term in one.Says
        select new ConditionIs(making, term);

    [Rule]
    static Facts<OutputIs> OutputsOfLaws(Table<Making> makings, Table<Meant> all) =>
        from making in makings.Rows from law in making.Of from formula in Weighing.InTheEnd(law, law.Output, law.DirectOutput)
        join one in all.Rows on new { In = Weighing.InFor(law, formula), IsCarried = false, Formula = formula } equals new { one.In, one.IsCarried, one.Formula }
        from term in one.Says
        select new OutputIs(making, term);

    [Rule]
    static Facts<ComputesOften> Often(Table<ReadHow> all) =>
        from one in all
        where one.How != WayToFact.Reads
        from reader in one.Read.In from fact in one.Read.Formula.Table from isGone in fact.IsDissolved
        where one.How == WayToFact.IsOwn || isGone
        from term in fact.ValueSays from second in term.ReadsSecond
        where second.Kind != NodeKind.Absent
        select new ComputesOften(reader, fact);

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

    [Rule] static Facts<UsedIn> OfConditions(Table<Making> makings) => from making in makings.Rows from term in making.ConditionIs select new UsedIn(making.In, null, 0, term);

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
        from own in making.ConditionIs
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

    // What is written. The two numbers of a state and of a tree's value are as Defining puts them.

    static bool IsState(NodeKind kind) => kind is NodeKind.StateBefore or NodeKind.StateAfter;

    [Rule]
    static Facts<FirstState> FirstStates(Table<IsUsed> used) =>
        from one in used where IsState(one.Term.Kind) from start in one.Term.A from next in one.Term.B select new FirstState(one.In, start, next, one.Term.Number, one.Term);

    [Rule]
    static Facts<FirstValue> FirstValues(Table<IsUsed> used) =>
        from one in used where one.Term.Kind == NodeKind.Climbed select new FirstValue(one.In, one.Term.Number / Defining.MostValues, one.Term);

    [Rule]
    static Facts<WritesAs> Totals(Table<IsUsed> used) =>
        from one in used where one.Term.Kind == NodeKind.CarriedTotal select new WritesAs(one.In, one.Term, WrittenAs.Total, one.Term, 0, false, 0, 0);

    [Rule]
    static Facts<WritesAs> States(Table<IsUsed> used, Table<FirstState> firsts) =>
        from one in used
        where IsState(one.Term.Kind)
        from start in one.Term.A from next in one.Term.B
        join first in firsts on new { one.In, Start = start, Next = next, one.Term.Number } equals new { first.In, first.Start, first.Next, first.Number }
        select new WritesAs(one.In, one.Term, one.Term.Kind == NodeKind.StateBefore ? WrittenAs.StateBefore : WrittenAs.StateAfter, first.Term, one.Term.Number / 2, one.Term.Number % 2 == 1, 0, 0);

    [Rule]
    static Facts<WritesAs> Trees(Table<IsUsed> used, Table<FirstValue> firsts) =>
        from one in used
        where one.Term.Kind == NodeKind.Climbed
        join first in firsts on new { one.In, Tree = one.Term.Number / Defining.MostValues } equals new { first.In, first.Tree }
        select new WritesAs(one.In, one.Term, WrittenAs.Tree, first.Term, 0, false, first.Tree, one.Term.Number % Defining.MostValues);

    [Rule]
    static Facts<WritesAs> Names(Table<IsNamed> all) =>
        from one in all
        where one.Term.Kind != NodeKind.CarriedTotal && one.Term.Kind != NodeKind.Climbed && !IsState(one.Term.Kind)
        select new WritesAs(one.In, one.Term, WrittenAs.Named, one.Term, 0, false, 0, 0);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Using
{
    [Rule] static Facts<IsUsed> Conditions(Table<Making> makings) => from making in makings.Rows from term in making.ConditionIs select new IsUsed(making.In, term);

    [Rule] static Facts<IsUsed> Outputs(Table<Making> makings) => from making in makings.Rows from term in making.OutputIs select new IsUsed(making.In, term);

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

    [Rule] static Facts<IsMade> All(Table<Making> makings) => from making in makings.Rows from term in making.OutputIs select new IsMade(making, term);

    [Rule] static Facts<IsMade> First(Table<IsMade> made) => from one in made where Holds(one.Term.Kind) from part in one.Term.A select new IsMade(one.Making, part);

    [Rule] static Facts<IsMade> Second(Table<IsMade> made) => from one in made where Holds(one.Term.Kind) from part in one.Term.B select new IsMade(one.Making, part);
}

/// <summary>Puts the rules of each pass together, with what they share once, or lets rules compute the facts that they read.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Formula), typeof(Meaning), typeof(Merged), typeof(Route), typeof(Law), typeof(LawColumn), typeof(Placeholder), typeof(Removable), typeof(ValueStep),
        typeof(Keeping), typeof(Making), typeof(byte)],
    Stages = [typeof(Weighing), typeof(TermMaking), typeof(Sharing)],
    Outputs = [typeof(Term), typeof(ConditionIs), typeof(OutputIs), typeof(IsUsed), typeof(IsNamed), typeof(IsIn), typeof(Along), typeof(IsDissolved), typeof(ComputesOften), typeof(WritesAs)])]
public static partial class RuleMerging;
