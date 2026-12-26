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
        typeof(IsOutput), typeof(AllOfIt)],
    Rules = [typeof(Speaking), typeof(Helping), typeof(CountingWays), typeof(Wanting), typeof(Seating), typeof(Resting), typeof(Gathering), typeof(Proving), typeof(Costing)])]
public static class Shortening
{
    /// <summary>How many cases a clause may have, how many ways to choose its rows are tried, and how many rows it may have for that.</summary>
    /// <remarks>
    /// Measured at 7e72006d5: a clause of the examples, the front end, the compiler's own rules and the random programs has up to
    /// 1,048,576 ways, far over the two numbers, but 4 times either changes no file of the examples, the front end or the own rules except for
    /// the number itself.
    /// </remarks>
    internal const int MostCases = 16, MostWays = 256, MostRows = 16;

    // A rule that a repeat does not need is only taken out once no repeat can go from row to row, which leaves out more.

    [Rule] static Facts<GoesByRowsSomewhere> Somewhere(Table<GoesByRows> all) => from way in all select new GoesByRowsSomewhere(way.Of.Repeat.All);

    [Rule] static Facts<SpareNow> Spares(Table<FirstSpare> all) => from spare in all where !spare.Step.All.GoesByRowsSomewhere select new SpareNow(spare.Step, spare.Clause);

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

    [Rule]
    static Facts<StepNumber> Steps(Table<Item> items) =>
        from one in (from item in items.Rows where item.Table is not null || item.OpensTo is not null orderby item select item).Number() select new StepNumber(one.Row, one.Position);

    [Rule] static Facts<FirstStep> FirstSteps(Table<StepNumber> steps) => from step in steps select new FirstStep(step.Item.Of, step.Number);

    [Rule] static Facts<LastStep> LastSteps(Table<StepNumber> steps) => from step in steps select new LastStep(step.Item.Of, step.Number);

    static bool IsSmall(Ref<Clause> clause) => clause.CasesOf is { } size && size.Ways <= MostCases;

    [Rule] static Facts<IsCased> OfGoals(Table<Goal> goals) => from goal in goals.Rows where IsSmall(goal.Of) select new IsCased(goal.Of, AsOf(goal));

    [Rule] static Facts<IsCased> OfReaders(Table<ReaderOf> all) => from one in all where IsSmall(one.Clause) select new IsCased(one.Clause, null);

    [Rule]
    static Facts<IsCased> OfGroups(Table<ReaderOf> all, Table<Clause> clauses) => from one in all join clause in clauses.Rows on one.Of.Repeat equals clause.Of.In where IsSmall(clause) select new IsCased(clause, null);

    [Rule] static Facts<RowsBefore> NoRowsBefore(Table<StepNumber> steps) => from step in steps where step.Number == step.Item.Of.FirstStep select new RowsBefore(step.Item, 0);

    [Rule]
    static Facts<RowsBefore> SomeRowsBefore(Table<ExtentUpTo> all, Table<StepNumber> steps) =>
        from one in all
        where one.Among == 1
        from number in one.Step.StepNumber
        join next in steps on number + 1 equals next.Number
        where next.Item.Of == one.Step.Of
        select new RowsBefore(next.Item, one.Extent.Rows);

    // What a case is about is one more row than those that are gone over.
    internal static int RowsIn(Extent size) => size.Rows + 1;

    [Rule]
    static Facts<IsTried> Tried(Table<Proves> all, Table<SizeOf> sizes) =>
        from one in all
        where IsSmall(one.Goal.Of) && one.By.Rows <= MostRows
        from size in one.Goal.Of.CasesOf
        join ways in sizes on new { Among = RowsIn(size), Clause = one.By } equals new { ways.Among, ways.Clause }
        where ways.Extent.Ways <= MostWays
        select new IsTried(one.Goal.Of, one.By);

    [Rule]
    static Facts<HasAny> AnyRows(Table<IsSought> all, Table<StepNumber> steps) =>
        from one in all
        where one.IsAny
        join step in steps on one.Clause equals step.Item.Of
        where step.Item.OpensTo is null
        from table in step.Item.Table from type in step.Item.Formula.Type from before in step.Item.RowsBefore
        select new HasAny(one.For, table, type, one.From + before);

    // What is so in them.

    [Rule] static Facts<IsMetBy> MetBy(Table<HasStep> all) => from one in all where one.Step.By is not null from step in one.Step.Step where step.Table is null select new IsMetBy(one.Rows, step, one.Step);

    [Rule] static Facts<LooksInto> LookedInto(Table<IsMetBy> all) => from one in all select new LooksInto(one.Rows, one.Test);

    [Rule]
    static Facts<SaysTest> TestsSay(Table<SaysOf> says, Table<Item> items) =>
        from said in says join item in items.Rows on new { said.Rows.Of, said.Formula } equals new { item.Of, item.Formula } where item.Table is null select new SaysTest(said.Rows, item, said.Term);

    [Rule]
    static Facts<Case> Cases(Table<IsCased> all, Table<IsUsedFor> used) =>
        from one in all join rows in used on new { For = one.Of, one.Of, IsAny = true, From = 0 } equals new { rows.For, rows.Placed.Of, rows.IsAny, rows.From } where Seating.IsComplete(rows.Placed) select new Case(rows.Placed, one.As);

    [Rule]
    static Facts<HasRow> RowsOfCase(Table<Case> cases, Table<RestsOn> rests, Table<HasStep> steps) =>
        from one in cases.Rows
        join other in rests on one.Root equals other.Rows
        join step in steps on other.Other equals step.Rows
        from row in step.Step.Row
        where row.Kind == NodeKind.Local
        select new HasRow(one, row);

