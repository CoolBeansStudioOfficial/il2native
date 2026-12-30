using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

/// <summary>What a rule does with some rows, one step after another.</summary>
/// <param name="In">The join that has these as its other rows, if one does.</param>
/// <param name="Place">What the rows are to the rule.</param>
/// <param name="IsEmitted">Whether the rule makes a fact.</param>
/// <param name="IsCounted">Whether it matters how often it makes it.</param>
/// <param name="IsFirstRound">Whether rows have not been given other orders for some of their rows yet.</param>
/// <param name="IsRepeated">
/// Whether this is done again and again, for rows that are new. They look for others in lists of whole tables, which are made once and for all
/// that look there. So a step that needs only the other rows of a join stays outside of them: inside, it would take a list of its own.
/// </param>
/// <param name="BeginsGrowing">Whether the rows that all begins with become more by that.</param>
/// <param name="For">What the rules are placed for.</param>
/// <param name="IsOfRepeat">Whether the rule is one of a repeat, at its top or inside.</param>
[Table] public readonly partial record struct Walk(
    Ref<WalkStep>? In, WalkPlace Place, bool IsEmitted, bool IsCounted, bool IsFirstRound, bool IsRepeated, bool BeginsGrowing, Target For, bool IsOfRepeat);

/// <summary>The rows of a rule, those that have an order of their own inside others, or the other rows of a join.</summary>
public enum WalkPlace { Rule, Inner, Other }

/// <summary>One step: a test, a value with a name, or something that goes over other rows.</summary>
/// <param name="Number">Its place among the steps as they are written.</param>
/// <param name="Other">For a join: what is done with the other rows.</param>
/// <param name="Needs">How many variables it uses that it does not define. For a join those are the ones in the keys that look for other rows.</param>
/// <param name="ReadsGrowing">Whether it reads a fact that becomes more while the rule is applied again and again.</param>
[Table] public readonly partial record struct WalkStep(Ref<Walk> Of, int Number, bool GoesOver, Ref<Walk>? Other, int Needs, bool ReadsGrowing);

/// <summary>One of the keys of a join.</summary>
[Table] public readonly partial record struct JoinKey(Ref<WalkStep> Join, int Key);

/// <summary>For a key of a join that is one word: a number that is the same for the same expression on the left side. Or -1 for others.</summary>
[Table] public readonly partial record struct KeyShape(Ref<WalkStep> Join, int Key, int Shape);

/// <summary>For a key of a join: which table its other rows are of, and what a list of them would cost that the join meets others with, if this were its last key.</summary>
/// <param name="Table">The number of the table, or -1 if they are of none.</param>
/// <param name="IsInTable">Whether the table has the rows of the join's other keys together and in the order of this one, so that no list has to be made.</param>
[Table] public readonly partial record struct KeyList(Ref<WalkStep> Join, int Key, int Table, bool IsInTable);

/// <summary>A variable, and where it is defined: by a step, or by the rows that all begins with.</summary>
[Table] public readonly partial record struct WalkVariable(Ref<Walk> Of, Ref<WalkStep>? By);

/// <summary>That a step uses a variable, numbered from zero.</summary>
[Table] public readonly partial record struct StepUse(Ref<WalkStep> Step, int Place, Ref<WalkVariable> Variable);

/// <summary>That a variable is used by what is made in the end.</summary>
[Table] public readonly partial record struct EndUse(Ref<WalkVariable> Variable);

/// <summary>That one of the keys by which a join looks for rows uses a variable.</summary>
[Table] public readonly partial record struct KeyUse(Ref<WalkStep> Join, int Key, Ref<WalkVariable> Variable);

/// <summary>The rows that a step belongs to. It goes into the other rows of a join if it needs only those.</summary>
[Fact(Combine.Only)] public readonly partial record struct HomeOf(Ref<WalkStep> Step, Ref<Walk> Walk);

/// <summary>The same for the variables that it uses up to one of them.</summary>
[Fact(Combine.Only)] public readonly partial record struct HomeUpTo(Ref<WalkStep> Step, int Place, Ref<Walk> Walk);

[Fact(Combine.Only)] public readonly partial record struct VariableHome(Ref<WalkVariable> Variable, Ref<Walk> Walk);

/// <summary>That rows are among the other rows of a join, itself or further in.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnder(Ref<Walk> Walk, Ref<WalkStep> Join);

/// <summary>That something other than a join itself uses what its other rows have.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUsedLater(Ref<WalkStep> Join);

/// <summary>That a join only asks whether there are other rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct OnlyAsks(Ref<WalkStep> Join);

/// <summary>For what goes over nothing: the step after which it comes, or -1 if that can be at once.</summary>
[Fact(Combine.Max)] public readonly partial record struct ComesAfter(Ref<WalkStep> Step, int Number);

/// <summary>The first step that goes over rows which become more, or -1 if all begins with such. What comes before it is found once, before all rounds.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstGrowing(Ref<Walk> Walk, int Number);

/// <summary>How many steps between two that go over rows must follow each other before one can be done, itself counted.</summary>
[Fact(Combine.Max)] public readonly partial record struct Rank(Ref<WalkStep> Step, int Number);

/// <summary>
/// Where a step is among those that come after the same: as it was written, since nothing is gained between them by another order. Those that
/// came from elsewhere follow by their rank, and then those that go over other rows.
/// </summary>
[Fact(Combine.Only)] public readonly partial record struct PlaceAmong(Ref<WalkStep> Step, int Number);

/// <summary>
/// Which of the tables that are joined a step uses alone: 0 for what all begins with, one more than its number for a join, or -1 for several
/// or none.
/// </summary>
[Fact(Combine.Only)] public readonly partial record struct TableOf(Ref<WalkStep> Step, int Table);

[Fact(Combine.Only)] public readonly partial record struct TableUpTo(Ref<WalkStep> Step, int Place, int Table);

