namespace Canopy.Compiler.Rules;

/// <summary>Two repeats of which neither finds values, the earlier one first, and what they would be if they were one.</summary>
[Table] public readonly partial record struct Pair(Ref<Equation> One, Ref<Equation> Other, Ref<Together> Both);

/// <summary>That a repeat finds values that may still improve, or rows that others refer to.</summary>
[Fact(Combine.Any)] public readonly partial record struct FindsValues(Ref<Together> Repeat);

/// <summary>That two repeats could not be one, because what one finds could be wrong once the other goes on.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsFaulty(Ref<Together> Both);

/// <summary>The repeats that another one can see as they grow.</summary>
[Fact(Combine.Union)] public readonly partial record struct GrowsWith(Ref<Equation> Repeat, Ref<Equation> Earlier);

/// <summary>That a repeat could share its rounds with others.</summary>
[Fact(Combine.Any)] public readonly partial record struct MayShare(Ref<Equation> Repeat);

/// <summary>
/// The order of the steps once repeats share their rounds: by how many of those repeats end before, and then what reads only what is
/// finished before what may still grow. Repeats that get the same number are one.
/// </summary>
[Fact(Combine.Only)] public readonly partial record struct PlaceAfterSharing(Ref<Equation> Step, int Place);

/// <summary>How many repeats that may share must end one after another before a step can begin.</summary>
[Fact(Combine.Max)] public readonly partial record struct RepeatsBefore(Ref<Equation> Step, int Number);

/// <summary>The first of the repeats that may share which get one place.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstAtPlace(int Place, Ref<Equation> Step);

/// <summary>The step that a step is part of from here on: the first of the repeats that are one with it, or itself.</summary>
[Fact(Combine.Only)] public readonly partial record struct StepWithin(Ref<Equation> Step, Ref<Equation> First);

/// <summary>That some repeats become one, so that the steps get another order.</summary>
[Fact(Combine.Any)] public readonly partial record struct SomeJoined(int Is);

/// <summary>What a step is ordered by first: its place where some repeats become one, and else nothing.</summary>
[Fact(Combine.Max)] public readonly partial record struct OrderBy(Ref<Equation> Step, int Key);

/// <summary>The number of a step among those that are left.</summary>
[Fact(Combine.Only)] public readonly partial record struct NewPlace(Ref<Equation> Step, int Number);

/// <summary>That a step needs another one, both as they are after joining.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsAfter(Ref<Equation> Step, Ref<Equation> For);

/// <summary>
/// Lets repeats grow together. A repeat may see what another one has found so far if that can only add to what it finds itself. Both then
/// need as many rounds as the longer one, and not as many as both. Repeats before which as many others must end become one.
/// </summary>
/// <remarks>
/// No fewer are possible: where a repeat has some number of others before it, these and itself must follow each other, so each is in another
/// one. No two of what comes out wait for each other, because what a step needs never has a higher number than itself. And repeats that can
/// grow together two by two can do so all at once, because what goes wrong when facts grow comes from one of them.
/// </remarks>
[Stage(
    Reads = [typeof(Equation), typeof(Need), typeof(Pair), typeof(GrowthFault), typeof(Owner), typeof(Name), typeof(Node), typeof(Typed), typeof(Declared), typeof(Field), typeof(Together)],
    Rules = [typeof(Waiting)])]
public static class RoundSharing
{
    [Rule] static Facts<IsFaulty> Faulty(Table<GrowthFault> faults) => from fault in faults select new IsFaulty(fault.Rule.In);

    [Rule] static Facts<GrowsWith> Together(Table<Pair> pairs) => from pair in pairs.Rows where !pair.Both.IsFaulty select new GrowsWith(pair.Other, pair.One);

    [Rule] static Facts<MayShare> Earlier(Table<Pair> pairs) => from pair in pairs.Rows select new MayShare(pair.One);

    [Rule] static Facts<MayShare> Later(Table<Pair> pairs) => from pair in pairs.Rows select new MayShare(pair.Other);

    [Rule]
    static Facts<PlaceAfterSharing> Places(Table<Equation> steps) =>
        from step in steps.Rows from before in step.RepeatsBefore select new PlaceAfterSharing(step, Arithmetic.AddSaturating(Arithmetic.AddSaturating(before, before), step.MayShare ? 1 : 0));

    [Rule]
    static Facts<FirstAtPlace> Firsts(Table<PlaceAfterSharing> places) => from one in places where one.Step.MayShare select new FirstAtPlace(one.Place, one.Step);

    [Rule]
    static Facts<StepWithin> Joins(Table<PlaceAfterSharing> places, Table<FirstAtPlace> firsts) =>
        from one in places
        where one.Step.MayShare
        join first in firsts on one.Place equals first.Place
        select new StepWithin(one.Step, first.Step);

    [Rule] static Facts<StepWithin> Alone(Table<Equation> steps) => from step in steps.Rows where !step.MayShare select new StepWithin(step, step);

    [Rule] static Facts<SomeJoined> Any(Table<StepWithin> all) => from one in all where one.Step != one.First select new SomeJoined(1);

    [Rule] static Facts<OrderBy> Unmoved(Table<Equation> steps) => from step in steps.Rows select new OrderBy(step, 0);

    [Rule]
    static Facts<OrderBy> Moved(Table<PlaceAfterSharing> places, Table<SomeJoined> some) => from one in places join joined in some on 1 equals joined.Is select new OrderBy(one.Step, one.Place);

    // What needs none of the repeats that end next comes before them. Where no repeats become one, the steps stay in their order.
    [Rule]
    static Facts<NewPlace> Ordered(Table<StepWithin> all, Table<OrderBy> keys) =>
        from one in (
            from within in all
            where within.Step == within.First
            join key in keys on within.Step equals key.Step
            orderby key.Key, within.Step
            select within.Step).Number()
        select new NewPlace(one.Row, one.Position);

    [Rule]
    static Facts<NeedsAfter> Needing(Table<Need> needs, Table<StepWithin> all, Table<StepWithin> also) =>
        from need in needs
        join one in all on need.Step equals one.Step
        join other in also on need.For equals other.Step
        where one.First != other.First
        select new NeedsAfter(one.First, other.First);
}

[Repeat(BoundedBy = "how many steps need each other in a row")]
static class Waiting
{
    [Rule] static Facts<RepeatsBefore> Begin(Table<Equation> steps) => from step in steps.Rows select new RepeatsBefore(step, 0);

    [Rule]
    static Facts<RepeatsBefore> Needed(Table<Need> needs) =>
        from need in needs from number in need.For.RepeatsBefore select new RepeatsBefore(need.Step, Arithmetic.AddSaturating(number, need.For.MayShare && !need.Step.GrowsWith.Contains(need.For) ? 1 : 0));

    [Rule]
    static Facts<RepeatsBefore> Apart(Table<Pair> pairs) =>
        from pair in pairs where pair.Both.IsFaulty from number in pair.One.RepeatsBefore select new RepeatsBefore(pair.Other, Arithmetic.AddSaturating(number, 1));
}

/// <summary>Finds the repeats that share their rounds.</summary>
[Pipeline(
    Inputs = [typeof(Name), typeof(Typed), typeof(Field), typeof(Declared), typeof(Node), typeof(Inside), typeof(Together), typeof(Owner), typeof(Equation), typeof(Need), typeof(Pair), typeof(byte)],
    Stages = [typeof(Growing), typeof(RoundSharing)],
    Outputs = [typeof(StepWithin), typeof(NewPlace), typeof(NeedsAfter)])]
public static partial class RepeatSharing;