    // A row that is not gone over is there too if something refers to it.
    [Rule]
    static Facts<HasRow> RowOfHead(Table<Case> cases, Table<SaysOf> says) =>
        from one in cases.Rows
        join said in says on new { Rows = one.Root, Formula = one.Root.Of.Made } equals new { said.Rows, said.Formula }
        from row in Seating.FirstColumn(said.Term)
        select new HasRow(one, row);

    [Rule]
    static Facts<IsForeign> Foreign(Table<Case> cases, Table<IsTried> tried, Table<IsUsedFor> used, Table<RestsOn> rests, Table<HasStep> steps) =>
        from one in cases.Rows
        join clause in tried on one.Root.Of equals clause.Of
        join rows in used on new { For = clause.Of, Of = clause.By, IsAny = false } equals new { rows.For, rows.Placed.Of, rows.IsAny }
        where Seating.IsComplete(rows.Placed)
        join other in rests on rows.Placed equals other.Rows
        join step in steps on other.Other equals step.Rows
        where step.Step.By is null
        from row in step.Step.Row
        where !one.HasRow.Contains(row)
        select new IsForeign(one, rows.Placed);

    [Rule]
    static Facts<TriesOn> Tries(Table<Case> cases, Table<IsTried> tried, Table<IsUsedFor> used) =>
        from one in cases.Rows
        join clause in tried on one.Root.Of equals clause.Of
        join rows in used on new { For = clause.Of, Of = clause.By, IsAny = false } equals new { rows.For, rows.Placed.Of, rows.IsAny }
        where Seating.IsComplete(rows.Placed) && !one.IsForeign.Contains(rows.Placed)
        select new TriesOn(one, rows.Placed);

    [Rule] static Facts<IsLookedAt> LooksAtCase(Table<Case> cases, Table<RestsOn> rests) => from one in cases.Rows join other in rests on one.Root equals other.Rows select new IsLookedAt(one, other.Other);

    [Rule] static Facts<IsLookedAt> LooksAtTried(Table<TriesOn> all, Table<RestsOn> rests) => from one in all join other in rests on one.Rows equals other.Rows select new IsLookedAt(one.In, other.Other);

    [Rule] static Facts<AtA> PartA(Table<At> all, Table<At> parts) => from at in all.Rows from a in at.Term.A join part in parts.Rows on new { at.In, Term = a } equals new { part.In, part.Term } select new AtA(at, part);

    [Rule] static Facts<AtB> PartB(Table<At> all, Table<At> parts) => from at in all.Rows from b in at.Term.B join part in parts.Rows on new { at.In, Term = b } equals new { part.In, part.Term } select new AtB(at, part);

    [Rule] static Facts<AtC> PartC(Table<At> all, Table<At> parts) => from at in all.Rows from c in at.Term.C join part in parts.Rows on new { at.In, Term = c } equals new { part.In, part.Term } select new AtC(at, part);

    [Rule]
    static Facts<IsGiven> Given(Table<Case> cases, Table<RestsOn> rests, Table<SaysTest> tests) =>
        from one in cases.Rows join other in rests on one.Root equals other.Rows join test in tests on other.Other equals test.Rows select new IsGiven(one, test.Term);

    static Ref<Term>? AskedBy(Ref<Term> test) => test.Kind == NodeKind.HasValue ? test.A : test;

    // What a fact is asked for is what it is made of.
    [Rule]
    static Facts<IsAlike> KeyOfMade(Table<Case> cases, Table<RestsOn> rests, Table<IsMetBy> met, Table<SaysTest> tests, Table<At> ones, Table<At> others) =>
        from one in cases.Rows
        join other in rests on one.Root equals other.Rows
        join step in met on other.Other equals step.Rows
        join test in tests on new { step.Rows, step.Test } equals new { test.Rows, test.Test }
        from asked in AskedBy(test.Term)
        from row in asked.A
        from made in step.Step.Row
        from key in Seating.FirstColumn(made)
        join x in ones.Rows on new { In = one, Term = row } equals new { x.In, x.Term }
        join y in others.Rows on new { In = one, Term = key } equals new { y.In, y.Term }
        select new IsAlike(one, other.Depth, step.Test, x, y);

    // Where only the largest or smallest value counts, it is what one of the rules makes.
    [Rule]
    static Facts<IsAlike> ValueOfMade(Table<Case> cases, Table<RestsOn> rests, Table<IsMetBy> met, Table<SaysTest> tests, Table<At> ones, Table<At> others) =>
        from one in cases.Rows
        join other in rests on one.Root equals other.Rows
        join step in met on other.Other equals step.Rows
        join test in tests on new { step.Rows, step.Test } equals new { test.Rows, test.Test }
        from asked in AskedBy(test.Term)
        from made in step.Step.Row
        from value in Seating.SecondColumn(made)
        join x in ones.Rows on new { In = one, Kind = NodeKind.ValueOf, A = (Ref<Term>?)asked } equals new { x.In, x.Term.Kind, x.Term.A }
        join y in others.Rows on new { In = one, Term = value } equals new { y.In, y.Term }
        select new IsAlike(one, other.Depth, step.Test, x, y);

    [Rule]
    static Facts<Misses> MissesTest(Table<TriesOn> all, Table<RestsOn> rests, Table<SaysTest> tests, Table<At> ats) =>
        from one in all
        join other in rests on one.Rows equals other.Rows
        join test in tests on other.Other equals test.Rows
        where !test.Rows.LooksInto.Contains(test.Test)
        join at in ats.Rows on new { one.In, test.Term } equals new { at.In, at.Term }
        where !at.IsKnown
        select new Misses(one.In, one.Rows);

