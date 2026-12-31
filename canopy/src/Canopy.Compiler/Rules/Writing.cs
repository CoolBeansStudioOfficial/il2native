using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Rules that write bytes. Their rows are put in an order first. On the CPU each block of rows then writes its own bytes, one row after another,
// and nothing that a row does not write. A graphics card stores for each piece of what a row writes how long it is and where it comes from,
// and one command puts all of them together.

/// <summary>A rule that writes bytes.</summary>
/// <param name="Place">The place of its first command after its rows are in order. The next one is that after it.</param>
[Fact(Combine.Any)] public readonly partial record struct WritingBytes(Ref<Partition> In, int Step, int Place, Ref<Node> Output, Ref<Owner> Rule);

/// <summary>That a card stores the pieces of a rule in several kernels, and one of them after the first.</summary>
[Fact(Combine.Any)] public readonly partial record struct MorePiecesOf(Ref<WritingBytes> Of, int Number);

[Stage(Reads = [typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(PiecesIn), typeof(Slot)])]
public static class ByteWriting
{
    internal const int ByRows = 3;

    /// <summary>
    /// How many pieces one kernel of a card stores. The time to translate a kernel grows faster than the kernel: of the text of all kernels of a program, 415 pieces a row, NVIDIA's driver took 36 s for one
    /// kernel with all of them and 22 s for one with two thirds of the text (RTX 4070 SUPER, 2026-12-29). Several are also translated at the same time. But each finds anew what it needs: with 16 pieces in
    /// each, AMD's driver took 279 s for these kernels, NVIDIA's for CUDA 15.6 and through Vulkan 13.7, and with 48 they took 161, 12.6 and 10.9.
    /// </summary>
    const int MostInCuda = 48;

    /// <summary>
    /// The same for WebGPU. NVIDIA's driver mixes up values of a kernel that makes many pieces in many steps: with 30 and with 48 pieces, names were written from the wrong place on an RTX 5070, while
    /// CUDA, other cards and one kernel for each 16 were right.
    /// </summary>
    internal const int MostInWebGpu = 16;

    static int PiecesInKernel(Target target) => target == Target.WebGpu ? MostInWebGpu : MostInCuda;

    /// <summary>The most kernels with pieces. The last of them has all that are left.</summary>
    internal const int MostKernels = 256;

    static int KernelsFor(int pieces, Target target) => Math.Min(target == Target.WebGpu ? (pieces + MostInWebGpu - 1) / MostInWebGpu : (pieces + MostInCuda - 1) / MostInCuda, MostKernels);

    /// <summary>The pieces that one of the kernels stores: from which on, and up to which.</summary>
    internal static (int From, int To) PiecesOf(int kernel, int pieces, Target target) =>
        (kernel * PiecesInKernel(target), kernel == KernelsFor(pieces, target) - 1 ? pieces : (kernel + 1) * PiecesInKernel(target));

    [Rule]
    static Facts<WritingBytes> Outputs(Table<DividedRule> rules) =>
        from one in rules.Rows
        where one.Rule.Kind == OwnerKind.Rule
        from output in one.Rule.Root.Second
        where output.Kind == NodeKind.WriteBytes
        select new WritingBytes(one.In, one.Step, Times.Of(output.Number, ByRows), output, one.Rule);

    static bool IsAlong(Ref<WritingBytes> one) => one.In.Target == Target.Cpu;

    static Label BodyOf(Ref<WritingBytes> one) => new(Parameter.ApplyKernel, one.Place, 0);

    static Time First(Ref<WritingBytes> one) => new(one.Step, one.Place, 0);

    static Time Second(Ref<WritingBytes> one) => new(one.Step, one.Place + MostKernels, 0);

    [Rule] static Facts<Command> Commands(Table<WritingBytes> all) => from one in all.Rows select new Command(one.In, First(one), IsAlong(one) ? CommandKind.Along : CommandKind.Apply, one.Rule);

    [Rule] static Facts<Command> Together(Table<WritingBytes> all) => from one in all.Rows where !IsAlong(one) select new Command(one.In, Second(one), CommandKind.WriteBytes, one.Rule);

    [Rule] static Facts<Doing> Binds(Table<WritingBytes> all) => from one in all.Rows select new Doing(one.In, BodyOf(one), 0, Task.Bind, one.Output, 0);

    [Rule] static Facts<Doing> Gives(Table<WritingBytes> all) => from one in all.Rows select new Doing(one.In, BodyOf(one), 1, Task.GiveBytes, one.Output, 0);

    [Rule]
    static Facts<MorePiecesOf> More(Table<WritingBytes> all, Table<PiecesIn> pieces) =>
        from one in all.Rows
        where !IsAlong(one)
        join piece in pieces.Rows on one.Output equals piece.Output
        from slot in one.In.Slots.Part(1, KernelsFor(piece.Number, one.In.Target) - 1).Rows
        select new MorePiecesOf(one, slot.Number);

    static Label BodyOf(Ref<MorePiecesOf> more) => new(Parameter.UpdateKernel, more.Of.Place + more.Number, 0);

    static Time TimeOf(Ref<MorePiecesOf> more) => new(more.Of.Step, more.Of.Place + more.Number, 0);

    [Rule] static Facts<Command> MoreCommands(Table<MorePiecesOf> all) => from more in all.Rows select new Command(more.Of.In, TimeOf(more), CommandKind.Update, more.Of.Rule);

    [Rule] static Facts<Doing> BindsMore(Table<MorePiecesOf> all) => from more in all.Rows select new Doing(more.Of.In, BodyOf(more), 0, Task.Bind, more.Of.Output, 0);

