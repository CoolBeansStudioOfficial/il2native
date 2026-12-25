using Canopy.Compiler.Division;

namespace Canopy.Compiler.Rules;

// Which back end has which kernel. Rules say the form of a kernel for what it does; here is the form as which each target makes it.

/// <summary>The form as which the back end of a partition's target makes a kernel of a form.</summary>
[Fact(Combine.Only)] public readonly partial record struct MadeAs(Ref<Partition> In, KernelForm Form, KernelForm As);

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
}

[Stage(Reads = [typeof(Partition)], Rules = [typeof(KernelMaking)])]
public static class MakingKernels;
