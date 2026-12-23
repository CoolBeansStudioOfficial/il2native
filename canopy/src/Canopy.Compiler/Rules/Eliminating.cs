using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>The rows that rules go over.</summary>
/// <param name="Row">The variable that goes through each row of a table once and in order, if there is one. Two ways through a table have the same.</param>
[Table] public readonly partial record struct Route(Ref<Formula>? Row);

/// <summary>One rule in the general form, as an equation for the fact that it makes.</summary>
/// <param name="Scans">The fact whose rows it goes over, if they are a fact's.</param>
/// <param name="Through">
/// The rule that alone makes that fact. This one can go over the rows of that one instead, and then has the direct condition and output.
/// </param>
/// <param name="NeedsUnique">Whether that is the same only if the other one makes at most one fact for each of its rows.</param>
[Table] public readonly partial record struct Law(
    Ref<Declared>? Fact, Ref<Route> Over, Ref<Declared>? Scans, Ref<Formula> Condition, Ref<Formula> Output,
    Ref<Law>? Through, bool NeedsUnique, Ref<Formula>? DirectCondition, Ref<Formula>? DirectOutput);

/// <summary>One column of what a rule makes.</summary>
[Table] public readonly partial record struct LawColumn(Ref<Law> Of, int Place, Ref<Formula> Value, Ref<Formula>? Direct);

/// <summary>A variable that stands for what a rule has in a column, or for its condition at <see cref="Weighing.OfCondition"/>.</summary>
[Table] public readonly partial record struct Placeholder(Ref<Formula> Variable, Ref<Law> Of, int Place);

/// <summary>A fact that only rules in the general form make.</summary>
/// <param name="Value">What reading it of a row gives, by the placeholders of its rules, if that can be said.</param>
/// <param name="Row">The variable that is the row in that.</param>
/// <param name="IsNeeded">Whether something needs it that is not in the general form.</param>
[Table] public readonly partial record struct Removable(Ref<Declared> Fact, Ref<Formula>? Value, Ref<Formula>? Row, bool IsNeeded);

/// <summary>A fact that a rule reads although it could compute it itself.</summary>
[Table] public readonly partial record struct Keeping(Ref<Law> Reader, Ref<Declared> Fact);

[Fact(Combine.Only)] public readonly partial record struct StandsFor(Ref<Formula> Variable, Ref<Formula> Value);

[Fact(Combine.Only)] public readonly partial record struct HoldsPlaceOf(Ref<Formula> Variable, Ref<Placeholder> Place);

[Fact(Combine.Only)] public readonly partial record struct AsRemovable(Ref<Declared> Fact, Ref<Removable> Row);

/// <summary>The facts that a rule keeps reading.</summary>
[Fact(Combine.Union)] public readonly partial record struct KeptBy(Ref<Law> Reader, Ref<Declared> Fact);

/// <summary>That something may use a total of the rows before a row, itself or through what it reads.</summary>
[Fact(Combine.Any)] public readonly partial record struct MayHaveTotal(Ref<Formula> Formula);

/// <summary>That something uses the state that it is inside of.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInState(Ref<Formula> Formula);

/// <summary>That something reads a fact that could be replaced.</summary>
[Fact(Combine.Any)] public readonly partial record struct AsksForFact(Ref<Formula> Formula);

/// <summary>What the direct form of a rule is made of.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInDirect(Ref<Law> Law, Ref<Formula> Formula);

/// <summary>
/// That the direct form of a rule would carry something along the rows that depends on a total. Then two rows together do not do the same
/// kind of thing as one, and rows can no longer be combined in any grouping.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsNotClosed(Ref<Law> Law);

/// <summary>Whether a rule goes over the rows of another one.</summary>
[Fact(Combine.Only)] public readonly partial record struct GoesThrough(Ref<Law> Law, bool Is);

/// <summary>The rows that a rule goes over in the end.</summary>
[Fact(Combine.Only)] public readonly partial record struct Along(Ref<Law> Law, Ref<Route> Route);

/// <summary>What a formula is, if it is only a name for that.</summary>
[Fact(Combine.Only)] public readonly partial record struct Plainly(Ref<Formula> Formula, Ref<Formula> Is);

/// <summary>Whether a rule makes at most one fact for each row, in the order of the rows, and that is about the row.</summary>
[Fact(Combine.Only)] public readonly partial record struct IsAboutOwnRow(Ref<Law> Law, bool Is);