    [Rule] static Facts<Doing> GivesMore(Table<MorePiecesOf> all) => from more in all.Rows select new Doing(more.Of.In, BodyOf(more), 1, Task.GiveBytes, more.Of.Output, more.Number);

    static Handed OfUpdate(Ref<MorePiecesOf> more, int number) => number switch
    {
        0 => Hand.Kernel(KernelForm.MorePieces, BodyOf(more)),
        1 => Hand.Count(Labels.RowsOf(more.Of.Output)),
        2 => Hand.ColumnsRead(),
        _ => Hand.CountsRead(),
    };

    [Rule]
    static Facts<Argument> GivenMore(Table<MorePiecesOf> all) =>
        from more in all.Rows from slot in more.Of.In.Slots.Part(0, 4).Rows select new Argument(more.Of.In, TimeOf(more), Parameter.UpdateKernel + slot.Number, 0, 0, 0, OfUpdate(more, slot.Number), null);

    // It changes the columns that the first one made. So it comes after that one, and before whoever puts the pieces together.
    [Rule]
    static Facts<Argument> ChangedByMore(Table<MorePiecesOf> all) =>
        from more in all.Rows
        from slot in more.Of.In.Slots.Part(1, 4).Rows
        select new Argument(more.Of.In, TimeOf(more), Parameter.UpdateChanges, 0, 0, slot.Number, Hand.Column(new Label(Parameter.ApplyWrites, more.Of.Place, slot.Number)), null);

    static Handed OfAlong(Ref<WritingBytes> one, int number) => number switch
    {
        0 => Hand.Kernel(KernelForm.Bytes, BodyOf(one)),
        1 => Hand.Number(-1),
        2 => Hand.Count(Labels.RowsOf(one.Output)),
        3 => Hand.ColumnsRead(),
        4 => Hand.CountsRead(),
        5 => Hand.List(),
        6 => Hand.Number(0),
        _ => Hand.Nothing(),
    };

    static Handed OfApply(Ref<WritingBytes> one, int pieces, int number) => number switch
    {
        0 => Hand.Kernel(KernelForm.Pieces, BodyOf(one)),
        1 => Hand.Count(Labels.RowsOf(one.Output)),
        2 => Hand.Number(pieces),
        3 => Hand.ColumnsRead(),
        4 => Hand.CountsRead(),
        _ => Hand.Nothing(),
    };

    [Rule]
    static Facts<Argument> Given(Table<WritingBytes> all, Table<PiecesIn> pieces) =>
        from one in all.Rows
        join piece in pieces.Rows on one.Output equals piece.Output
        from slot in one.In.Slots.Part(0, 7).Rows
        let value = IsAlong(one) ? OfAlong(one, slot.Number) : OfApply(one, piece.Number, slot.Number)
        where value.Is != Giving.Nothing
        select new Argument(one.In, First(one), IsAlong(one) ? Parameter.AlongKernel + slot.Number : Parameter.ApplyKernel + slot.Number, 0, 0, 0, value, null);

    /// <summary>No state of it is found by a table.</summary>
    [Rule]
    static Facts<Argument> NoTable(Table<WritingBytes> all) =>
        from one in all.Rows
        where IsAlong(one)
        from slot in one.In.Slots.Part(0, 4).Rows
        select new Argument(one.In, First(one), Parameter.AlongClass + slot.Number, 0, 0, 0, Hand.Number(-1), null);

    /// <summary>The one result of a command that goes along rows: how many bytes, no columns, the bytes, and that not every row has a place.</summary>
    static Handed OfResult(int field) => field switch
    {
        0 => new Handed(Giving.Record, Labels.One(), Stored.Narrow, 0),
        1 => Hand.NewCount(),
        2 => Hand.List(),
        3 => Hand.NewColumn(Stored.Text),
        _ => Hand.Number(-1),
    };

    [Rule]
    static Facts<Argument> Result(Table<WritingBytes> all) =>
        from one in all.Rows where IsAlong(one) from slot in one.In.Slots.Part(0, 5).Rows select new Argument(one.In, First(one), Parameter.AlongResults, 0, slot.Number, 0, OfResult(slot.Number), null);

    // The length of each piece and three words.
    [Rule]
    static Facts<Argument> Pieces(Table<WritingBytes> all) =>
        from one in all.Rows where !IsAlong(one) from slot in one.In.Slots.Part(1, 4).Rows select new Argument(one.In, First(one), Parameter.ApplyWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    static Handed OfBytes(Ref<WritingBytes> one, int pieces, Ref<Declared>? input, int number) => number switch
    {
        0 => Hand.Count(Labels.RowsOf(one.Output)),
        1 => Hand.Number(pieces),
        6 => Hand.Column(input is { } table ? new Label(Parameter.TableColumn, table.Number, Labels.PartOf(0, 0)) : Labels.RowNumber()),
        7 => Hand.NewCount(),
        8 => Hand.NewColumn(Stored.Text),
        _ => Hand.Column(new Label(Parameter.ApplyWrites, one.Place, number - 1)),
    };

    [Rule]
    static Facts<Argument> Written(Table<WritingBytes> all, Table<PiecesIn> pieces) =>
        from one in all.Rows
        where !IsAlong(one)
        join piece in pieces.Rows on one.Output equals piece.Output
        from slot in one.In.Slots.Part(0, 9).Rows
        select new Argument(one.In, Second(one), Parameter.WriteBytesRows + slot.Number, 0, 0, 0, OfBytes(one, piece.Number, piece.Input, slot.Number), null);
}
