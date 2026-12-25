using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// An Expand makes the pairs of rows: which row each comes from, and which of those that it leads to. Where one kernel alone reads them, it finds
// both itself, where each row's begin, and nobody stores them: tables exist only where they are needed (CANOPY.md 8.4). Which kernels read them
// is known once all bodies are.

/// <summary>That a command has a body which comes from the pairs that the Expand at a place makes.</summary>
[Fact(Combine.Any)] public readonly partial record struct ReadsPairs(Ref<Partition> In, int Place, Time At, Label Body, CommandKind Do);

/// <summary>
/// That a command Expand is what makes the pairs at a place. Others are named there without one, as the rows that a repeat walks, and nothing
/// can find those.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct ExpandsAt(Ref<Partition> In, int Place);

/// <summary>A kernel that does, and a body. Two kernels may have the same one, one that counts and one that stores.</summary>
[Fact(Combine.Any)] public readonly partial record struct PairKernel(Ref<Partition> In, int Place, Time At);

[Fact(Combine.Any)] public readonly partial record struct PairBody(Ref<Partition> In, int Place, Label Body);

[Fact(Combine.Sum)] public readonly partial record struct PairKernels(Ref<Partition> In, int Place, long Number);

[Fact(Combine.Sum)] public readonly partial record struct PairBodies(Ref<Partition> In, int Place, long Number);

/// <summary>
/// That the pairs of an Expand are read by one kernel of CUDA that compacts, or by one body of WebGPU that counts and then puts what it makes
/// into places, so that they are found where each row's begin, and nobody stores them.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct SharedPairs(Ref<Partition> In, int Place);

/// <summary>1 where the pairs of an Expand are shared like that, and 0 where they are stored.</summary>
[Fact(Combine.Max)] public readonly partial record struct PairsForm(Ref<Partition> In, int Place, int Form);

/// <summary>Finds whether the pairs of each Expand are stored, and gives it its arguments.</summary>
[Stage(Reads = [typeof(Partition), typeof(Slot), typeof(Running), typeof(Doing), typeof(ReadsPairs), typeof(ExpandsAt), typeof(PairKernel), typeof(PairBody), typeof(PairKernels), typeof(PairBodies), typeof(SharedPairs), typeof(PairsForm)])]
public static class PairSharing
{
    static Handed ArgumentOfExpand(int place, Label rows, int form, int number) => number switch
    {
        0 => Hand.Column(new Label(Parameter.ApplyWrites, place, 1)),
        1 => Hand.Column(new Label(Parameter.ApplyWrites, place, 2)),
        2 => Hand.Count(rows),
        3 => Hand.NewCount(),
        4 or 5 => form == 1 ? Hand.Number(-1) : Hand.NewColumn(Stored.Narrow),
        _ => form == 1 ? Hand.NewColumn(Stored.Narrow) : Hand.Nothing(),
    };

    [Rule]
    static Facts<ReadsPairs> Readers(Table<Running> runs, Table<Doing> doings) =>
        from run in runs.Rows
        join doing in doings.Rows on new { run.In, run.Body } equals new { doing.In, doing.Body }
        where doing.Do == Task.Enter || doing.Do == Task.At
        select new ReadsPairs(run.In, Arrivals.PlaceOf(doing.Number), run.At, run.Body, run.Do);

    [Rule] static Facts<ExpandsAt> Expands(Table<Running> runs) => from run in runs.Rows where run.Form == KernelForm.Stage select new ExpandsAt(run.In, Routing.PlaceOf(run) + 1);

    [Rule] static Facts<PairKernel> Kernels(Table<ReadsPairs> all) => from one in all select new PairKernel(one.In, one.Place, one.At);

    [Rule] static Facts<PairBody> Bodies(Table<ReadsPairs> all) => from one in all select new PairBody(one.In, one.Place, one.Body);

    [Rule] static Facts<PairKernels> CountKernels(Table<PairKernel> all) => from one in all select new PairKernels(one.In, one.Place, 1);

    [Rule] static Facts<PairBodies> CountBodies(Table<PairBody> all) => from one in all select new PairBodies(one.In, one.Place, 1);

    [Rule]
    static Facts<SharedPairs> SharedOnCuda(Table<ReadsPairs> all, Table<PairKernels> counts, Table<ExpandsAt> expands) =>
        from one in all.Rows
        where one.Do == CommandKind.Compact && one.In.Target == Target.Cuda
        join count in counts.Rows on new { one.In, one.Place } equals new { count.In, count.Place }
        where count.Number == 1
        join expand in expands.Rows on new { one.In, one.Place } equals new { expand.In, expand.Place }
        select new SharedPairs(one.In, one.Place);

    [Rule]
    static Facts<SharedPairs> SharedOnWebGpu(Table<ReadsPairs> all, Table<PairBodies> counts, Table<ExpandsAt> expands) =>
        from one in all.Rows
        where one.Do == CommandKind.Emplace && one.In.Target == Target.WebGpu
        join count in counts.Rows on new { one.In, one.Place } equals new { count.In, count.Place }
        where count.Number == 1
        join expand in expands.Rows on new { one.In, one.Place } equals new { expand.In, expand.Place }
        select new SharedPairs(one.In, one.Place);

    [Rule] static Facts<PairsForm> FormsKept(Table<Running> runs) => from run in runs.Rows where run.Form == KernelForm.Stage select new PairsForm(run.In, Routing.PlaceOf(run) + 1, 0);

    [Rule] static Facts<PairsForm> FormsShared(Table<SharedPairs> all) => from one in all select new PairsForm(one.In, one.Place, 1);

    [Rule]
    static Facts<Argument> Expanded(Table<Running> runs, Table<PairsForm> forms) =>
        from run in runs.Rows
        where run.Form == KernelForm.Stage
        join form in forms.Rows on new { run.In, Place = Routing.PlaceOf(run) + 1 } equals new { form.In, form.Place }
        from slot in run.In.Slots.Part(0, 7).Rows
        let value = ArgumentOfExpand(Routing.PlaceOf(run), run.Rows, form.Form, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(run.In, Routing.After(run.At), Parameter.ExpandStart + slot.Number, 0, 0, 0, value, null);
}