/// <summary>The first and the last of the ways over rows that rules go to make a fact. If they are the same, there is one.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstRoute(Ref<Declared> Fact, Ref<Route> Route);

[Fact(Combine.Max)] public readonly partial record struct LastRoute(Ref<Declared> Fact, Ref<Route> Route);

/// <summary>That one of the rules of a fact is not about its own row.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAboutOthers(Ref<Declared> Fact);

/// <summary>
/// A formula that is needed, and where. The same one can mean different things in two rules, because one of them may have to read a fact
/// that the other one computes. If it reads no such fact, it is there once and in no rule.
/// </summary>
/// <param name="IsCarried">Whether it is part of what is carried along the rows.</param>
[Fact(Combine.Any)] public readonly partial record struct Meant(Ref<Law>? In, bool IsCarried, Ref<Formula> Formula);

[Fact(Combine.Only)] public readonly partial record struct MeantA(Ref<Meant> Of, Ref<Meant> Part);

[Fact(Combine.Only)] public readonly partial record struct MeantB(Ref<Meant> Of, Ref<Meant> Part);

[Fact(Combine.Only)] public readonly partial record struct MeantC(Ref<Meant> Of, Ref<Meant> Part);

/// <summary>For a variable: what it stands for.</summary>
[Fact(Combine.Only)] public readonly partial record struct MeantBy(Ref<Meant> Variable, Ref<Meant> Value);

/// <summary>How a rule can come to a fact that it reads.</summary>
public enum WayToFact
{
    /// <summary>It must read it.</summary>
    Reads,

    /// <summary>The fact is about the row that the rule is at, and made from the same rows. What it is made from is at hand.</summary>
    IsOwn,

    /// <summary>It could be computed for another row, if that is little. That is only worth it if nothing else needs the fact.</summary>
    Elsewhere,
}

[Fact(Combine.Only)] public readonly partial record struct ReadHow(Ref<Meant> Read, WayToFact How);

/// <summary>That a fact must be stored, whatever its definition turns out to be.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNeeded(Ref<Declared> Fact);

/// <summary>That a rule would have to compute a fact for another row than its own.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsReadElsewhere(Ref<Declared> Fact);

/// <summary>What reading a fact gives, by its rules.</summary>
[Fact(Combine.Only)] public readonly partial record struct ValueMeant(Ref<Declared> Fact, Ref<Meant> Value);

/// <summary>
/// Weighs which facts rules can compute themselves. A fact that no one needs any more is not made at all, and what it was made from is
/// where it was read. Which rules can do that does not depend on what becomes of the others, except for how large a definition is.
/// </summary>
[Stage(
    Reads = [
        typeof(Formula), typeof(Meaning), typeof(Making), typeof(Merged), typeof(Route), typeof(Law), typeof(LawColumn), typeof(Placeholder), typeof(Removable), typeof(Keeping), typeof(Typed),
        typeof(Declared), typeof(Name), typeof(Field)],
    Rules = [typeof(Totaling), typeof(InState), typeof(AskingForFacts), typeof(DirectParts), typeof(ChoosingRows), typeof(Meaningful)])]
public static class Weighing
{
    /// <summary>The place of a rule's condition among its columns.</summary>
    internal const int OfCondition = -1;

    /// <summary>The number of the variable that is the state before a row, inside what says the state after it.</summary>
    internal const int Here = -1;

    internal static bool IsState(NodeKind kind) => kind is NodeKind.StateBefore or NodeKind.StateAfter;

    internal static bool IsCarried(NodeKind kind) => IsState(kind) || kind == NodeKind.CarriedTotal;

    /// <summary>Whether something is a fact that can be computed where it is read.</summary>
    internal static bool CanBeReplaced(Ref<Formula> formula) => formula.Kind == NodeKind.FactOf && formula.Table is { } fact && fact.AsRemovable is { } known && known.Value is not null;

    [Rule] static Facts<StandsFor> Known(Table<Meaning> meanings) => from one in meanings select new StandsFor(one.Variable, one.Value);

    [Rule] static Facts<HoldsPlaceOf> Places(Table<Placeholder> all) => from one in all.Rows select new HoldsPlaceOf(one.Variable, one);

    [Rule] static Facts<AsRemovable> Removables(Table<Removable> all) => from one in all.Rows select new AsRemovable(one.Fact, one);

    [Rule] static Facts<KeptBy> Kept(Table<Keeping> all) => from one in all select new KeptBy(one.Reader, one.Fact);