    [Rule]
    static Facts<Misses> MissesKey(Table<TriesOn> all, Table<RestsOn> rests, Table<IsMetBy> met, Table<SaysTest> tests, Table<At> ones, Table<At> others) =>
        from one in all
        join other in rests on one.Rows equals other.Rows
        join step in met on other.Other equals step.Rows
        join test in tests on new { step.Rows, step.Test } equals new { test.Rows, test.Test }
        from asked in AskedBy(test.Term)
        from row in asked.A
        from made in step.Step.Row
        from key in Seating.FirstColumn(made)
        join x in ones.Rows on new { one.In, Term = row } equals new { x.In, x.Term }
        join y in others.Rows on new { one.In, Term = key } equals new { y.In, y.Term }
        where !x.SameAs.Contains(y)
        select new Misses(one.In, one.Rows);

    // What was shown.

    [Rule]
    static Facts<HeadOf> Heads(Table<Case> cases, Table<SaysOf> says, Table<At> ats) =>
        from one in cases.Rows
        join said in says on new { Rows = one.Root, Formula = one.Root.Of.Made } equals new { said.Rows, said.Formula }
        join at in ats.Rows on new { In = one, said.Term } equals new { at.In, at.Term }
        select new HeadOf(one, at);

    [Rule] static Facts<IsIdle> Impossible(Table<IsKnown> all) => from one in all where one.At.Term.Kind == NodeKind.Const && one.At.Term.Number == 2 select new IsIdle(one.At.In);

    static bool AreSame(Ref<At>? one, Ref<At>? other) => one is { } first && other is { } second && first.SameAs.Contains(second);

    static Ref<At>? AboutOf(Ref<At>? made) => made is { } known && known.AtA is { } columns ? columns.AtA : null;

    [Rule]
    static Facts<IsIdle> Already(Table<IsKnown> all) =>
        from one in all
        where one.At.Term.Kind == NodeKind.FactOf && (one.At.Term.Table == one.At.In.Root.Of.Makes || one.At.Term.Table == one.At.In.As) && AreSame(one.At.AtA, AboutOf(one.At.In.HeadOf))
        select new IsIdle(one.At.In);

    [Rule]
    static Facts<FoundBy> Found(Table<TriesOn> all, Table<SaysOf> says, Table<At> ats) =>
        from one in all
        where !one.In.Misses.Contains(one.Rows)
        join said in says on new { one.Rows, Formula = one.Rows.Of.Made } equals new { said.Rows, said.Formula }
        join at in ats.Rows on new { one.In, said.Term } equals new { at.In, at.Term }
        from head in one.In.HeadOf
        where AreSame(at.AtA, head.AtA)
        select new FoundBy(one.In, one.Rows.Of);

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

    // A tree finds in few steps what rounds find one link at a time. One core is better off without it, because the rounds visit every row
    // once all the same. A graphics card has to wait between rounds, so there the tree stays and the rounds begin with what it found.
    [Rule]
    static Facts<MadeByTree> ByTree(Table<Saying> all) => from one in all.Rows where one.Kind == SayingKind.Tree from fact in one.Makes select new MadeByTree(fact);

    [Rule]
    static Facts<TreeTakenOver> OfTree(Table<TakesOver> all) =>
        from one in all where !one.Clause.MustTakeOver && one.From.MadeByTree select new TreeTakenOver(one.Clause.Of.In.All);

    [Rule]
    static Facts<FirstSpare> SpareToTake(Table<TakesOver> all) =>
        from one in all where !one.Clause.MustTakeOver && !(one.Clause.Of.In.All.ForCards && one.From.MadeByTree) select new FirstSpare(one.Clause.Of.In, one.Clause);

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
    static Facts<Basis> Bases(Table<IsToBeSaid> all, Table<RestsOn> rests, Table<HasStep> steps, Table<At> ats) =>
        from one in all
        join other in rests on one.In.Root equals other.Rows
        join step in steps on other.Other equals step.Rows
        from row in step.Step.Row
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

    [Rule]
    static Facts<IsTest> TestsOf(Table<IsToBeSaid> all, Table<RestsOn> rests, Table<SaysTest> tests, Table<At> ats) =>
        from one in all
        join other in rests on one.In.Root equals other.Rows
        join test in tests on other.Other equals test.Rows
        where !test.Rows.LooksInto.Contains(test.Test) && !(test.Term.Kind == NodeKind.Const && test.Term.Number == 1)
        join at in ats.Rows on new { one.In, test.Term } equals new { at.In, at.Term }
        select new IsTest(one.In, other.Depth, test.Test, at);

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
        from test in tests join basis in bases.Rows on test.In equals basis.In where !IsEqual(test.At) && !IsAboutGroups(basis, test.At) && !IsOfGroup(basis, test.At) select new NewTest(basis, TestKind.Plain, test.Depth, test.Test, test.At);

    [Rule]
    static Facts<NewTest> OfRows(Table<IsTest> tests, Table<Basis> bases, Table<MemberOf> members) =>
        from test in tests
        join basis in bases.Rows on test.In equals basis.In
        where IsOfGroup(basis, test.At)
        from asked in test.At.AtA
        join member in members on new { By = basis, Group = asked } equals new { member.By, member.Group }
        select new NewTest(basis, TestKind.OfRow, test.Depth, test.Test, member.Row);

    [Rule]
    static Facts<MustEqual> EqualOnes(Table<IsTest> tests, Table<Basis> bases) =>
        from test in tests join basis in bases.Rows on test.In equals basis.In where IsEqual(test.At) from one in test.At.AtA select new MustEqual(basis, test.Depth, test.Test, one);

