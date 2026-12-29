using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>That a body calls a function.</summary>
[Fact(Combine.Any)] public readonly partial record struct BodyCalls(Ref<Body> Body, Ref<Body> Function);

/// <summary>That a body reads a column, or a function that it calls does.</summary>
[Fact(Combine.Any)] public readonly partial record struct BodyReads(Ref<Body> Body, int Column);

/// <summary>The same for a row count that it looks at.</summary>
[Fact(Combine.Any)] public readonly partial record struct BodyCounts(Ref<Body> Body, int Rows);

/// <summary>Finds what has to be there for each body. Only what its lines do counts, because what nothing needs has none.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(Body), typeof(Block), typeof(Effect), typeof(Holds), typeof(Listing), typeof(HasTurns), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded), typeof(Quantity), typeof(Stands), typeof(FirstSaid),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(SaidSetting), typeof(Setting),
        typeof(Deed), typeof(Zone), typeof(Area), typeof(KernelLine)],
    Rules = [typeof(Reaching)])]
public static class ReadingBodies
{
    /// <summary>Whether a line is one of those that a body has for one row, and says what it does.</summary>
    static bool Says(Ref<KernelLine> line) => line.Piece == 0 && line.Area.Zone.Side != Side.Vectors;

    static int First(Ref<KernelLine> line) => line.Step is { } step ? step.Is.A : line.Effect is { } effect ? effect.X : -1;

    static int Second(Ref<KernelLine> line) => line.Step is { } step ? step.Is.B : line.Effect is { } effect ? effect.Y : -1;

    [Rule]
    static Facts<BodyCalls> Calls(Table<KernelLine> lines, Table<Body> bodies) =>
        from line in lines.Rows where Says(line) && line.Do is Act.Call or Act.WriteCall join body in bodies.Rows on First(line) equals body.Number select new BodyCalls(line.Area.Zone.Body, body);

    [Rule]
    static Facts<BodyReads> OfLines(Table<KernelLine> lines) =>
        from line in lines.Rows
        where Says(line) && line.Do is Act.Load or Act.HasBit or Act.Await or Act.TakeOne or Act.Gain or Act.OverChain or Act.OverSet or Act.HasKey or Act.HasAny or Act.FirstKey or Act.AfterKey or Act.RowOf
        select new BodyReads(line.Area.Zone.Body, First(line));

    [Rule]
    static Facts<BodyReads> OfSeconds(Table<KernelLine> lines) =>
        from line in lines.Rows where Says(line) && line.Do is Act.OverChain or Act.WriteRange or Act.HasKey or Act.HasAny or Act.FirstKey or Act.AfterKey or Act.RowOf or Act.MeetSide or Act.MeetKeep or Act.MeetLook select new BodyReads(line.Area.Zone.Body, Second(line));

    // What finds something in a growing set.
    [Rule]
    static Facts<BodyReads> OfSets(Table<KernelLine> lines) =>
        from line in lines.Rows
        where Says(line) && line.Do == Act.Has
        from step in line.Step
        from kept in step.Of.Kept
        from column in kept.Columns.Rows
        select new BodyReads(line.Area.Zone.Body, column.Column);

    [Rule] static Facts<BodyCounts> OfCounts(Table<KernelLine> lines) => from line in lines.Rows where Says(line) && line.Do == Act.RowCount select new BodyCounts(line.Area.Zone.Body, First(line));
}

[Repeat(BoundedBy = "how deep functions call each other")]
static class Reaching
{
    [Rule] static Facts<BodyReads> Reads(Table<BodyCalls> calls, Table<BodyReads> all) => from call in calls join one in all on call.Function equals one.Body select new BodyReads(call.Body, one.Column);

    [Rule] static Facts<BodyCounts> Counts(Table<BodyCalls> calls, Table<BodyCounts> all) => from call in calls join one in all on call.Function equals one.Body select new BodyCounts(call.Body, one.Rows);
}