    [Rule]
    static Facts<IsNotClosed> NotClosed(Table<IsInDirect> all) =>
        from one in all where IsCarried(one.Formula.Kind) && (Has(one.Formula.A) || Has(one.Formula.B)) select new IsNotClosed(one.Law);

    static bool Has(Ref<Formula>? part) => part is { } known && known.MayHaveTotal;

    [Rule] static Facts<FirstRoute> First(Table<Law> laws) => from law in laws.Rows from fact in law.Fact from route in law.Along select new FirstRoute(fact, route);

    [Rule] static Facts<LastRoute> Last(Table<Law> laws) => from law in laws.Rows from fact in law.Fact from route in law.Along select new LastRoute(fact, route);

    [Rule] static Facts<IsAboutOthers> Others(Table<Law> laws) => from law in laws.Rows from fact in law.Fact from isOwn in law.IsAboutOwnRow where !isOwn select new IsAboutOthers(fact);

    // Where what is needed gets its parts from.

    internal static Ref<Law>? InFor(Ref<Law>? law, Ref<Formula> part) => part.AsksForFact ? law : null;

    internal static bool CarriedFor(bool isCarried, Ref<Formula> of, Ref<Formula> part) => part.AsksForFact && (isCarried || IsCarried(of.Kind));

    [Rule]
    static Facts<MeantA> PartA(Table<Meant> all, Table<Meant> parts) =>
        from one in all.Rows
        where IsMadeOfParts(one.Formula)
        from a in one.Formula.A
        join part in parts.Rows on new { In = InFor(one.In, a), IsCarried = CarriedFor(one.IsCarried, one.Formula, a), Formula = a } equals new { part.In, part.IsCarried, part.Formula }
        select new MeantA(one, part);

    [Rule]
    static Facts<MeantB> PartB(Table<Meant> all, Table<Meant> parts) =>
        from one in all.Rows
        where IsMadeOfParts(one.Formula)
        from b in one.Formula.B
        join part in parts.Rows on new { In = InFor(one.In, b), IsCarried = CarriedFor(one.IsCarried, one.Formula, b), Formula = b } equals new { part.In, part.IsCarried, part.Formula }
        select new MeantB(one, part);

    [Rule]
    static Facts<MeantC> PartC(Table<Meant> all, Table<Meant> parts) =>
        from one in all.Rows
        where IsMadeOfParts(one.Formula)
        from c in one.Formula.C
        join part in parts.Rows on new { In = InFor(one.In, c), IsCarried = CarriedFor(one.IsCarried, one.Formula, c), Formula = c } equals new { part.In, part.IsCarried, part.Formula }
        select new MeantC(one, part);

    internal static bool IsMadeOfParts(Ref<Formula> formula) => formula.StandsFor is null && formula.HoldsPlaceOf is null;

    [Rule]
    static Facts<MeantBy> ByMeaning(Table<Meant> all, Table<Meant> parts) =>
        from one in all.Rows
        from value in one.Formula.StandsFor
        join part in parts.Rows on new { In = InFor(one.In, value), IsCarried = CarriedFor(one.IsCarried, one.Formula, value), Formula = value } equals new { part.In, part.IsCarried, part.Formula }
        select new MeantBy(one, part);

    /// <summary>What a rule has in the end: the one or the other form.</summary>
    internal static Ref<Formula>? InTheEnd(Ref<Law> law, Ref<Formula> own, Ref<Formula>? direct) => law.GoesThrough is { } goes ? goes ? direct : own : null;

    [Rule]
    static Facts<MeantBy> ByCondition(Table<Meant> all, Table<Meant> parts) =>
        from one in all.Rows
        from place in one.Formula.HoldsPlaceOf
        where place.Place == OfCondition
        from value in InTheEnd(place.Of, place.Of.Condition, place.Of.DirectCondition)
        join part in parts.Rows on new { In = InFor(place.Of, value), IsCarried = false, Formula = value } equals new { part.In, part.IsCarried, part.Formula }
        select new MeantBy(one, part);

    [Rule]
    static Facts<MeantBy> ByColumn(Table<Meant> all, Table<Meant> parts, Table<LawColumn> columns) =>
        from one in all.Rows
        from place in one.Formula.HoldsPlaceOf
        join column in columns.Rows on new { place.Of, place.Place } equals new { column.Of, column.Place }
        from value in InTheEnd(column.Of, column.Value, column.Direct)
        join part in parts.Rows on new { In = InFor(column.Of, value), IsCarried = false, Formula = value } equals new { part.In, part.IsCarried, part.Formula }
        select new MeantBy(one, part);