    [Rule]
    static Facts<MustEqual> EqualOthers(Table<IsTest> tests, Table<Basis> bases) =>
        from test in tests join basis in bases.Rows on test.In equals basis.In where IsEqual(test.At) from other in test.At.AtB select new MustEqual(basis, test.Depth, test.Test, other);

    // What was found for a test must be for what it asks for. Where only the largest or smallest value counts, it must be that.

    [Rule]
    static Facts<MustEqual> AlikeOnes(Table<IsAlike> all, Table<Basis> bases) => from one in all join basis in bases.Rows on one.In equals basis.In select new MustEqual(basis, one.Depth, one.Test, one.One);

    [Rule]
    static Facts<MustEqual> AlikeOthers(Table<IsAlike> all, Table<Basis> bases) => from one in all join basis in bases.Rows on one.In equals basis.In select new MustEqual(basis, one.Depth, one.Test, one.Other);

    [Rule] static Facts<NewTest> Equalities(Table<MustEqual> all) => from one in all where one.In.CanSayItself.Contains(one.At) select new NewTest(one.In, TestKind.Same, one.Depth, one.Test, one.At);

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

    [Rule] static Facts<NeedsGroups> TooManyRead(Table<ReaderOf> all) => from one in all where !(one.Clause.CasesOf is { } size && size.Ways == 1) select new NeedsGroups(one.Of);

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
static class CountingWays
{
    const int Most = 1 << 20;

    // One case for each way, where every variable is one row. And the ways to choose rows from those of a case.

    [Rule] static Facts<IsCounted> OfGoals(Table<Goal> goals) => from goal in goals.Rows select new IsCounted(1, goal.Of);

    [Rule] static Facts<IsCounted> OfReaders(Table<ReaderOf> all) => from one in all select new IsCounted(1, one.Clause);

    [Rule] static Facts<IsCounted> OfGroups(Table<ReaderOf> all, Table<Clause> clauses) => from one in all join clause in clauses.Rows on one.Of.Repeat equals clause.Of.In select new IsCounted(1, clause);

    [Rule] static Facts<IsCounted> OfProofs(Table<Proves> all) => from one in all from size in one.Goal.Of.CasesOf select new IsCounted(Shortening.RowsIn(size), one.By);

    [Rule]
    static Facts<IsCounted> Makers(Table<IsCounted> all, Table<OpensTo> opened, Table<Clause> clauses) =>
        from one in all join step in opened on one.Clause equals step.Item.Of join maker in clauses.Rows on step.Fact equals maker.Makes select new IsCounted(one.Among, maker);

    [Rule]
    static Facts<ExtentOf> ForRow(Table<IsCounted> all, Table<StepNumber> steps) =>
        from one in all join step in steps on one.Clause equals step.Item.Of where step.Item.OpensTo is null select new ExtentOf(one.Among, step.Item, new Extent(one.Among, 1));

    // Where rows are chosen, a test can also be met without looking into what it asks for.
    [Rule]
    static Facts<ExtentOf> ForMade(Table<IsCounted> all, Table<OpensTo> opened, Table<MakersUpTo> makers) =>
        from one in all
        join step in opened on one.Clause equals step.Item.Of
        join last in makers on new { one.Among, step.Fact } equals new { last.Among, Fact = last.Last.Makes }
        where last.Last.Place == step.Fact.LastPlace
        select new ExtentOf(one.Among, step.Item, new Extent(last.Extent.Ways + (one.Among > 1 && step.Item.Table is null ? 1 : 0), last.Extent.Rows));

    static Extent Both(Extent one, Extent other) => new((int)Math.Min(Most, (long)one.Ways * other.Ways), Math.Min(Most, one.Rows + other.Rows));

    [Rule] static Facts<ExtentUpTo> First(Table<ExtentOf> all) => from one in all where one.Step.StepNumber == one.Step.Of.FirstStep select new ExtentUpTo(one.Among, one.Step, one.Extent);

    [Rule]
    static Facts<ExtentUpTo> Next(Table<ExtentUpTo> all, Table<StepNumber> steps, Table<ExtentOf> extents) =>
        from before in all
        from number in before.Step.StepNumber
        join step in steps on number + 1 equals step.Number
        where step.Item.Of == before.Step.Of
        join one in extents on new { before.Among, Step = step.Item } equals new { one.Among, one.Step }
        select new ExtentUpTo(one.Among, one.Step, Both(before.Extent, one.Extent));

    [Rule] static Facts<SizeOf> Nothing(Table<IsCounted> all) => from one in all where one.Clause.FirstStep is null select new SizeOf(one.Among, one.Clause, new Extent(1, 0));

    [Rule] static Facts<SizeOf> All(Table<ExtentUpTo> all) => from one in all where one.Step.StepNumber == one.Step.Of.LastStep select new SizeOf(one.Among, one.Step.Of, one.Extent);

    [Rule] static Facts<CasesOf> Cases(Table<SizeOf> all) => from one in all where one.Among == 1 select new CasesOf(one.Clause, one.Extent);

    [Rule] static Facts<MakersUpTo> FirstMaker(Table<SizeOf> all) => from one in all where one.Clause.Place == 0 select new MakersUpTo(one.Among, one.Clause, one.Extent);

