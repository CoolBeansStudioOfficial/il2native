using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

// Which back end has which kernel. Rules say the form of a kernel for what it does; here is the form as which each target makes it.

/// <summary>The form as which the back end of a partition's target makes a kernel of a form.</summary>
[Fact(Combine.Only)] public readonly partial record struct MadeAs(Ref<Partition> In, KernelForm Form, KernelForm As);

/// <summary>
/// One of the bodies of the passes of a fold on a target that goes over the rows more than once, and its pass, by the number of its place among all
/// of them. A card with CUDA folds in one kernel, which has them all.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct FoldPass(Ref<Partition> In, int Number, Role Pass, Role Body);

/// <summary>What the back end of a partition's target does another way than the others.</summary>
/// <param name="LooksRowsUp">
/// Whether rows are found by looking their keys up in lists that it makes and chooses itself when it runs, which hold the words of the keys too.
/// Otherwise steps sort rows into buckets, and keep the words of their keys in columns.
/// </param>
/// <param name="WritesAlong">Whether bytes are written by a pass along rows, whose results say how many there are and where.</param>
[Fact(Combine.Only)] public readonly partial record struct BackEnd(Ref<Partition> In, bool LooksRowsUp, bool WritesAlong);

static class KernelMaking
{
    // A processor does both.
    static bool IsProcessor(Target target) => target == Target.Cpu;

    /// <summary>
    /// Whether the code that a back end has for one row at a time chooses between values by jumping, as a processor's does. Cards run
    /// rows in lanes of a warp, and what a jump costs them is not measured, so they are not said to.
    /// </summary>
    internal static bool Jumps(Target target) => IsProcessor(target);

    [Rule]
    static Facts<BackEnd> BackEnds(Table<Partition> partitions) =>
        from partition in partitions.Rows select new BackEnd(partition, IsProcessor(partition.Target), IsProcessor(partition.Target));

    const int Forms = (int)KernelForm.MorePieces + 1;

    // A card goes about a kernel as its form says. The CPU has no table of chains to make in a kernel of its own, and no stages: what changes
    // columns, or leaves rows out in them, does that where they are.
    static KernelForm On(Target target, KernelForm form) => target != Target.Cpu ? form : form switch
    {
        KernelForm.Chain => KernelForm.Each,
        KernelForm.Change or KernelForm.SharedChange => KernelForm.Update,
        KernelForm.Some => KernelForm.SomeInPlace,
        _ => form,
    };

    [Rule]
    static Facts<MadeAs> Made(Table<Partition> partitions) =>
        from partition in partitions.Rows
        from slot in partition.Slots.Part(0, Forms).Rows
        let form = (KernelForm)slot.Number
        select new MadeAs(partition, form, On(partition.Target, form));

    // Each group of rows is folded from every state on its own; then what each group begins with is carried across the groups, from the first
    // state on; then each group goes over its rows again, with what it begins with, and makes the results.
    static Role PassAt(int place) => place switch { 0 => Role.Folding, 1 => Role.Carrying, _ => Role.Finishing };

    static Role BodyAt(int place) => place switch { 1 => Role.Start, 3 => Role.Body, _ => Role.Fold };

    [Rule]
    static Facts<FoldPass> Passes(Table<Partition> partitions) =>
        from partition in partitions.Rows
        where partition.Target == Target.WebGpu
        from slot in partition.Slots.Part(0, 4).Rows
        select new FoldPass(partition, slot.Number, PassAt(slot.Number), BodyAt(slot.Number));
}

[Stage(Reads = [typeof(Partition), typeof(Slot)], Rules = [typeof(KernelMaking)])]
public static class MakingKernels;
