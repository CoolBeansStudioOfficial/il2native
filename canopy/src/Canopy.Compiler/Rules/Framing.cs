using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What is around that which kernels compute. A frame is a text in a back end's language with places in it: CpuFrames.cs and the like have
// them. A kernel is a frame and what fills its places. Rules put both together, and what the bodies do between them.

/// <summary>What fills places: a kernel, something that it has, or that it has several of. What each has is in <see cref="Roles"/>.</summary>
public enum Role
{
    None,

    // Whole kernels and functions.

    Apply, Parts, Stream, Along, Climb, Ascend, Rise, Function,

    /// <summary>Those of graphics cards: how many rows each makes and the rows, at most one row from each, a table by the hash of a key, links for shortcuts.</summary>
    Sizes, Emplace, Compact, Chain, Links,

    /// <summary>What counts, what marks at first, and what lets it spread, in rounds or without them.</summary>
    Count, Begin, Push, Spread,

    /// <summary>The general form: what is carried to rows, and their results.</summary>
    Folding, Finishing,

    /// <summary>A repeat without rounds.</summary>
    Flow,

    /// <summary>
    /// Only on WebGPU: what counts or changes something for rows, what is carried to groups of rows, and the parts of rules, new rows, and what
    /// claims places for them or puts them into a larger table, for a repeat whose rounds have the same few kernels for all rules.
    /// </summary>
    Stage, Carrying, Advance, Adding, Claiming, Placing,

    /// <summary>The end of what a division has.</summary>
    Ending,

    // What kernels have.

    /// <summary>What is done for a row, the same for several rows at once, and what is done before all.</summary>
    Body, Vectors, Start,

    /// <summary>What is done for what the children of a row have, or to go on with what is carried.</summary>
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

    /// <summary>A growing set in which something is looked for, and a column that holds words of what is in a table.</summary>
    Set, Held,

    /// <summary>A column that is zero until a body stores something, and one whose values wait in registers.</summary>
    Cleared, Kept,

    /// <summary>One of the states that a row may be in, a total, a result whose rows one of them counts, and a column that may have less room than there are rows.</summary>
    Case, Total, Counted, Bounded,

    // Repeats without rounds.

    /// <summary>A column that others change while the kernel runs.</summary>
    Live,

    /// <summary>A fact that rows are added to, what finds these, and the words that tell facts apart or must be the same then.</summary>
    Grown, Index, Word, Other,

    /// <summary>The value of a fact that grows, if a better one takes its place.</summary>
    Better,

    /// <summary>Where rows come from, a part of a rule, a row met before the one that it is for, and which rows the next part is told.</summary>
    Source, Task, Found, Passed,

    /// <summary>All parts of rules, of which each task stands for one or some, and the table of each use of a fact.</summary>
    Step, Table,

    /// <summary>A row that a task has met, everything that a task has, a register, and a column that several parts have in common.</summary>
    Met, Array, Register, Renamed,

    /// <summary>A step to one of several parts, or to the table whose row is awaited, and a column that a part is told.</summary>
    Branch, Wait, Told,

    /// <summary>A function of the library that a back end has.</summary>
    Library,

    // What rules find.

    /// <summary>A column that has a name in a kernel, and one of which it is known how many values it has.</summary>
    Name, Size,

    /// <summary>
    /// What a kernel of the CPU asks the cache for before it works on some rows: where the rows of a lookup begin, and then where they are.
    /// </summary>
    Ahead,

    /// <summary>What a row of a kernel of the CPU does where its first lookup is in a table of keys: the rows of a place are the place itself.</summary>
    Direct,

    /// <summary>A column whose values wait in registers until a total says where they go.</summary>
    Delayed,

    /// <summary>A column that is read in the order of the lists of what waits for a fact.</summary>
    Listed,

    /// <summary>For a kernel of the CPU whose first lookup has keys of one word: some of its rows, of which it is counted how many find one.</summary>
    Sample,

    /// <summary>For a kernel of the CPU that keeps a list for each row: the place of the key by which the row finds it.</summary>
    Group,

    /// <summary>The first lookup of a body by itself, whose places are written down for a loop after it.</summary>
    Look,
}

/// <summary>
/// What is so of a filler. Frames have parts that are only there if one of these holds. Those of roles that never meet share their bits:
/// <see cref="Roles"/> says which a role can have.
/// </summary>
[Flags]
public enum Traits
{
    None = 0,

    /// <summary>It is the first of its role.</summary>
    First = 1,

    /// <summary>Its kind is bool, or one with 64 bits.</summary>
    Truth = 2, Wide = 4,

    /// <summary>For a kernel: a body may leave a row from within a loop, or has arrays or sums, which are made before the first row.</summary>
    Stops = 8, Prepares = 16,

    /// <summary>It counts something, or a fact must be awaited before its row is read.</summary>
    Counts = 32, Awaits = 64,