    [Rule]
    static Facts<MakersUpTo> NextMaker(Table<MakersUpTo> all, Table<SizeOf> sizes) =>
        from before in all
        join one in sizes on new { before.Among, Fact = before.Last.Makes, Place = before.Last.Place + 1 } equals new { one.Among, Fact = one.Clause.Makes, one.Clause.Place }
        select new MakersUpTo(one.Among, one.Clause, new Extent(Math.Min(Most, before.Extent.Ways + one.Extent.Ways), Math.Max(before.Extent.Rows, one.Extent.Rows)));
}

[Repeat(BoundedBy = "how facts are made from each other")]
static class Wanting
{
    /// <summary>More columns than a fact has.</summary>
    const int MostSought = 1 << 20;

    [Rule] static Facts<IsSought> AnyRows(Table<IsCased> all) => from one in all select new IsSought(one.Of, one.Of, true, 0);

    [Rule] static Facts<IsSought> RowsToTry(Table<IsTried> all) => from one in all select new IsSought(one.By, one.Of, false, 0);

    [Rule]
    static Facts<IsSought> ForMakers(Table<IsSought> all, Table<OpensTo> opened, Table<Clause> clauses) =>
        from one in all
        join step in opened on one.Clause equals step.Item.Of
        join maker in clauses.Rows on step.Fact equals maker.Makes
        let first = Seating.FirstFor(step.Item, one.IsAny, one.From)
        where first >= 0 && first <= MostSought
        select new IsSought(maker, one.For, one.IsAny, first);
}

[Repeat(BoundedBy = "how many rows there are, and how deep expressions are")]
static class Seating
{
    // Rows, one step after another.

    /// <summary>The number of the step that comes next, or -1 if there is none.</summary>
    static int NextOf(Ref<Placed> placed) =>
        placed.Step is not { } step ? placed.Of.FirstStep ?? -1 : step.StepNumber is { } number && placed.Of.LastStep is { } last && number < last ? number + 1 : -1;

    internal static bool IsComplete(Ref<Placed> placed) => NextOf(placed) < 0;

    /// <summary>The number of the first row of a step.</summary>
    internal static int FirstFor(Ref<Item> step, bool isAny, int from) => isAny ? from + (step.RowsBefore ?? 0) : 0;

    [Rule] static Facts<Placed> Nothing(Table<IsSought> all) => from one in all select new Placed(one.Clause, null, null, null, null);

    [Rule]
    static Facts<IsUsedFor> NothingYet(Table<IsSought> all, Table<Placed> placed) =>
        from one in all join start in placed.Rows on new { Of = one.Clause, Step = (Ref<Item>?)null } equals new { start.Of, start.Step } select new IsUsedFor(start, one.For, one.IsAny, one.From);

    [Rule]
    static Facts<Term> AnyRow(Table<HasAny> all, Table<Term> terms) =>
        from one in all join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind select new Term(NodeKind.Local, one.Type, null, null, one.Number, nothing, nothing, nothing);

    [Rule]
    static Facts<GoesOnWith> WithAny(Table<IsUsedFor> all, Table<StepNumber> steps, Table<Term> terms) =>
        from one in all
        where one.IsAny
        join step in steps on NextOf(one.Placed) equals step.Number
        where step.Item.OpensTo is null
        join row in terms.Rows on new { Kind = NodeKind.Local, step.Item.Formula.Type, Number = FirstFor(step.Item, true, one.From) } equals new { row.Kind, row.Type, row.Number }
        select new GoesOnWith(one.Placed, one.For, true, one.From, step.Item, row, null);

    [Rule]
    static Facts<GoesOnWith> WithRowOfCase(Table<IsUsedFor> all, Table<StepNumber> steps, Table<MayHave> rows) =>
        from one in all
        where !one.IsAny
        join step in steps on NextOf(one.Placed) equals step.Number
        where step.Item.OpensTo is null
        from table in step.Item.Table
        join row in rows on new { Clause = one.For, Table = table } equals new { row.Clause, row.Table }
        select new GoesOnWith(one.Placed, one.For, false, 0, step.Item, row.Row, null);

    [Rule]
    static Facts<GoesOnWith> WithMade(Table<IsUsedFor> all, Table<StepNumber> steps, Table<IsUsedFor> makers, Table<SaysOf> says) =>
        from one in all
        join step in steps on NextOf(one.Placed) equals step.Number
        from fact in step.Item.OpensTo
        join maker in makers on new { one.For, one.IsAny, From = FirstFor(step.Item, one.IsAny, one.From), Fact = fact } equals new { maker.For, maker.IsAny, maker.From, Fact = maker.Placed.Of.Makes }
        where IsComplete(maker.Placed)
        join said in says on new { Rows = maker.Placed, Formula = maker.Placed.Of.Made } equals new { said.Rows, said.Formula }
        select new GoesOnWith(one.Placed, one.For, one.IsAny, one.From, step.Item, said.Term, maker.Placed);

    // The fact may be there in the case as it is asked for.
    [Rule]
    static Facts<GoesOnWith> WithoutMade(Table<IsUsedFor> all, Table<StepNumber> steps) =>
        from one in all where !one.IsAny join step in steps on NextOf(one.Placed) equals step.Number where step.Item.Table is null select new GoesOnWith(one.Placed, one.For, false, 0, step.Item, null, null);

    [Rule] static Facts<Placed> Further(Table<GoesOnWith> all) => from one in all select new Placed(one.Before.Of, one.Before, one.Step, one.Row, one.By);

    [Rule]
    static Facts<IsUsedFor> UsedFurther(Table<GoesOnWith> all, Table<Placed> placed) =>
        from one in all
        join next in placed.Rows on new { Before = (Ref<Placed>?)one.Before, Step = (Ref<Item>?)one.Step, one.Row, one.By } equals new { next.Before, next.Step, next.Row, next.By }
        select new IsUsedFor(next, one.For, one.IsAny, one.From);

