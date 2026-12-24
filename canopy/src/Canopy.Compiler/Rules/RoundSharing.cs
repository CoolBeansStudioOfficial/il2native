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
    Outputs = [typeof(PlaceAfterSharing)])]
public static partial class RepeatSharing;
