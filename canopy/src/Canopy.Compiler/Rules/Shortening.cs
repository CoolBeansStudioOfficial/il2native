using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>
/// Finds what repeats do not need. Whether two sets of rules that repeat mean the same cannot be decided in general (Shmueli, "Equivalence of
/// Datalog Queries is Undecidable", 1993). What can be is whether each fact of one follows from the rules of the other, by induction over
/// how it was found (Sagiv, "Optimizing Datalog Programs", 1988).
/// <para>
/// A clause finds nothing new if others find the same wherever it finds something. So its rows are taken to be any rows, all its tests to be
/// true, and the others are used on that. Where it asks for facts that other rules make, there is a case for each way in which they can.
/// </para>
/// </summary>
/// <remarks>
/// Shorter is also faster: a fact that spreads takes at most about twice as long as over the best tree (see <c>Limits</c>), so what a tree or a
/// group finds first only costs time.
/// </remarks>
[Stage(
    Reads = [
        typeof(Formula), typeof(Meaning), typeof(Typed), typeof(Declared), typeof(Name), typeof(Field), typeof(Turn), typeof(Saying), typeof(Clause), typeof(Item), typeof(Grouping), typeof(Mention),
        typeof(IsOutput)],
    Rules = [typeof(Speaking), typeof(Helping), typeof(Sizing), typeof(MayingUse), typeof(CountingWays), typeof(Proving), typeof(Costing)])]
public static class Shortening
{
    /// <summary>How many cases a clause may have, how many ways to choose its rows are tried, and how many rows it may have for that.</summary>
    internal const int MostCases = 16, MostWays = 256, MostRows = 16;

    /// <summary>Whether a fact only says that something is so of a row.</summary>
    internal static bool IsFlag(Ref<Declared> fact) => fact.IsFact && fact.Combine == Combining.Any && Bypassing.IsFlag(fact);

    /// <summary>The fact that a test asks for.</summary>
    internal static Ref<Formula>? AskedIn(Ref<Formula> test) => test.Kind == NodeKind.FactOf ? test : test.Kind == NodeKind.HasValue && test.A is { } optional && optional.Kind == NodeKind.FactOf ? optional : null;

    /// <summary>What a clause makes its fact of, if that is one thing.</summary>
    static Ref<Formula>? AboutIn(Ref<Clause> clause) => clause.Made.A is { } columns ? columns.A : null;

    // What facts are made from.

    [Rule] static Facts<StandsFor> Known(Table<Meaning> meanings) => from one in meanings select new StandsFor(one.Variable, one.Value);

    [Rule] static Facts<HasMaker> Makers(Table<Saying> all) => from one in all.Rows from fact in one.Makes select new HasMaker(fact);

    [Rule] static Facts<IsSealed> Sealed(Table<Saying> all) => from one in all.Rows where one.In.IsRepeat || one.Kind != SayingKind.Whole from fact in one.Makes select new IsSealed(fact);

    static bool CanOpen(Ref<Declared> fact) => fact.IsFact && fact.HasMaker && !fact.IsSealed && fact.Nesting == 0;

    [Rule] static Facts<OpensTo> Rows(Table<Item> items) => from item in items.Rows from fact in item.Table where CanOpen(fact) && fact.Combine == Combining.Any select new OpensTo(item, fact);

    // What a rule makes a fact with is its value for at least one of its rules.
    [Rule]
    static Facts<OpensTo> Tests(Table<Item> items) =>
        from item in items.Rows
        where item.Table is null
        from asked in AskedIn(item.Formula)
        from fact in asked.Table
        where CanOpen(fact) && fact.Keys == 1 && (asked == item.Formula ? IsFlag(fact) : fact.Combine is Combining.Only or Combining.Min or Combining.Max)
        select new OpensTo(item, fact);

    [Rule] static Facts<GoesOn> OwnFact(Table<IsSaidIn> all) => from one in all where one.Formula.Kind is NodeKind.FactOf or NodeKind.ColumnOf && one.Formula.Table == one.Clause.Makes select new GoesOn(one.Clause);

    [Rule] static Facts<GoesOn> OwnRows(Table<Item> items) => from item in items.Rows where item.Table == item.Of.Makes select new GoesOn(item.Of);

    static bool IsFalse(Ref<Formula>? formula) => formula is { } known && known.Kind == NodeKind.Const && known.Number == 2;

    // Whether there is a parent is only left out where it makes no difference.
    [Rule]
    static Facts<IsUnfit> Unfit(Table<Clause> clauses) =>
        from clause in clauses.Rows where clause.Kind is ClauseKind.Start or ClauseKind.Next && (!IsFalse(clause.Begins) || (clause.Becomes is { } next && next.MayStop)) select new IsUnfit(clause.Of);

    [Rule] static Facts<LastPlace> Last(Table<Clause> clauses) => from clause in clauses.Rows where clause.Kind == ClauseKind.Rule select new LastPlace(clause.Makes, clause.Place);

    // Rules of repeats.

    static bool MayBeLeftOut(Ref<Clause> clause) => clause.Kind == ClauseKind.Rule && clause.Of.In.IsRepeat && clause.Of.In.Rules > 1 && IsFlag(clause.Makes);

    [Rule] static Facts<Goal> Itself(Table<Clause> clauses) => from clause in clauses.Rows where MayBeLeftOut(clause) select new Goal(clause, clause, clause.Of.In);

    [Rule]
    static Facts<IsHidden> Hidden(Table<Saying> all) =>
        from one in all.Rows where one.In.IsRepeat ? one.Kind != SayingKind.Whole : one.Kind != SayingKind.Tree || one.IsUnfit from fact in one.Makes select new IsHidden(fact);

    [Rule]
    static Facts<TakesOver> TakenOver(Table<Item> items) =>
        from item in items.Rows
        where item.Place == 1 && item.Of.Items == 2 && item.Of.Rows == 1 && MayBeLeftOut(item.Of) && item.Formula.Kind == NodeKind.FactOf
        from row in item.Formula.A
        from fact in item.Formula.Table
        where row.Kind == NodeKind.Local && row.StandsFor is null && row == AboutIn(item.Of) && IsFlag(fact) && fact != item.Of.Makes && fact.HasMaker && !fact.IsHidden
        select new TakesOver(item.Of, fact);

    // A repeat can find for itself what it takes over if it begins with the same, and goes on wherever that does.
    [Rule] static Facts<Goal> ByMaker(Table<TakesOver> all, Table<Clause> clauses) => from one in all join maker in clauses.Rows on one.From equals maker.Makes select new Goal(maker, one.Clause, one.Clause.Of.In);

    /// <summary>The fact that what a clause makes is taken for.</summary>
    static Ref<Declared>? AsOf(Ref<Goal> goal) => goal.Without.Makes == goal.Of.Makes ? null : goal.Without.Makes;

    [Rule]
    static Facts<Proves> ByOthers(Table<Goal> goals, Table<Clause> clauses) =>
        from goal in goals.Rows
        join clause in clauses.Rows on goal.Without.Makes equals clause.Makes
        where clause.Of.In == goal.In && clause.Kind == ClauseKind.Rule && clause != goal.Without
        select new Proves(goal, clause);

    // What it begins with is there in any case.
    [Rule]
    static Facts<Proves> ByBeginning(Table<Goal> goals, Table<Clause> clauses) =>
        from goal in goals.Rows where AsOf(goal) is not null && goal.Of.GoesOn join clause in clauses.Rows on goal.Of.Makes equals clause.Makes where !clause.GoesOn select new Proves(goal, clause);

    // Groups.

    [Rule] static Facts<FirstSaying> First(Table<Saying> all) => from one in all.Rows from fact in one.Makes select new FirstSaying(fact, one);

    [Rule] static Facts<LastSaying> LastOne(Table<Saying> all) => from one in all.Rows from fact in one.Makes select new LastSaying(fact, one);

    [Rule]
    static Facts<FirstUser> FirstUse(Table<Grouping> all, Table<Mention> mentions) =>
        from one in all.Rows join mention in mentions.Rows on one.Along.Makes equals mention.Table where mention.In != one.Repeat select new FirstUser(one, mention.In);

    [Rule]
    static Facts<LastUser> LastUse(Table<Grouping> all, Table<Mention> mentions) =>
        from one in all.Rows join mention in mentions.Rows on one.Along.Makes equals mention.Table where mention.In != one.Repeat select new LastUser(one, mention.In);

    static bool IsMadeOnlyIn(Ref<Declared> fact, Ref<Turn> step) => fact.FirstSaying is { } first && first.In == step && fact.LastSaying is { } last && last.In == step;

    [Rule] static Facts<NeedsGroups> Asked(Table<Grouping> all, Table<IsOutput> outputs) => from one in all.Rows join output in outputs.Rows on one.Along.Makes equals output.Fact select new NeedsGroups(one);

    [Rule]
    static Facts<ReaderOf> Readers(Table<Grouping> all, Table<Clause> clauses) =>
        from one in all.Rows
        where one.Of.Makes is { } inGroups && inGroups.Combine == Combining.Only && IsMadeOnlyIn(inGroups, one.Of.In) && IsFlag(one.Along.Makes) && IsMadeOnlyIn(one.Along.Makes, one.Repeat) && one.FirstUser == one.LastUser
        from step in one.FirstUser
        where !step.IsRepeat
        join clause in clauses.Rows on step equals clause.Of.In
        where clause.Kind == ClauseKind.Rule && IsFlag(clause.Makes) && IsMadeOnlyIn(clause.Makes, step)
        select new ReaderOf(one, clause);

