using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What the variables that a part of a plan defines stand for, as formulas. A line says that one of them stands for something, and the
// solver only does what each line says. The way back is in Terms.

/// <summary>A part of a plan.</summary>
/// <param name="Values">For a tree or a graph: how many values it gives.</param>
/// <param name="Tree">For a tree or a graph: the same number for those that are written the same.</param>
/// <param name="States">For a state: what it may be.</param>
[Table] public readonly partial record struct DefinedPart(PartShape Shape, int Values, int Tree, int States);

[Table] public readonly partial record struct ValuePlace(int Number);

/// <summary>
/// A variable of a part, by the number of its property or, of a tree, of its value, stands for a formula of the kind, with its number and
/// the properties A and B as parts. Of the kind <see cref="NodeKind.Absent"/> it stands for A itself. Where Here is set, the state before
/// is not itself in B but the variable that stands for it there.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct VariableIs(Ref<DefinedPart> Part, int Variable, NodeKind Kind, int A, int B, int Number, bool Here);

[Stage(Reads = [typeof(DefinedPart), typeof(ValuePlace)])]
public static class Defining
{
    /// <summary>More than the values that any tree or graph gives a row.</summary>
    internal const int MostValues = 8;

    static int StateNumber(Ref<DefinedPart> part) => part.States * 2 + (part.Shape == PartShape.StateAnew ? 1 : 0);

    [Rule] static Facts<VariableIs> Names(Table<DefinedPart> all) => from one in all.Rows where one.Shape == PartShape.Named select new VariableIs(one, 0, NodeKind.Absent, 1, -1, 0, false);

    [Rule] static Facts<VariableIs> Totals(Table<DefinedPart> all) => from one in all.Rows where one.Shape == PartShape.Total select new VariableIs(one, 0, NodeKind.CarriedTotal, 1, -1, 0, false);

    // A state's variables are before and after, and what it begins with and becomes are what each of them depends on.
    [Rule]
    static Facts<VariableIs> Before(Table<DefinedPart> all) =>
        from one in all.Rows where one.Shape == PartShape.State || one.Shape == PartShape.StateAnew select new VariableIs(one, 0, NodeKind.StateBefore, 2, 3, StateNumber(one), true);

    [Rule]
    static Facts<VariableIs> After(Table<DefinedPart> all) =>
        from one in all.Rows where one.Shape == PartShape.State || one.Shape == PartShape.StateAnew select new VariableIs(one, 1, NodeKind.StateAfter, 2, 3, StateNumber(one), true);

    [Rule]
    static Facts<VariableIs> Values(Table<DefinedPart> all, Table<ValuePlace> places) =>
        from one in all.Rows
        join place in places.Rows on 0 equals 0
        where one.Shape == PartShape.Tree && place.Number < one.Values
        select new VariableIs(one, place.Number, NodeKind.Climbed, -1, -1, one.Tree * MostValues + place.Number, false);
}

[Pipeline(Inputs = [typeof(DefinedPart), typeof(ValuePlace)], Stages = [typeof(Defining)], Outputs = [typeof(VariableIs)])]
public static partial class PartDefinitions;
