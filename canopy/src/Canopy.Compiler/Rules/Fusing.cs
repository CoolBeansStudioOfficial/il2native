using System.Numerics;

namespace Canopy.Compiler.Rules;

/// <summary>A step of a pipeline that is being solved. What it needs comes before it.</summary>
/// <param name="Number">Its number among all steps.</param>
/// <param name="Over">The rows it goes over, as a number that steps over the same rows share. One that goes alone has -1.</param>
[Table] public readonly partial record struct Equation(int Number, int Over);

/// <summary>That a step reads what another one makes.</summary>
[Table] public readonly partial record struct Need(Ref<Equation> Step, Ref<Equation> For);

/// <summary>That a step is the rule of a number, among the rules that compute facts again.</summary>
[Table] public readonly partial record struct StepRule(Ref<Equation> Step, int Rule);

/// <summary>That a step makes the fact of a number.</summary>
[Table] public readonly partial record struct StepFact(Ref<Equation> Step, int Fact);

/// <summary>That a rule computes a fact that other steps make for others too.</summary>
[Table] public readonly partial record struct Again(int Number, int Rule, int Fact);

/// <summary>That the general form of a step's rule still says what it said before anything was solved, and carries nothing from row to row.</summary>
/// <param name="IsOfEvery">Whether every row has a result, which is about the row itself.</param>
[Table] public readonly partial record struct Unchanged(Ref<Equation> Step, bool IsOfEvery);

/// <summary>That a step computes a fact itself that another step makes for others too.</summary>
/// <param name="Number">The same for all steps that make the fact or compute it for the same rule.</param>
[Fact(Combine.Any)] public readonly partial record struct Recomputed(int Number, Ref<Equation> Step, Ref<Equation> Maker);

/// <summary>All steps of a pipeline.</summary>
[Table] public readonly partial record struct Equations(Range<Equation> All);

/// <summary>The first step over some rows, how many go over them, and the place of these rows among all.</summary>
[Fact(Combine.Min)] public readonly partial record struct KindFirst(int Over, Ref<Equation> First);

[Fact(Combine.Sum)] public readonly partial record struct KindSize(Ref<Equation> First, long Steps);

/// <summary>How many bits the number of states of a search of every order has at most.</summary>
[Fact(Combine.Sum)] public readonly partial record struct StateBits(int One, long Bits);

/// <summary>That only a good order is looked for, because the search of every order could be too large.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsTooLarge(Ref<Equations> All);

/// <summary>A set of the places in a window of 256.</summary>
public readonly record struct PlaceSet(long A, long B, long C, long D);

/// <summary>That a step needs one that shares passes, itself or through steps that do not.</summary>
[Fact(Combine.Any)] public readonly partial record struct Near(Ref<Equation> Step, Ref<Equation> Other);

/// <summary>That a step needs one that shares passes, in any way.</summary>
[Fact(Combine.Union)] public readonly partial record struct Before(Ref<Equation> Step, Ref<Equation> Other);

/// <summary>That one step may not simply go wherever another one does.</summary>
[Fact(Combine.Union)] public readonly partial record struct Apart(Ref<Equation> Step, Ref<Equation> From);

/// <summary>The step that one goes with, wherever that goes.</summary>
[Fact(Combine.Min)] public readonly partial record struct Leader(Ref<Equation> Step, Ref<Equation> Other);

[Fact(Combine.Any)] public readonly partial record struct IsLed(Ref<Equation> Step);

/// <summary>Where a step is among those that must be placed.</summary>
[Fact(Combine.Only)] public readonly partial record struct PlaceOf(Ref<Equation> Step, int Number);

/// <summary>The step at a place. The place is called by the row with its number.</summary>
[Fact(Combine.Only)] public readonly partial record struct StepAt(Ref<Equation> Place, Ref<Equation> Step);

/// <summary>What must be done before the step at a place, of its window.</summary>
[Fact(Combine.Only)] public readonly partial record struct Needed(Ref<Equation> Place, PlaceSet Of);