    /// <summary>For a kernel: threads work with what others change, so all that it does with the heap is atomic.</summary>
    Atomic = 1024,

    /// <summary>For a kernel of the CPU: it asks the cache for what rows ahead of it look up.</summary>
    Asks = 4096,

    /// <summary>For a kernel of the CPU: what a row looks up first has keys of one word or two, so that a loop of its own is there for each way in which those are found.</summary>
    Finds = 8192,

    /// <summary>For a kernel that finds rows so: its keys have two words.</summary>
    Pairs = 65536,

    /// <summary>For a kernel of the CPU: it keeps a list while a loop goes on, so that rows with the same list one after another keep it on.</summary>
    Keeps = 16384,

    /// <summary>For a kernel of the CPU: all matches of a row have its key, so that their total is kept until the row is done.</summary>
    Totals = 32768,

    /// <summary>For a kernel of the CPU: where no two rows share the key of the first lookup, a row makes one at most. So there may be room for those of many rows before their loop.</summary>
    Once = 131072,

    /// <summary>For the parts of rules on WebGPU: they are the first ones, some have others after them, and some give new facts.</summary>
    Gives = 2048,

    /// <summary>For a function: it writes bytes, or gives several values. Results may write bytes too, or have their rows one after another.</summary>
    Writes = 128, Several = 256, Stacked = 512,

    /// <summary>For a fact: something waits for it, it has a value, and the least is the best.</summary>
    Awaited = 8, Valued = 16, Least = 32,

    /// <summary>
    /// For what waits: it waits for the row with its own number and not for a list, it is only marked and has no body, and what is marked is the row itself. For the only result of a kernel of
    /// the CPU: its rows are what the kernel is given itself.
    /// </summary>
    Own = 8, Marks = 16, Itself = 32,

    /// <summary>For a state: it stands for many, which a loop goes through.</summary>
    Many = 8,

    /// <summary>For a fact that grows: how a row is found by what it says, whether that is two numbers, whether rows are in lists, and whether they are nested.</summary>
    Keyed = 16, Hashed = 32, Placed = 64, Paired = 128, Listed = 256, Nested = 512,

    /// <summary>For a repeat without rounds: some of its facts have values that improve.</summary>
    Improves = 128,

    /// <summary>For a source: it has a number of rows from the beginning.</summary>
    Stated = 8,

    /// <summary>For a part of a rule: it is a first one, goes through a list, has another after it, and is there for several. Then it may be told the list and what is next.</summary>
    Begins = 8, Lists = 16, Goes = 32, Shared = 64, Follows = 128, Leads = 256,

    /// <summary>For a step to a part: it begins a choice, goes to its other side, ends it, or is the part.</summary>
    Opens = 512, Turns = 1024, Closes = 2048, Alone = 4096,

    /// <summary>For a column that is told: its size is too.</summary>
    Checked = 8,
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

    /// <summary>How many values a column has, what points to it, where it begins, and where the state says where columns begin.</summary>
    Size, Pointer, Place, Slots,