    [Rule] static Facts<Goal> Along(Table<ReaderOf> all) => from one in all select new Goal(one.Of.Along, one.Of.Along, one.Of.Repeat);

    [Rule] static Facts<Goal> Back(Table<ReaderOf> all) => from one in all select new Goal(one.Of.Back, one.Of.Back, one.Of.Repeat);

    // Cases to look at.

    static bool IsSmall(Ref<Clause> clause) => clause.SizeOf is { } size && size.Cases <= MostCases;

    [Rule] static Facts<IsCased> OfGoals(Table<Goal> goals) => from goal in goals.Rows where IsSmall(goal.Of) select new IsCased(goal.Of, AsOf(goal));

    [Rule] static Facts<IsCased> OfReaders(Table<ReaderOf> all) => from one in all where IsSmall(one.Clause) select new IsCased(one.Clause, null);

    [Rule]
    static Facts<IsCased> OfGroups(Table<ReaderOf> all, Table<Clause> clauses) => from one in all join clause in clauses.Rows on one.Of.Repeat equals clause.Of.In where IsSmall(clause) select new IsCased(clause, null);

    // What a clause makes is one more row than it has.
    [Rule] static Facts<UsedAmong> Among(Table<MayUse> all) => from one in all from size in one.Of.SizeOf select new UsedAmong(size.Rows + 1, one.By);

    [Rule]
    static Facts<IsTried> Tried(Table<MayUse> all, Table<WaysOf> ways) =>
        from one in all from size in one.Of.SizeOf join way in ways on new { Rows = size.Rows + 1, Clause = one.By } equals new { way.Rows, way.Clause } where way.Ways <= MostWays && one.By.Rows <= MostRows select new IsTried(one.Of, one.As, one.By);

    // What was shown.

    [Rule] static Facts<HeadOf> Heads(Table<Case> cases, Table<SaysOf> says, Table<At> ats) =>
        from one in cases.Rows
        from rows in one.Root.RowsOf
        join said in says on new { Rows = rows, Formula = one.Root.Of.Made } equals new { said.Rows, said.Formula }
        join at in ats.Rows on new { In = one, said.Term } equals new { at.In, at.Term }
        select new HeadOf(one, at);

    [Rule] static Facts<IsIdle> Impossible(Table<IsKnown> all) => from one in all where one.At.Term.Kind == NodeKind.Const && one.At.Term.Number == 2 select new IsIdle(one.At.In);

    static bool AreSame(Ref<At>? one, Ref<At>? other) => one is { } first && other is { } second && first.SameAs.Contains(second);

    static Ref<At>? AboutOf(Ref<At>? made) => made is { } known && known.AtA is { } columns ? columns.AtA : null;

    [Rule]
    static Facts<IsIdle> Already(Table<IsKnown> all) =>
        from one in all
        where one.At.Term.Kind == NodeKind.FactOf && one.At.Term.Table == (one.At.In.As ?? one.At.In.Root.Of.Makes) && AreSame(one.At.AtA, AboutOf(one.At.In.HeadOf))
        select new IsIdle(one.At.In);

    [Rule]
    static Facts<FoundBy> Found(Table<Finds> all) => from one in all from head in one.In.HeadOf where AreSame(one.Made.AtA, head.AtA) select new FoundBy(one.In, one.By);

    [Rule]
    static Facts<ShownFor> ShownIdle(Table<Goal> goals, Table<Case> cases) =>
        from goal in goals.Rows join one in cases.Rows on new { goal.Of, As = AsOf(goal) } equals new { one.Root.Of, one.As } where one.IsIdle select new ShownFor(one, goal);

    [Rule]
    static Facts<ShownFor> Shown(Table<Proves> all, Table<Case> cases) =>
        from proof in all join one in cases.Rows on new { proof.Goal.Of, As = AsOf(proof.Goal) } equals new { one.Root.Of, one.As } where one.FoundBy.Contains(proof.By) select new ShownFor(one, proof.Goal);

    /// <summary>Whether what is to be shown may as well be said by a new rule.</summary>
    static bool MayBeSaid(Ref<Goal> goal) => AsOf(goal) is not null && !goal.Of.GoesOn;

    [Rule] static Facts<Fails> TooLarge(Table<Goal> goals) => from goal in goals.Rows where !IsSmall(goal.Of) select new Fails(goal);

    [Rule]
    static Facts<Fails> NotShown(Table<Goal> goals, Table<Case> cases) =>
        from goal in goals.Rows
        join one in cases.Rows on new { goal.Of, As = AsOf(goal) } equals new { one.Root.Of, one.As }
        where !one.ShownFor.Contains(goal) && !(MayBeSaid(goal) && one.IsSayable)
        select new Fails(goal);

    [Rule] static Facts<IsLeftOut> LeftOut(Table<Goal> goals) => from goal in goals.Rows where goal.Of == goal.Without && goal.Of.Kind == ClauseKind.Rule && !goal.Fails select new IsLeftOut(goal.Of);

    [Rule] static Facts<MustTakeOver> Must(Table<Goal> goals) => from goal in goals.Rows where AsOf(goal) is not null && goal.Fails select new MustTakeOver(goal.Without);

    [Rule] static Facts<FirstSpare> Spare(Table<IsLeftOut> all) => from one in all select new FirstSpare(one.Clause.Of.In, one.Clause);

    [Rule] static Facts<FirstSpare> SpareToTake(Table<TakesOver> all) => from one in all where !one.Clause.MustTakeOver select new FirstSpare(one.Clause.Of.In, one.Clause);

    // Rules that are written anew.

    [Rule]
    static Facts<IsToBeSaid> Beginnings(Table<Goal> goals, Table<Case> cases) =>
        from goal in goals.Rows
        where MayBeSaid(goal)
        join one in cases.Rows on new { goal.Of, As = AsOf(goal) } equals new { one.Root.Of, one.As }
        where !one.ShownFor.Contains(goal)
        select new IsToBeSaid(one, null);

    [Rule]
    static Facts<IsToBeSaid> OfSpreading(Table<ReaderOf> all, Table<Case> cases) =>
        from reader in all join one in cases.Rows on reader.Of.Repeat equals one.Root.Of.Of.In where one.As is null && one.Root.Of.Kind == ClauseKind.Rule select new IsToBeSaid(one, reader.Of);

    [Rule]
    static Facts<IsToBeSaid> OfReader(Table<ReaderOf> all, Table<Case> cases) => from reader in all join one in cases.Rows on reader.Clause equals one.Root.Of where one.As is null select new IsToBeSaid(one, reader.Of);

    [Rule]
    static Facts<Basis> Bases(Table<IsToBeSaid> all, Table<IsInCase> inside, Table<At> ats) =>
        from one in all
        join there in inside on one.In equals there.In
        where there.Placed.Item is { } item && item.Table is not null
        from row in there.Placed.Row
        where row.Kind == NodeKind.Local
        join at in ats.Rows on new { one.In, Term = row } equals new { at.In, at.Term }
        select new Basis(one.In, one.By, at);

    [Rule] static Facts<CanSayItself> SaidItself(Table<OwnCost> all) => from one in all select new CanSayItself(one.By, one.At);

    [Rule] static Facts<CanSay> Said(Table<Cost> all) => from one in all select new CanSay(one.By, one.At);

    [Rule]
    static Facts<IsSaidAs> SaidAs(Table<Cost> all, Table<OwnCost> own, Table<SameAs> same) =>
        from one in all
        join other in same on one.At equals other.One
        join cost in own on new { one.By, At = other.Other } equals new { cost.By, cost.At }
        where cost.Cost == one.Least
        select new IsSaidAs(one.By, one.At, other.Other);

    static bool Names(Ref<At> at, Ref<Declared>? fact) => at.Term.Kind == NodeKind.FactOf && at.Term.Table == fact;

    [Rule]
    static Facts<MemberOf> Members(Table<Basis> bases, Table<At> ats, Table<SameAs> same) =>
        from basis in bases.Rows
        from groups in basis.By
        join at in ats.Rows on basis.In equals at.In
        where at.Term.Kind == NodeKind.ValueOf
        from read in at.AtA
        where Names(read, groups.Of.Makes)
        from row in read.AtA
        where basis.CanSay.Contains(row)
        join other in same on at equals other.One
        select new MemberOf(basis, other.Other, row);

    [Rule] static Facts<IsGroupIn> GroupsIn(Table<MemberOf> all) => from one in all select new IsGroupIn(one.By, one.Group);

    // Tests that others were put in the place of are none any more.
    [Rule]
    static Facts<IsTest> TestsOf(Table<IsInCase> inside, Table<SaysOf> says, Table<At> ats) =>
        from one in inside
        where one.Placed.By is null
        from item in one.Placed.Item
        where item.Table is null
        from rows in one.Placed.RowsOf
        join said in says on new { Rows = rows, item.Formula } equals new { said.Rows, said.Formula }
        where !(said.Term.Kind == NodeKind.Const && said.Term.Number == 1)
        join at in ats.Rows on new { one.In, said.Term } equals new { at.In, at.Term }
        select new IsTest(one.In, one.Depth, one.Placed, at);