/// <summary>The same, of those over the same rows alone.</summary>
[Fact(Combine.Only)] public readonly partial record struct NeededKin(Ref<Equation> Place, PlaceSet Of);

/// <summary>All of a window that go over the same rows as the step at a place.</summary>
[Fact(Combine.Only)] public readonly partial record struct Kin(Ref<Equation> Place, PlaceSet Of);

/// <summary>What can have been done after some passes.</summary>
[Fact(Combine.Any)] public readonly partial record struct Reachable(Ref<Equations> In, int Window, PlaceSet Done);

/// <summary>What the passes that are tried next could take.</summary>
[Fact(Combine.Any)] public readonly partial record struct Choice(Ref<Equations> In, int Window, PlaceSet Done, PlaceSet Next);

/// <summary>That one pass leads from one state to another one, or none if it only goes on to the next window.</summary>
[Fact(Combine.Any)] public readonly partial record struct Way(Ref<Reachable> From, Ref<Reachable> To, int Passes);

/// <summary>The fewest passes that lead to a state.</summary>
[Fact(Combine.Min)] public readonly partial record struct Fewest(Ref<Reachable> State, int Passes);

[Fact(Combine.Min)] public readonly partial record struct CameFrom(Ref<Reachable> State, Ref<Reachable> Earlier);

[Fact(Combine.Any)] public readonly partial record struct IsOnWay(Ref<Reachable> State);

/// <summary>The pass of a step that was placed.</summary>
[Fact(Combine.Only)] public readonly partial record struct Taken(Ref<Equation> Step, int Pass);

/// <summary>The pass of a step that shares one.</summary>
[Fact(Combine.Only)] public readonly partial record struct PassOf(Ref<Equation> Step, int Pass);

/// <summary>How many steps must be finished one after another before a step can begin. Steps over the same rows with the same number are one pass.</summary>
[Fact(Combine.Max)] public readonly partial record struct Level(Ref<Equation> Step, int Number);

/// <summary>The first step that is in one pass with a step: over the same rows, and as many steps are finished before both.</summary>
[Fact(Combine.Min)] public readonly partial record struct PassWith(Ref<Equation> Step, Ref<Equation> First);

/// <summary>The first step of the pass of a step, which is the step itself where it shares none.</summary>
[Fact(Combine.Min)] public readonly partial record struct PassStart(Ref<Equation> Step, Ref<Equation> First);

/// <summary>That a step shares its pass with others.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasCompany(Ref<Equation> Step);

/// <summary>
/// That a step stays the rule that it was, because solving neither changed it nor put others into its pass. Its solution would do the same in other words, and how fast a processor goes over
/// a loop depends on the words by up to 8 %. Only where every row has a result is the solution better, since nothing has to be put together then.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct StaysAsItWas(Ref<Equation> Step);

/// <summary>The order in which the steps are written: level by level, on each what is no pass first, then the passes, each with its steps together.</summary>
[Fact(Combine.Only)] public readonly partial record struct StepOrder(Ref<Equation> Step, int Number);

/// <summary>Whether all steps that compute a fact again come after those that make it, so that it had better be read.</summary>
[Fact(Combine.All)] public readonly partial record struct ReadBetter(int Number, bool Is);

/// <summary>
/// Puts steps into passes, as few as possible. A pass goes over its rows once for any number of steps, none of which needs another. To find
/// the fewest is NP-complete (Darte, "On the Complexity of Loop Fusion", 2000), so every method takes long for some. This one tries every
/// order that could matter, which for most pipelines is one.
/// </summary>
/// <remarks>
/// A pass takes all that is ready of its rows, since waiting gains nothing. Rows are taken at once if none of their steps waits for steps
/// over other rows alone: whatever the first pass over them is in the best order, all of it is ready now, so it can as well come first.
/// The same holds for a few kinds of rows together that wait only for each other. One of them comes first, so only these are tried.
/// </remarks>
[Stage(Reads = [typeof(Equation), typeof(Need), typeof(Equations), typeof(StepRule), typeof(StepFact), typeof(Again), typeof(Unchanged)], Rules = [typeof(Nearing), typeof(Preceding), typeof(Searching), typeof(Counting), typeof(Tracing), typeof(Leveling)])]
public static class Fusing
{
    /// <summary>
    /// A search of every order goes through states that say how many steps over each kind of rows are done, so at most as many as the sizes of
    /// the kinds, each one more, multiplied. It is made where these are at most 2 to this power, which is some hundred thousand. IL2Native's
    /// front end has some thousand.
    /// </summary>
    internal const long MostBits = 17;