    static Ref<Declared>? TableOf(Ref<Term> row) => row.Type is { } type && type.Form == TypeForm.Ref ? type.Declared : null;

    [Rule]
    static Facts<MayHave> Rows(Table<HasAny> all, Table<Term> terms) =>
        from one in all join row in terms.Rows on new { Kind = NodeKind.Local, Type = (Ref<Typed>?)one.Type, one.Number } equals new { row.Kind, row.Type, row.Number } select new MayHave(one.Clause, one.Table, row);

    [Rule]
    static Facts<MayHave> WhatItIsAbout(Table<IsUsedFor> all, Table<SaysOf> says) =>
        from one in all
        where one.IsAny && one.From == 0 && one.For == one.Placed.Of && IsComplete(one.Placed)
        join said in says on new { Rows = one.Placed, Formula = one.For.Made } equals new { said.Rows, said.Formula }
        from row in FirstColumn(said.Term)
        from table in TableOf(row)
        select new MayHave(one.For, table, row);

    // What formulas say of rows.

    internal static Ref<Term>? FirstColumn(Ref<Term> made) => made.A is { } columns ? columns.A : null;

    internal static Ref<Term>? SecondColumn(Ref<Term> made) => made.A is { } columns && columns.B is { } rest ? rest.A : null;

    /// <summary>What a variable stands for, or the value of a fact that is looked into: one of the rows, or a column of one.</summary>
    static Ref<Term>? RowOf(Ref<Placed> rows, Ref<Formula> formula)
    {
        if (formula.Kind != NodeKind.Local && formula.Kind != NodeKind.ValueOf) return null;
        var at = rows;
        for (var i = 0; i < 64; i++)
        {
            if (at.Step is not { } step) return null;
            if (step.Formula == formula) return at.Row;

            // Only where there is one value is it the one that was found.
            if (formula.Kind == NodeKind.ValueOf && step.Table is null && at.Row is { } made && step.OpensTo is { } fact && fact.Combine == Combining.Only && Shortening.AskedIn(step.Formula) == formula.A) return SecondColumn(made);
            if (at.Before is not { } before) return null;
            at = before;
        }

        return null;
    }

    [Rule]
    static Facts<SaysOf> SaysRow(Table<IsSaidIn> said, Table<Placed> placed) =>
        from one in said
        where one.Formula.Kind is NodeKind.Local or NodeKind.ValueOf
        join rows in placed.Rows on one.Clause equals rows.Of
        where IsComplete(rows)
        from row in RowOf(rows, one.Formula)
        select new SaysOf(rows, one.Formula, row);

    [Rule]
    static Facts<SaysOf> States(Table<IsSaidIn> said, Table<Placed> placed, Table<Term> terms) =>
        from one in said
        where one.Formula.Kind == NodeKind.Local && one.Formula.Number == Weighing.Here
        join rows in placed.Rows on one.Clause equals rows.Of
        where IsComplete(rows)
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
        where IsComplete(rows)
        join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind
        select new SaysOf(rows, one.Formula, nothing);

    [Rule]
    static Facts<PartsOf> Parts(Table<IsSaidIn> said, Table<Placed> placed, Table<SaysOf> firsts, Table<SaysOf> seconds, Table<SaysOf> thirds) =>
        from one in said
        where one.Formula.Kind is not (NodeKind.Local or NodeKind.Absent)
        join rows in placed.Rows on one.Clause equals rows.Of
        where IsComplete(rows) && RowOf(rows, one.Formula) is null
        from a in one.Formula.A from b in one.Formula.B from c in one.Formula.C
        join x in firsts on new { Rows = rows, Formula = a } equals new { x.Rows, x.Formula }
        join y in seconds on new { Rows = rows, Formula = b } equals new { y.Rows, y.Formula }
        join z in thirds on new { Rows = rows, Formula = c } equals new { z.Rows, z.Formula }
        select new PartsOf(rows, one.Formula, x.Term, y.Term, z.Term);

    /// <summary>The column that is read of a fact whose columns are known.</summary>
    static Ref<Term>? ColumnIn(Ref<Formula> column, Ref<Term> made)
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

    static Simpler WayOf(Ref<Formula> formula, Ref<Term> a, Ref<Term> b, Ref<Term> c) => TermMaking.WayOf(formula.Kind, formula.Type, formula.Number, a, b, c);

    /// <summary>The part that says the same as the whole.</summary>
    static Ref<Term>? PartOf(Ref<Formula> formula, Ref<Term> a, Ref<Term> b, Ref<Term> c) => ColumnIn(formula, a) ?? TermMaking.Part(WayOf(formula, a, b, c), a, b, c);

    [Rule] static Facts<SaysOf> SaysPart(Table<PartsOf> all) => from one in all from part in PartOf(one.Formula, one.A, one.B, one.C) select new SaysOf(one.Rows, one.Formula, part);

    [Rule]
    static Facts<SaysOf> SaysConstant(Table<PartsOf> all, Table<Term> terms) =>
        from one in all
        let way = WayOf(one.Formula, one.A, one.B, one.C)
        where way is Simpler.True or Simpler.False
        join known in terms.Rows on new { Kind = NodeKind.Const, Number = way == Simpler.True ? 1 : 2 } equals new { known.Kind, known.Number }
        select new SaysOf(one.Rows, one.Formula, known);

    static bool IsPlain(Ref<Formula> formula, Ref<Term> a, Ref<Term> b, Ref<Term> c) => PartOf(formula, a, b, c) is null && WayOf(formula, a, b, c) is not (Simpler.True or Simpler.False);

