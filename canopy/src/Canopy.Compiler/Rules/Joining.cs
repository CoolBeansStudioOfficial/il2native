namespace Canopy.Compiler.Rules;

/// <summary>What a rule does with some rows, one step after another.</summary>
/// <param name="In">The join that has these as its other rows, if one does.</param>
/// <param name="IsReduced">Whether rows are dropped before they meet others, if they will meet none further on.</param>
/// <param name="MayAsk">Whether it makes no difference how often a row comes out. Then rows can be asked for without going over them.</param>
/// <param name="MayTurn">Whether some rows may take joins in another order than others.</param>
[Table] public readonly partial record struct Walk(Ref<WalkStep>? In, bool IsReduced, bool MayAsk, bool MayTurn);

/// <summary>One step: a test, a value with a name, or something that goes over other rows.</summary>
/// <param name="Number">Its place among the steps as they are written.</param>
/// <param name="Other">For a join: what is done with the other rows.</param>
/// <param name="Needs">How many variables it uses that it does not define. For a join those are the ones in the keys that look for other rows.</param>
[Table] public readonly partial record struct WalkStep(Ref<Walk> Of, int Number, bool GoesOver, Ref<Walk>? Other, int Needs);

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

/// <summary>How many steps between two that go over rows must follow each other before one can be done, itself counted.</summary>
[Fact(Combine.Max)] public readonly partial record struct Rank(Ref<WalkStep> Step, int Number);

/// <summary>Where a step is among those that come after the same: by its rank, and one that goes over other rows after one that does not.</summary>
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

[Stage(
    Reads = [typeof(Walk), typeof(WalkStep), typeof(WalkVariable), typeof(StepUse), typeof(EndUse), typeof(KeyUse)],
    Rules = [typeof(Homing), typeof(Containing), typeof(Ranking), typeof(Tabling), typeof(Splitting), typeof(CircleWays)])]
public static class Joining
{
    [Rule]
    static Facts<PlaceAmong> Among(Table<WalkStep> steps) =>
        from step in steps.Rows from rank in step.Rank select new PlaceAmong(step, Arithmetic.AddSaturating(Arithmetic.AddSaturating(rank, rank), step.Other != null ? 1 : 0));

    /// <summary>How deep joins may be inside the other rows of joins.</summary>
    const int Deepest = 64;

    /// <summary>Whether some rows are others, or among the other rows of one of their joins.</summary>
    static bool IsWithin(Ref<Walk> walk, Ref<Walk> outer)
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

    [Rule] static Facts<OnlyAsks> Asks(Table<WalkStep> steps) => from step in steps.Rows where step.Other is not null && step.Of.MayAsk && !step.IsUsedLater select new OnlyAsks(step);

    // Rows that will meet none.

    [Rule] static Facts<FirstJoin> First(Table<WalkStep> steps) => from step in steps.Rows where step.Other is not null && Goes(step) select new FirstJoin(step.Of, step.Number);

    [Rule]
    static Facts<NeedsLater> Later(Table<StepUse> uses) =>
        from use in uses where use.Step.Other is not null from walk in use.Variable.VariableHome where walk == use.Step.Of select new NeedsLater(use.Step);

    [Rule]
    static Facts<KeepsWhatMeets> AtOnce(Table<WalkStep> steps) =>
        from step in steps.Rows
        where step.Other is not null && Goes(step) && step.Of.IsReduced
        from table in step.TableOf
        where table == 0 && step.Of.FirstJoin != step.Number
        select new KeepsWhatMeets(null, step);

    [Rule]
    static Facts<KeepsWhatMeets> OfOther(Table<WalkStep> steps, Table<WalkStep> others) =>
        from step in steps.Rows
        where step.Other is not null && Goes(step) && step.Of.IsReduced && !step.NeedsLater
        from table in step.TableOf
        where table > 0
        join other in others.Rows on new { step.Of, Number = table - 1 } equals new { other.Of, other.Number }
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
        where step.GoesOver && step.Of.MayTurn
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
        where pair.Near.Needs > 0 && !pair.Near.HasBetween && !pair.Far.HasMixedKey
        join key in early on pair.Far equals key.Join
        from late in pair.Far.LateKeys
        select new CanTurn(pair.Near, pair.Far);

    [Rule] static Facts<FirstCircle> FirstOfAll(Table<CanTurn> all) => from one in all select new FirstCircle(one.Near.Of, one.Near.Number);

    [Rule]
    static Facts<NextCircle> After(Table<CanTurn> all, Table<CanTurn> others) =>
        from one in all join other in others on one.Far.Of equals other.Near.Of where other.Near.Number > one.Far.Number select new NextCircle(one.Far, other.Near.Number);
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

    [Rule] static Facts<HomeOf> InTheEnd(Table<HomeUpTo> all) => from one in all where one.Place == one.Step.Needs - 1 select new HomeOf(one.Step, one.Walk);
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
    Inputs = [typeof(Walk), typeof(WalkStep), typeof(WalkVariable), typeof(StepUse), typeof(EndUse), typeof(KeyUse)],
    Stages = [typeof(Joining)],
    Outputs = [typeof(HomeOf), typeof(OnlyAsks), typeof(ComesAfter), typeof(PlaceAmong), typeof(KeepsWhatMeets), typeof(Circle), typeof(IsEarlyKey), typeof(WayTake)])]
public static partial class JoinPlacing;