    static bool IsEqual(Ref<At> at) => at.Term.Kind == NodeKind.Binary && (BinaryKind)at.Term.Number == BinaryKind.Equal;

    static bool IsUnequal(Ref<At> at) => at.Term.Kind == NodeKind.Binary && (BinaryKind)at.Term.Number == BinaryKind.NotEqual;

    [Rule] static Facts<IsGiver> Givers(Table<IsTest> tests, Table<SameAs> same) =>
        from test in tests where test.At.Term.Kind == NodeKind.FactOf && test.At.Term.Table == test.In.Root.Of.Makes from giver in test.At.AtA join other in same on giver equals other.One select new IsGiver(other.Other);

    /// <summary>
    /// Whether a test says nothing about rows. Every row has a group. And a group that gives something to itself gives nothing, so whether it
    /// does makes no difference.
    /// </summary>
    static bool IsAboutGroups(Ref<Basis> basis, Ref<At> test) =>
        basis.By is { } groups && ((test.Term.Kind == NodeKind.HasValue && test.AtA is { } read && Names(read, groups.Of.Makes))
            || (IsUnequal(test) && AboutOf(basis.In.HeadOf) is { } head && ((AreSame(test.AtA, head) && test.AtB is { } b && b.IsGiver) || (AreSame(test.AtB, head) && test.AtA is { } a && a.IsGiver))));

    static bool IsOfGroup(Ref<Basis> basis, Ref<At> test) => basis.By is { } groups && Names(test, groups.Along.Makes);

    [Rule]
    static Facts<NewTest> PlainTests(Table<IsTest> tests, Table<Basis> bases) =>
        from test in tests join basis in bases.Rows on test.In equals basis.In where !IsEqual(test.At) && !IsAboutGroups(basis, test.At) && !IsOfGroup(basis, test.At) select new NewTest(basis, TestKind.Plain, test.Depth, test.Step, test.At);

    [Rule]
    static Facts<NewTest> OfRows(Table<IsTest> tests, Table<Basis> bases, Table<MemberOf> members) =>
        from test in tests
        join basis in bases.Rows on test.In equals basis.In
        where IsOfGroup(basis, test.At)
        from asked in test.At.AtA
        join member in members on new { By = basis, Group = asked } equals new { member.By, member.Group }
        select new NewTest(basis, TestKind.OfRow, test.Depth, test.Step, member.Row);

    [Rule]
    static Facts<MustEqual> EqualOnes(Table<IsTest> tests, Table<Basis> bases) =>
        from test in tests join basis in bases.Rows on test.In equals basis.In where IsEqual(test.At) from one in test.At.AtA select new MustEqual(basis, test.Depth, test.Step, one);

    [Rule]
    static Facts<MustEqual> EqualOthers(Table<IsTest> tests, Table<Basis> bases) =>
        from test in tests join basis in bases.Rows on test.In equals basis.In where IsEqual(test.At) from other in test.At.AtB select new MustEqual(basis, test.Depth, test.Step, other);

    // Rows that were found for a test must be for what it asks for. Where only the largest or smallest value counts, theirs must be that.

    /// <summary>Whether two things are the same in a case because rows were found for a test.</summary>
    static bool IsBySteps(Ref<Placed> step, Ref<Term> made) =>
        step.By is not null && step.Item is { } item && item.Table is null && step.Row is { } row && row.A is { } columns
        && (columns.A == made || (item.OpensTo is { } fact && fact.Combine != Combining.Only && columns.B is { } rest && rest.A == made));

    [Rule]
    static Facts<MustEqual> OpenedFor(Table<IsInCase> inside, Table<Basis> bases, Table<IsAlike> alike, Table<At> ats) =>
        from one in inside
        join same in alike on one.In equals same.In
        where IsBySteps(one.Placed, same.Other)
        join basis in bases.Rows on one.In equals basis.In
        join at in ats.Rows on new { one.In, Term = same.One } equals new { at.In, at.Term }
        select new MustEqual(basis, one.Depth, one.Placed, at);

    [Rule]
    static Facts<MustEqual> OpenedAs(Table<IsInCase> inside, Table<Basis> bases, Table<IsAlike> alike, Table<At> ats) =>
        from one in inside
        join same in alike on one.In equals same.In
        where IsBySteps(one.Placed, same.Other)
        join basis in bases.Rows on one.In equals basis.In
        join at in ats.Rows on new { one.In, Term = same.Other } equals new { at.In, at.Term }
        select new MustEqual(basis, one.Depth, one.Placed, at);

    [Rule] static Facts<NewTest> Equalities(Table<MustEqual> all) => from one in all where one.In.CanSayItself.Contains(one.At) select new NewTest(one.In, TestKind.Same, one.Depth, one.Step, one.At);

    // What something is the same as is asked of it, unless it is only a name, or the one group that a name stands for.

    [Rule]
    static Facts<IsUnasked> OnlyNames(Table<MustEqual> all) =>
        from one in all where one.At.Term.Kind == NodeKind.Local && (one.In.CanSay.Contains(one.At) || one.In.IsGroupIn.Contains(one.At)) select new IsUnasked(one.In, one.At);

    [Rule]
    static Facts<IsUnasked> OnlyGroups(Table<MustEqual> all, Table<MemberOf> members) =>
        from one in all
        where one.At.Term.Kind == NodeKind.ValueOf
        from read in one.At.AtA
        where one.In.By is { } groups && Names(read, groups.Of.Makes)
        from row in read.AtA
        join member in members on new { By = one.In, Group = one.At } equals new { member.By, member.Group }
        where member.Row.SameAs.Contains(row)
        select new IsUnasked(one.In, one.At);

    [Rule] static Facts<IsUnsaid> WithoutEqual(Table<MustEqual> all) => from one in all where !one.In.CanSayItself.Contains(one.At) && !one.In.IsUnasked.Contains(one.At) select new IsUnsaid(one.In);

    [Rule] static Facts<IsUnsaid> WithoutTest(Table<NewTest> tests) => from test in tests where !test.In.CanSay.Contains(test.At) select new IsUnsaid(test.In);

    [Rule]
    static Facts<IsUnsaid> WithoutGroup(Table<IsTest> tests, Table<Basis> bases) =>
        from test in tests join basis in bases.Rows on test.In equals basis.In where IsOfGroup(basis, test.At) from asked in test.At.AtA where !basis.IsGroupIn.Contains(asked) select new IsUnsaid(basis);

    // Every other row that there must be is one that the row says, or its group.
    [Rule] static Facts<IsUnsaid> WithoutRow(Table<Basis> bases, Table<Basis> others) =>
        from basis in bases.Rows join other in others.Rows on new { basis.In, basis.By } equals new { other.In, other.By } where !basis.CanSay.Contains(other.Row) && !basis.IsGroupIn.Contains(other.Row) select new IsUnsaid(basis);

    [Rule]
    static Facts<IsUnsaid> WithoutHead(Table<Basis> bases) =>
        from basis in bases.Rows from about in AboutOf(basis.In.HeadOf) where !(basis.By is not null && !IsReader(basis) ? basis.IsGroupIn.Contains(about) : basis.CanSay.Contains(about)) select new IsUnsaid(basis);

    /// <summary>Whether a rule gives rows what their groups have. What it makes is about rows already.</summary>
    static bool IsReader(Ref<Basis> basis) => basis.By is { } groups && groups.ReaderOf is { } reader && reader == basis.In.Root.Of;

    [Rule] static Facts<FirstBasis> FirstOne(Table<Basis> bases) => from basis in bases.Rows where !basis.IsUnsaid select new FirstBasis(basis.In, basis.By, basis);

    [Rule] static Facts<IsSayable> Sayable(Table<FirstBasis> all) => from one in all where one.By is null select new IsSayable(one.In);

    // Whether groups are needed.

    [Rule] static Facts<NeedsGroups> TooMany(Table<ReaderOf> all, Table<Clause> clauses) =>
        from one in all join clause in clauses.Rows on one.Of.Repeat equals clause.Of.In where !IsSmall(clause) select new NeedsGroups(one.Of);

    [Rule] static Facts<NeedsGroups> TooManyRead(Table<ReaderOf> all) => from one in all where !(one.Clause.SizeOf is { } size && size.Cases == 1) select new NeedsGroups(one.Of);

    [Rule] static Facts<NeedsGroups> OtherRules(Table<ReaderOf> all, Table<Saying> sayings) => from one in all join saying in sayings.Rows on one.Of.Repeat equals saying.In where saying.Kind != SayingKind.Whole select new NeedsGroups(one.Of);

    [Rule] static Facts<NeedsGroups> NotSaid(Table<IsToBeSaid> all) => from one in all from groups in one.By where !one.In.IsRowed select new NeedsGroups(groups);

    [Rule] static Facts<IsRowed> Rowed(Table<FirstBasis> all) => from one in all where one.By is not null select new IsRowed(one.In);

    // Every row must get what its group has, for no other reason.
    [Rule]
    static Facts<AsksMore> More(Table<NewTest> tests) => from test in tests where test.Kind != TestKind.OfRow || !test.At.SameAs.Contains(test.In.Row) select new AsksMore(test.In);