    [Rule] static Facts<Term> Built(Table<PartsOf> all) => from one in all where IsPlain(one.Formula, one.A, one.B, one.C) let f = one.Formula select new Term(f.Kind, f.Type, f.Table, f.Name, f.Number, one.A, one.B, one.C);

    [Rule]
    static Facts<SaysOf> SaysBuilt(Table<PartsOf> all, Table<Term> terms) =>
        from one in all
        where IsPlain(one.Formula, one.A, one.B, one.C)
        let f = one.Formula
        join t in terms.Rows on new { f.Kind, f.Type, f.Table, f.Name, f.Number, A = (Ref<Term>?)one.A, B = (Ref<Term>?)one.B, C = (Ref<Term>?)one.C } equals new { t.Kind, t.Type, t.Table, t.Name, t.Number, t.A, t.B, t.C }
        select new SaysOf(one.Rows, one.Formula, t);

    [Rule] static Facts<Term> NoTerm(Table<Formula> formulas) => from f in formulas.Rows where f.Kind == NodeKind.Absent select new Term(NodeKind.Absent, null, null, null, 0, null, null, null);

    [Rule]
    static Facts<Term> Truths(Table<Formula> formulas, Table<Term> terms) =>
        from f in formulas.Rows where f.Kind == NodeKind.Const && f.Number is 1 or 2 join nothing in terms.Rows on NodeKind.Absent equals nothing.Kind select new Term(f.Kind, f.Type, f.Table, f.Name, f.Number, nothing, nothing, nothing);
}

[Repeat(BoundedBy = "how many rows there are")]
static class Resting
{
    /// <summary>More steps than rest on each other.</summary>
    const int MostDeep = 1 << 20;

    [Rule] static Facts<HasStep> Itself(Table<Placed> placed) => from one in placed.Rows where Seating.IsComplete(one) select new HasStep(one, one);

    [Rule] static Facts<HasStep> Earlier(Table<HasStep> all) => from one in all from before in one.Step.Before select new HasStep(one.Rows, before);

    [Rule] static Facts<RestsOn> OnItself(Table<Placed> placed) => from one in placed.Rows where Seating.IsComplete(one) select new RestsOn(one, one, 0);

    [Rule] static Facts<RestsOn> OnMakers(Table<RestsOn> all, Table<HasStep> steps) => from one in all join step in steps on one.Other equals step.Rows from maker in step.Step.By where one.Depth < MostDeep select new RestsOn(one.Rows, maker, one.Depth + 1);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Gathering
{
    [Rule] static Facts<At> Tests(Table<IsLookedAt> all, Table<SaysTest> tests) => from one in all join test in tests on one.Rows equals test.Rows select new At(one.In, test.Term);

    [Rule] static Facts<At> Rows(Table<IsLookedAt> all, Table<HasStep> steps) => from one in all join step in steps on one.Rows equals step.Rows from row in step.Step.Row select new At(one.In, row);

    [Rule]
    static Facts<At> Made(Table<IsLookedAt> all, Table<SaysOf> says) => from one in all join said in says on new { one.Rows, Formula = one.Rows.Of.Made } equals new { said.Rows, said.Formula } select new At(one.In, said.Term);

    [Rule] static Facts<At> InA(Table<At> all) => from at in all from part in at.Term.A select new At(at.In, part);

    [Rule] static Facts<At> InB(Table<At> all) => from at in all from part in at.Term.B select new At(at.In, part);

    [Rule] static Facts<At> InC(Table<At> all) => from at in all from part in at.Term.C select new At(at.In, part);
}

[Repeat(BoundedBy = "how much is the same")]
static class Proving
{
    // What is the same.

    [Rule] static Facts<SameAs> Itself(Table<At> all) => from at in all.Rows select new SameAs(at, at);

    [Rule] static Facts<SameAs> Alike(Table<IsAlike> all) => from one in all select new SameAs(one.One, one.Other);

    static bool Is(Ref<At> at, BinaryKind kind) => at.Term.Kind == NodeKind.Binary && (BinaryKind)at.Term.Number == kind;

    [Rule] static Facts<SameAs> Equal(Table<IsKnown> all) => from one in all where Is(one.At, BinaryKind.Equal) from a in one.At.AtA from b in one.At.AtB select new SameAs(a, b);

    [Rule] static Facts<SameAs> TurnedRound(Table<SameAs> all) => from one in all select new SameAs(one.Other, one.One);

    [Rule] static Facts<SameAs> Through(Table<SameAs> all, Table<SameAs> others) => from one in all where one.One != one.Other join other in others on one.Other equals other.One select new SameAs(one.One, other.Other);

    static bool SayTheSame(Ref<Term> one, Ref<Term> other) => one.Kind == other.Kind && one.Type == other.Type && one.Table == other.Table && one.Name == other.Name && one.Number == other.Number;

    [Rule]
    static Facts<SameAs> ByA(Table<SameAs> all, Table<AtA> ones, Table<AtA> others) =>
        from same in all
        where same.One != same.Other
        join one in ones on same.One equals one.Part
        join other in others on same.Other equals other.Part
        where SayTheSame(one.Of.Term, other.Of.Term)
        from b in one.Of.AtB from b2 in other.Of.AtB where b.SameAs.Contains(b2)
        from c in one.Of.AtC from c2 in other.Of.AtC where c.SameAs.Contains(c2)
        select new SameAs(one.Of, other.Of);

    [Rule]
    static Facts<SameAs> ByB(Table<SameAs> all, Table<AtB> ones, Table<AtB> others) =>
        from same in all
        where same.One != same.Other
        join one in ones on same.One equals one.Part
        join other in others on same.Other equals other.Part
        where SayTheSame(one.Of.Term, other.Of.Term)
        from a in one.Of.AtA from a2 in other.Of.AtA where a.SameAs.Contains(a2)
        from c in one.Of.AtC from c2 in other.Of.AtC where c.SameAs.Contains(c2)
        select new SameAs(one.Of, other.Of);