    /// <summary>A line that gives a column its name, and one that finds where it is.</summary>
    Declare, Find,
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
/// <param name="Columns">A bit for each of A to F that is a column which gets a name, and 64 times that for those whose size has one.</param>
/// <param name="Texts">What values are called, or anything else that is a text already.</param>
/// <param name="Lines">For a body: what it does.</param>
/// <param name="Sizes">For a body: the columns whose size it needs besides those that its lines say.</param>
/// <param name="Whole">For what a kernel has: the filler that is the kernel itself.</param>
[Table] public readonly partial record struct Filler(
    Ref<Divided> In, Role Role, int Place, Traits Traits, int A, int B, int C, int D, int E, int F, int Columns, Primitive Kind, Range<Operand> Texts, Range<Instruction> Lines, Range<NumberOf> Sizes, Range<Filler> Inner, Ref<Filler>? Whole);

/// <param name="IsIndex">Whether numbers may find their place in this column of starts without a hash.</param>
[Table] public readonly partial record struct StoredColumn(Primitive Kind, bool IsIndex);

/// <summary>A pipeline divided for one back end.</summary>
/// <param name="Functions">All row functions of its kernels. Those that one calls come before it.</param>
/// <param name="Sets">All growing sets that its kernels look in. A is the number of each.</param>
/// <param name="Fields">The numbers of a filler's fields.</param>
/// <param name="Slots">For graphics cards: where the state says where columns begin.</param>
[Table] public readonly partial record struct Divided(Target Target, Range<StoredColumn> Columns, Range<Filler> Functions, Range<Filler> Sets, Range<NumberOf> Fields, int Slots);

/// <summary>A kernel, or on the CPU a function. They are in the order in which they are written.</summary>
[Table] public readonly partial record struct Kernel(Ref<Divided> In, int Number, Ref<Frame> Frame, Ref<Filler> Whole);

/// <summary>That a function is called by a body or by another function, or a set is looked in.</summary>
[Fact(Combine.Any)] public readonly partial record struct CallsOf(Ref<Filler> By, Ref<Filler> Function);

/// <summary>That a kernel needs a function or a set, itself or through what it calls.</summary>
[Fact(Combine.Any)] public readonly partial record struct Needs(Ref<Filler> Kernel, Ref<Filler> Function);

[Fact(Combine.Any)] public readonly partial record struct IsCalled(Ref<Filler> Function);

/// <summary>That something calls a column by its name, or its size.</summary>
[Fact(Combine.Any)] public readonly partial record struct Mentions(Ref<Filler> By, bool IsSize, int Column);

/// <summary>That a column has a name in a kernel or in a function, or its size.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasName(Ref<Filler> In, bool IsSize, int Column);

/// <summary>That the body of a kernel has arrays or sums.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsPrepared(Ref<Filler> Kernel);

/// <summary>The first line of a body of the CPU that does not compute a value from a row.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstDoing(Ref<Filler> Body, Ref<Instruction> Line);

/// <summary>The last line of the first lookup of a body, if all that comes before it may be done for rows ahead.</summary>
[Fact(Combine.Min)] public readonly partial record struct AheadEnd(Ref<Filler> Body, Ref<Instruction> Line);

/// <summary>How many words a key of the first lookup of a body has besides the first.</summary>
[Fact(Combine.Sum)] public readonly partial record struct MoreWords(Ref<Filler> Body, long Number);

/// <summary>The loop of a body over the rows that its first lookup finds.</summary>
[Fact(Combine.Min)] public readonly partial record struct FoundLoop(Ref<Filler> Body, Ref<Instruction> Line);

/// <summary>The column of the rows that the first lookup of a body looks in.</summary>
[Fact(Combine.Min)] public readonly partial record struct AheadMembers(Ref<Filler> Body, int Column);

/// <summary>That a kernel asks ahead.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAsking(Ref<Filler> Kernel);

/// <summary>The first lookup of a body that keeps a list for each row, if only the row says its key, and the end of that line.</summary>
[Fact(Combine.Min)] public readonly partial record struct KeptLookup(Ref<Filler> Body, Ref<Instruction> Line);

[Fact(Combine.Min)] public readonly partial record struct KeptEnd(Ref<Filler> Body, Ref<Instruction> Line);

[Fact(Combine.Any)] public readonly partial record struct IsKeeping(Ref<Filler> Kernel);

/// <summary>For whoever writes frames: a kernel whose first lookup has keys of one word.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsFinding(Ref<Filler> Kernel);

/// <summary>That a kernel makes rows deeper than in the loop over what its first lookup finds, so several for one that is found.</summary>
[Fact(Combine.Any)] public readonly partial record struct MakesSeveral(Ref<Filler> Kernel);

[Fact(Combine.Any)] public readonly partial record struct FindsPairs(Ref<Filler> Kernel);

/// <summary>How many columns have names.</summary>
[Fact(Combine.Sum)] public readonly partial record struct NameCount(Ref<Filler> In, int Count);

/// <summary>One of several that a frame may repeat something for.</summary>
/// <param name="Value">The number of the column, for names.</param>
/// <param name="Traits">What is so of it. It has A to D itself, because rules may have found them.</param>
[Fact(Combine.Any)] public readonly partial record struct Repeated(Ref<Filler> Of, Role Role, int Place, Ref<Filler>? Filler, int Traits, int A, int B, int C, int D);

/// <summary>A place of a kernel with what fills it. Their order is that of the text.</summary>
/// <param name="Item">Which of the outer ones, and <paramref name="Other"/> which of the inner ones.</param>
/// <param name="Of">Whose value it is.</param>
[Fact(Combine.Any)] public readonly partial record struct Filled(Ref<Kernel> Kernel, int Section, int Item, int Step, int Other, Ref<Spot> Spot, Ref<Filler>? Of, int Value);

/// <param name="Filler">Its text, and the same for kernels in which threads work with what others change.</param>
/// <param name="Needs">What it calls itself.</param>
[Table] public readonly partial record struct LibraryText(LibraryPart Part, Ref<Filler> Filler, Range<LibraryNeed> Needs);

[Table] public readonly partial record struct LibraryNeed(Ref<LibraryText> Of);

/// <summary>That a kernel or a function calls something of the library.</summary>
[Fact(Combine.Any)] public readonly partial record struct LibraryCall(Ref<Filler> By, LibraryPart Part);

/// <summary>That a kernel needs something of the library, itself or through what it calls.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsText(Ref<Filler> Kernel, Ref<LibraryText> Text);

[Stage(
    Reads = [typeof(Frame), typeof(Spot), typeof(Filler), typeof(StoredColumn), typeof(Divided), typeof(NumberOf), typeof(Kernel), typeof(Instruction), typeof(Operand), typeof(LibraryText), typeof(LibraryNeed), typeof(byte),
        typeof(LiveIn), typeof(StoodForBy), typeof(StandsForOthers), typeof(IsToldList), typeof(ToldColumn), typeof(ToldAs), typeof(IsToldSize), typeof(ToldName), typeof(CalledInstead), typeof(ChoiceOf)],
    Rules = [typeof(Calling), typeof(Needing)])]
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