    static long BitsFor(long steps) => steps <= 1 ? 1 : steps <= 3 ? 2 : steps <= 7 ? 3 : steps <= 15 ? 4 : steps <= 31 ? 5 : steps <= 63 ? 6 : steps <= 127 ? 7 : steps <= 255 ? 8 : MostBits + 1;

    [Rule] static Facts<KindFirst> Kinds(Table<Equation> steps) => from step in steps.Rows where step.Over >= 0 select new KindFirst(step.Over, step);

    [Rule]
    static Facts<KindSize> Sizes(Table<Equation> steps, Table<KindFirst> firsts) =>
        from step in steps.Rows where step.Over >= 0 join kind in firsts on step.Over equals kind.Over select new KindSize(kind.First, 1L);

    [Rule] static Facts<StateBits> Bits(Table<KindSize> sizes) => from size in sizes select new StateBits(1, BitsFor(size.Steps));

    [Rule]
    static Facts<IsTooLarge> Large(Table<Equations> all, Table<StateBits> bits) =>
        from one in all.Rows join sum in bits on 1 equals sum.One where sum.Bits > MostBits select new IsTooLarge(one);

    // Sets of places.

    /// <summary>How many places a set of them can have, four numbers of 64 bits.</summary>
    internal const int MostInPlaceSet = 256;

    [Rule]
    static Facts<PassWith> SamePass(Table<Level> one, Table<Level> other) =>
        from step in one
        join with in other on new { step.Number, step.Step.Over } equals new { with.Number, with.Step.Over }
        where step.Step.Over >= 0
        select new PassWith(step.Step, with.Step);

    [Rule] static Facts<HasCompany> Accompanying(Table<PassWith> all) => from one in all where one.First != one.Step select new HasCompany(one.Step);

    [Rule] static Facts<HasCompany> Accompanied(Table<PassWith> all) => from one in all where one.First != one.Step select new HasCompany(one.First);

    [Rule] static Facts<StaysAsItWas> Staying(Table<Unchanged> all) => from one in all.Rows where !one.IsOfEvery && !one.Step.HasCompany select new StaysAsItWas(one.Step);

    [Rule] static Facts<PassStart> Alone(Table<Equation> steps) => from step in steps.Rows select new PassStart(step, step);

    [Rule] static Facts<PassStart> Shared(Table<PassWith> all) => from one in all select new PassStart(one.Step, one.First);

    [Rule]
    static Facts<StepOrder> Ordered(Table<PassStart> all) =>
        from one in (
            from start in all from level in start.Step.Level orderby level, start.Step.Over < 0 ? 0 : 1, start.First, start.Step select start.Step).Number()
        select new StepOrder(one.Row, one.Position);

    internal static PlaceSet None() => new(0, 0, 0, 0);

    static PlaceSet One(int at) =>
        new((at >> 6) == 0 ? 1L << (at & 63) : 0, (at >> 6) == 1 ? 1L << (at & 63) : 0, (at >> 6) == 2 ? 1L << (at & 63) : 0, (at >> 6) == 3 ? 1L << (at & 63) : 0);

    internal static bool Has(PlaceSet set, int at) => (((at >> 6) switch { 0 => set.A, 1 => set.B, 2 => set.C, _ => set.D } >> (at & 63)) & 1) != 0;

    internal static bool IsNone(PlaceSet set) => (set.A | set.B | set.C | set.D) == 0;

    internal static PlaceSet Or(PlaceSet a, PlaceSet b) => new(a.A | b.A, a.B | b.B, a.C | b.C, a.D | b.D);