    [Rule] static Facts<AsksGroup> ForGroup(Table<NewTest> tests) => from test in tests where test.Kind == TestKind.OfRow select new AsksGroup(test.In);

    [Rule]
    static Facts<NeedsGroups> NotForAll(Table<FirstBasis> all) =>
        from one in all
        where IsReader(one.Basis)
        from groups in one.By
        where one.Basis.AsksMore || !one.Basis.AsksGroup || one.Basis.Row.Term.Type is not { } type || type.Declared != groups.Table || !AreSame(AboutOf(one.In.HeadOf), one.Basis.Row)
        select new NeedsGroups(groups);

    // The fact must reach everyone in a group: along each link, or against each.
    [Rule]
    static Facts<NeedsGroups> NotAll(Table<Goal> goals, Table<Goal> others, Table<Grouping> all) =>
        from one in all.Rows
        join along in goals.Rows on one.Along equals along.Of
        join back in others.Rows on one.Back equals back.Of
        where along.Fails && back.Fails
        select new NeedsGroups(one);

    [Rule] static Facts<GoesByRows> ByRows(Table<ReaderOf> all) => from one in all where !one.Of.NeedsGroups select new GoesByRows(one.Of, one.Clause);

    [Rule]
    static Facts<NewRule> ForTaken(Table<FirstSpare> all, Table<Goal> goals, Table<FirstBasis> bases) =>
        from one in all
        where !one.Clause.IsLeftOut
        join goal in goals.Rows on one.Clause equals goal.Without
        where MayBeSaid(goal)
        join basis in bases on new { goal.Of, As = AsOf(goal) } equals new { basis.In.Root.Of, basis.In.As }
        where basis.By is null && !basis.In.ShownFor.Contains(goal)
        from about in AboutOf(basis.In.HeadOf)
        select new NewRule(one.Clause, basis.Basis, about);