    [Rule]
    static Facts<CallsOf> Looks(Table<Filler> fillers) =>
        from one in fillers.Rows from line in one.Lines.Rows where line.Do == Act.Has from set in one.In.Sets.Rows where set.A == line.A select new CallsOf(one.Whole ?? one, set);

    [Rule] static Facts<IsCalled> Needed(Table<Needs> needs) => from need in needs select new IsCalled(need.Function);

    /// <summary>Whether A is a column that a line calls by its name. In a function of the CPU B says otherwise.</summary>
    static bool NamesFirst(Ref<Instruction> line, Target target) =>
        line.Do is Act.HasBit or Act.HasKey or Act.HasAny or Act.FirstKey or Act.AfterKey or Act.RowOf or Act.Await or Act.TakeOne or Act.Gain or Act.OverChain or Act.OverSet or Act.Store or Act.SetOne or Act.Mark or Act.ClaimOne or Act.Claim or Act.ClaimColumn or Act.Differs or Act.NextDiffers
            or Act.Lower or Act.Raise or Act.AddTo or Act.Unite or Act.VectorLoad or Act.VectorStore
        || (line.Do == Act.Load && (line.B != 2 || target != Target.Cpu));

    static bool NamesSecond(Ref<Instruction> line) => line.Do is Act.OverChain or Act.HasKey or Act.HasAny or Act.FirstKey or Act.AfterKey or Act.RowOf or Act.MeetSide or Act.MeetKeep or Act.MeetLook || (line.Do == Act.WriteRange && line.From != Primitive.U8);

    /// <summary>Whether a line asks how large that column is.</summary>
    static bool NamesSize(Ref<Instruction> line, Target target) => target != Target.Cpu && (line.Do is Act.HasBit or Act.OverChain || (line.Do == Act.Load && line.B != 0));

    /// <summary>What a body's columns have their names in: its kernel, or on WebGPU itself.</summary>
    static Ref<Filler> ScopeOf(Ref<Filler> body) => body.In.Target == Target.WebGpu ? body : body.Whole ?? body;

    // Names that stand for several columns are no columns.
    [Rule]
    static Facts<Mentions> Naming(Table<Filler> fillers) =>
        from one in fillers.Rows from line in one.Lines.Rows where NamesFirst(line, one.In.Target) && line.A < one.In.Columns.Count select new Mentions(ScopeOf(one), false, line.A);

    [Rule]
    static Facts<Mentions> NamingSecond(Table<Filler> fillers) =>
        from one in fillers.Rows from line in one.Lines.Rows where NamesSecond(line) select new Mentions(ScopeOf(one), false, line.B);

    [Rule]
    static Facts<Mentions> Sizing(Table<Filler> fillers) =>
        from one in fillers.Rows from line in one.Lines.Rows where NamesSize(line, one.In.Target) && line.A < one.In.Columns.Count select new Mentions(ScopeOf(one), true, line.A);

    [Rule] static Facts<Mentions> SizingElsewhere(Table<Filler> fillers) => from one in fillers.Rows from size in one.Sizes.Rows select new Mentions(ScopeOf(one), true, size.Value);

    static int ValueOf(Ref<Filler>? of, int field, int place) => of is { } one ? field switch { 0 => one.A, 1 => one.B, 2 => one.C, 3 => one.D, 4 => one.E, 5 => one.F, _ => place } : place;

    // And those that the frame itself names.
    [Rule]
    static Facts<Mentions> NamingInFrames(Table<Filler> fillers) =>
        from one in fillers.Rows
        where one.Columns != 0
        from field in one.In.Fields.Rows
        where ((one.Columns >> field.Value) & 1) != 0
        select new Mentions(one.Whole ?? one, false, ValueOf(one, field.Value, 0));

    [Rule]
    static Facts<Mentions> SizingInFrames(Table<Filler> fillers) =>
        from one in fillers.Rows
        where one.Columns != 0
        from field in one.In.Fields.Rows
        where ((one.Columns >> (field.Value + 6)) & 1) != 0
        select new Mentions(one.Whole ?? one, true, ValueOf(one, field.Value, 0));

    [Rule] static Facts<HasName> Names(Table<Mentions> all) => from one in all select new HasName(one.By, one.IsSize, one.Column);

    // On CUDA a kernel finds all columns once, those of its functions too.
    [Rule]
    static Facts<HasName> NamesOfCalled(Table<Needs> needs, Table<Mentions> all) =>
        from need in needs where need.Kernel.In.Target == Target.Cuda join one in all on need.Function equals one.By select new HasName(need.Kernel, one.IsSize, one.Column);