/// <summary>That a join looks for rows by something that is computed after those of its table have been found.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsLater(Ref<WalkStep> Join);

/// <summary>The first join of some rows. It finds out by itself which rows meet none.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstJoin(Ref<Walk> Walk, int Number);

/// <summary>
/// That the rows of one join are kept only if they meet some of another one, which comes later. If the first one is missing, that is what
/// all begins with.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct KeepsWhatMeets(Ref<WalkStep>? Join, Ref<WalkStep> Later);

/// <summary>The next step after one that goes over rows too.</summary>
[Fact(Combine.Min)] public readonly partial record struct NextGoing(Ref<WalkStep> Step, int Number);

/// <summary>That two joins of the same rows follow each other.</summary>
[Fact(Combine.Any)] public readonly partial record struct NextJoin(Ref<WalkStep> Near, Ref<WalkStep> Far);

/// <summary>That something comes between a step that goes over rows and the next one.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasBetween(Ref<WalkStep> Step);

/// <summary>The keys of a join that use what the join in front of it has just found.</summary>
[Fact(Combine.Union)] public readonly partial record struct LateKeys(Ref<WalkStep> Join, int Key);

/// <summary>That one of those keys uses something else too. Then the join in front cannot look for rows by it.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasMixedKey(Ref<WalkStep> Join);

/// <summary>A key of a join that could look for rows before the join in front of it does.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsEarlyKey(Ref<WalkStep> Join, int Key);

/// <summary>That two joins that follow each other could be done the other way round, with some of the keys of the second.</summary>
[Fact(Combine.Any)] public readonly partial record struct CanTurn(Ref<WalkStep> Near, Ref<WalkStep> Far);

// Joins that meet. A join far behind a near one meets it if one of its keys is computed from what the near one has found, and all others from
// what was there before: both then say which values that may have, and only those that all say are gone over.

/// <summary>A key of a join that uses what an earlier join of the same rows has found.</summary>
[Fact(Combine.Any)] public readonly partial record struct LateOf(Ref<WalkStep> Far, Ref<WalkStep> Near, int Key);

[Fact(Combine.Sum)] public readonly partial record struct LateNumber(Ref<WalkStep> Far, Ref<WalkStep> Near, long Number);

[Fact(Combine.Sum)] public readonly partial record struct KeyNumber(Ref<WalkStep> Join, long Number);

/// <summary>The number that <see cref="KeyShape"/> has for the key that is late.</summary>
[Fact(Combine.Only)] public readonly partial record struct LateShape(Ref<WalkStep> Far, Ref<WalkStep> Near, int Shape);

/// <summary>That the list that a far join would meet a near one with is in its table as it is.</summary>
[Fact(Combine.Union)] public readonly partial record struct IsAtHandFor(Ref<WalkStep> Far, Ref<WalkStep> Near);

/// <summary>
/// That a join meets others with a list that is in its table as it is. Leaving rows out of that ahead of time would go over the whole table and make a list of what is left, where so only the rows that are
/// met are looked at, and the later join leaves the same ones out.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct MeetsAsItIs(Ref<WalkStep> Join);

/// <summary>That two joins of the same rows look for rows of the same table, so that lists made for one serve the other.</summary>
[Fact(Combine.Union)] public readonly partial record struct SharesTable(Ref<WalkStep> Join, Ref<WalkStep> Other);

/// <summary>Rows with a step that goes over more rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsDeep(Ref<Walk> Walk);

/// <summary>Why a join cannot meet a near one.</summary>
[Fact(Combine.Union)] public readonly partial record struct UnfitWith(Ref<WalkStep> Far, Ref<WalkStep> Near);

[Fact(Combine.Union)] public readonly partial record struct FitWith(Ref<WalkStep> Far, Ref<WalkStep> Near);

/// <summary>That a join could meet one before it, and so is no near one.</summary>
[Fact(Combine.Any)] public readonly partial record struct FitsSome(Ref<WalkStep> Join);

/// <summary>That a join meets a near one, and with it those between the two, which all follow each other.</summary>
[Fact(Combine.Any)] public readonly partial record struct MeetsNear(Ref<WalkStep> Far, Ref<WalkStep> Near);

[Fact(Combine.Any)] public readonly partial record struct IsInMeet(Ref<WalkStep> Join);

/// <summary>Which key of a join that meets is the late one.</summary>
[Fact(Combine.Any)] public readonly partial record struct Met(Ref<WalkStep> Far, int Key);