    internal static PlaceSet And(PlaceSet a, PlaceSet b) => new(a.A & b.A, a.B & b.B, a.C & b.C, a.D & b.D);

    static PlaceSet Except(PlaceSet a, PlaceSet b) => new(a.A & ~b.A, a.B & ~b.B, a.C & ~b.C, a.D & ~b.D);

    internal static int First(PlaceSet set) =>
        set.A != 0 ? BitOperations.TrailingZeroCount(set.A) : set.B != 0 ? 64 + BitOperations.TrailingZeroCount(set.B)
        : set.C != 0 ? 128 + BitOperations.TrailingZeroCount(set.C) : set.D != 0 ? 192 + BitOperations.TrailingZeroCount(set.D) : 256;

    internal static int SizeOf(PlaceSet set) => BitOperations.PopCount((ulong)set.A) + BitOperations.PopCount((ulong)set.B) + BitOperations.PopCount((ulong)set.C) + BitOperations.PopCount((ulong)set.D);

    /// <summary>What is known of a place of a window, if it has a step.</summary>
    static Ref<Equation>? Placed(Ref<Equations> all, int window, int at) => all.All.At((window << 8) + at) is { } place && place.StepAt is not null ? place : null;

    internal static PlaceSet KinOf(Ref<Equation> place) => place.Kin ?? None();

    static PlaceSet LeftFor(Ref<Equation> place, PlaceSet done) => Except(place.Needed ?? None(), done);

    /// <summary>Whether a step waits for steps over other rows alone.</summary>
    static bool WaitsForOthers(Ref<Equation> place, PlaceSet done) => !IsNone(LeftFor(place, done)) && IsNone(Except(place.NeededKin ?? None(), done));

    /// <summary>The set without its first place.</summary>
    static PlaceSet Rest(PlaceSet set) => Except(set, One(First(set)));

    /// <summary>All steps over the rows that some wait for.</summary>
    static PlaceSet AskedBy(Ref<Equations> all, int window, PlaceSet done, Ref<Equation> place)
    {
        var asked = None();
        var left = LeftFor(place, done);
        for (var i = 0; i < 256; i++)
        {
            if (IsNone(left)) break;
            if (Placed(all, window, First(left)) is { } other) asked = Or(asked, KinOf(other));
            left = Rest(left);
        }

        return asked;
    }

    /// <summary>Some steps, all that they wait for, and all over the rows of any of these.</summary>
    static PlaceSet Closed(Ref<Equations> all, int window, PlaceSet done, PlaceSet waiting, PlaceSet some)
    {
        var set = some;
        var left = And(waiting, some);
        for (var i = 0; i < 256; i++)
        {
            if (IsNone(left)) break;
            var asked = Placed(all, window, First(left)) is { } place ? AskedBy(all, window, done, place) : None();
            left = Or(Rest(left), And(waiting, Except(asked, set)));
            set = Or(set, asked);
        }

        return set;
    }

    /// <summary>All steps that a next pass worth trying could take. Each pass takes those over its rows.</summary>
    internal static PlaceSet Next(Ref<Equations> all, int window, PlaceSet done)
    {
        var ready = None();
        var waiting = None();
        var held = None();
        for (var i = 0; i < 256; i++)
        {
            if (Placed(all, window, i) is not { } place) break;
            if (Has(done, i)) continue;
            if (IsNone(LeftFor(place, done))) ready = Or(ready, One(i));
            else if (WaitsForOthers(place, done))
            {
                waiting = Or(waiting, One(i));
                held = Or(held, KinOf(place));
            }
        }

        if (IsNone(ready)) return ready;
        var free = Except(ready, held);
        if (!IsNone(free) || all.IsTooLarge) return Placed(all, window, First(IsNone(free) ? ready : free)) is { } one ? And(ready, KinOf(one)) : None();

        // The smallest group of rows whose steps wait only for each other. Each is looked at from a step that waits.
        var best = ready;
        var size = 257;
        var left = waiting;
        for (var i = 0; i < 256; i++)
        {
            if (IsNone(left)) break;
            if (Placed(all, window, First(left)) is not { } place) break;
            var closed = Closed(all, window, done, waiting, KinOf(place));
            if (SizeOf(closed) < size)
            {
                size = SizeOf(closed);
                best = And(ready, closed);
            }

            left = Except(left, KinOf(place));
        }

        return best;
    }