    static bool IsGeneral(Role kernel) => kernel is Role.Folding or Role.Carrying or Role.Finishing;

    // The general form on WebGPU calls the columns of all its bodies by names.
    [Rule]
    static Facts<HasName> NamesOfAll(Table<Mentions> all) =>
        from one in all from whole in one.By.Whole where whole.In.Target == Target.WebGpu && IsGeneral(whole.Role) select new HasName(whole, one.IsSize, one.Column);

    [Rule] static Facts<NameCount> Counting(Table<HasName> names) => from one in names where !one.IsSize select new NameCount(one.In, 1);

    // What there are several of.

    // Parts of rules, and tables whose rows are awaited, are chosen from.
    [Rule]
    static Facts<Repeated> Inner(Table<Filler> fillers) =>
        from one in fillers.Rows
        from inner in one.Inner.Rows
        where inner.Role is not (Role.Step or Role.Table)
        select new Repeated(one, inner.Role, inner.Place, inner, AllTraits(inner), inner.A, inner.B, inner.C, inner.D);

    static int If(bool holds, Traits trait) => holds ? (int)trait : 0;

    // What follows from the numbers of a filler, of which -1 is none. So no back end says it.
    static int Found(Ref<Filler> one) => one.Role switch
    {
        Role.Use => If(one.A < 0, Traits.Own) | If(one.B < 0, Traits.Itself) | If(one.C >= 0, Traits.Marks),
        Role.Fact => If(one.B >= 0, Traits.Valued),
        _ => 0,
    };

    static int AllTraits(Ref<Filler> one) => (int)one.Traits | Found(one);

    // A kernel of the CPU has its arrays and sums before the first row, and so it matters whether its body has any.
    [Rule]
    static Facts<IsPrepared> Preparing(Table<Filler> fillers) =>
        from one in fillers.Rows
        where one.Role == Role.Body && one.In.Target == Target.Cpu
        from line in one.Lines.Rows
        where line.Do is Act.NewArray or Act.MeetNew or Act.AddTo or Act.PutTogether
        from kernel in one.Whole
        select new IsPrepared(kernel);

    // The first lookup of a row whose key depends only on the row is asked for some rows ahead. So the processor waits for memory for many
    // rows at once instead of one after another (Chen, Ailamaki, Gibbons and Mowry, ICDE 2004). A lookup that a test comes before is asked
    // for the rows that pass the test.
    static bool IsOfRow(Ref<Instruction> line) =>
        line.Depth == 0 && line.Do is Act.Copy or Act.Load or Act.RowCount or Act.Choose or Act.Unary or Act.Binary or Act.Convert or Act.Word or Act.HasBit or Act.SkipUnless;

    static bool Asks(Ref<Filler> kernel) => kernel.Role is Role.Stream or Role.Apply;