/// <summary>The first join of the same rows after one that could turn with it, if that could turn with the join after it.</summary>
[Fact(Combine.Min)] public readonly partial record struct NextCircle(Ref<WalkStep> Far, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstCircle(Ref<Walk> Walk, int Number);

/// <summary>Two joins that some rows take one way round and others the other way, by their place among those of a rule. No join is in two of them.</summary>
[Fact(Combine.Any)] public readonly partial record struct Circle(Ref<WalkStep> Near, Ref<WalkStep> Far, int Place);

/// <summary>
/// Puts the steps of rules in the order in which they do the least. A condition is tested as soon as all it needs is known. Rows that are only
/// asked whether there are any are looked up and not gone over. And rows that will meet none further on are dropped before they meet others, so
/// what a rule goes over is as much as what it reads and makes, and no more (Yannakakis 1981). Where rows meet in a circle there is no such
/// order. There each row goes over the shorter of two lists and looks up in the other, which no order of whole tables can do as well (Ngo,
/// Porat, Ré and Rudra 2012).
/// </summary>
/// <summary>How many circles a rule has.</summary>
[Fact(Combine.Max)] public readonly partial record struct CircleCount(Ref<Walk> Walk, int Number);

/// <summary>One way to take the first circles of a rule, one bit for each, the first one the highest. Set is the other way round.</summary>
[Fact(Combine.Any)] public readonly partial record struct WayUpTo(Ref<Walk> Walk, int Circles, int Number);

/// <summary>Which way a way takes each circle. There is one for each choice of all of them.</summary>
[Fact(Combine.Any)] public readonly partial record struct WayTake(Ref<Walk> Walk, int Way, int Place, bool IsFirst);

/// <summary>What is done with the rows at a step: they go over more, keep those that meet some of them, or a test or value of its own.</summary>
public enum WalkDeed { Over, Ask, Apply }

/// <summary>
/// A step of rows in the order found. After is the number of the step that goes over rows that it comes after. Those that go over rows come at
/// their own number, and the others after them, by rank.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct BuiltLine(Ref<Walk> Of, int After, int Phase, int Rank, WalkDeed Do, Ref<WalkStep> Step);

/// <summary>A step of rows as they were given, with the steps that belong to them now: first those written there, then those that moved there.</summary>
[Fact(Combine.Any)] public readonly partial record struct PlainLine(Ref<Walk> Of, int Phase, Ref<WalkStep> Step);

[Fact(Combine.Any)] public readonly partial record struct IsNear(Ref<WalkStep> Step);

[Fact(Combine.Any)] public readonly partial record struct IsFar(Ref<WalkStep> Step);

/// <summary>What a way does at a step of rows that are taken round a circle.</summary>
public enum TurnKind
{
    /// <summary>The step as it is.</summary>
    Plain,

    /// <summary>Rows go over the shorter of two lists and look up in the other.</summary>
    Fewer,

    /// <summary>A join with some keys.</summary>
    Join,
}

/// <param name="At">The number of the step where this is done, and the order of what is done there.</param>
/// <param name="Other">For the circle of the two, the other join.</param>
[Fact(Combine.Any)] public readonly partial record struct TurnedLine(Ref<Walk> Of, int Way, int At, int Sub, TurnKind What, Ref<WalkStep> Step, Ref<WalkStep>? Other, bool IsFirst);

/// <summary>A key of what is done there, by the join that it is of and its place among its keys.</summary>
/// <param name="Group">The keys of the first join come first.</param>
/// <param name="IsSwapped">Whether its sides are taken the other way round.</param>
[Fact(Combine.Any)] public readonly partial record struct TurnedKey(Ref<Walk> Of, int Way, int At, int Sub, int Group, int Key, Ref<WalkStep> From, bool IsSwapped);

/// <summary>A key of a join that is early, as one of a set.</summary>
[Fact(Combine.Union)] public readonly partial record struct EarlyAmong(Ref<WalkStep> Join, int Key);

[Stage(
    Reads = [typeof(Walk), typeof(WalkStep), typeof(WalkVariable), typeof(StepUse), typeof(EndUse), typeof(KeyUse), typeof(JoinKey), typeof(KeyShape), typeof(KeyList)],
    Rules = [typeof(Homing), typeof(Containing), typeof(Ranking), typeof(Tabling), typeof(Fitting), typeof(MeetingJoins), typeof(Splitting), typeof(CircleWays), typeof(Recipes)])]
public static class Joining
{
    [Rule]
    static Facts<PlaceAmong> Among(Table<WalkStep> steps) =>
        from step in steps.Rows
        from home in step.HomeOf
        from rank in step.Rank
        select new PlaceAmong(step, Arithmetic.AddSaturating(home == step.Of ? step.Number : Arithmetic.AddSaturating(MostSteps, rank), step.Other != null ? 2 * MostSteps : 0));

    /// <summary>More steps than any rule has.</summary>
    const int MostSteps = 1 << 28;

    /// <summary>How deep joins may be inside the other rows of joins.</summary>
    const int Deepest = 64;

    /// <summary>Whether some rows are others, or among the other rows of one of their joins.</summary>
    internal static bool IsWithin(Ref<Walk> walk, Ref<Walk> outer)
    {
        var at = walk;
        for (var i = 0; i < Deepest; i++)
        {
            if (at == outer) return true;
            if (at.In is not { } join) return false;
            at = join.Of;
        }

        return false;
    }

    /// <summary>The innermost rows that two are within.</summary>
    internal static Ref<Walk> Common(Ref<Walk> one, Ref<Walk> other)
    {
        var at = one;
        for (var i = 0; i < Deepest; i++)
        {
            if (IsWithin(other, at) || at.In is not { } join) return at;
            at = join.Of;
        }

        return at;
    }

    /// <summary>The number of the join of some rows that others are among the other rows of, or -1.</summary>
    internal static int JoinTo(Ref<Walk> walk, Ref<Walk> outer)
    {
        var at = walk;
        for (var i = 0; i < Deepest; i++)
        {
            if (at.In is not { } join) return -1;
            if (join.Of == outer) return join.Number;
            at = join.Of;
        }

        return -1;
    }

    /// <summary>Whether a step still goes over rows.</summary>
    internal static bool Goes(Ref<WalkStep> step) => step.GoesOver && !step.OnlyAsks;

    /// <summary>The rows that a step is with in the end.</summary>
    internal static Ref<Walk> Home(Ref<WalkStep> step) => Goes(step) ? step.Of : step.HomeOf ?? step.Of;

    // What may be done with rows: what a rule makes a fact from may be dropped early, and asked for if it makes no difference how often it comes, and
    // taken in other orders. A rule of a repeat goes over rows that become more, so none of that is done. What has an order of its own is dropped early.

    internal static bool IsMade(Ref<Walk> walk) => walk.Place == WalkPlace.Rule && walk.IsEmitted && !walk.IsRepeated;

    internal static bool IsReduced(Ref<Walk> walk) => walk.Place == WalkPlace.Inner || IsMade(walk);

    internal static bool MayAsk(Ref<Walk> walk) => IsMade(walk) && !walk.IsCounted;

    internal static bool MayTurn(Ref<Walk> walk) => IsMade(walk) && walk.IsFirstRound;

    // What grows.

    [Rule] static Facts<FirstGrowing> FromTheStart(Table<Walk> walks) => from walk in walks.Rows where walk.BeginsGrowing select new FirstGrowing(walk, -1);

    [Rule] static Facts<FirstGrowing> FromStep(Table<WalkStep> steps) => from step in steps.Rows where step.GoesOver && step.ReadsGrowing select new FirstGrowing(step.Of, step.Number);

    // Joins that only ask.

    [Rule]
    static Facts<IsUsedLater> ByStep(Table<StepUse> uses, Table<IsUnder> under) =>
        from use in uses
        from walk in use.Variable.VariableHome
        join one in under on walk equals one.Walk
        where one.Join != use.Step && !IsWithOther(use.Step, one.Join)
        select new IsUsedLater(one.Join);

    /// <summary>Whether a step is with the other rows of a join.</summary>
    static bool IsWithOther(Ref<WalkStep> step, Ref<WalkStep> join) => join.Other is { } other && IsWithin(step.GoesOver ? step.Of : step.HomeOf ?? step.Of, other);

    [Rule]
    static Facts<IsUsedLater> AtTheEnd(Table<EndUse> uses, Table<IsUnder> under) =>
        from use in uses from walk in use.Variable.VariableHome join one in under on walk equals one.Walk select new IsUsedLater(one.Join);

    [Rule] static Facts<OnlyAsks> Asks(Table<WalkStep> steps) => from step in steps.Rows where step.Other is not null && MayAsk(step.Of) && !step.IsUsedLater select new OnlyAsks(step);

    // Rows that will meet none.

    [Rule] static Facts<FirstJoin> First(Table<WalkStep> steps) => from step in steps.Rows where step.Other is not null && Goes(step) select new FirstJoin(step.Of, step.Number);

    [Rule]
    static Facts<NeedsLater> Later(Table<StepUse> uses) =>
        from use in uses where use.Step.Other is not null from walk in use.Variable.VariableHome where walk == use.Step.Of select new NeedsLater(use.Step);

    [Rule]
    static Facts<KeepsWhatMeets> AtOnce(Table<WalkStep> steps) =>
        from step in steps.Rows
        where step.Other is not null && Goes(step) && IsReduced(step.Of)
        from table in step.TableOf
        where table == 0 && step.Of.FirstJoin != step.Number
        select new KeepsWhatMeets(null, step);

    [Rule]
    static Facts<KeepsWhatMeets> OfOther(Table<WalkStep> steps, Table<WalkStep> others) =>
        from step in steps.Rows
        where step.Other is not null && Goes(step) && IsReduced(step.Of) && !step.NeedsLater
        from table in step.TableOf
        where table > 0
        join other in others.Rows on new { step.Of, Number = table - 1 } equals new { other.Of, other.Number }
        where !other.MeetsAsItIs
        select new KeepsWhatMeets(other, step);

    // Circles.

    [Rule] static Facts<CircleCount> Circles(Table<Circle> all) => from one in all select new CircleCount(one.Near.Of, one.Place + 1);

    [Rule]
    static Facts<HasBetween> Followed(Table<WalkStep> steps, Table<WalkStep> others) =>
        from step in steps.Rows
        where !step.GoesOver
        from home in step.HomeOf
        from after in step.ComesAfter
        join other in others.Rows on new { Of = home, Number = after } equals new { other.Of, other.Number }
        select new HasBetween(other);

    [Rule]
    static Facts<NextGoing> Next(Table<WalkStep> steps, Table<WalkStep> others) =>
        from step in steps.Rows
        where step.GoesOver && MayTurn(step.Of)
        join other in others.Rows on step.Of equals other.Of
        where other.GoesOver && other.Number > step.Number
        select new NextGoing(step, other.Number);

    [Rule]
    static Facts<NextJoin> Pairs(Table<WalkStep> steps, Table<WalkStep> others) =>
        from step in steps.Rows
        where step.Other is not null
        from next in step.NextGoing
        join other in others.Rows on new { step.Of, Number = next } equals new { other.Of, other.Number }
        where other.Other is not null
        select new NextJoin(step, other);

    [Rule]
    static Facts<LateKeys> Late(Table<NextJoin> pairs, Table<KeyUse> uses) =>
        from pair in pairs
        join use in uses on pair.Far equals use.Join
        from walk in use.Variable.VariableHome
        where pair.Near.Other is { } other && IsWithin(walk, other)
        select new LateKeys(pair.Far, use.Key);

    [Rule]
    static Facts<IsEarlyKey> EarlyKeys(Table<NextJoin> pairs, Table<KeyUse> uses) =>
        from pair in pairs join use in uses on pair.Far equals use.Join where !pair.Far.LateKeys.Contains(use.Key) select new IsEarlyKey(pair.Far, use.Key);

    [Rule]
    static Facts<HasMixedKey> Mixed(Table<NextJoin> pairs, Table<KeyUse> uses) =>
        from pair in pairs
        join use in uses on pair.Far equals use.Join
        where pair.Far.LateKeys.Contains(use.Key)
        from walk in use.Variable.VariableHome
        where pair.Near.Other is { } other && !IsWithin(walk, other)
        select new HasMixedKey(pair.Far);

    [Rule]
    static Facts<CanTurn> Turning(Table<NextJoin> pairs, Table<IsEarlyKey> early) =>
        from pair in pairs
        where pair.Near.Needs > 0 && !pair.Near.HasBetween && !pair.Far.HasMixedKey && !pair.Near.IsInMeet && !pair.Far.IsInMeet
        join key in early on pair.Far equals key.Join
        from late in pair.Far.LateKeys
        select new CanTurn(pair.Near, pair.Far);

    [Rule] static Facts<FirstCircle> FirstOfAll(Table<CanTurn> all) => from one in all select new FirstCircle(one.Near.Of, one.Near.Number);

    [Rule]
    static Facts<NextCircle> After(Table<CanTurn> all, Table<CanTurn> others) =>
        from one in all join other in others on one.Far.Of equals other.Near.Of where other.Near.Number > one.Far.Number select new NextCircle(one.Far, other.Near.Number);
}

static class Fitting
{
    /// <summary>Whether a step is a join that may meet others: one of rows that may, which goes over rows of its own.</summary>
    static bool IsJoin(Ref<WalkStep> step) => step.Other is not null && MayMeet(step.Of) && Joining.IsMade(step.Of);

    // Processors meet the lists of several joins at once. Graphics cards do not, and neither do the rules of a repeat.
    static bool MayMeet(Ref<Walk> walk) => walk.For == Target.Cpu && !walk.IsOfRepeat;

    [Rule]
    static Facts<LateOf> Late(Table<WalkStep> fars, Table<WalkStep> nears, Table<KeyUse> uses) =>
        from far in fars.Rows
        where IsJoin(far)
        join near in nears.Rows on far.Of equals near.Of
        where IsJoin(near) && near.Number < far.Number
        join use in uses on far equals use.Join
        from walk in use.Variable.VariableHome
        where near.Other is { } other && Joining.IsWithin(walk, other)
        select new LateOf(far, near, use.Key);

    [Rule] static Facts<LateNumber> Counted(Table<LateOf> all) => from one in all select new LateNumber(one.Far, one.Near, 1L);

    [Rule] static Facts<KeyNumber> Keys(Table<JoinKey> keys) => from key in keys select new KeyNumber(key.Join, 1L);

    [Rule]
    static Facts<LateShape> Shapes(Table<LateOf> all, Table<LateNumber> counts, Table<KeyShape> shapes) =>
        from one in all
        join count in counts on new { one.Far, one.Near } equals new { count.Far, count.Near }
        where count.Number == 1L
        join shape in shapes on new { Join = one.Far, one.Key } equals new { shape.Join, shape.Key }
        where shape.Shape >= 0
        select new LateShape(one.Far, one.Near, shape.Shape);

    [Rule]
    static Facts<IsAtHandFor> AtHand(Table<LateOf> all, Table<KeyList> lists) =>
        from one in all join list in lists.Rows on new { Join = one.Far, one.Key } equals new { list.Join, list.Key } where list.IsInTable select new IsAtHandFor(one.Far, one.Near);

    [Rule]
    static Facts<SharesTable> OfOneTable(Table<KeyList> lists, Table<KeyList> others) =>
        from one in lists.Rows
        where one.Key == 0 && one.Table >= 0
        join other in others.Rows on new { one.Join.Of, one.Table, Key = 0 } equals new { other.Join.Of, other.Table, other.Key }
        where one.Join != other.Join
        select new SharesTable(one.Join, other.Join);

    [Rule] static Facts<IsDeep> Deep(Table<WalkStep> steps) => from step in steps.Rows where step.GoesOver select new IsDeep(step.Of);

    // Several late keys, a late key that uses more than the near join has found, one that is not of one word, or nothing to be found before.

    [Rule]
    static Facts<UnfitWith> Several(Table<LateNumber> all) =>
        from one in all where one.Number > 1L || one.Far.KeyNumber < 2L select new UnfitWith(one.Far, one.Near);

    [Rule]
    static Facts<UnfitWith> Mixed(Table<LateOf> all, Table<KeyUse> uses) =>
        from one in all
        join use in uses on one.Far equals use.Join
        where use.Key == one.Key
        from walk in use.Variable.VariableHome
        where one.Near.Other is { } other && !Joining.IsWithin(walk, other)
        select new UnfitWith(one.Far, one.Near);

    // A key that uses what a join between the two has found comes too late for the near one.
    [Rule]
    static Facts<UnfitWith> Between(Table<LateNumber> all, Table<KeyUse> uses, Table<WalkStep> others) =>
        from one in all
        join use in uses on one.Far equals use.Join
        from walk in use.Variable.VariableHome
        join other in others.Rows on one.Far.Of equals other.Of
        where other.Number > one.Near.Number && other.Number < one.Far.Number && other.Other is { } rows && Joining.IsWithin(walk, rows)
        select new UnfitWith(one.Far, one.Near);

    static bool IsDeepSide(Ref<WalkStep> step) => step.Other is { } other && other.IsDeep;

    [Rule]
    static Facts<UnfitWith> Else(Table<LateNumber> all) =>
        from one in all
        where !Joining.Goes(one.Far) || !Joining.Goes(one.Near) || one.Near.Needs == 0 || IsDeepSide(one.Far) || IsDeepSide(one.Near)
        select new UnfitWith(one.Far, one.Near);

    [Rule]
    static Facts<UnfitWith> Unshaped(Table<LateOf> all, Table<KeyShape> shapes) =>
        from one in all join shape in shapes on new { Join = one.Far, one.Key } equals new { shape.Join, shape.Key } where shape.Shape < 0 select new UnfitWith(one.Far, one.Near);

    [Rule]
    static Facts<FitWith> Fit(Table<LateNumber> all) => from one in all where !one.Far.UnfitWith.Contains(one.Near) select new FitWith(one.Far, one.Near);

    [Rule] static Facts<FitsSome> Some(Table<LateNumber> all) => from one in all where !one.Far.UnfitWith.Contains(one.Near) select new FitsSome(one.Far);
}

[Repeat(BoundedBy = "how many joins follow each other")]
static class MeetingJoins
{
    [Rule]
    static Facts<MeetsNear> First(Table<NextJoin> pairs) =>
        from pair in pairs
        where !pair.Near.FitsSome && !pair.Near.HasBetween && pair.Far.FitWith.Contains(pair.Near)
        select new MeetsNear(pair.Far, pair.Near);

    // Two lists pay by themselves: only what both have is gone over. A third one saves less, since what is left is few and is looked up one by one, so it is not made for that alone. A table of a
    // million rows put in order for lists of a few cost a front end more than all that it saved.
    [Rule]
    static Facts<MeetsNear> Further(Table<MeetsNear> all, Table<NextJoin> pairs, Table<LateShape> shapes, Table<LateShape> others) =>
        from one in all
        join pair in pairs on one.Far equals pair.Near
        where !pair.Near.HasBetween && pair.Far.FitWith.Contains(one.Near)
        where pair.Far.IsAtHandFor.Contains(one.Near) || pair.Far.SharesTable.Contains(one.Near) || pair.Far.SharesTable.Contains(one.Far)
        join shape in shapes on new { one.Far, one.Near } equals new { shape.Far, shape.Near }
        join other in others on new { pair.Far, one.Near } equals new { other.Far, other.Near }
        where shape.Shape == other.Shape
        select new MeetsNear(pair.Far, one.Near);

    [Rule] static Facts<MeetsAsItIs> AsItIs(Table<MeetsNear> all) => from one in all where one.Far.IsAtHandFor.Contains(one.Near) select new MeetsAsItIs(one.Far);

    [Rule] static Facts<IsInMeet> OfFar(Table<MeetsNear> all) => from one in all select new IsInMeet(one.Far);

    [Rule] static Facts<IsInMeet> OfNear(Table<MeetsNear> all) => from one in all select new IsInMeet(one.Near);

    [Rule]
    static Facts<Met> Which(Table<MeetsNear> all, Table<LateOf> late) =>
        from one in all join key in late on new { one.Far, one.Near } equals new { key.Far, key.Near } select new Met(one.Far, key.Key);
}

[Repeat(BoundedBy = "how many circles of a rule are split")]
static class Splitting
{
    /// <summary>How many that may be. Each doubles the kernels of the rule.</summary>
    internal const int Most = 2;

    [Rule] static Facts<Circle> First(Table<CanTurn> all) => from one in all where one.Near.Number == one.Near.Of.FirstCircle select new Circle(one.Near, one.Far, 0);

    [Rule]
    static Facts<Circle> Next(Table<Circle> all, Table<CanTurn> pairs) =>
        from before in all
        where before.Place + 1 < Most
        from number in before.Far.NextCircle
        join one in pairs on new { before.Far.Of, Number = number } equals new { one.Near.Of, one.Near.Number }
        select new Circle(one.Near, one.Far, before.Place + 1);
}

/// <summary>Lists the rules that take each circle one way round or the other, one for each choice of all of them.</summary>
[Repeat(BoundedBy = "how many circles a rule may have")]
static class CircleWays
{
    /// <summary>How many rules one may become: each circle doubles them.</summary>
    const int MostWays = 1 << Splitting.Most;

    [Rule] static Facts<WayUpTo> None(Table<CircleCount> all) => from one in all select new WayUpTo(one.Walk, 0, 0);

    [Rule]
    static Facts<WayUpTo> Early(Table<WayUpTo> all, Table<CircleCount> counts) =>
        from one in all join count in counts on one.Walk equals count.Walk where one.Circles < Splitting.Most && one.Circles < count.Number && one.Number >= 0 && one.Number < MostWays select new WayUpTo(one.Walk, one.Circles + 1, 2 * one.Number);

    [Rule]
    static Facts<WayUpTo> Late(Table<WayUpTo> all, Table<CircleCount> counts) =>
        from one in all join count in counts on one.Walk equals count.Walk where one.Circles < Splitting.Most && one.Circles < count.Number && one.Number >= 0 && one.Number < MostWays select new WayUpTo(one.Walk, one.Circles + 1, 2 * one.Number + 1);

    [Rule]
    static Facts<WayTake> Takes(Table<WayUpTo> all, Table<CircleCount> counts, Table<Circle> circles) =>
        from way in all
        join count in counts on way.Walk equals count.Walk
        where way.Circles == count.Number
        join circle in circles on way.Walk equals circle.Near.Of
        select new WayTake(way.Walk, way.Number, circle.Place, ((way.Number >> (way.Circles - 1 - circle.Place)) & 1) == 0);
}

[Repeat(BoundedBy = "how many values are computed from each other")]
static class Homing
{
    [Rule] static Facts<VariableHome> OfRows(Table<WalkVariable> variables) => from v in variables.Rows where v.By is null select new VariableHome(v, v.Of);

    [Rule] static Facts<VariableHome> OfStep(Table<WalkVariable> variables) => from v in variables.Rows from step in v.By where step.GoesOver select new VariableHome(v, v.Of);

    [Rule] static Facts<VariableHome> OfMoved(Table<WalkVariable> variables) => from v in variables.Rows from step in v.By where !step.GoesOver from home in step.HomeOf select new VariableHome(v, home);

    [Rule] static Facts<HomeOf> Anywhere(Table<WalkStep> steps) => from step in steps.Rows where step.Needs == 0 select new HomeOf(step, step.Of);

    [Rule] static Facts<HomeUpTo> First(Table<StepUse> uses) => from use in uses where use.Place == 0 from walk in use.Variable.VariableHome select new HomeUpTo(use.Step, 0, walk);

    [Rule]
    static Facts<HomeUpTo> Further(Table<HomeUpTo> all, Table<StepUse> uses) =>
        from before in all
        join use in uses on new { before.Step, Place = before.Place + 1 } equals new { use.Step, use.Place }
        from walk in use.Variable.VariableHome
        select new HomeUpTo(use.Step, use.Place, Joining.Common(before.Walk, walk));

    [Rule] static Facts<HomeOf> InTheEnd(Table<HomeUpTo> all) => from one in all where one.Place == one.Step.Needs - 1 select new HomeOf(one.Step, one.Step.Of.IsRepeated ? one.Step.Of : one.Walk);
}

[Repeat(BoundedBy = "how deep joins are inside others")]
static class Containing
{
    [Rule] static Facts<IsUnder> Itself(Table<Walk> walks) => from walk in walks.Rows from outer in walk.In select new IsUnder(walk, outer);

    [Rule] static Facts<IsUnder> Further(Table<IsUnder> all) => from one in all from outer in one.Join.Of.In select new IsUnder(one.Walk, outer);
}

[Repeat(BoundedBy = "how many values are computed from each other")]
static class Ranking
{
    [Rule] static Facts<ComesAfter> AtOnce(Table<WalkStep> steps) => from step in steps.Rows select new ComesAfter(step, -1);

    [Rule] static Facts<Rank> Lowest(Table<WalkStep> steps) => from step in steps.Rows select new Rank(step, 1);

    /// <summary>The number of the step that goes over rows and gives a variable to those that a step is with, or -1.</summary>
    static int Giving(Ref<WalkVariable> variable, Ref<Walk> home) =>
        variable.VariableHome is not { } walk ? -1 : walk != home ? Joining.JoinTo(walk, home) : variable.By is { } step && Joining.Goes(step) ? step.Number : -1;

    [Rule] static Facts<ComesAfter> Rows(Table<StepUse> uses) => from use in uses from home in use.Step.HomeOf select new ComesAfter(use.Step, Giving(use.Variable, home));

    /// <summary>
    /// In a repeat, what steps make of rows that never change is made once, before all rounds, if nothing in front of them reads what grows. So
    /// what does read it stays behind them.
    /// </summary>
    [Rule]
    static Facts<ComesAfter> WhatGrows(Table<WalkStep> steps, Table<WalkStep> others) =>
        from step in steps.Rows
        where step.ReadsGrowing && !step.GoesOver
        join other in others.Rows on step.Of equals other.Of
        where other.GoesOver && other.Number < step.Number && other.Number < (step.Of.FirstGrowing ?? int.MaxValue)
        select new ComesAfter(step, other.Number);

    static bool IsMovedTo(Ref<WalkVariable> variable, Ref<Walk> home) => variable.By is { } step && !step.GoesOver && variable.VariableHome == home;

    [Rule]
    static Facts<ComesAfter> Values(Table<StepUse> uses) =>
        from use in uses from home in use.Step.HomeOf where IsMovedTo(use.Variable, home) from step in use.Variable.By from after in step.ComesAfter select new ComesAfter(use.Step, after);

    [Rule]
    static Facts<Rank> AfterValues(Table<StepUse> uses) =>
        from use in uses from home in use.Step.HomeOf where IsMovedTo(use.Variable, home) from step in use.Variable.By from rank in step.Rank select new Rank(use.Step, Arithmetic.AddSaturating(rank, 1));
}

[Repeat(BoundedBy = "how many values are computed from each other")]
static class Tabling
{
    [Rule] static Facts<TableOf> OfNone(Table<WalkStep> steps) => from step in steps.Rows where step.Needs == 0 select new TableOf(step, -1);

    /// <summary>The table of a variable, if it is not computed.</summary>
    static int? Known(Ref<WalkVariable> variable, Ref<Walk> of) =>
        variable.VariableHome is not { } walk ? null : walk != of ? Joining.JoinTo(walk, of) + 1 : variable.By is null ? 0 : null;

    [Rule]
    static Facts<TableUpTo> First(Table<StepUse> uses) => from use in uses where use.Place == 0 from table in Known(use.Variable, use.Step.Of) select new TableUpTo(use.Step, 0, table);

    static bool IsComputed(Ref<WalkVariable> variable, Ref<Walk> of) => variable.By is not null && variable.VariableHome == of;

    [Rule]
    static Facts<TableUpTo> FirstComputed(Table<StepUse> uses) =>
        from use in uses where use.Place == 0 && IsComputed(use.Variable, use.Step.Of) from step in use.Variable.By from table in step.TableOf select new TableUpTo(use.Step, 0, table);

    [Rule]
    static Facts<TableUpTo> Further(Table<TableUpTo> all, Table<StepUse> uses) =>
        from before in all
        join use in uses on new { before.Step, Place = before.Place + 1 } equals new { use.Step, use.Place }
        from table in Known(use.Variable, use.Step.Of)
        select new TableUpTo(use.Step, use.Place, before.Table == table ? table : -1);

    [Rule]
    static Facts<TableUpTo> FurtherComputed(Table<TableUpTo> all, Table<StepUse> uses) =>
        from before in all
        join use in uses on new { before.Step, Place = before.Place + 1 } equals new { use.Step, use.Place }
        where IsComputed(use.Variable, use.Step.Of)
        from step in use.Variable.By from table in step.TableOf
        select new TableUpTo(use.Step, use.Place, before.Table == table ? table : -1);

    [Rule] static Facts<TableOf> InTheEnd(Table<TableUpTo> all) => from one in all where one.Place == one.Step.Needs - 1 select new TableOf(one.Step, one.Table);
}

/// <summary>Puts the joins of rules in order.</summary>
[Pipeline(
    Inputs = [typeof(Walk), typeof(WalkStep), typeof(WalkVariable), typeof(StepUse), typeof(EndUse), typeof(KeyUse), typeof(JoinKey), typeof(KeyShape), typeof(KeyList)],
    Stages = [typeof(Joining)],
    Outputs = [typeof(Met), typeof(KeepsWhatMeets), typeof(BuiltLine), typeof(PlainLine), typeof(TurnedLine), typeof(TurnedKey), typeof(WayTake)])]
public static partial class JoinPlacing;

/// <summary>Says how rows are written again: in the order found, as they were, and each way round a circle.</summary>
static class Recipes
{
    // Those that go over rows, in their order, and after each of them those that are tests or only ask there.

    [Rule]
    static Facts<BuiltLine> Going(Table<WalkStep> steps) =>
        from step in steps.Rows where Joining.Goes(step) select new BuiltLine(step.Of, step.Number, 0, 0, WalkDeed.Over, step);

    [Rule]
    static Facts<BuiltLine> Between(Table<WalkStep> steps) =>
        from step in steps.Rows
        where !Joining.Goes(step)
        from home in step.HomeOf
        from after in step.ComesAfter
        from rank in step.PlaceAmong
        select new BuiltLine(home, after, 1, rank, step.Other != null ? WalkDeed.Ask : WalkDeed.Apply, step);

    // Rows that will meet none are dropped at the start.
    [Rule]
    static Facts<BuiltLine> Begins(Table<KeepsWhatMeets> all) =>
        from one in all
        where one.Join == null
        from after in one.Later.ComesAfter
        from rank in one.Later.PlaceAmong
        select new BuiltLine(one.Later.Of, after, 1, rank, WalkDeed.Ask, one.Later);

    static bool Stays(Ref<WalkStep> step) => step.GoesOver || step.HomeOf is { } home && home == step.Of;

    [Rule] static Facts<PlainLine> Written(Table<WalkStep> steps) => from step in steps.Rows where Stays(step) select new PlainLine(step.Of, 0, step);

    [Rule]
    static Facts<PlainLine> Moved(Table<WalkStep> steps) =>
        from step in steps.Rows where !step.GoesOver from home in step.HomeOf where home != step.Of select new PlainLine(home, 1, step);

    // Ways round circles. Nothing between the two joins needs the first, so both can be done where the second is.

    [Rule] static Facts<IsNear> Near(Table<Circle> all) => from one in all select new IsNear(one.Near);

    [Rule] static Facts<IsFar> Far(Table<Circle> all) => from one in all select new IsFar(one.Far);

    [Rule]
    static Facts<TurnedLine> Untouched(Table<WayTake> ways, Table<WalkStep> steps) =>
        from way in ways
        where way.Place == 0
        join step in steps.Rows on way.Walk equals step.Of
        where !step.IsNear && !step.IsFar && Stays(step)
        select new TurnedLine(way.Walk, way.Way, step.Number, 0, TurnKind.Plain, step, null, false);

    [Rule]
    static Facts<TurnedLine> Shorter(Table<WayTake> ways, Table<Circle> circles) =>
        from way in ways join circle in circles on new { way.Walk, way.Place } equals new { Walk = circle.Near.Of, circle.Place }
        select new TurnedLine(way.Walk, way.Way, circle.Far.Number, 0, TurnKind.Fewer, circle.Far, circle.Near, way.IsFirst);

    // The side that the rows take first is joined first, with all its keys.
    [Rule]
    static Facts<TurnedLine> Then(Table<WayTake> ways, Table<Circle> circles) =>
        from way in ways join circle in circles on new { way.Walk, way.Place } equals new { Walk = circle.Near.Of, circle.Place }
        select new TurnedLine(way.Walk, way.Way, circle.Far.Number, 1, TurnKind.Join, way.IsFirst ? circle.Near : circle.Far, null, way.IsFirst);

    [Rule]
    static Facts<TurnedLine> Last(Table<WayTake> ways, Table<Circle> circles) =>
        from way in ways join circle in circles on new { way.Walk, way.Place } equals new { Walk = circle.Near.Of, circle.Place }
        select new TurnedLine(way.Walk, way.Way, circle.Far.Number, 2, TurnKind.Join, way.IsFirst ? circle.Far : circle.Near, null, way.IsFirst);

    // Keys of the lists that Fewer looks by: all of the first join, and the early ones of the second.

    [Rule] static Facts<EarlyAmong> EarlySet(Table<IsEarlyKey> all) => from one in all select new EarlyAmong(one.Join, one.Key);

    [Rule]
    static Facts<TurnedKey> FewerNear(Table<TurnedLine> lines, Table<JoinKey> keys) =>
        from line in lines where line.What == TurnKind.Fewer
        from near in line.Other
        join key in keys on near equals key.Join
        select new TurnedKey(line.Of, line.Way, line.At, 0, 0, key.Key, near, false);

    [Rule]
    static Facts<TurnedKey> FewerFar(Table<TurnedLine> lines, Table<IsEarlyKey> keys) =>
        from line in lines where line.What == TurnKind.Fewer
        join key in keys on line.Step equals key.Join
        select new TurnedKey(line.Of, line.Way, line.At, 0, 1, key.Key, line.Step, false);

    // Where the first join of the two is taken first, both are joined as they are. Else the second one has only its early keys, and the first
    // one has its own and then the others of the second, the other side round.

    [Rule]
    static Facts<TurnedKey> Whole(Table<TurnedLine> lines, Table<JoinKey> keys) =>
        from line in lines where line.What == TurnKind.Join && line.IsFirst
        join key in keys on line.Step equals key.Join
        select new TurnedKey(line.Of, line.Way, line.At, line.Sub, 0, key.Key, line.Step, false);

    [Rule]
    static Facts<TurnedKey> Early(Table<TurnedLine> lines, Table<IsEarlyKey> keys) =>
        from line in lines where line.What == TurnKind.Join && !line.IsFirst && line.Sub == 1
        join key in keys on line.Step equals key.Join
        select new TurnedKey(line.Of, line.Way, line.At, line.Sub, 0, key.Key, line.Step, false);

    [Rule]
    static Facts<TurnedKey> Own(Table<TurnedLine> lines, Table<JoinKey> keys) =>
        from line in lines where line.What == TurnKind.Join && !line.IsFirst && line.Sub == 2
        join key in keys on line.Step equals key.Join
        select new TurnedKey(line.Of, line.Way, line.At, line.Sub, 0, key.Key, line.Step, false);

    [Rule]
    static Facts<TurnedKey> Late(Table<TurnedLine> lines, Table<TurnedLine> fewer, Table<JoinKey> keys) =>
        from line in lines where line.What == TurnKind.Join && !line.IsFirst && line.Sub == 2
        join one in fewer on new { line.Of, line.Way, line.At } equals new { one.Of, one.Way, one.At }
        where one.What == TurnKind.Fewer
        join key in keys on one.Step equals key.Join
        where !one.Step.EarlyAmong.Contains(key.Key)
        select new TurnedKey(line.Of, line.Way, line.At, line.Sub, 1, key.Key, one.Step, true);
}