    /// <summary>Whether everything in a window is done, and there is another one or not.</summary>
    internal static bool IsDone(Ref<Equations> all, int window, PlaceSet done, bool hasMore)
    {
        for (var i = 0; i < 256; i++)
        {
            if (Placed(all, window, i) is null) return !hasMore;
            if (!Has(done, i)) return false;
        }

        return (Placed(all, window + 1, 0) is not null) == hasMore;
    }

    // What must be placed.

    // What one step needs directly and another one does not need tells them apart, and so does what needs it.

    [Rule]
    static Facts<Apart> NeedingMore(Table<Near> nears, Table<Equation> steps) =>
        from near in nears
        where near.Step.Over >= 0
        join other in steps.Rows on near.Step.Over equals other.Over
        where !other.Before.Contains(near.Other)
        select new Apart(near.Step, other);

    [Rule]
    static Facts<Apart> NeededByMore(Table<Near> nears, Table<Equation> steps) =>
        from near in nears
        where near.Step.Over >= 0
        join other in steps.Rows on near.Other.Over equals other.Over
        where !near.Step.Before.Contains(other)
        select new Apart(near.Other, other);

    /// <summary>Whether a step can go with another one: that needs all that it needs, and all that need it need that too.</summary>
    static bool GoesWith(Ref<Equation> step, Ref<Equation> other) =>
        step != other && !step.Apart.Contains(other) && (other.Apart.Contains(step) || other.Number < step.Number);

    [Rule]
    static Facts<IsLed> Led(Table<Equation> steps) =>
        from step in steps.Rows where step.Over >= 0 join other in steps.Rows on step.Over equals other.Over where GoesWith(step, other) select new IsLed(step);

    [Rule]
    static Facts<Leader> Leading(Table<Equation> steps) =>
        from step in steps.Rows where step.Over >= 0 join other in steps.Rows on step.Over equals other.Over where GoesWith(step, other) && !other.IsLed select new Leader(step, other);

    [Rule]
    static Facts<PlaceOf> Numbered(Table<Equation> steps) =>
        from one in (from step in steps.Rows where step.Over >= 0 && !step.IsLed orderby step select step).Number() select new PlaceOf(one.Row, one.Position);

    [Rule]
    static Facts<StepAt> Named(Table<Equations> all) =>
        from equations in all.Rows from step in equations.All.Rows from number in step.PlaceOf from place in equations.All.At(number) select new StepAt(place, step);

    static bool ShareWindow(Ref<Equation> step, Ref<Equation> other) => step.PlaceOf is { } one && other.PlaceOf is { } two && (one >> 8) == (two >> 8);

    static PlaceSet PlaceIn(Ref<Equation> step) => step.PlaceOf is { } number ? One(number & 255) : None();

    static bool IsKin(Ref<Equation> step, Ref<Equation> other) => step.Over == other.Over;

    // Each step is there once, so adding up their places is the set of them.
    [Rule]
    static Facts<Needed> Needing(Table<Equations> all, Table<Before> befores) =>
        from equations in all.Rows
        from place in equations.All.Rows
        from step in place.StepAt
        join before in befores on step equals before.Step
        where ShareWindow(step, before.Other)
        group PlaceIn(before.Other) by place into places
        select new Needed(places.Key, new PlaceSet(places.Sum(p => p.A), places.Sum(p => p.B), places.Sum(p => p.C), places.Sum(p => p.D)));

    [Rule]
    static Facts<NeededKin> NeedingKin(Table<Equations> all, Table<Before> befores) =>
        from equations in all.Rows
        from place in equations.All.Rows
        from step in place.StepAt
        join before in befores on step equals before.Step
        where ShareWindow(step, before.Other) && IsKin(step, before.Other)
        group PlaceIn(before.Other) by place into places
        select new NeededKin(places.Key, new PlaceSet(places.Sum(p => p.A), places.Sum(p => p.B), places.Sum(p => p.C), places.Sum(p => p.D)));

