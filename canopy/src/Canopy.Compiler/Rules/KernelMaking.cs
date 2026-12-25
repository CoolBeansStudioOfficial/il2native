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

static class KernelMaking
{
    const int Forms = (int)KernelForm.Update + 1;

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
    static (Role Pass, Role Body) PassOf(int place) => place switch
    {
        0 => (Role.Folding, Role.Fold),
        1 => (Role.Carrying, Role.Start),
        2 => (Role.Finishing, Role.Fold),
        _ => (Role.Finishing, Role.Body),
    };

    [Rule]
    static Facts<FoldPass> Passes(Table<Partition> partitions) =>
        from partition in partitions.Rows
        where partition.Target == Target.WebGpu
        from slot in partition.Slots.Part(0, 4).Rows
        select new FoldPass(partition, slot.Number, PassOf(slot.Number).Pass, PassOf(slot.Number).Body);
}

[Stage(Reads = [typeof(Partition)], Rules = [typeof(KernelMaking)])]
public static class MakingKernels;