    [Rule]
    static Facts<SameAs> ByC(Table<SameAs> all, Table<AtC> ones, Table<AtC> others) =>
        from same in all
        where same.One != same.Other
        join one in ones on same.One equals one.Part
        join other in others on same.Other equals other.Part
        where SayTheSame(one.Of.Term, other.Of.Term)
        from a in one.Of.AtA from a2 in other.Of.AtA where a.SameAs.Contains(a2)
        from b in one.Of.AtB from b2 in other.Of.AtB where b.SameAs.Contains(b2)
        select new SameAs(one.Of, other.Of);

    [Rule]
    static Facts<SameAs> InOptional(Table<SameAs> all, Table<AtA> ats) =>
        from same in all where same.Other.Term.Kind == NodeKind.Some join value in ats on same.One equals value.Part where value.Of.Term.Kind == NodeKind.ValueOf from inside in same.Other.AtA select new SameAs(value.Of, inside);

    /// <summary>A choice that has a value only if its condition holds.</summary>
    static Ref<At>? ChoiceIn(Ref<At> test) => test.Term.Kind == NodeKind.HasValue && test.AtA is { } choice && choice.Term.Kind == NodeKind.Choose && choice.Term.C is { } other && other.Kind == NodeKind.None ? choice : null;

    [Rule] static Facts<SameAs> Chosen(Table<IsKnown> all) => from one in all from choice in ChoiceIn(one.At) from value in choice.AtB select new SameAs(choice, value);

    // What is so.

    [Rule] static Facts<IsKnown> Given(Table<IsGiven> all, Table<At> ats) => from one in all join at in ats.Rows on new { one.In, one.Term } equals new { at.In, at.Term } select new IsKnown(at);

    [Rule] static Facts<IsKnown> True(Table<At> ats) => from at in ats.Rows where at.Term.Kind == NodeKind.Const && at.Term.Number == 1 select new IsKnown(at);

    [Rule] static Facts<IsKnown> FirstOfAll(Table<IsKnown> all) => from one in all where Is(one.At, BinaryKind.And) from part in one.At.AtA select new IsKnown(part);

    [Rule] static Facts<IsKnown> SecondOfAll(Table<IsKnown> all) => from one in all where Is(one.At, BinaryKind.And) from part in one.At.AtB select new IsKnown(part);

    [Rule] static Facts<IsKnown> Both(Table<At> ats) => from at in ats.Rows where Is(at, BinaryKind.And) from a in at.AtA from b in at.AtB where a.IsKnown && b.IsKnown select new IsKnown(at);

    [Rule] static Facts<IsKnown> Either(Table<At> ats) => from at in ats.Rows where Is(at, BinaryKind.Or) from a in at.AtA from b in at.AtB where a.IsKnown || b.IsKnown select new IsKnown(at);

    [Rule] static Facts<IsKnown> Equals(Table<At> ats) => from at in ats.Rows where Is(at, BinaryKind.Equal) from a in at.AtA from b in at.AtB where a.SameAs.Contains(b) select new IsKnown(at);

    [Rule]
    static Facts<IsKnown> HasValue(Table<SameAs> all, Table<AtA> ats) => from same in all where same.Other.Term.Kind == NodeKind.Some join test in ats on same.One equals test.Part where test.Of.Term.Kind == NodeKind.HasValue select new IsKnown(test.Of);

    [Rule] static Facts<IsKnown> LikeOther(Table<SameAs> all) => from one in all where one.One != one.Other && one.Other.IsKnown select new IsKnown(one.One);

    [Rule] static Facts<IsKnown> ConditionOfChoice(Table<IsKnown> all) => from one in all from choice in ChoiceIn(one.At) from condition in choice.AtA select new IsKnown(condition);

    // What was found for the fact of the clause itself, others have found for theirs.
    [Rule]
    static Facts<IsKnown> TakenAs(Table<IsKnown> all, Table<At> ats) =>
        from one in all
        where one.At.Term.Kind == NodeKind.FactOf && one.At.Term.Table == one.At.In.Root.Of.Makes
        from taken in one.At.In.As
        join at in ats.Rows on new { one.At.In, Kind = NodeKind.FactOf, Table = (Ref<Declared>?)taken } equals new { at.In, at.Term.Kind, at.Term.Table }
        from a in one.At.AtA from b in at.AtA
        where a.SameAs.Contains(b)
        select new IsKnown(at);

    // Every row has a group.
    [Rule]
    static Facts<IsKnown> InGroup(Table<Grouping> all, Table<At> ats) =>
        from groups in all.Rows
        from fact in groups.Of.Makes
        where fact.FirstSaying == groups.Of && fact.LastSaying == groups.Of
        join at in ats.Rows on (Ref<Declared>?)fact equals at.Term.Table
        where at.Term.Kind == NodeKind.FactOf
        join test in ats.Rows on new { at.In, A = (Ref<Term>?)at.Term } equals new { test.In, test.Term.A }
        where test.Term.Kind == NodeKind.HasValue
        select new IsKnown(test);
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
        typeof(AllOfIt), typeof(byte)],
    Stages = [typeof(Shortening), typeof(Rewriting)],
    Outputs = [typeof(Term), typeof(At), typeof(Basis), typeof(IsSaidAs), typeof(SpareNow), typeof(GoesByRows), typeof(NewRule), typeof(NewCondition), typeof(TreeTakenOver)])]
public static partial class DetourFinding;