    [Rule]
    static Facts<ValueMeant> Values(Table<Removable> all, Table<Meant> parts) =>
        from one in all.Rows
        from value in one.Value
        join part in parts.Rows on new { In = (Ref<Law>?)null, IsCarried = false, Formula = value } equals new { part.In, part.IsCarried, part.Formula }
        select new ValueMeant(one.Fact, part);

    // What becomes of each fact that is read.

    static WayToFact HowOf(Ref<Law> reader, Ref<Declared> fact, Ref<Removable> known, bool isCarried, Ref<Formula> row, Ref<Formula> plain)
    {
        if (fact.IsAboutOthers || reader.KeptBy.Contains(fact) || row.IsInState || (isCarried && known.Value is { } value && value.MayHaveTotal)) return WayToFact.Reads;
        return reader.Along is { } route && route.Row is { } own && own == plain && fact.FirstRoute == route && fact.LastRoute == route ? WayToFact.IsOwn : WayToFact.Elsewhere;
    }

    [Rule]
    static Facts<ReadHow> Reads(Table<Meant> all) =>
        from one in all.Rows
        where CanBeReplaced(one.Formula)
        from reader in one.In
        from fact in one.Formula.Table
        from known in fact.AsRemovable
        from row in one.Formula.A
        from plain in row.Plainly
        select new ReadHow(one, HowOf(reader, fact, known, one.IsCarried, row, plain));

    [Rule] static Facts<IsNeeded> FromOutside(Table<Removable> all) => from one in all where one.IsNeeded select new IsNeeded(one.Fact);

    [Rule]
    static Facts<IsNeeded> ByReading(Table<ReadHow> all) =>
        from one in all where one.How == WayToFact.Reads from fact in one.Read.Formula.Table select new IsNeeded(fact);

    [Rule]
    static Facts<IsNeeded> WithoutValue(Table<Meant> all) =>
        from one in all where one.Formula.Kind == NodeKind.FactOf && !CanBeReplaced(one.Formula) from fact in one.Formula.Table select new IsNeeded(fact);

    [Rule] static Facts<IsNeeded> ByGoing(Table<Law> laws) => from law in laws.Rows from fact in law.Scans from goes in law.GoesThrough where !goes select new IsNeeded(fact);

    [Rule]
    static Facts<IsReadElsewhere> Elsewhere(Table<ReadHow> all) =>
        from one in all where one.How == WayToFact.Elsewhere from fact in one.Read.Formula.Table select new IsReadElsewhere(fact);
}

[Repeat(BoundedBy = "how facts are made from each other")]
static class Totaling
{
    [Rule] static Facts<MayHaveTotal> Itself(Table<Formula> formulas) => from f in formulas.Rows where f.Kind == NodeKind.CarriedTotal select new MayHaveTotal(f);

    [Rule] static Facts<MayHaveTotal> InA(Table<Formula> formulas) => from f in formulas.Rows from part in f.A where part.MayHaveTotal select new MayHaveTotal(f);

    [Rule] static Facts<MayHaveTotal> InB(Table<Formula> formulas) => from f in formulas.Rows from part in f.B where part.MayHaveTotal select new MayHaveTotal(f);

    [Rule] static Facts<MayHaveTotal> InC(Table<Formula> formulas) => from f in formulas.Rows from part in f.C where part.MayHaveTotal select new MayHaveTotal(f);

    [Rule] static Facts<MayHaveTotal> ByMeaning(Table<Meaning> meanings) => from one in meanings where one.Value.MayHaveTotal select new MayHaveTotal(one.Variable);

    [Rule]
    static Facts<MayHaveTotal> ByFact(Table<Formula> formulas) =>
        from f in formulas.Rows where f.Kind == NodeKind.FactOf from fact in f.Table from known in fact.AsRemovable from value in known.Value where value.MayHaveTotal select new MayHaveTotal(f);

    [Rule]
    static Facts<MayHaveTotal> ByCondition(Table<Placeholder> places) =>
        from one in places where one.Place == Weighing.OfCondition && one.Of.Condition.MayHaveTotal select new MayHaveTotal(one.Variable);

    [Rule]
    static Facts<MayHaveTotal> ByDirectCondition(Table<Placeholder> places) =>
        from one in places where one.Place == Weighing.OfCondition from direct in one.Of.DirectCondition where direct.MayHaveTotal select new MayHaveTotal(one.Variable);

