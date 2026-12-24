using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What is around that which kernels compute. A frame is a text in a back end's language with places in it: CpuFrames.cs and the like have
// them. A kernel is a frame and what fills its places. Rules put both together, and what the bodies do between them.

/// <summary>What fills places: something that a kernel has, or that it has several of. What A to D are for each is in <see cref="Roles"/>.</summary>
public enum Role
{
    None,

    // Whole kernels and functions.

    Apply, Parts, Push, Stream, Along, Climb, Ascend, Rise, Function,

    /// <summary>Ends what a division has.</summary>
    Ending,

    // What kernels have.

    /// <summary>What is done for a row, the same for several rows at once, and what is done before all.</summary>
    Body, Vectors, Start,

    /// <summary>What is done for what the children of a row have.</summary>
    Fold,

    /// <summary>One of several tables that a kernel goes over.</summary>
    Part,

    /// <summary>A fact that spreads, and a list of rows that wait for one.</summary>
    Fact, Use,

    /// <summary>A result, a column that is written, and what a body gives to its kernel.</summary>
    Result, Write, Given,

    /// <summary>Something that is known of a row and carried to others.</summary>
    State,

    Parameter,

    // What rules find.

    /// <summary>A column that has a name in a kernel.</summary>
    Name,
}

/// <summary>What is so of a filler. Frames have parts that are only there if one of these holds.</summary>
[Flags]
public enum Traits
{
    None = 0,

    /// <summary>It is the first of its role.</summary>
    First = 1,

    /// <summary>Its kind is bool.</summary>
    Truth = 2,

    /// <summary>A body may leave a row from within a loop.</summary>
    Stops = 4,

    /// <summary>The body has arrays or sums, which are made before the first row.</summary>
    Prepares = 8,

    Counts = 16,

    /// <summary>Something waits for a fact.</summary>
    Awaited = 32,

    /// <summary>Rows wait for the row with their own number, and not for a list of them.</summary>
    Own = 64,

    /// <summary>What waits is only marked, and has no body.</summary>
    Marks = 128,

    /// <summary>What is marked is the row itself, and not a member of a list.</summary>
    Itself = 256,

    /// <summary>It writes bytes.</summary>
    Writes = 512,

    /// <summary>Its rows are put one after another.</summary>
    Stacked = 1024,

    /// <summary>A function gives several values.</summary>
    Several = 2048,
}

/// <summary>What a place is filled with.</summary>
public enum Filling
{
    Nothing,

    /// <summary>What a body does, and what it has before the first row and after the last.</summary>
    Lines, Before, After,

    /// <summary>A number, and the number of the kernel.</summary>
    Number, Kernel,

    /// <summary>The name of a column, how many rows there are, how a column is stored, and the type of the filler's kind.</summary>
    Column, Rows, Stored, Kind,

    /// <summary>One of the filler's texts.</summary>
    Text,

    /// <summary>A line that gives a column its name.</summary>
    Declare,
}

/// <summary>One frame.</summary>
[Table] public readonly partial record struct Frame(Range<Spot> Spots);

/// <summary>A place in a frame, and the text before it. All of a frame's are in their order.</summary>
/// <param name="Depth">For lines: in how many blocks they are.</param>
/// <param name="Outer">If this is there for each of several: their role.</param>
/// <param name="Inner">If it is there for each of several for each of those: their role.</param>
/// <param name="IsOfKernel">Whether the inner ones are the kernel's, and not the outer one's.</param>
/// <param name="Section">What all that repeats together has in common, in the order of the frame.</param>
/// <param name="Step">The same within the outer repetition.</param>
/// <param name="Level">Whose value fills it: the kernel's own, the outer one's or the inner one's.</param>
/// <param name="Field">Which of its values.</param>
/// <param name="Mask">Which traits of all three say whether it is there, and <paramref name="Value"/> which of these have to hold.</param>
/// <param name="Only">One line for all that has no others.</param>
[Table] public readonly partial record struct Spot(
    Range<byte> Text, Filling Filling, int Depth, Role Outer, Role Inner, bool IsOfKernel, int Section, int Step, int Level, int Field, long Mask, long Value, Range<Instruction> Only);

/// <summary>What fills places.</summary>
/// <param name="Place">Which of those with this role it is.</param>
/// <param name="Columns">A bit for each of A to D that is a column which gets a name.</param>
/// <param name="Texts">What values are called, or anything else that is a text already.</param>
/// <param name="Lines">For a body: what it does.</param>
/// <param name="Whole">For what a kernel has: the filler that is the kernel itself.</param>
[Table] public readonly partial record struct Filler(
    Ref<Divided> In, Role Role, int Place, Traits Traits, int A, int B, int C, int D, int Columns, Primitive Kind, Range<Operand> Texts, Range<Instruction> Lines, Range<Filler> Inner, Ref<Filler>? Whole);