    [Rule]
    static Facts<FirstDoing> DoingFirst(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.Role == Role.Body && body.In.Target == Target.Cpu
        from kernel in body.Whole
        where Asks(kernel)
        from line in body.Lines.Rows
        where !IsOfRow(line)
        select new FirstDoing(body, line);

    [Rule]
    static Facts<AheadEnd> EndOfAsked(Table<Filler> fillers) =>
        from body in fillers.Rows
        from first in body.FirstDoing
        where first.Do == Act.Place && first.Depth == 0
        from line in body.Lines.Rows
        where line.Do == Act.EndOfCall && body.Lines.IndexOf(line) > body.Lines.IndexOf(first)
        select new AheadEnd(body, line);

    [Rule]
    static Facts<AheadMembers> MembersOfAsked(Table<Filler> fillers) =>
        from body in fillers.Rows
        from first in body.FirstDoing
        where first.Do == Act.Place
        from line in body.Lines.Rows
        where line.Do is Act.HasKey or Act.HasAny or Act.RowOf && line.A == first.A
        select new AheadMembers(body, line.B);

    [Rule]
    static Facts<IsAsking> Asking(Table<Filler> fillers) =>
        from body in fillers.Rows where body.AheadEnd is not null from kernel in body.Whole select new IsAsking(kernel);

    [Rule]
    static Facts<Repeated> AsksStarts(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null
        from first in body.FirstDoing
        from members in body.AheadMembers
        from kernel in body.Whole
        select new Repeated(kernel, Role.Ahead, 0, body, 0, first.A, members, 0, 0);

    [Rule]
    static Facts<MoreWords> Words(Table<Filler> fillers) =>
        from body in fillers.Rows
        from end in body.AheadEnd
        from line in body.Lines.Rows
        where line.Do == Act.NextWord && body.Lines.IndexOf(line) < body.Lines.IndexOf(end)
        select new MoreWords(body, 1L);

    [Rule]
    static Facts<FoundLoop> LoopOverFound(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null
        from first in body.FirstDoing
        from found in body.Lines.Rows
        where found.Do is Act.HasKey or Act.RowOf && found.A == first.A
        from line in body.Lines.Rows
        where line.Do == Act.OverRows && line.Operands.At(0) is { } row && found.Operands.At(0) is { } other && row.Text == other.Text
        select new FoundLoop(body, line);

    // Only a run knows how keys of one word or two are found: in a table if no two rows share one, by their hash, or by their own number. So the loop is written once, and
    // the runtime compiles it for each.
    [Rule]
    static Facts<Repeated> Directly(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null && body.MoreWords < 2
        from first in body.FirstDoing
        from members in body.AheadMembers
        from kernel in body.Whole
        where kernel.Role == Role.Stream
        select new Repeated(kernel, Role.Direct, 0, body, 0, first.A, members, 0, 0);

    // A list that stays is marked once for as many rows as have it one after another. So a run may ask which one each row has, and put those with the same one together.

    [Rule]
    static Facts<KeptLookup> KeptFirst(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.Role == Role.Body && body.In.Target == Target.Cpu
        from kernel in body.Whole
        where kernel.Role == Role.Stream
        from keep in body.Lines.Rows
        where keep.Do == Act.MeetKeep && keep.Depth == 0
        from line in body.Lines.Rows
        where line.Do == Act.Place && line.Depth == 0 && body.Lines.IndexOf(line) < body.Lines.IndexOf(keep)
        select new KeptLookup(body, line);

    [Rule]
    static Facts<KeptEnd> EndOfKept(Table<Filler> fillers) =>
        from body in fillers.Rows
        from first in body.KeptLookup
        from line in body.Lines.Rows
        where line.Do == Act.EndOfCall && body.Lines.IndexOf(line) > body.Lines.IndexOf(first)
        select new KeptEnd(body, line);

    [Rule]
    static Facts<Repeated> Grouping(Table<Filler> fillers) =>
        from body in fillers.Rows from first in body.KeptLookup from kernel in body.Whole select new Repeated(kernel, Role.Group, 0, body, 0, first.A, 0, 0, 0);

    [Rule] static Facts<IsKeeping> Keeping(Table<Filler> fillers) => from body in fillers.Rows where body.KeptLookup is not null from kernel in body.Whole select new IsKeeping(kernel);

    [Rule]
    static Facts<FindsPairs> FindingPairs(Table<Filler> fillers) =>
        from body in fillers.Rows where body.AheadEnd is not null && body.AheadMembers is not null && body.MoreWords == 1L from kernel in body.Whole where kernel.Role == Role.Stream select new FindsPairs(kernel);

    [Rule]
    static Facts<MakesSeveral> MakingSeveral(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null
        from line in body.Lines.Rows
        where line.Do == Act.Grow && line.Depth > (body.FoundLoop is { } loop ? loop.Depth + 1 : 0)
        from kernel in body.Whole
        select new MakesSeveral(kernel);

    [Rule]
    static Facts<Repeated> Looking(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null && body.MoreWords < 2
        from first in body.FirstDoing
        from members in body.AheadMembers
        from kernel in body.Whole
        where kernel.Role == Role.Stream
        select new Repeated(kernel, Role.Look, 0, body, 0, first.A, members, 0, 0);

    [Rule]
    static Facts<Repeated> Sampling(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null && body.MoreWords < 2
        from first in body.FirstDoing
        from members in body.AheadMembers
        from kernel in body.Whole
        where kernel.Role == Role.Stream
        select new Repeated(kernel, Role.Sample, 0, body, 0, first.A, members, 0, 0);

    [Rule]
    static Facts<IsFinding> Finding(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null && body.AheadMembers is not null && body.MoreWords < 2
        from kernel in body.Whole
        where kernel.Role == Role.Stream
        select new IsFinding(kernel);

    [Rule]
    static Facts<Repeated> AsksMembers(Table<Filler> fillers) =>
        from body in fillers.Rows
        where body.AheadEnd is not null
        from first in body.FirstDoing
        from members in body.AheadMembers
        from kernel in body.Whole
        select new Repeated(kernel, Role.Ahead, 1, body, 0, first.A, members, 0, 0);

    static int Told(Ref<Filler> part) => If(true, Traits.Shared) | If(part.IsToldList, Traits.Follows) | If(part.B >= 0, Traits.Leads);

    // A part that stands for others is told where it goes on.
    [Rule]
    static Facts<Repeated> Tasks(Table<StoodForBy> parts) =>
        from one in parts
        where one.By == one.Part
        from kernel in one.Part.Whole
        select new Repeated(kernel, Role.Task, one.Part.Place, one.Part, (int)one.Part.Traits | (one.Part.StandsForOthers ? Told(one.Part) : 0), one.Part.A, one.Part.B, one.Part.C, one.Part.D);

    [Rule]
    static Facts<Repeated> ToldColumns(Table<StoodForBy> parts, Table<ToldColumn> columns) =>
        from one in parts
        join column in columns.Rows on one.By equals column.Part
        from name in column.ToldAs
        let own = PartSharing.ColumnAt(one.Part, column.Line)
        select new Repeated(one.Part, Role.Told, name, null, If(column.IsToldSize, Traits.Checked), name, own, own, -1);

    [Rule] static Facts<Repeated> Renamed(Table<ToldName> names) => from one in names select new Repeated(one.Kernel, Role.Renamed, one.Name, null, 0, one.Name, one.Like, -1, -1);

    // One of many by its number. At each place some choices end, the inner ones first, one goes to its other side, and some begin, the outer ones first.

    static Role ChosenAs(Role role) => role == Role.Step ? Role.Branch : Role.Wait;

    [Rule]
    static Facts<Repeated> Begun(Table<ChoiceOf> choices) =>
        from one in choices where one.Count > 1
        select new Repeated(one.Kernel, ChosenAs(one.Role), 64 * one.From + 24 + one.Depth, null, (int)Traits.Opens, -1, one.From + one.Count / 2, -1, one.From + one.Count / 2);

    [Rule]
    static Facts<Repeated> Turned(Table<ChoiceOf> choices) =>
        from one in choices where one.Count > 1 select new Repeated(one.Kernel, ChosenAs(one.Role), 64 * (one.From + one.Count / 2) + 23, null, (int)Traits.Turns, -1, -1, -1, -1);

    [Rule]
    static Facts<Repeated> Ended(Table<ChoiceOf> choices) =>
        from one in choices where one.Count > 1 select new Repeated(one.Kernel, ChosenAs(one.Role), 64 * (one.From + one.Count) + 22 - one.Depth, null, (int)Traits.Closes, -1, -1, -1, -1);

    [Rule]
    static Facts<Repeated> Chosen(Table<ChoiceOf> choices, Table<Filler> fillers) =>
        from filler in fillers.Rows
        where filler.Role is Role.Step or Role.Table
        from kernel in filler.Whole
        join one in choices on new { Kernel = kernel, filler.Role, From = filler.Place, Count = 1 } equals new { one.Kernel, one.Role, one.From, one.Count }
        let leader = filler.StoodForBy ?? filler
        select new Repeated(
            one.Kernel, ChosenAs(one.Role), 64 * one.From + 63, filler, one.Role == Role.Table ? (int)filler.Traits : leader.StandsForOthers ? Told(leader) : (int)Traits.Alone, one.Role == Role.Table ? filler.A : leader.A, filler.B, filler.C, filler.D);

    [Rule] static Facts<Repeated> Named(Table<HasName> named) => from one in named select new Repeated(one.In, one.IsSize ? Role.Size : Role.Name, one.Column, null, 0, one.Column, -1, -1, -1);

    [Rule] static Facts<Repeated> Called(Table<Needs> needs) => from need in needs where need.Kernel.In.Target != Target.Cpu select new Repeated(need.Kernel, need.Function.Role, need.Function.Place, need.Function, (int)need.Function.Traits, need.Function.A, need.Function.B, need.Function.C, need.Function.D);

    // The library of WebGPU.

    [Rule]
    static Facts<LibraryCall> InLines(Table<Filler> fillers) =>
        from one in fillers.Rows where one.In.Target == Target.WebGpu from line in one.Lines.Rows let part = WgslUses.Main(line) where part != LibraryPart.None select new LibraryCall(one.Whole ?? one, part);

    [Rule]
    static Facts<LibraryCall> ForOperands(Table<Filler> fillers) =>
        from one in fillers.Rows where one.In.Target == Target.WebGpu from line in one.Lines.Rows let part = WgslUses.ForOperands(line) where part != LibraryPart.None select new LibraryCall(one.Whole ?? one, part);

    [Rule]
    static Facts<LibraryCall> AfterLines(Table<Filler> fillers) =>
        from one in fillers.Rows where one.In.Target == Target.WebGpu from line in one.Lines.Rows where WgslUses.IsRounded(line) select new LibraryCall(one.Whole ?? one, LibraryPart.F32FromF64);

    // The frame of a set finds a place by a hash, and totals with 64 bits are added up.
    [Rule]
    static Facts<LibraryCall> InFrames(Table<Filler> fillers) =>
        from one in fillers.Rows
        where one.In.Target == Target.WebGpu && (one.Role == Role.Set || (one.Role == Role.Total && Has(one.Traits, Traits.Wide)))
        select new LibraryCall(one.Whole ?? one, one.Role == Role.Set ? LibraryPart.HashWord : LibraryPart.Add64);

    static bool Has(Traits all, Traits one) => ((int)all & (int)one) != 0;

    [Rule] static Facts<Repeated> Library(Table<NeedsText> needs) => from need in needs select new Repeated(need.Kernel, Role.Library, need.Text.Filler.Place, need.Text.Filler, 0, -1, -1, -1, -1);

    // Frames.

    /// <summary>A function of the CPU is there once, if anything calls it.</summary>
    static bool IsWritten(Ref<Kernel> kernel) => kernel.Whole.Role != Role.Function || kernel.Whole.IsCalled;

    static int ValueIn(Repeated item, int field) => field switch { 0 => item.A, 1 => item.B, 2 => item.C, 3 => item.D, _ => ValueOf(item.Filler, field, item.Place) };

    static long TraitsOf(Ref<Filler>? filler) => filler is { } one ? (long)(AllTraits(one) | If(one.IsPrepared, Traits.Prepares) | If(one.IsAsking, Traits.Asks) | If(one.IsFinding, Traits.Finds) | If(one.IsFinding && !one.MakesSeveral, Traits.Once) | If(one.FindsPairs, Traits.Pairs) | If(one.IsKeeping, Traits.Keeps)) : 0;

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
        where IsThere(spot, TraitsOf(kernel.Whole) | (long)item.Traits << 20)
        select new Filled(
            kernel, spot.Section, item.Place, spot.Step, 0, spot, spot.Level == 0 ? kernel.Whole : item.Filler, spot.Level == 0 ? ValueOf(kernel.Whole, spot.Field, kernel.Number) : ValueIn(item, spot.Field));

    [Rule]
    static Facts<Filled> EachOfEach(Table<Kernel> kernels, Table<Repeated> items) =>
        from kernel in kernels.Rows
        where IsWritten(kernel)
        from spot in kernel.Frame.Spots.Rows
        where spot.Inner != Role.None
        join item in items on new { Of = kernel.Whole, Role = spot.Outer } equals new { item.Of, item.Role }
        from filler in item.Filler
        join inner in items on new { Of = spot.IsOfKernel ? kernel.Whole : filler, Role = spot.Inner } equals new { inner.Of, inner.Role }
        where IsThere(spot, TraitsOf(kernel.Whole) | (long)item.Traits << 20 | (long)inner.Traits << 40)
        select new Filled(
            kernel, spot.Section, item.Place, spot.Step, inner.Place, spot, spot.Level == 0 ? kernel.Whole : spot.Level == 1 ? filler : inner.Filler,
            spot.Level == 0 ? ValueOf(kernel.Whole, spot.Field, kernel.Number) : spot.Level == 1 ? ValueIn(item, spot.Field) : ValueIn(inner, spot.Field));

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

    [Rule]
    static Bytes Cuda(Table<Filled> all) =>
        (from one in all.Rows
         where one.Kernel.In.Target == Target.Cuda
         from line in LinesOf(one).Rows
         orderby one, line
         select new { one, line }).WriteBytes(row => CudaCode.Text(row.one, row.line));

    [Rule]
    static Bytes WebGpu(Table<Filled> all) =>
        (from one in all.Rows
         where one.Kernel.In.Target == Target.WebGpu
         from line in LinesOf(one).Rows
         orderby one, line
         select new { one, line }).WriteBytes(row => WgslCode.Text(row.one, row.line));
}

[Repeat(BoundedBy = "how functions call each other")]
static class Calling
{
    [Rule] static Facts<Needs> Itself(Table<CallsOf> calls) => from call in calls where call.By.Role != Role.Function select new Needs(call.By, call.Function);

    [Rule] static Facts<Needs> Further(Table<Needs> needs, Table<CallsOf> calls) => from need in needs join call in calls on need.Function equals call.By select new Needs(need.Kernel, call.Function);
}

[Repeat(BoundedBy = "how the library's functions call each other")]
static class Needing
{
    [Rule]
    static Facts<NeedsText> Itself(Table<LibraryCall> calls, Table<LibraryText> texts) =>
        from call in calls where call.By.Role is not (Role.Function or Role.Set) join text in texts.Rows on call.Part equals text.Part select new NeedsText(call.By, text);

    [Rule]
    static Facts<NeedsText> ByCalled(Table<Needs> needs, Table<LibraryCall> calls, Table<LibraryText> texts) =>
        from need in needs join call in calls on need.Function equals call.By join text in texts.Rows on call.Part equals text.Part select new NeedsText(need.Kernel, text);

    [Rule] static Facts<NeedsText> Further(Table<NeedsText> needs) => from need in needs from other in need.Text.Needs.Rows select new NeedsText(need.Kernel, other.Of);
}

/// <summary>Writes all kernels of a program.</summary>
[Pipeline(
    Inputs = [typeof(Frame), typeof(Spot), typeof(Filler), typeof(StoredColumn), typeof(Divided), typeof(NumberOf), typeof(Kernel), typeof(Instruction), typeof(Operand), typeof(LibraryText), typeof(LibraryNeed), typeof(Chosen), typeof(byte)],
    Stages = [typeof(PartSharing), typeof(Framing)], Outputs = [])]
public static partial class KernelWriting;