    [Rule]
    static Facts<MayHaveTotal> ByColumn(Table<Placeholder> places, Table<LawColumn> columns) =>
        from one in places join column in columns on new { one.Of, one.Place } equals new { column.Of, column.Place } where column.Value.MayHaveTotal select new MayHaveTotal(one.Variable);

    [Rule]
    static Facts<MayHaveTotal> ByDirectColumn(Table<Placeholder> places, Table<LawColumn> columns) =>
        from one in places join column in columns on new { one.Of, one.Place } equals new { column.Of, column.Place } from direct in column.Direct where direct.MayHaveTotal select new MayHaveTotal(one.Variable);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class InState
{
    [Rule] static Facts<IsInState> Itself(Table<Formula> formulas) => from f in formulas.Rows where f.Kind == NodeKind.Local && f.Number == Weighing.Here select new IsInState(f);

    [Rule] static Facts<IsInState> InA(Table<Formula> formulas) => from f in formulas.Rows from part in f.A where part.IsInState select new IsInState(f);

    // What a state becomes has its own state before.
    [Rule] static Facts<IsInState> InB(Table<Formula> formulas) => from f in formulas.Rows where !Weighing.IsState(f.Kind) from part in f.B where part.IsInState select new IsInState(f);

    [Rule] static Facts<IsInState> InC(Table<Formula> formulas) => from f in formulas.Rows from part in f.C where part.IsInState select new IsInState(f);

    [Rule] static Facts<IsInState> ByMeaning(Table<Meaning> meanings) => from one in meanings where one.Value.IsInState select new IsInState(one.Variable);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class AskingForFacts
{
    [Rule] static Facts<AsksForFact> Itself(Table<Formula> formulas) => from f in formulas.Rows where Weighing.CanBeReplaced(f) select new AsksForFact(f);

    [Rule] static Facts<AsksForFact> InA(Table<Formula> formulas) => from f in formulas.Rows from part in f.A where part.AsksForFact select new AsksForFact(f);

    [Rule] static Facts<AsksForFact> InB(Table<Formula> formulas) => from f in formulas.Rows from part in f.B where part.AsksForFact select new AsksForFact(f);

    [Rule] static Facts<AsksForFact> InC(Table<Formula> formulas) => from f in formulas.Rows from part in f.C where part.AsksForFact select new AsksForFact(f);

    [Rule] static Facts<AsksForFact> ByMeaning(Table<Meaning> meanings) => from one in meanings where one.Value.AsksForFact select new AsksForFact(one.Variable);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class DirectParts
{
    [Rule] static Facts<IsInDirect> Conditions(Table<Law> laws) => from law in laws.Rows from direct in law.DirectCondition select new IsInDirect(law, direct);

    [Rule] static Facts<IsInDirect> Outputs(Table<Law> laws) => from law in laws.Rows from direct in law.DirectOutput select new IsInDirect(law, direct);

    [Rule] static Facts<IsInDirect> InA(Table<IsInDirect> all) => from one in all from part in one.Formula.A select new IsInDirect(one.Law, part);

    [Rule] static Facts<IsInDirect> InB(Table<IsInDirect> all) => from one in all from part in one.Formula.B select new IsInDirect(one.Law, part);

    [Rule] static Facts<IsInDirect> InC(Table<IsInDirect> all) => from one in all from part in one.Formula.C select new IsInDirect(one.Law, part);

    [Rule] static Facts<IsInDirect> ByMeaning(Table<IsInDirect> all) => from one in all from value in one.Formula.StandsFor select new IsInDirect(one.Law, value);
}

[Repeat(BoundedBy = "how many rules go over what others make")]
static class ChoosingRows
{
    [Rule] static Facts<GoesThrough> Own(Table<Law> laws) => from law in laws.Rows where law.Through is null || law.IsNotClosed select new GoesThrough(law, false);

    [Rule] static Facts<GoesThrough> Free(Table<Law> laws) => from law in laws.Rows where law.Through is not null && !law.IsNotClosed && !law.NeedsUnique select new GoesThrough(law, true);

    [Rule]
    static Facts<GoesThrough> IfUnique(Table<Law> laws) =>
        from law in laws.Rows where !law.IsNotClosed && law.NeedsUnique from other in law.Through from isOwn in other.IsAboutOwnRow select new GoesThrough(law, isOwn);

    [Rule] static Facts<Along> OwnRows(Table<Law> laws) => from law in laws.Rows from goes in law.GoesThrough where !goes select new Along(law, law.Over);

    [Rule] static Facts<Along> OtherRows(Table<Law> laws) => from law in laws.Rows from goes in law.GoesThrough where goes from other in law.Through from route in other.Along select new Along(law, route);

    [Rule] static Facts<Plainly> Itself(Table<Formula> formulas) => from f in formulas.Rows where Weighing.IsMadeOfParts(f) select new Plainly(f, f);

    [Rule] static Facts<Plainly> ByMeaning(Table<Meaning> meanings) => from one in meanings from plain in one.Value.Plainly select new Plainly(one.Variable, plain);

    [Rule]
    static Facts<Plainly> ByColumn(Table<Placeholder> places, Table<LawColumn> columns) =>
        from one in places
        join column in columns.Rows on new { one.Of, one.Place } equals new { column.Of, column.Place }
        from goes in column.Of.GoesThrough
        from value in goes ? column.Direct : column.Value
        from plain in value.Plainly
        select new Plainly(one.Variable, plain);

    [Rule]
    static Facts<Plainly> ByCondition(Table<Placeholder> places) =>
        from one in places where one.Place == Weighing.OfCondition from goes in one.Of.GoesThrough from value in goes ? one.Of.DirectCondition : one.Of.Condition from plain in value.Plainly select new Plainly(one.Variable, plain);

    [Rule]
    static Facts<IsAboutOwnRow> AboutOwn(Table<LawColumn> columns) =>
        from column in columns.Rows
        where column.Place == 0
        from goes in column.Of.GoesThrough
        from route in column.Of.Along
        from value in goes ? column.Direct : column.Value
        from plain in value.Plainly
        select new IsAboutOwnRow(column.Of, route.Row == plain);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Meaningful
{
    // What rules put together, and what they are made of.

    [Rule] static Facts<Meant> Conditions(Table<Making> makings) => from making in makings.Rows from formula in making.Condition select new Meant(null, false, formula);

    [Rule] static Facts<Meant> Outputs(Table<Making> makings) => from making in makings.Rows from formula in making.Output select new Meant(null, false, formula);

    [Rule]
    static Facts<Meant> OfLaws(Table<Law> laws) =>
        from law in laws.Rows from formula in Weighing.InTheEnd(law, law.Condition, law.DirectCondition) select new Meant(Weighing.InFor(law, formula), false, formula);

    [Rule]
    static Facts<Meant> MadeByLaws(Table<Law> laws) =>
        from law in laws.Rows from formula in Weighing.InTheEnd(law, law.Output, law.DirectOutput) select new Meant(Weighing.InFor(law, formula), false, formula);

    [Rule]
    static Facts<Meant> Columns(Table<LawColumn> columns) =>
        from column in columns.Rows from formula in Weighing.InTheEnd(column.Of, column.Value, column.Direct) select new Meant(Weighing.InFor(column.Of, formula), false, formula);

    // Rules may come to these where no one wrote them.
    [Rule]
    static Facts<Meant> Truths(Table<Formula> formulas) => from f in formulas.Rows where f.Kind == NodeKind.Const && f.Number is 1 or 2 select new Meant(null, false, f);

    [Rule] static Facts<Meant> Values(Table<Removable> all) => from one in all.Rows from value in one.Value select new Meant(null, false, value);

    [Rule]
    static Facts<Meant> InA(Table<Meant> all) =>
        from one in all where Weighing.IsMadeOfParts(one.Formula) from part in one.Formula.A select new Meant(Weighing.InFor(one.In, part), Weighing.CarriedFor(one.IsCarried, one.Formula, part), part);

    [Rule]
    static Facts<Meant> InB(Table<Meant> all) =>
        from one in all where Weighing.IsMadeOfParts(one.Formula) from part in one.Formula.B select new Meant(Weighing.InFor(one.In, part), Weighing.CarriedFor(one.IsCarried, one.Formula, part), part);

    [Rule]
    static Facts<Meant> InC(Table<Meant> all) =>
        from one in all where Weighing.IsMadeOfParts(one.Formula) from part in one.Formula.C select new Meant(Weighing.InFor(one.In, part), Weighing.CarriedFor(one.IsCarried, one.Formula, part), part);

    [Rule]
    static Facts<Meant> ByMeaning(Table<Meant> all) =>
        from one in all from value in one.Formula.StandsFor select new Meant(Weighing.InFor(one.In, value), Weighing.CarriedFor(one.IsCarried, one.Formula, value), value);
}