/// <param name="IsIndex">Whether numbers may find their place in this column of starts without a hash.</param>
[Table] public readonly partial record struct StoredColumn(Primitive Kind, bool IsIndex);

/// <summary>A pipeline divided for one back end.</summary>
/// <param name="Functions">All row functions of its kernels. Those that one calls come before it.</param>
/// <param name="Fields">The numbers of a filler's fields.</param>
[Table] public readonly partial record struct Divided(Target Target, Range<StoredColumn> Columns, Range<Filler> Functions, Range<NumberOf> Fields);

/// <summary>A kernel, or on the CPU a function. They are in the order in which they are written.</summary>
[Table] public readonly partial record struct Kernel(Ref<Divided> In, int Number, Ref<Frame> Frame, Ref<Filler> Whole);

/// <summary>That a function is called by a body, or by another function.</summary>
[Fact(Combine.Any)] public readonly partial record struct CallsOf(Ref<Filler> By, Ref<Filler> Function);

/// <summary>That a kernel needs a function.</summary>
[Fact(Combine.Any)] public readonly partial record struct Needs(Ref<Filler> Kernel, Ref<Filler> Function);

[Fact(Combine.Any)] public readonly partial record struct IsCalled(Ref<Filler> Function);

/// <summary>That a column has a name in a kernel or in a function.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasName(Ref<Filler> In, int Column);

/// <summary>One of several that a frame may repeat something for.</summary>
/// <param name="Value">The number of the column, for names.</param>
[Fact(Combine.Any)] public readonly partial record struct Repeated(Ref<Filler> Of, Role Role, int Place, Ref<Filler>? Filler);

/// <summary>A place of a kernel with what fills it. Their order is that of the text.</summary>
/// <param name="Item">Which of the outer ones, and <paramref name="Other"/> which of the inner ones.</param>
/// <param name="Of">Whose value it is.</param>
[Fact(Combine.Any)] public readonly partial record struct Filled(Ref<Kernel> Kernel, int Section, int Item, int Step, int Other, Ref<Spot> Spot, Ref<Filler>? Of, int Value);

[Stage(
    Reads = [typeof(Frame), typeof(Spot), typeof(Filler), typeof(StoredColumn), typeof(Divided), typeof(NumberOf), typeof(Kernel), typeof(Instruction), typeof(Operand), typeof(byte)],
    Rules = [typeof(Calling)])]
public static class Framing
{
    // What bodies call, and which columns they name.

    static bool IsCall(Act act) => act is Act.Call or Act.WriteCall;

    [Rule]
    static Facts<CallsOf> Calls(Table<Filler> fillers) =>
        from one in fillers.Rows
        from line in one.Lines.Rows
        where IsCall(line.Do)
        from function in one.In.Functions.Part(line.A, 1).Rows
        select new CallsOf(one.Whole ?? one, function);

    [Rule] static Facts<IsCalled> Needed(Table<Needs> needs) => from need in needs select new IsCalled(need.Function);

    /// <summary>Whether A is a column that a line calls by its name. In a function B says otherwise.</summary>
    static bool NamesFirst(Ref<Instruction> line) =>
        line.Do is Act.HasBit or Act.HasKey or Act.RowOf or Act.Await or Act.TakeOne or Act.OverChain or Act.OverSet or Act.Store or Act.SetOne or Act.Mark or Act.ClaimOne or Act.Claim or Act.ClaimColumn or Act.Differs or Act.NextDiffers
            or Act.Lower or Act.Raise or Act.AddTo
            or Act.VectorLoad or Act.VectorStore
        || (line.Do == Act.Load && line.B != 2);

    static bool NamesSecond(Ref<Instruction> line) => line.Do is Act.OverChain or Act.HasKey or Act.RowOf || (line.Do == Act.WriteRange && line.From != Primitive.U8);

    [Rule]
    static Facts<HasName> Naming(Table<Filler> fillers) =>
        from one in fillers.Rows from line in one.Lines.Rows where NamesFirst(line) select new HasName(one.Whole ?? one, line.A);

    [Rule]
    static Facts<HasName> NamingSecond(Table<Filler> fillers) =>
        from one in fillers.Rows from line in one.Lines.Rows where NamesSecond(line) select new HasName(one.Whole ?? one, line.B);

    static int ValueOf(Ref<Filler>? of, int field, int place) => of is { } one ? field switch { 0 => one.A, 1 => one.B, 2 => one.C, 3 => one.D, _ => place } : place;

    // And those that the frame itself names.
    [Rule]
    static Facts<HasName> NamingInFrames(Table<Filler> fillers) =>
        from one in fillers.Rows
        where one.Columns != 0
        from field in one.In.Fields.Rows
        where ((one.Columns >> field.Value) & 1) != 0
        select new HasName(one.Whole ?? one, ValueOf(one, field.Value, 0));