    [Rule]
    static Facts<Kin> Alike(Table<Equation> places, Table<Equation> steps) =>
        from place in places.Rows
        from step in place.StepAt
        join other in steps.Rows on step.Over equals other.Over
        where ShareWindow(step, other)
        group PlaceIn(other) by place into all
        select new Kin(all.Key, new PlaceSet(all.Sum(p => p.A), all.Sum(p => p.B), all.Sum(p => p.C), all.Sum(p => p.D)));

    // How the end was reached.

    [Rule]
    static Facts<Way> ByPass(Table<Reachable> states, Table<Choice> choices, Table<Reachable> laters) =>
        from choice in choices
        from place in choice.In.All.Rows
        where Begins(place, choice.In, choice.Window, choice.Next)
        let done = Or(choice.Done, And(choice.Next, KinOf(place)))
        join state in states.Rows on new { choice.In, choice.Window, choice.Done } equals new { state.In, state.Window, state.Done }
        join later in laters.Rows on new { choice.In, choice.Window, Done = done } equals new { later.In, later.Window, later.Done }
        select new Way(state, later, 1);

    [Rule]
    static Facts<Way> ByWindow(Table<Reachable> states, Table<Reachable> laters) =>
        from state in states.Rows
        where IsDone(state.In, state.Window, state.Done, true)
        join later in laters.Rows on new { state.In, Window = state.Window + 1 } equals new { later.In, later.Window }
        where IsNone(later.Done)
        select new Way(state, later, 0);

    [Rule]
    static Facts<CameFrom> Back(Table<Way> ways) =>
        from way in ways where way.To.Fewest is { } passes && way.From.Fewest is { } before && passes == before + way.Passes select new CameFrom(way.To, way.From);

    /// <summary>Whether a place is the first of those over its rows that a next pass takes.</summary>
    internal static bool Begins(Ref<Equation> place, Ref<Equations> all, int window, PlaceSet next) =>
        all.All.IndexOf(place) is { } at && (at >> 8) == window && Has(next, at & 255) && First(And(next, KinOf(place))) == (at & 255);

    [Rule]
    static Facts<Taken> Taking(Table<Reachable> states) =>
        from state in states.Rows
        where state.IsOnWay
        from before in state.CameFrom
        where before.Window == state.Window
        from place in state.In.All.Rows
        where IsNew(place, state, before)
        from step in place.StepAt
        from passes in state.Fewest
        select new Taken(step, passes);

    static bool IsNew(Ref<Equation> place, Ref<Reachable> state, Ref<Reachable> before) =>
        state.In.All.IndexOf(place) is { } at && (at >> 8) == state.Window && Has(Except(state.Done, before.Done), at & 255);

    [Rule]
    static Facts<Recomputed> Computing(Table<Again> all, Table<StepRule> readers, Table<StepFact> makers) =>
        from one in all.Rows
        join reader in readers.Rows on one.Rule equals reader.Rule
        join maker in makers.Rows on one.Fact equals maker.Fact
        select new Recomputed(one.Number, reader.Step, maker.Step);

    [Rule] static Facts<ReadBetter> Worth(Table<Recomputed> all) => from one in all select new ReadBetter(one.Number, one.Maker.Level < one.Step.Level);

    [Rule]
    static Facts<PassOf> Sharing(Table<Equation> steps) =>
        from step in steps.Rows from pass in (step.Leader ?? step).Taken select new PassOf(step, pass);
}

[Repeat(BoundedBy = "how many steps that go alone need each other in a row")]
static class Nearing
{
    [Rule] static Facts<Near> Directly(Table<Need> needs) => from need in needs where need.For.Over >= 0 select new Near(need.Step, need.For);

    [Rule]
    static Facts<Near> Through(Table<Need> needs, Table<Near> nears) =>
        from need in needs where need.For.Over < 0 join near in nears on need.For equals near.Step select new Near(need.Step, near.Other);
}

