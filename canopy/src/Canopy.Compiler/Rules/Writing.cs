using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Rules that write bytes. Their rows are put in an order first. On the CPU each block of rows then writes its own bytes, one row after another,
// and nothing that a row does not write. A graphics card stores for each piece of what a row writes how long it is and where it comes from,
// and one command puts all of them together.

/// <summary>A rule that writes bytes.</summary>
/// <param name="Place">The place of its first command after its rows are in order. The next one is that after it.</param>
[Fact(Combine.Any)] public readonly partial record struct WritingBytes(Ref<Partition> In, int Step, int Place, Ref<Node> Output, Ref<Owner> Rule);

[Stage(Reads = [typeof(Partition), typeof(DividedRule), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(PiecesIn), typeof(Slot)])]
public static class ByteWriting
{
    internal const int ByRows = 3;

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

    static Time Second(Ref<WritingBytes> one) => new(one.Step, one.Place + 1, 0);

    [Rule] static Facts<Command> Commands(Table<WritingBytes> all) => from one in all.Rows select new Command(one.In, First(one), IsAlong(one) ? CommandKind.Along : CommandKind.Apply, one.Rule);

    [Rule] static Facts<Command> Together(Table<WritingBytes> all) => from one in all.Rows where !IsAlong(one) select new Command(one.In, Second(one), CommandKind.WriteBytes, one.Rule);

    [Rule] static Facts<Doing> Binds(Table<WritingBytes> all) => from one in all.Rows select new Doing(one.In, BodyOf(one), 0, Task.Bind, one.Output, 0);

    [Rule] static Facts<Doing> Gives(Table<WritingBytes> all) => from one in all.Rows select new Doing(one.In, BodyOf(one), 1, Task.GiveBytes, one.Output, 0);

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
        from slot in one.In.Slots.Part(0, 2).Rows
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