    // What there are several of.

    [Rule] static Facts<Repeated> Inner(Table<Filler> fillers) => from one in fillers.Rows from inner in one.Inner.Rows select new Repeated(one, inner.Role, inner.Place, inner);

    [Rule] static Facts<Repeated> Names(Table<HasName> named) => from one in named select new Repeated(one.In, Role.Name, one.Column, null);

    // Frames.

    /// <summary>A function of the CPU is there once, if anything calls it.</summary>
    static bool IsWritten(Ref<Kernel> kernel) => kernel.Whole.Role != Role.Function || kernel.Whole.IsCalled;

    static long TraitsOf(Ref<Filler>? filler) => filler is { } one ? (long)(int)one.Traits : 0;

    static bool IsThere(Ref<Spot> spot, long traits) => (traits & spot.Mask) == spot.Value;

    [Rule]
    static Facts<Filled> Once(Table<Kernel> kernels) =>
        from kernel in kernels.Rows
        where IsWritten(kernel)
        from spot in kernel.Frame.Spots.Rows
        where spot.Outer == Role.None && IsThere(spot, TraitsOf(kernel.Whole))
        select new Filled(kernel, spot.Section, 0, 0, 0, spot, kernel.Whole, ValueOf(kernel.Whole, spot.Field, kernel.Number));

    [Rule]
    static Facts<Filled> Each(Table<Kernel> kernels, Table<Repeated> items) =>
        from kernel in kernels.Rows
        where IsWritten(kernel)
        from spot in kernel.Frame.Spots.Rows
        where spot.Outer != Role.None && spot.Inner == Role.None
        join item in items on new { Of = kernel.Whole, Role = spot.Outer } equals new { item.Of, item.Role }
        where IsThere(spot, TraitsOf(kernel.Whole) | TraitsOf(item.Filler) << 20)
        select new Filled(
            kernel, spot.Section, item.Place, spot.Step, 0, spot, spot.Level == 0 ? kernel.Whole : item.Filler, spot.Level == 0 ? ValueOf(kernel.Whole, spot.Field, kernel.Number) : ValueOf(item.Filler, spot.Field, item.Place));

    [Rule]
    static Facts<Filled> EachOfEach(Table<Kernel> kernels, Table<Repeated> items) =>
        from kernel in kernels.Rows
        where IsWritten(kernel)
        from spot in kernel.Frame.Spots.Rows
        where spot.Inner != Role.None
        join item in items on new { Of = kernel.Whole, Role = spot.Outer } equals new { item.Of, item.Role }
        from filler in item.Filler
        join inner in items on new { Of = spot.IsOfKernel ? kernel.Whole : filler, Role = spot.Inner } equals new { inner.Of, inner.Role }
        where IsThere(spot, TraitsOf(kernel.Whole) | TraitsOf(filler) << 20 | TraitsOf(inner.Filler) << 40)
        select new Filled(
            kernel, spot.Section, item.Place, spot.Step, inner.Place, spot, spot.Level == 0 ? kernel.Whole : spot.Level == 1 ? filler : inner.Filler,
            spot.Level == 0 ? ValueOf(kernel.Whole, spot.Field, kernel.Number) : spot.Level == 1 ? ValueOf(filler, spot.Field, item.Place) : ValueOf(inner.Filler, spot.Field, inner.Place));

    // Texts.

    /// <summary>What a body does where its lines belong, and otherwise one line that says nothing.</summary>
    static Range<Instruction> LinesOf(Ref<Filled> one) => one.Spot.Filling is Filling.Lines or Filling.Before or Filling.After && one.Of is { } body ? body.Lines : one.Spot.Only;

    [Rule]
    static Bytes Cpu(Table<Filled> all) =>
        (from one in all.Rows
         where one.Kernel.In.Target == Target.Cpu
         from line in LinesOf(one).Rows
         orderby one, line
         select new { one, line }).WriteBytes(row => CpuCode.Text(row.one, row.line));
}

[Repeat(BoundedBy = "how functions call each other")]
static class Calling
{
    [Rule] static Facts<Needs> Itself(Table<CallsOf> calls) => from call in calls where call.By.Role != Role.Function select new Needs(call.By, call.Function);

    [Rule] static Facts<Needs> Further(Table<Needs> needs, Table<CallsOf> calls) => from need in needs join call in calls on need.Function equals call.By select new Needs(need.Kernel, call.Function);
}

/// <summary>Writes all kernels of a program.</summary>
[Pipeline(
    Inputs = [typeof(Frame), typeof(Spot), typeof(Filler), typeof(StoredColumn), typeof(Divided), typeof(NumberOf), typeof(Kernel), typeof(Instruction), typeof(Operand), typeof(byte)],
    Stages = [typeof(Framing)], Outputs = [])]
public static partial class KernelWriting;