    [Rule]
    static Facts<NewRule> ForGroups(Table<GoesByRows> all, Table<FirstBasis> bases, Table<MemberOf> members) =>
        from one in all
        join basis in bases on (Ref<Grouping>?)one.Of equals basis.By
        where !IsReader(basis.Basis)
        from about in AboutOf(basis.In.HeadOf)
        join member in members on new { By = basis.Basis, Group = about } equals new { member.By, member.Group }
        select new NewRule(basis.In.Root.Of, basis.Basis, member.Row);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Speaking
{
    [Rule] static Facts<IsSaidIn> Items(Table<Item> items) => from item in items.Rows select new IsSaidIn(item.Of, item.Formula);

    [Rule] static Facts<IsSaidIn> Made(Table<Clause> clauses) => from clause in clauses.Rows select new IsSaidIn(clause, clause.Made);

    [Rule] static Facts<IsSaidIn> InA(Table<IsSaidIn> all) => from one in all from part in one.Formula.A select new IsSaidIn(one.Clause, part);

    [Rule] static Facts<IsSaidIn> InB(Table<IsSaidIn> all) => from one in all from part in one.Formula.B select new IsSaidIn(one.Clause, part);

    [Rule] static Facts<IsSaidIn> InC(Table<IsSaidIn> all) => from one in all from part in one.Formula.C select new IsSaidIn(one.Clause, part);

    [Rule] static Facts<IsSaidIn> ByMeaning(Table<IsSaidIn> all) => from one in all from value in one.Formula.StandsFor select new IsSaidIn(one.Clause, value);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Helping
{
    static bool IsState(Ref<Formula> formula) => formula.Kind == NodeKind.Local && formula.Number == Weighing.Here;

    [Rule] static Facts<HasState> Itself(Table<Formula> formulas) => from f in formulas.Rows where IsState(f) select new HasState(f);

    [Rule] static Facts<HasState> InParts(Table<Formula> formulas) => from f in formulas.Rows where (f.A is { } a && a.HasState) || (f.B is { } b && b.HasState) || (f.C is { } c && c.HasState) select new HasState(f);

    [Rule] static Facts<HasState> ByMeaning(Table<Meaning> meanings) => from one in meanings where one.Value.HasState select new HasState(one.Variable);

    /// <summary>Whether something that is true stays so when its first part becomes true, or the others.</summary>
    static bool KeepsFirst(Ref<Formula> formula) => formula.Kind == NodeKind.Binary && (BinaryKind)formula.Number is BinaryKind.And or BinaryKind.Or;

    static bool KeepsOthers(Ref<Formula> formula) => KeepsFirst(formula) || formula.Kind == NodeKind.Choose;

    [Rule]
    static Facts<MayStop> Turned(Table<Formula> formulas) =>
        from f in formulas.Rows
        where (f.A is { } a && (a.MayStop || (a.HasState && !KeepsFirst(f)))) || (f.B is { } b && (b.MayStop || (b.HasState && !KeepsOthers(f)))) || (f.C is { } c && (c.MayStop || (c.HasState && !KeepsOthers(f))))
        select new MayStop(f);

    [Rule] static Facts<MayStop> TurnedByMeaning(Table<Meaning> meanings) => from one in meanings where one.Value.MayStop select new MayStop(one.Variable);
}

[Repeat(BoundedBy = "how facts are made from each other")]
static class Sizing
{
    const int Most = 1 << 20;

    static Extent Both(Extent one, Extent other) => new((int)Math.Min(Most, (long)one.Cases * other.Cases), Math.Min(Most, one.Rows + other.Rows));

    static Extent Either(Extent one, Extent other) => new(Math.Min(Most, one.Cases + other.Cases), Math.Max(one.Rows, other.Rows));

    static Extent WithRow(Extent extent, bool isRow) => new(extent.Cases, Math.Min(Most, extent.Rows + (isRow ? 1 : 0)));

    [Rule] static Facts<ExtentOf> Plainly(Table<Item> items) => from item in items.Rows where item.OpensTo is null select new ExtentOf(item, new Extent(1, item.Table is null ? 0 : 1));

    [Rule] static Facts<ExtentOf> Opened(Table<Item> items) => from item in items.Rows from fact in item.OpensTo from extent in fact.MakersOf select new ExtentOf(item, WithRow(extent, item.Table is not null));

    [Rule] static Facts<ExtentUpTo> First(Table<ExtentOf> all) => from one in all where one.Item.Place == 0 select new ExtentUpTo(one.Item, one.Extent);

    [Rule]
    static Facts<ExtentUpTo> Next(Table<ExtentUpTo> all, Table<ExtentOf> extents) =>
        from before in all join one in extents on new { before.Item.Of, Place = before.Item.Place + 1 } equals new { one.Item.Of, one.Item.Place } select new ExtentUpTo(one.Item, Both(before.Extent, one.Extent));

    [Rule] static Facts<SizeOf> Nothing(Table<Clause> clauses) => from clause in clauses.Rows where clause.Items == 0 select new SizeOf(clause, new Extent(1, 0));

    [Rule] static Facts<SizeOf> All(Table<ExtentUpTo> all) => from one in all where one.Item.Place == one.Item.Of.Items - 1 select new SizeOf(one.Item.Of, one.Extent);

    [Rule] static Facts<MakersUpTo> FirstMaker(Table<SizeOf> all) => from one in all where one.Clause.Kind == ClauseKind.Rule && one.Clause.Place == 0 select new MakersUpTo(one.Clause, one.Extent);

    [Rule]
    static Facts<MakersUpTo> NextMaker(Table<MakersUpTo> all, Table<SizeOf> sizes) =>
        from before in all
        join one in sizes on new { Fact = before.Last.Makes, Place = before.Last.Place + 1 } equals new { Fact = one.Clause.Makes, one.Clause.Place }
        where one.Clause.Kind == ClauseKind.Rule
        select new MakersUpTo(one.Clause, Either(before.Extent, one.Extent));

    [Rule] static Facts<MakersOf> AllMakers(Table<MakersUpTo> all) => from one in all where one.Last.Place == one.Last.Makes.LastPlace select new MakersOf(one.Last.Makes, one.Extent);
}

[Repeat(BoundedBy = "how facts are made from each other")]
static class MayingUse
{
    static Ref<Declared>? AsOf(Ref<Goal> goal) => goal.Without.Makes == goal.Of.Makes ? null : goal.Without.Makes;

    [Rule] static Facts<MayUse> Itself(Table<Proves> all) => from one in all select new MayUse(one.Goal.Of, AsOf(one.Goal), one.By);

    [Rule]
    static Facts<MayUse> ForItems(Table<MayUse> all, Table<OpensTo> opened, Table<Clause> clauses) =>
        from one in all join item in opened on one.By equals item.Item.Of join maker in clauses.Rows on item.Fact equals maker.Makes select new MayUse(one.Of, one.As, maker);
}

[Repeat(BoundedBy = "how facts are made from each other")]
static class CountingWays
{
    static int Times(int one, int other) => (int)Math.Min(1 << 20, (long)one * other);

    [Rule] static Facts<WaysOf> NoRows(Table<UsedAmong> all) => from one in all where one.Clause.Rows == 0 select new WaysOf(one.Rows, one.Clause, 1);

    [Rule] static Facts<WaysOf> Last(Table<WaysUpTo> all) => from one in all where one.Item.Place == one.Item.Of.Rows - 1 select new WaysOf(one.Rows, one.Item.Of, one.Ways);

    [Rule]
    static Facts<WaysUpTo> First(Table<UsedAmong> all, Table<Item> items) =>
        from one in all join item in items.Rows on new { Of = one.Clause, Place = 0 } equals new { item.Of, item.Place } where item.Table is not null && item.OpensTo is null select new WaysUpTo(one.Rows, item, one.Rows);

    [Rule]
    static Facts<WaysUpTo> Next(Table<WaysUpTo> all, Table<Item> items) =>
        from before in all
        join item in items.Rows on new { before.Item.Of, Place = before.Item.Place + 1 } equals new { item.Of, item.Place }
        where item.Table is not null && item.OpensTo is null
        select new WaysUpTo(before.Rows, item, Times(before.Ways, before.Rows));

    // Rows of a fact are those of the case and those that its rules find there.
    [Rule]
    static Facts<WaysUpTo> FirstOpened(Table<UsedAmong> all, Table<Item> items, Table<FoundUpTo> found) =>
        from one in all
        join item in items.Rows on new { Of = one.Clause, Place = 0 } equals new { item.Of, item.Place }
        where item.Table is not null
        from fact in item.OpensTo
        join rows in found on new { one.Rows, Fact = fact } equals new { rows.Rows, Fact = rows.Last.Makes }
        where rows.Last.Place == fact.LastPlace
        select new WaysUpTo(one.Rows, item, one.Rows + rows.Found);

    [Rule]
    static Facts<WaysUpTo> NextOpened(Table<WaysUpTo> all, Table<Item> items, Table<FoundUpTo> found) =>
        from before in all
        join item in items.Rows on new { before.Item.Of, Place = before.Item.Place + 1 } equals new { item.Of, item.Place }
        where item.Table is not null
        from fact in item.OpensTo
        join rows in found on new { before.Rows, Fact = fact } equals new { rows.Rows, Fact = rows.Last.Makes }
        where rows.Last.Place == fact.LastPlace
        select new WaysUpTo(before.Rows, item, Times(before.Ways, before.Rows + rows.Found));

    // A clause with too many ways is not tried, and finds nothing.
    static int FoundIn(int ways) => ways <= Shortening.MostWays ? ways : 0;

    [Rule] static Facts<FoundUpTo> FirstMaker(Table<WaysOf> all) => from one in all where one.Clause.Place == 0 select new FoundUpTo(one.Rows, one.Clause, FoundIn(one.Ways));

    [Rule]
    static Facts<FoundUpTo> NextMaker(Table<FoundUpTo> all, Table<WaysOf> ways) =>
        from before in all
        join one in ways on new { before.Rows, Fact = before.Last.Makes, Place = before.Last.Place + 1 } equals new { one.Rows, Fact = one.Clause.Makes, one.Clause.Place }
        select new FoundUpTo(before.Rows, one.Clause, Math.Min(1 << 20, before.Found + FoundIn(one.Ways)));
}

[Repeat(BoundedBy = "how many rows there are, and how deep expressions are")]
static class Proving
{
    // Rows, one after another.

    /// <summary>The place of the item that comes next.</summary>
    static int NextPlace(Ref<Placed> placed) => placed.Item is { } item ? item.Place + 1 : 0;

    static bool IsComplete(Ref<Placed> placed) => NextPlace(placed) == placed.Of.Items;

    [Rule] static Facts<AsksAny> ForCases(Table<IsCased> all) => from one in all select new AsksAny(one.Of, 0);

    [Rule] static Facts<Placed> Nothing(Table<AsksAny> all) => from one in all select new Placed(one.Clause, null, null, null, null);

    [Rule] static Facts<Placed> NothingTried(Table<IsTried> all) => from one in all select new Placed(one.By, null, null, null, null);

    [Rule]
    static Facts<IsAny> NothingYet(Table<AsksAny> all, Table<Placed> placed) =>
        from one in all join start in placed.Rows on new { Of = one.Clause, Item = (Ref<Item>?)null } equals new { start.Of, start.Item } select new IsAny(start, one.From, one.From);

    static bool IsNewRow(Ref<Item> item) => item.Table is not null && item.OpensTo is null;

    [Rule]
    static Facts<Term> NewRow(Table<IsAny> all, Table<Item> items, Table<Term> terms) =>
        from one in all
        join item in items.Rows on new { one.Placed.Of, Place = NextPlace(one.Placed) } equals new { item.Of, item.Place }
        where IsNewRow(item)
        join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind
        select new Term(NodeKind.Local, item.Formula.Type, null, null, one.Next, nothing, nothing, nothing);

    [Rule]
    static Facts<GoesOnWith> WithNewRow(Table<IsAny> all, Table<Item> items, Table<Term> terms) =>
        from one in all
        join item in items.Rows on new { one.Placed.Of, Place = NextPlace(one.Placed) } equals new { item.Of, item.Place }
        where IsNewRow(item)
        join row in terms.Rows on new { Kind = NodeKind.Local, item.Formula.Type, Number = one.Next } equals new { row.Kind, row.Type, row.Number }
        select new GoesOnWith(one.Placed, one.From, one.Next + 1, row, null);

    [Rule]
    static Facts<GoesOnWith> WithTest(Table<IsAny> all, Table<Item> items) =>
        from one in all
        join item in items.Rows on new { one.Placed.Of, Place = NextPlace(one.Placed) } equals new { item.Of, item.Place }
        where item.Table is null && item.OpensTo is null
        select new GoesOnWith(one.Placed, one.From, one.Next, null, null);

    [Rule]
    static Facts<AsksAny> ForItem(Table<IsAny> all, Table<OpensTo> opened, Table<Clause> clauses) =>
        from one in all
        join item in opened on new { one.Placed.Of, Place = NextPlace(one.Placed) } equals new { item.Item.Of, item.Item.Place }
        join maker in clauses.Rows on item.Fact equals maker.Makes
        select new AsksAny(maker, one.Next);

    [Rule]
    static Facts<GoesOnWith> WithMade(Table<IsAny> all, Table<OpensTo> opened, Table<IsAny> makers, Table<SaysOf> says) =>
        from one in all
        join item in opened on new { one.Placed.Of, Place = NextPlace(one.Placed) } equals new { item.Item.Of, item.Item.Place }
        join maker in makers on new { Fact = item.Fact, From = one.Next } equals new { Fact = maker.Placed.Of.Makes, maker.From }
        where IsComplete(maker.Placed)
        from rows in maker.Placed.RowsOf
        join said in says on new { Rows = rows, Formula = maker.Placed.Of.Made } equals new { said.Rows, said.Formula }
        select new GoesOnWith(one.Placed, one.From, maker.Next, said.Term, maker.Placed);

    [Rule]
    static Facts<Placed> Further(Table<GoesOnWith> all, Table<Item> items) =>
        from one in all join item in items.Rows on new { one.Before.Of, Place = NextPlace(one.Before) } equals new { item.Of, item.Place } select new Placed(one.Before.Of, one.Before, item, one.Row, one.By);

    [Rule]
    static Facts<IsAny> FurtherAny(Table<GoesOnWith> all, Table<Placed> placed) =>
        from one in all join next in placed.Rows on new { Before = (Ref<Placed>?)one.Before, one.Row, one.By } equals new { next.Before, next.Row, next.By } select new IsAny(next, one.From, one.Next);

    [Rule] static Facts<RowsOf> Itself(Table<Placed> all) => from one in all.Rows where NextPlace(one) == one.Of.Rows select new RowsOf(one, one);

    [Rule] static Facts<RowsOf> LikeBefore(Table<Placed> all) => from one in all.Rows where NextPlace(one) > one.Of.Rows from before in one.Before from rows in before.RowsOf select new RowsOf(one, rows);

    // What formulas say of rows.

    /// <summary>The row that a variable of a clause is.</summary>
    static Ref<Term>? RowOf(Ref<Placed> rows, Ref<Formula> variable)
    {
        var at = rows;
        for (var i = 0; i < Shortening.MostRows; i++)
        {
            if (at.Item is not { } item) return null;
            if (item.Formula == variable) return at.Row;
            if (at.Before is not { } before) return null;
            at = before;
        }

        return null;
    }

    static bool HasAllRows(Ref<Placed> placed) => NextPlace(placed) == placed.Of.Rows;

    [Rule]
    static Facts<SaysOf> Rows(Table<IsSaidIn> said, Table<Placed> placed) =>
        from one in said
        where one.Formula.Kind == NodeKind.Local
        join rows in placed.Rows on one.Clause equals rows.Of
        where HasAllRows(rows)
        from row in RowOf(rows, one.Formula)
        select new SaysOf(rows, one.Formula, row);

    [Rule]
    static Facts<SaysOf> States(Table<IsSaidIn> said, Table<Placed> placed, Table<Term> terms) =>
        from one in said
        where one.Formula.Kind == NodeKind.Local && one.Formula.Number == Weighing.Here
        join rows in placed.Rows on one.Clause equals rows.Of
        where HasAllRows(rows)
        join state in terms.Rows on new { Kind = NodeKind.Const, Number = one.Clause.Kind == ClauseKind.Next ? 1 : 2 } equals new { state.Kind, state.Number }
        select new SaysOf(rows, one.Formula, state);

    [Rule]
    static Facts<SaysOf> ByMeaning(Table<IsSaidIn> said, Table<SaysOf> all) =>
        from one in said
        from value in one.Formula.StandsFor
        join known in all on new { Formula = value, Of = one.Clause } equals new { known.Formula, known.Rows.Of }
        select new SaysOf(known.Rows, one.Formula, known.Term);

    [Rule]
    static Facts<SaysOf> SaysNothing(Table<IsSaidIn> said, Table<Placed> placed, Table<Term> terms) =>
        from one in said
        where one.Formula.Kind == NodeKind.Absent
        join rows in placed.Rows on one.Clause equals rows.Of
        where HasAllRows(rows)
        join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind
        select new SaysOf(rows, one.Formula, nothing);

    static bool IsBuilt(NodeKind kind) => kind is not (NodeKind.Local or NodeKind.Absent);

    [Rule]
    static Facts<PartsOf> Parts(Table<IsSaidIn> said, Table<Placed> placed, Table<SaysOf> firsts, Table<SaysOf> seconds, Table<SaysOf> thirds) =>
        from one in said
        where IsBuilt(one.Formula.Kind)
        join rows in placed.Rows on one.Clause equals rows.Of
        where HasAllRows(rows)
        from a in one.Formula.A from b in one.Formula.B from c in one.Formula.C
        join x in firsts on new { Rows = rows, Formula = a } equals new { x.Rows, x.Formula }
        join y in seconds on new { Rows = rows, Formula = b } equals new { y.Rows, y.Formula }
        join z in thirds on new { Rows = rows, Formula = c } equals new { z.Rows, z.Formula }
        select new PartsOf(rows, one.Formula, x.Term, y.Term, z.Term);

    [Rule] static Facts<Term> Built(Table<PartsOf> all) => from one in all let f = one.Formula select new Term(f.Kind, f.Type, f.Table, f.Name, f.Number, one.A, one.B, one.C);

    [Rule]
    static Facts<SaysOf> SaysBuilt(Table<PartsOf> all, Table<Term> terms) =>
        from one in all
        let f = one.Formula
        join t in terms.Rows on new { f.Kind, f.Type, f.Table, f.Name, f.Number, A = (Ref<Term>?)one.A, B = (Ref<Term>?)one.B, C = (Ref<Term>?)one.C } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        from simple in t.Simplest
        select new SaysOf(one.Rows, one.Formula, simple);

    // Terms in their simplest form. See Simplifying.

    [Rule] static Facts<Term> NoTerm(Table<Formula> formulas) => from f in formulas.Rows where f.Kind == NodeKind.Absent select new Term(NodeKind.Absent, null, null, null, 0, null, null, null);

    [Rule]
    static Facts<Term> Truths(Table<Formula> formulas, Table<Term> terms) =>
        from f in formulas.Rows where f.Kind == NodeKind.Const && f.Number is 1 or 2 join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind select new Term(f.Kind, f.Type, f.Table, f.Name, f.Number, nothing, nothing, nothing);

    /// <summary>The column that is read of a fact whose columns are known.</summary>
    static Ref<Term>? ColumnIn(Ref<Term> column, Ref<Term> made)
    {
        if (column.Kind != NodeKind.ColumnOf || made.Kind != NodeKind.Emit || made.Table is not { } fact || made.A is not { } first) return null;
        var at = first;
        for (var i = 0; i < 64; i++)
        {
            if (fact.Columns.At(i) is not { } field || at.Kind != NodeKind.Items) return null;
            if (field.Name == column.Name) return at.A;
            if (at.B is not { } rest) return null;
            at = rest;
        }

        return null;
    }

    [Rule] static Facts<Simplest> NothingItself(Table<Term> terms) => from t in terms.Rows where t.Kind == NodeKind.Absent select new Simplest(t, t);

    [Rule]
    static Facts<Simplest> TermItself(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.None && ColumnIn(t, a) is null select new Simplest(t, t);

    [Rule] static Facts<Simplest> ItsColumn(Table<Term> terms) => from t in terms.Rows from a in t.A from value in ColumnIn(t, a) select new Simplest(t, value);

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

    [Rule]
    static Facts<Rewritten> Others(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Other
        from x in TermMaking.OtherA(t.Kind, a) from y in TermMaking.OtherB(t.Kind, a, b, c)
        join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind
        select new Rewritten(t, TermMaking.OtherKind(t.Kind), t.Type, TermMaking.OtherName(t.Kind, a), TermMaking.OtherNumber(t.Kind, b), x, y, nothing);

    [Rule]
    static Facts<Term> AskFirst(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Both from x in a.B select new Term(t.Kind, t.Type, null, null, 0, x, b, c);

    [Rule]
    static Facts<Term> AskSecond(Table<Term> terms) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Both from x in a.C select new Term(t.Kind, t.Type, null, null, 0, x, b, c);

    [Rule]
    static Facts<Rewritten> OfBoth(Table<Term> terms, Table<Term> firsts, Table<Term> seconds) =>
        from t in terms.Rows from a in t.A from b in t.B from c in t.C
        where TermMaking.WayOf(t.Kind, t.Type, t.Number, a, b, c) == Simpler.Both
        from condition in a.A from x in a.B from y in a.C
        join first in firsts.Rows on new { t.Kind, A = (Ref<Term>?)x } equals new { first.Kind, first.A }
        join second in seconds.Rows on new { t.Kind, A = (Ref<Term>?)y } equals new { second.Kind, second.A }
        from one in first.Simplest from other in second.Simplest
        select new Rewritten(t, NodeKind.Choose, t.Type, null, 0, condition, one, other);

    [Rule] static Facts<Term> Made(Table<Rewritten> all) => from one in all select new Term(one.Kind, one.Type, null, one.Name, one.Number, one.A, one.B, one.C);

    [Rule]
    static Facts<Simplest> ByOther(Table<Rewritten> all, Table<Term> terms) =>
        from one in all
        join t in terms.Rows on new { one.Kind, one.Type, Table = (Ref<Declared>?)null, one.Name, one.Number, A = (Ref<Term>?)one.A, B = (Ref<Term>?)one.B, C = (Ref<Term>?)one.C } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        from simple in t.Simplest
        select new Simplest(one.Term, simple);

    // Cases, and what is so in them.

    [Rule]
    static Facts<Case> Cases(Table<IsCased> all, Table<IsAny> rows) =>
        from one in all join any in rows on new { one.Of, From = 0 } equals new { any.Placed.Of, any.From } where IsComplete(any.Placed) select new Case(any.Placed, one.As);

    [Rule] static Facts<IsInCase> Root(Table<Case> cases) => from one in cases.Rows select new IsInCase(one, one.Root, 0);

    [Rule] static Facts<IsInCase> Earlier(Table<IsInCase> all) => from one in all from before in one.Placed.Before select new IsInCase(one.In, before, one.Depth);

    [Rule] static Facts<IsInCase> Behind(Table<IsInCase> all) => from one in all from maker in one.Placed.By select new IsInCase(one.In, maker, one.Depth + 1);

    [Rule]
    static Facts<IsGiven> Tests(Table<IsInCase> all, Table<SaysOf> says) =>
        from one in all
        from item in one.Placed.Item
        where item.Table is null
        from rows in one.Placed.RowsOf
        join said in says on new { Rows = rows, item.Formula } equals new { said.Rows, said.Formula }
        select new IsGiven(one.In, said.Term);

    [Rule] static Facts<At> OfGiven(Table<IsGiven> all) => from one in all select new At(one.In, one.Term);

    [Rule] static Facts<At> OfRows(Table<IsInCase> all) => from one in all from row in one.Placed.Row select new At(one.In, row);

    [Rule]
    static Facts<At> OfHead(Table<Case> cases, Table<SaysOf> says) =>
        from one in cases.Rows from rows in one.Root.RowsOf join said in says on new { Rows = rows, Formula = one.Root.Of.Made } equals new { said.Rows, said.Formula } select new At(one, said.Term);

    [Rule] static Facts<At> PartA(Table<At> all) => from at in all.Rows from part in at.Term.A select new At(at.In, part);

    [Rule] static Facts<At> PartB(Table<At> all) => from at in all.Rows from part in at.Term.B select new At(at.In, part);

    [Rule] static Facts<At> PartC(Table<At> all) => from at in all.Rows from part in at.Term.C select new At(at.In, part);

    [Rule] static Facts<AtA> KnownA(Table<At> all, Table<At> parts) => from at in all.Rows from a in at.Term.A join part in parts.Rows on new { at.In, Term = a } equals new { part.In, part.Term } select new AtA(at, part);

    [Rule] static Facts<AtB> KnownB(Table<At> all, Table<At> parts) => from at in all.Rows from b in at.Term.B join part in parts.Rows on new { at.In, Term = b } equals new { part.In, part.Term } select new AtB(at, part);

    [Rule] static Facts<AtC> KnownC(Table<At> all, Table<At> parts) => from at in all.Rows from c in at.Term.C join part in parts.Rows on new { at.In, Term = c } equals new { part.In, part.Term } select new AtC(at, part);

    [Rule] static Facts<IsKnown> Given(Table<IsGiven> all, Table<At> ats) => from one in all join at in ats.Rows on new { one.In, one.Term } equals new { at.In, at.Term } select new IsKnown(at);

    static bool Is(Ref<At> at, BinaryKind kind) => at.Term.Kind == NodeKind.Binary && (BinaryKind)at.Term.Number == kind;

    [Rule] static Facts<IsKnown> FirstOfAll(Table<IsKnown> all) => from one in all where Is(one.At, BinaryKind.And) from part in one.At.AtA select new IsKnown(part);

    [Rule] static Facts<IsKnown> SecondOfAll(Table<IsKnown> all) => from one in all where Is(one.At, BinaryKind.And) from part in one.At.AtB select new IsKnown(part);

    // What was found for the fact of the clause itself, others have found for theirs.
    static bool IsTaken(Ref<At> at) => at.In.As is not null && at.Term.Kind == NodeKind.FactOf && at.Term.Table == at.In.Root.Of.Makes;

    [Rule]
    static Facts<Term> TakenAs(Table<IsKnown> all) => from one in all where IsTaken(one.At) let t = one.At.Term select new Term(t.Kind, t.Type, one.At.In.As, t.Name, t.Number, t.A, t.B, t.C);

    [Rule]
    static Facts<IsGiven> KnownAs(Table<IsKnown> all, Table<Term> terms) =>
        from one in all
        where IsTaken(one.At)
        let own = one.At.Term
        join t in terms.Rows on new { own.Kind, own.Type, Table = one.At.In.As, own.Name, own.Number, own.A, own.B, own.C } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        select new IsGiven(one.At.In, t);

    // What is the same.

    static bool IsOpenedTest(Ref<Placed> placed) => placed.By is not null && placed.Item is { } item && item.Table is null;

    static Ref<Term>? FirstColumn(Ref<Term>? made) => made is { } known && known.A is { } columns ? columns.A : null;

    static Ref<Term>? SecondColumn(Ref<Term>? made) => made is { } known && known.A is { } columns && columns.B is { } rest ? rest.A : null;

    static Ref<Formula>? AskedBy(Ref<Placed> placed) => placed.Item is { } item ? Shortening.AskedIn(item.Formula) : null;

    [Rule]
    static Facts<IsAlike> KeyOfMade(Table<IsInCase> all, Table<SaysOf> says) =>
        from one in all
        where IsOpenedTest(one.Placed)
        from rows in one.Placed.RowsOf
        from asked in AskedBy(one.Placed)
        join said in says on new { Rows = rows, Formula = asked } equals new { said.Rows, said.Formula }
        from row in said.Term.A
        from key in FirstColumn(one.Placed.Row)
        select new IsAlike(one.In, row, key);

    [Rule]
    static Facts<IsAlike> ValueOfMade(Table<IsInCase> all, Table<SaysOf> says, Table<At> ats) =>
        from one in all
        where IsOpenedTest(one.Placed)
        from rows in one.Placed.RowsOf
        from asked in AskedBy(one.Placed)
        join said in says on new { Rows = rows, Formula = asked } equals new { said.Rows, said.Formula }
        join value in ats.Rows on new { one.In, Kind = NodeKind.ValueOf, A = (Ref<Term>?)said.Term } equals new { value.In, value.Term.Kind, value.Term.A }
        from made in SecondColumn(one.Placed.Row)
        select new IsAlike(one.In, value.Term, made);

    [Rule] static Facts<SameAs> AsItself(Table<At> all) => from at in all.Rows select new SameAs(at, at);

    [Rule]
    static Facts<SameAs> Alike(Table<IsAlike> all, Table<At> ones, Table<At> others) =>
        from one in all
        join at in ones.Rows on new { one.In, Term = one.One } equals new { at.In, at.Term }
        join other in others.Rows on new { one.In, Term = one.Other } equals new { other.In, other.Term }
        select new SameAs(at, other);

    [Rule] static Facts<SameAs> Equal(Table<IsKnown> all) => from one in all where Is(one.At, BinaryKind.Equal) from a in one.At.AtA from b in one.At.AtB select new SameAs(a, b);

    [Rule] static Facts<SameAs> TurnedRound(Table<SameAs> all) => from one in all select new SameAs(one.Other, one.One);

    [Rule] static Facts<SameAs> Through(Table<SameAs> all, Table<SameAs> others) => from one in all where one.One != one.Other join other in others on one.Other equals other.One select new SameAs(one.One, other.Other);

    static bool SayTheSame(Ref<Term> one, Ref<Term> other) => one.Kind == other.Kind && one.Type == other.Type && one.Table == other.Table && one.Name == other.Name && one.Number == other.Number;

    [Rule]
    static Facts<SameAs> ByA(Table<SameAs> all, Table<At> ones, Table<At> others) =>
        from same in all
        where same.One != same.Other
        join one in ones.Rows on new { same.One.In, A = (Ref<Term>?)same.One.Term } equals new { one.In, one.Term.A }
        join other in others.Rows on new { same.Other.In, A = (Ref<Term>?)same.Other.Term } equals new { other.In, other.Term.A }
        where SayTheSame(one.Term, other.Term)
        from b in one.AtB from b2 in other.AtB where b.SameAs.Contains(b2)
        from c in one.AtC from c2 in other.AtC where c.SameAs.Contains(c2)
        select new SameAs(one, other);

    [Rule]
    static Facts<SameAs> ByB(Table<SameAs> all, Table<At> ones, Table<At> others) =>
        from same in all
        where same.One != same.Other
        join one in ones.Rows on new { same.One.In, B = (Ref<Term>?)same.One.Term } equals new { one.In, one.Term.B }
        join other in others.Rows on new { same.Other.In, B = (Ref<Term>?)same.Other.Term } equals new { other.In, other.Term.B }
        where SayTheSame(one.Term, other.Term)
        from a in one.AtA from a2 in other.AtA where a.SameAs.Contains(a2)
        from c in one.AtC from c2 in other.AtC where c.SameAs.Contains(c2)
        select new SameAs(one, other);

    [Rule]
    static Facts<SameAs> ByC(Table<SameAs> all, Table<At> ones, Table<At> others) =>
        from same in all
        where same.One != same.Other
        join one in ones.Rows on new { same.One.In, C = (Ref<Term>?)same.One.Term } equals new { one.In, one.Term.C }
        join other in others.Rows on new { same.Other.In, C = (Ref<Term>?)same.Other.Term } equals new { other.In, other.Term.C }
        where SayTheSame(one.Term, other.Term)
        from a in one.AtA from a2 in other.AtA where a.SameAs.Contains(a2)
        from b in one.AtB from b2 in other.AtB where b.SameAs.Contains(b2)
        select new SameAs(one, other);

    [Rule]
    static Facts<SameAs> InOptional(Table<SameAs> all, Table<At> ats) =>
        from same in all
        where same.Other.Term.Kind == NodeKind.Some
        join value in ats.Rows on new { same.One.In, Kind = NodeKind.ValueOf, A = (Ref<Term>?)same.One.Term } equals new { value.In, value.Term.Kind, value.Term.A }
        from inside in same.Other.AtA
        select new SameAs(value, inside);

    [Rule] static Facts<SameAs> Chosen(Table<At> ats) => from at in ats.Rows where at.Term.Kind == NodeKind.Choose from condition in at.AtA where condition.Holds from value in at.AtB select new SameAs(at, value);

    // What holds.

    [Rule] static Facts<Holds> IfKnown(Table<IsKnown> all) => from one in all select new Holds(one.At);

    [Rule] static Facts<Holds> True(Table<At> ats) => from at in ats.Rows where at.Term.Kind == NodeKind.Const && at.Term.Number == 1 select new Holds(at);

    [Rule] static Facts<Holds> Both(Table<At> ats) => from at in ats.Rows where Is(at, BinaryKind.And) from a in at.AtA from b in at.AtB where a.Holds && b.Holds select new Holds(at);

    [Rule] static Facts<Holds> Either(Table<At> ats) => from at in ats.Rows where Is(at, BinaryKind.Or) from a in at.AtA from b in at.AtB where a.Holds || b.Holds select new Holds(at);

    [Rule] static Facts<Holds> Equals(Table<At> ats) => from at in ats.Rows where Is(at, BinaryKind.Equal) from a in at.AtA from b in at.AtB where a.SameAs.Contains(b) select new Holds(at);

    [Rule] static Facts<Holds> HasValue(Table<At> ats) => from at in ats.Rows where at.Term.Kind == NodeKind.HasValue from optional in at.AtA where optional.IsThere select new Holds(at);

    [Rule] static Facts<Holds> LikeOther(Table<SameAs> all) => from one in all where one.Other.Holds select new Holds(one.One);

    [Rule] static Facts<IsThere> ThereLikeOther(Table<SameAs> all) => from one in all where one.Other.IsThere || one.Other.Term.Kind == NodeKind.Some select new IsThere(one.One);

    [Rule] static Facts<IsThere> IfKnownThere(Table<IsKnown> all) => from one in all where one.At.Term.Kind == NodeKind.HasValue from optional in one.At.AtA select new IsThere(optional);

    // Every row has a group.
    [Rule]
    static Facts<IsThere> Groups(Table<Grouping> all, Table<At> ats) =>
        from groups in all.Rows
        from fact in groups.Of.Makes
        where fact.FirstSaying == groups.Of && fact.LastSaying == groups.Of
        join at in ats.Rows on new { Kind = NodeKind.FactOf, Table = (Ref<Declared>?)fact } equals new { at.Term.Kind, at.Term.Table }
        select new IsThere(at);

    // Other clauses on the rows of a case.

    [Rule] static Facts<IsRow> RowsOfCase(Table<IsInCase> all) => from one in all from item in one.Placed.Item from table in item.Table from row in one.Placed.Row select new IsRow(one.In, table, row);

    static Ref<Declared>? TableOf(Ref<Term> row) => row.Type is { } type && type.Form == TypeForm.Ref ? type.Declared : null;

    // A row that is not gone over is there too if something refers to it.
    [Rule]
    static Facts<IsRow> RowOfHead(Table<Case> cases, Table<SaysOf> says) =>
        from one in cases.Rows
        from rows in one.Root.RowsOf
        join said in says on new { Rows = rows, Formula = one.Root.Of.Made } equals new { said.Rows, said.Formula }
        from row in FirstColumn(said.Term)
        from table in TableOf(row)
        select new IsRow(one, table, row);

    [Rule]
    static Facts<IsMet> Begin(Table<Case> cases, Table<IsTried> tried, Table<Placed> placed) =>
        from one in cases.Rows
        join clause in tried on new { one.Root.Of, one.As } equals new { clause.Of, clause.As }
        join start in placed.Rows on new { Of = clause.By, Item = (Ref<Item>?)null } equals new { start.Of, start.Item }
        select new IsMet(one, start, 0);

    [Rule]
    static Facts<TriesRow> Next(Table<IsMet> all, Table<Item> items, Table<IsRow> rows) =>
        from one in all
        where one.Items < one.Placed.Of.Rows
        join item in items.Rows on new { one.Placed.Of, Place = one.Items } equals new { item.Of, item.Place }
        from table in item.Table
        join row in rows on new { one.In, Table = table } equals new { row.In, row.Table }
        select new TriesRow(one.In, one.Placed, item, row.Row);

    [Rule] static Facts<Placed> Tried(Table<TriesRow> all) => from one in all select new Placed(one.Before.Of, one.Before, one.Item, one.Row, null);

    [Rule]
    static Facts<IsMet> Met(Table<TriesRow> all, Table<Placed> placed) =>
        from one in all
        join next in placed.Rows on new { Before = (Ref<Placed>?)one.Before, Row = (Ref<Term>?)one.Row, By = (Ref<Placed>?)null } equals new { next.Before, next.Row, next.By }
        select new IsMet(one.In, next, one.Item.Place + 1);

    [Rule]
    static Facts<At> Asked(Table<IsMet> all, Table<Item> items, Table<SaysOf> says) =>
        from one in all
        where one.Items >= one.Placed.Of.Rows
        join item in items.Rows on new { one.Placed.Of, Place = one.Items } equals new { item.Of, item.Place }
        join said in says on new { Rows = one.Placed, item.Formula } equals new { said.Rows, said.Formula }
        select new At(one.In, said.Term);

    [Rule]
    static Facts<IsMet> MetTest(Table<IsMet> all, Table<Item> items, Table<SaysOf> says, Table<At> ats) =>
        from one in all
        where one.Items >= one.Placed.Of.Rows
        join item in items.Rows on new { one.Placed.Of, Place = one.Items } equals new { item.Of, item.Place }
        join said in says on new { Rows = one.Placed, item.Formula } equals new { said.Rows, said.Formula }
        join at in ats.Rows on new { one.In, said.Term } equals new { at.In, at.Term }
        where at.Holds
        select new IsMet(one.In, one.Placed, one.Items + 1);

    [Rule]
    static Facts<At> Makes(Table<IsMet> all, Table<SaysOf> says) =>
        from one in all
        where one.Items == one.Placed.Of.Items && HasAllRows(one.Placed)
        join said in says on new { Rows = one.Placed, Formula = one.Placed.Of.Made } equals new { said.Rows, said.Formula }
        select new At(one.In, said.Term);

    [Rule]
    static Facts<Finds> Finding(Table<IsMet> all, Table<SaysOf> says, Table<At> ats) =>
        from one in all
        where one.Items == one.Placed.Of.Items && HasAllRows(one.Placed)
        join said in says on new { Rows = one.Placed, Formula = one.Placed.Of.Made } equals new { said.Rows, said.Formula }
        join at in ats.Rows on new { one.In, said.Term } equals new { at.In, at.Term }
        select new Finds(one.In, one.Placed.Of, at);

    // Facts that are finished before the repeat are there as soon as one of their rules finds them. What the repeat itself finds is only
    // there once it was found, so nothing else may follow from it.

    static bool IsFinished(Ref<Clause> clause) => clause.Kind == ClauseKind.Rule && !clause.Of.In.IsRepeat;

    [Rule] static Facts<IsRow> RowsFound(Table<Finds> all) => from one in all where IsFinished(one.By) && one.By.Makes.Combine == Combining.Any && !Bypassing.HasValue(one.By.Makes) select new IsRow(one.In, one.By.Makes, one.Made.Term);

    [Rule]
    static Facts<Holds> FlagsFound(Table<Finds> all, Table<At> ats) =>
        from one in all
        where IsFinished(one.By) && Shortening.IsFlag(one.By.Makes)
        join at in ats.Rows on new { one.In, Kind = NodeKind.FactOf, Table = (Ref<Declared>?)one.By.Makes } equals new { at.In, at.Term.Kind, at.Term.Table }
        from about in at.AtA from columns in one.Made.AtA from key in columns.AtA
        where about.SameAs.Contains(key)
        select new Holds(at);

    static bool IsOptional(Ref<Term> term) => term.Type is { } type && type.Form == TypeForm.Optional;

    [Rule]
    static Facts<IsThere> ValuesFound(Table<Finds> all, Table<At> ats) =>
        from one in all
        where IsFinished(one.By) && one.By.Makes.Keys == 1
        join at in ats.Rows on new { one.In, Kind = NodeKind.FactOf, Table = (Ref<Declared>?)one.By.Makes } equals new { at.In, at.Term.Kind, at.Term.Table }
        where IsOptional(at.Term)
        from about in at.AtA from columns in one.Made.AtA from key in columns.AtA
        where about.SameAs.Contains(key)
        select new IsThere(at);

    // Only one value there means that it is the one that was found.
    [Rule]
    static Facts<SameAs> ValueFound(Table<Finds> all, Table<At> ats, Table<At> values) =>
        from one in all
        where IsFinished(one.By) && one.By.Makes.Keys == 1 && one.By.Makes.Combine == Combining.Only
        join at in ats.Rows on new { one.In, Kind = NodeKind.FactOf, Table = (Ref<Declared>?)one.By.Makes } equals new { at.In, at.Term.Kind, at.Term.Table }
        from about in at.AtA from columns in one.Made.AtA from key in columns.AtA
        where about.SameAs.Contains(key)
        join value in values.Rows on new { one.In, Kind = NodeKind.ValueOf, A = (Ref<Term>?)at.Term } equals new { value.In, value.Term.Kind, value.Term.A }
        from rest in columns.AtB
        from made in rest.AtA
        select new SameAs(value, made);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Costing
{
    [Rule] static Facts<OwnCost> OfRow(Table<Basis> bases) => from basis in bases.Rows select new OwnCost(basis, basis.Row, 1);

    [Rule] static Facts<OwnCost> OfNothing(Table<Basis> bases, Table<At> ats) => from basis in bases.Rows join at in ats.Rows on basis.In equals at.In where at.Term.Kind == NodeKind.Absent select new OwnCost(basis, at, 0);

    static bool IsForbidden(Ref<Basis> basis, Ref<Term> term) => term.Kind == NodeKind.FactOf && basis.By is { } groups && (term.Table == groups.Of.Makes || term.Table == groups.Along.Makes);

    [Rule]
    static Facts<OwnCost> OfParts(Table<Basis> bases, Table<At> ats, Table<Cost> firsts, Table<Cost> seconds, Table<Cost> thirds) =>
        from basis in bases.Rows
        join at in ats.Rows on basis.In equals at.In
        where at.Term.Kind is not (NodeKind.Local or NodeKind.Absent) && !IsForbidden(basis, at.Term)
        from a in at.AtA from b in at.AtB from c in at.AtC
        join x in firsts on new { By = basis, At = a } equals new { x.By, x.At }
        join y in seconds on new { By = basis, At = b } equals new { y.By, y.At }
        join z in thirds on new { By = basis, At = c } equals new { z.By, z.At }
        select new OwnCost(basis, at, Arithmetic.AddSaturating(Arithmetic.AddSaturating(x.Least, y.Least), Arithmetic.AddSaturating(z.Least, 1)));

    [Rule] static Facts<Cost> LikeOther(Table<OwnCost> all, Table<SameAs> same) => from one in all join other in same on one.At equals other.One select new Cost(one.By, other.Other, one.Cost);
}

/// <summary>Finds what repeats do not need.</summary>
[Pipeline(
    Inputs = [
        typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Formula), typeof(Meaning), typeof(Turn), typeof(Saying), typeof(Clause), typeof(Item), typeof(Grouping), typeof(Mention), typeof(IsOutput),
        typeof(byte)],
    Stages = [typeof(Shortening)],
    Outputs = [typeof(Term), typeof(At), typeof(Basis), typeof(IsSaidAs), typeof(FirstSpare), typeof(GoesByRows), typeof(NewRule), typeof(NewTest)])]
public static partial class DetourFinding;