[Repeat(BoundedBy = "how many steps need each other in a row")]
static class Preceding
{
    [Rule] static Facts<Before> Directly(Table<Near> nears) => from near in nears where near.Step.Over >= 0 select new Before(near.Step, near.Other);

    [Rule]
    static Facts<Before> Further(Table<Before> befores, Table<Near> nears) =>
        from before in befores join near in nears on before.Other equals near.Step select new Before(before.Step, near.Other);
}

[Repeat(BoundedBy = "how many passes there are")]
static class Searching
{
    [Rule] static Facts<Reachable> Begin(Table<Equations> all) => from equations in all.Rows select new Reachable(equations, 0, Fusing.None());

    [Rule]
    static Facts<Choice> Choosing(Table<Reachable> states) =>
        from state in states
        let next = Fusing.Next(state.In, state.Window, state.Done)
        where Fusing.SizeOf(next) >= 0 && Fusing.SizeOf(next) <= Fusing.MostInPlaceSet
        select new Choice(state.In, state.Window, state.Done, next);

    [Rule]
    static Facts<Reachable> Pass(Table<Choice> choices) =>
        from choice in choices
        from place in choice.In.All.Rows
        where Fusing.Begins(place, choice.In, choice.Window, choice.Next)
        let done = Fusing.Or(choice.Done, Fusing.And(choice.Next, Fusing.KinOf(place)))
        where Fusing.SizeOf(done) >= 0 && Fusing.SizeOf(done) <= Fusing.MostInPlaceSet
        select new Reachable(choice.In, choice.Window, done);

    [Rule]
    static Facts<Reachable> NextWindow(Table<Reachable> states) =>
        from state in states where Fusing.IsDone(state.In, state.Window, state.Done, true) && state.Window < state.In.All.Count select new Reachable(state.In, state.Window + 1, Fusing.None());
}

[Repeat(BoundedBy = "how many passes there are")]
static class Counting
{
    [Rule] static Facts<Fewest> Begin(Table<Reachable> states) => from state in states.Rows where state.Window == 0 && Fusing.IsNone(state.Done) select new Fewest(state, 0);

    [Rule]
    static Facts<Fewest> Further(Table<Way> ways) =>
        from way in ways from passes in way.From.Fewest select new Fewest(way.To, Arithmetic.AddSaturating(passes, way.Passes));
}

[Repeat(BoundedBy = "how many passes there are")]
static class Tracing
{
    [Rule]
    static Facts<IsOnWay> Last(Table<Reachable> states) =>
        from state in states.Rows where Fusing.IsDone(state.In, state.Window, state.Done, false) select new IsOnWay(state);

    [Rule] static Facts<IsOnWay> Earlier(Table<Reachable> states) => from state in states.Rows where state.IsOnWay from before in state.CameFrom select new IsOnWay(before);
}

[Repeat(BoundedBy = "how many steps need each other in a row")]
static class Leveling
{
    [Rule] static Facts<Level> First(Table<Equation> steps) => from step in steps.Rows select new Level(step, 0);

    [Rule]
    static Facts<Level> After(Table<Need> needs) =>
        from need in needs from level in need.For.Level select new Level(need.Step, Arithmetic.AddSaturating(level, 1));

    // A pass begins when all of its steps can.
    [Rule]
    static Facts<Level> Together(Table<PassOf> passes, Table<PassOf> others) =>
        from one in passes join other in others on one.Pass equals other.Pass from level in other.Step.Level select new Level(one.Step, level);
}

/// <summary>Puts the steps of a pipeline into passes.</summary>
[Pipeline(Inputs = [typeof(Equation), typeof(Need), typeof(Equations), typeof(StepRule), typeof(StepFact), typeof(Again), typeof(Unchanged)], Stages = [typeof(Fusing)], Outputs = [typeof(Level), typeof(ReadBetter), typeof(PassWith), typeof(StepOrder), typeof(StaysAsItWas)])]
public static partial class PassPlacing;
