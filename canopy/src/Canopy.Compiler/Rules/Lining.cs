using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// The lines of a body in their order. A zone that a quantity has is written wherever the quantity is needed first, so it can be there more
// than once: each time is an area. Lines are sorted within their areas. Where they are in all of the body follows from how many there are
// in the areas that begin before them.

/// <summary>A zone where it is written.</summary>
[Fact(Combine.Any, Nesting = 4000)] public readonly partial record struct Area(Ref<Area>? In, Ref<Zone> Zone);

/// <summary>The areas that one is in.</summary>
[Fact(Combine.Union)] public readonly partial record struct AreaIn(Ref<Area> Area, Ref<Area> Other);

/// <summary>What a line of an area is for. Those for the same effect are in this order.</summary>
public enum LineRank { Value, Effect, Choice, Result }

/// <summary>One line, or a piece of one. Their order in an area is that of their columns.</summary>
/// <param name="At">The number of the effect that it is for, or that first needs what it computes.</param>
/// <param name="Turn">When the quantity that it is for was first said.</param>
/// <param name="Piece">Which piece of the step's or the effect's line it is.</param>
/// <param name="Opens">The area that follows it.</param>
[Fact(Combine.Any)] public readonly partial record struct KernelLine(
    Ref<Area> Area, int At, LineRank Rank, long Turn, Ref<Quantity>? Of, int Number, int Piece, Act Do, Ref<Deed>? Step, Ref<Effect>? Effect, Ref<Area>? Opens);

/// <summary>That a step's value has the name of a line in an area, and in all that are in it. Without a step it is whether the quantity is known.</summary>
[Fact(Combine.Any)] public readonly partial record struct Called(Ref<Quantity> Of, Ref<Deed>? Step, Ref<Area> Area, Ref<KernelLine> Line);

/// <summary>The call or whatever else that a step is a part of the result of.</summary>
[Fact(Combine.Only)] public readonly partial record struct PartOfStep(Ref<Deed> Step, Ref<Deed> Whole);

/// <summary>That a line has a step's value as an operand.</summary>
[Fact(Combine.Any)] public readonly partial record struct Wants(Ref<KernelLine> Line, int Place, Ref<Deed> Step);

/// <summary>An operand of a line: the step it comes from, the line that it has its name from, if it has one, and how it is said.</summary>
[Fact(Combine.Any)] public readonly partial record struct LineOperand(Ref<KernelLine> Line, int Place, Ref<Deed>? Step, Ref<KernelLine>? Name, OperandForm By, Primitive Kind, long Number);

[Fact(Combine.Any)] public readonly partial record struct HasOperand(Ref<KernelLine> Line);

[Fact(Combine.Only)] public readonly partial record struct FirstKind(Ref<KernelLine> Line, Primitive Is);

/// <summary>What the text of a line needs to know besides its operands.</summary>
/// <param name="IsNamed">Whether it has the name of the line.</param>
/// <param name="Before">How the depth changes before it.</param>
/// <param name="After">How it changes after it.</param>
/// <param name="IsGiven">Whether it is no line: its operand is what the body gives.</param>
/// <param name="Calls">1 if it calls the function with the number A, 2 if A is the number of the function it is in.</param>
[Fact(Combine.Only)] public readonly partial record struct LineCode(Ref<KernelLine> Line, bool IsNamed, Primitive Kind, Primitive From, int A, int B, int Before, int After, bool IsGiven, int Calls);

[Fact(Combine.Only)] public readonly partial record struct LineNumber(Ref<KernelLine> Line, int Number);

[Fact(Combine.Min)] public readonly partial record struct FirstLine(Ref<Area> Area, Ref<KernelLine> Line);

/// <summary>How many lines an area has itself.</summary>
[Fact(Combine.Sum)] public readonly partial record struct OwnLines(Ref<Area> Area, int Count);

/// <summary>How many it has with those in it.</summary>
[Fact(Combine.Sum)] public readonly partial record struct AllLines(Ref<Area> Area, int Count);

/// <summary>How many lines are in areas that begin before a line, of all that there are.</summary>
[Fact(Combine.Only)] public readonly partial record struct InnerBefore(Ref<KernelLine> Line, long Count);

/// <summary>Where a line is among those of its area and of all that are in it.</summary>
[Fact(Combine.Only)] public readonly partial record struct PlaceInArea(Ref<KernelLine> Line, int Place);

/// <summary>Where an area begins among the lines of its body.</summary>
[Fact(Combine.Sum)] public readonly partial record struct AreaBegin(Ref<Area> Area, int Place);

/// <summary>Where an area begins in the one that it is directly in.</summary>
[Fact(Combine.Only)] public readonly partial record struct OpenedAt(Ref<Area> Area, int Place);

/// <summary>A line at its place in a body.</summary>
[Fact(Combine.Any)] public readonly partial record struct BodyLine(Ref<Body> Body, bool IsVectors, int Place, Ref<KernelLine> Line);

/// <summary>Puts what bodies do into lines.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(Body), typeof(Block), typeof(Effect), typeof(Holds), typeof(Listing), typeof(HasTurns), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded), typeof(Quantity), typeof(Stands), typeof(FirstSaid),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(SaidSetting), typeof(Setting),
        typeof(Deed), typeof(Takes), typeof(Given), typeof(Effort), typeof(Zone), typeof(ZoneOf), typeof(AllOf), typeof(FirstOf), typeof(SecondOf), typeof(Home), typeof(Outer), typeof(Above), typeof(IsWanted),
        typeof(Due), typeof(Site), typeof(IsCovered), typeof(IsSiteCovered), typeof(IsShared), typeof(Seen), typeof(SeenSite), typeof(IsRemembered), typeof(Memory), typeof(IsBranching), typeof(IsSingle), typeof(IsBeside)],
    Rules = [typeof(Nesting), typeof(AreasIn)])]
public static class Lining
{
    /// <summary>The number of the lines that say whether something is known, after those of all steps.</summary>
    const int Known = 1 << 24;

    static bool IsHashed(Act act) => act is Act.Bucket or Act.OverChain or Act.HashedKey;

    /// <summary>How many pieces a line has with a list of some length.</summary>
    static int PiecesOf(Act act, int listed) => IsHashed(act) ? 2 * listed + 3 : Lower.TakesList(act) ? listed + 2 : 1;

    static Act PieceOf(Target target, Act act, int listed, int piece) =>
        piece == 0 ? act
        : IsHashed(act) ? (piece <= listed ? Act.Hash : piece == listed + 1 ? Act.NoHash : piece <= 2 * listed + 1 ? Act.Hashed : act == Act.Bucket ? Act.EndOfBucket : act == Act.OverChain ? Act.EndOfChain : Act.EndOfLine)
        : piece > listed ? (act == Act.ReturnAll && target == Target.Cuda ? Act.EndOfLine : Act.EndOfCall)
        : act is Act.Has or Act.Place or Act.HasKey or Act.HasAny or Act.FirstKey or Act.AfterKey ? (piece == 1 && (act != Act.Has || target != Target.Cpu) ? Act.FirstWord : Act.NextWord)
        : act == Act.ReturnAll && target == Target.Cuda ? Act.ReturnField
        : piece == 1 && (act == Act.ReturnAll || target != Target.Cpu) ? Act.FirstOperand : Act.NextOperand;

    /// <summary>Which operand of the step or the effect is one of a piece, or -1.</summary>
    static int OperandOf(Act act, int listed, int piece, int place) =>
        !Lower.TakesList(act) ? place
        : place > 0 ? -1
        : IsHashed(act) ? (piece > listed + 1 && piece <= 2 * listed + 1 ? Lower.Listed + piece - listed - 2 : piece == 2 * listed + 2 && act == Act.Bucket ? 1 : -1)
        : piece > 0 && piece <= listed ? Lower.Listed + piece - 1 : -1;

    static int ListedBy(Ref<Quantity> q) => q.A is { } list ? list.Size : 0;

    static long TurnOf(Ref<Quantity> q) => q.FirstSaid ?? 0;

    static int ListedByEffect(Ref<Effect> effect) => effect.Listing ?? 0;

    /// <summary>Whether a step has a line where it is done.</summary>
    static bool HasLine(Ref<Due> due) => !due.IsCovered && due.Step.Is.Do is not (Act.Result or Act.Item) && (!Placing.HasOwnZones(due.Step.Of) || due.Zone.Of == due.Step.Of);

    /// <summary>What the line of a step does. The value of a choice whose sides have something to do is set there.</summary>
    static Act ActOf(Ref<Deed> step) => step.IsBeside ? Act.Copy : step.Of.Form == QuantityKind.Choose && step.Of.IsBranching ? Act.Declare : step.Is.Do;

    // Steps.

    [Rule]
    static Facts<KernelLine> OfSteps(Table<Due> dues, Table<Area> areas) =>
        from due in dues.Rows
        where HasLine(due) && !due.Step.IsShared
        join area in areas.Rows on due.Zone equals area.Zone
        from slot in due.Step.Of.Body.All.Slots.Part(0, PiecesOf(due.Step.Is.Do, ListedBy(due.Step.Of))).Rows
        select new KernelLine(area, due.At, LineRank.Value, TurnOf(due.Step.Of), due.Step.Of, due.Step.Number, slot.Number, PieceOf(due.Step.Of.Body.Target, ActOf(due.Step), ListedBy(due.Step.Of), slot.Number), due.Step, null, null);

    [Rule]
    static Facts<KernelLine> OfSharedSteps(Table<Due> dues, Table<Seen> seen, Table<Area> areas) =>
        from due in dues.Rows
        where HasLine(due) && due.Step.IsShared
        join first in seen on new { due.Step, due.Zone } equals new { first.Step, first.Zone }
        join area in areas.Rows on due.Zone equals area.Zone
        from slot in due.Step.Of.Body.All.Slots.Part(0, PiecesOf(due.Step.Is.Do, ListedBy(due.Step.Of))).Rows
        select new KernelLine(area, first.At, LineRank.Value, TurnOf(due.Step.Of), due.Step.Of, due.Step.Number, slot.Number, PieceOf(due.Step.Of.Body.Target, ActOf(due.Step), ListedBy(due.Step.Of), slot.Number), due.Step, null, null);

    static Act VectorFormOf(Act act) => act switch
    {
        Act.Load => Act.VectorLoad,
        Act.RowCount => Act.VectorRowCount,
        Act.Choose => Act.VectorChoose,
        Act.Unary => Act.VectorUnary,
        Act.Binary => Act.VectorBinary,
        Act.Convert => Act.VectorConvert,
        Act.Word => Act.VectorWord,
        Act.SkipUnless => Act.VectorKeep,
        Act.Grow => Act.VectorGrow,
        Act.GrowColumn or Act.EndOfGrow => act,
        Act.StoreMade => Act.VectorPut,
        Act.CountMade => Act.VectorMade,
        Act.PutTogether => Act.VectorTogether,
        _ => Act.VectorStore,
    };

    // Several rows at a time do everything, one after another.
    [Rule]
    static Facts<KernelLine> OfVectors(Table<Due> dues, Table<Area> areas) =>
        from due in dues.Rows
        where due.Step.Of.Body.MayBeVectors && !due.Step.Of.Body.IsSingle
        join area in areas.Rows on new { due.Zone.Body, Side = Side.Vectors } equals new { area.Zone.Body, area.Zone.Side }
        select new KernelLine(area, 0, LineRank.Value, TurnOf(due.Step.Of), due.Step.Of, due.Step.Number, 0, VectorFormOf(due.Step.Is.Do), due.Step, null, null);

    // Effects.

    [Rule]
    static Facts<KernelLine> OfEffects(Table<IsWanted> wanted, Table<Area> areas) =>
        from one in wanted
        from zone in one.Effect.Block.ZoneOf
        where one.Effect.Opens is null
        join area in areas.Rows on zone equals area.Zone
        from slot in one.Effect.Block.Body.All.Slots.Part(0, PiecesOf(one.Effect.Do, ListedByEffect(one.Effect))).Rows
        select new KernelLine(area, one.Effect.Number, LineRank.Effect, 0, null, 0, slot.Number, PieceOf(one.Effect.Block.Body.Target, one.Effect.Do, ListedByEffect(one.Effect), slot.Number), null, one.Effect, null);

    [Rule]
    static Facts<KernelLine> OfOpeningEffects(Table<IsWanted> wanted, Table<Area> areas) =>
        from one in wanted
        from block in one.Effect.Opens
        from zone in block.ZoneOf
        join area in areas.Rows on zone equals area.Zone
        from outer in area.In
        select new KernelLine(outer, one.Effect.Number, LineRank.Effect, 0, null, 0, 0, one.Effect.Do, null, one.Effect, area);

    [Rule]
    static Facts<KernelLine> OfEffectsOfVectors(Table<IsWanted> wanted, Table<Area> areas) =>
        from one in wanted
        where one.Effect.Block.Body.MayBeVectors && !one.Effect.Block.Body.IsSingle
        join area in areas.Rows on new { one.Effect.Block.Body, Side = Side.Vectors } equals new { area.Zone.Body, area.Zone.Side }
        select new KernelLine(area, one.Effect.Number, LineRank.Effect, 0, null, 0, 0, VectorFormOf(one.Effect.Do), null, one.Effect, null);

    // Quantities with zones of their own.

    [Rule]
    static Facts<KernelLine> OfSites(Table<Area> areas, Table<SeenSite> sites) =>
        from area in areas.Rows
        where area.Zone.Side == Side.All
        from q in area.Zone.Of
        from outer in area.In
        join site in sites on new { Of = q, outer.Zone } equals new { site.Of, site.Zone }
        select new KernelLine(outer, site.At, LineRank.Value, TurnOf(q), q, 0, 0, q.IsRemembered ? Act.UnlessBegin : Act.Enter, null, null, area);

    [Rule]
    static Facts<KernelLine> EndsOfSites(Table<Area> areas, Table<SeenSite> sites) =>
        from area in areas.Rows
        where area.Zone.Side == Side.All
        from q in area.Zone.Of
        where q.IsRemembered
        from outer in area.In
        join site in sites on new { Of = q, outer.Zone } equals new { site.Of, site.Zone }
        select new KernelLine(outer, site.At, LineRank.Value, TurnOf(q), q, 0, 1, Act.End, null, null, null);

    /// <summary>The lines around the sides of a choice.</summary>
    [Rule]
    static Facts<KernelLine> OfChoices(Table<Area> areas) =>
        from area in areas.Rows
        where area.Zone.Side is Side.First or Side.Second
        from q in area.Zone.Of
        from outer in area.In
        select new KernelLine(outer, 0, LineRank.Choice, TurnOf(q), q, area.Zone.Side == Side.First ? 0 : 1, 0, area.Zone.Side == Side.First ? Act.IfBegin : Act.ElseBegin, null, null, area);

    [Rule]
    static Facts<KernelLine> EndsOfChoices(Table<Area> areas) =>
        from area in areas.Rows where area.Zone.Side == Side.Second from q in area.Zone.Of from outer in area.In select new KernelLine(outer, 0, LineRank.Choice, TurnOf(q), q, 2, 0, Act.End, null, null, null);

    [Rule]
    static Facts<KernelLine> ResultsOfChoices(Table<Area> areas, Table<Due> dues) =>
        from area in areas.Rows
        where area.Zone.Side is Side.First or Side.Second
        from q in area.Zone.Of
        from all in q.AllOf
        join due in dues.Rows on all equals due.Zone
        where due.Step.Of == q
        select new KernelLine(area, 0, LineRank.Result, TurnOf(q), q, due.Step.Number, 0, Act.Set, due.Step, null, null);

    // What is remembered: a variable for each value, and one that says whether they are known.

    /// <summary>Whether a step is one of the values that a quantity gives, and not only on the way to them.</summary>
    static bool IsGiven(Ref<Deed> step) => step.Of.Form == QuantityKind.Contains ? step.Number == 4 : step.Of.Size == 1 || step.Number > 0;

    [Rule]
    static Facts<KernelLine> Memories(Table<Memory> all, Table<SeenSite> sites, Table<Area> areas, Table<Due> dues) =>
        from one in all
        join site in sites on new { one.Of, one.Zone } equals new { site.Of, site.Zone }
        join area in areas.Rows on one.Zone equals area.Zone
        from zone in one.Of.AllOf
        join due in dues.Rows on zone equals due.Zone
        where due.Step.Of == one.Of && IsGiven(due.Step)
        select new KernelLine(area, site.At, LineRank.Value, TurnOf(one.Of), one.Of, due.Step.Number, 0, Act.Vary, due.Step, null, null);

    [Rule]
    static Facts<KernelLine> KnownAtFirst(Table<Memory> all, Table<SeenSite> sites, Table<Area> areas) =>
        from one in all
        join site in sites on new { one.Of, one.Zone } equals new { site.Of, site.Zone }
        join area in areas.Rows on one.Zone equals area.Zone
        select new KernelLine(area, site.At, LineRank.Value, TurnOf(one.Of), one.Of, Known, 0, Act.Vary, null, null, null);

    [Rule]
    static Facts<KernelLine> Remembering(Table<Area> areas, Table<Due> dues) =>
        from area in areas.Rows
        where area.Zone.Side == Side.All
        from q in area.Zone.Of
        where q.IsRemembered
        join due in dues.Rows on area.Zone equals due.Zone
        where due.Step.Of == q && IsGiven(due.Step)
        select new KernelLine(area, 0, LineRank.Result, TurnOf(q), q, due.Step.Number, 0, Act.Set, due.Step, null, null);

    [Rule]
    static Facts<KernelLine> KnownNow(Table<Area> areas) =>
        from area in areas.Rows where area.Zone.Side == Side.All from q in area.Zone.Of where q.IsRemembered select new KernelLine(area, 0, LineRank.Result, TurnOf(q), q, Known, 0, Act.Set, null, null, null);

    // Names.

    [Rule]
    static Facts<Called> OfLines(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank == LineRank.Value && line.Piece == 0 && line.Do is not (Act.Enter or Act.UnlessBegin)
        from q in line.Of
        select new Called(q, line.Step, line.Area, line);

    // What a zone of a quantity gives is seen where that is needed, unless it is remembered.
    [Rule]
    static Facts<Called> OutsideZones(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank == LineRank.Value && line.Piece == 0
        from q in line.Of
        where line.Area.Zone.Side == Side.All && line.Area.Zone.Of == q && !q.IsRemembered
        from outer in line.Area.In
        select new Called(q, line.Step, outer, line);

    [Rule]
    static Facts<Called> OfResults(Table<Deed> steps, Table<KernelLine> lines) =>
        from step in steps.Rows
        where step.Is.Do == Act.Result
        join line in lines.Rows on new { Effect = step.Of.Pin, Piece = 0 } equals new { line.Effect, line.Piece }
        select new Called(step.Of, step, line.Area, line);

    // Operands.

    static bool IsSeenFrom(Ref<Area> area, Ref<Area> other) => area == other || area.AreaIn.Contains(other);

    [Rule] static Facts<PartOfStep> Parts(Table<Takes> operands) => from operand in operands where operand.Of.Is.Do == Act.Item select new PartOfStep(operand.Of, operand.Is);

    [Rule]
    static Facts<Wants> OfStepLines(Table<KernelLine> lines, Table<Takes> operands) =>
        from line in lines.Rows
        where line.Rank == LineRank.Value && line.Do is not (Act.Declare or Act.Vary)
        from step in line.Step
        from slot in step.Of.Body.All.Slots.Part(0, 4).Rows
        join operand in operands on new { Of = step, Place = OperandOf(step.Is.Do, ListedBy(step.Of), line.Piece, slot.Number) } equals new { operand.Of, operand.Place }
        select new Wants(line, slot.Number, operand.Is);

    [Rule]
    static Facts<Wants> OfEffectLines(Table<KernelLine> lines, Table<Given> given) =>
        from line in lines.Rows
        from effect in line.Effect
        from slot in effect.Block.Body.All.Slots.Part(0, 4).Rows
        join operand in given on new { Of = effect, Place = OperandOf(effect.Do, ListedByEffect(effect), line.Piece, slot.Number) } equals new { operand.Of, operand.Place }
        where line.Do != Act.VectorStore || slot.Number == 1
        select new Wants(line, PlaceOfGiven(line.Do, slot.Number), operand.Is);

    [Rule]
    static Facts<Wants> ConditionsOfChoices(Table<KernelLine> lines, Table<Deed> steps, Table<Takes> operands) =>
        from line in lines.Rows
        where line.Do == Act.IfBegin && line.Rank == LineRank.Choice
        from q in line.Of
        join step in steps.Rows on new { Of = q, Number = 0 } equals new { step.Of, step.Number }
        join operand in operands on new { Of = step, Place = 0 } equals new { operand.Of, operand.Place }
        select new Wants(line, 0, operand.Is);

    [Rule]
    static Facts<Wants> ValuesOfSides(Table<KernelLine> lines, Table<Takes> operands) =>
        from line in lines.Rows
        where line.Rank == LineRank.Result && line.Area.Zone.Side != Side.All
        from step in line.Step
        join operand in operands on new { Of = step, Place = line.Area.Zone.Side == Side.First ? 1 : 2 } equals new { operand.Of, operand.Place }
        select new Wants(line, 1, operand.Is);

    // How an operand is said.

    static bool IsVectors(Ref<KernelLine> line) => line.Area.Zone.Side == Side.Vectors;

    /// <summary>Where an operand of an effect goes. Several rows at once are stored without the row, and a loop over rows names its variable first.</summary>
    static int PlaceOfGiven(Act act, int place) => act == Act.VectorStore ? place - 1 : act == Act.OverRows ? place + 1 : place;

    /// <param name="isOwn">Whether the line that it has its name from is that of the step itself.</param>
    static OperandForm FormOf(Ref<Deed> step, Ref<KernelLine> line, bool isOwn) => step.Is.Do switch
    {
        Act.Literal => step.Is.A == Lower.Nothing ? OperandForm.Written : OperandForm.Number,
        Act.Named => OperandForm.Said,
        Act.Row => IsVectors(line) ? OperandForm.Rows : OperandForm.Row,
        Act.Member => OperandForm.Member,
        Act.Walked => OperandForm.Walked,
        Act.Item => isOwn ? OperandForm.Text : step.Is.B == 1 ? OperandForm.Part : OperandForm.Item,
        _ => OperandForm.Text,
    };

    static long NumberOf(Ref<Deed> step) => step.Is.Do == Act.Literal ? step.Is.A == Lower.Nothing ? 0 : Lower.ValueOf(step.Is.A) : step.Is.Do == Act.Item ? step.Is.A : 0;

    // Those that need no line, such as constants, have no name either.
    [Rule]
    static Facts<LineOperand> Inline(Table<Wants> asks) =>
        from ask in asks where Lower.IsInline(ask.Step.Is.Do) select new LineOperand(ask.Line, ask.Place, ask.Step, null, FormOf(ask.Step, ask.Line, false), ask.Step.Is.Kind, NumberOf(ask.Step));

    [Rule]
    static Facts<LineOperand> ByName(Table<Wants> asks, Table<Called> names) =>
        from ask in asks
        where !Lower.IsInline(ask.Step.Is.Do)
        join name in names on (Ref<Deed>?)ask.Step equals name.Step
        where IsSeenFrom(ask.Line.Area, name.Area)
        select new LineOperand(ask.Line, ask.Place, ask.Step, name.Line, FormOf(ask.Step, ask.Line, name.Line.Step == ask.Step), ask.Step.Is.Kind, NumberOf(ask.Step));

    [Rule]
    static Facts<LineOperand> ByNameOfWhole(Table<Wants> asks, Table<Called> names) =>
        from ask in asks
        from whole in ask.Step.PartOfStep
        join name in names on (Ref<Deed>?)whole equals name.Step
        where IsSeenFrom(ask.Line.Area, name.Area)
        select new LineOperand(ask.Line, ask.Place, ask.Step, name.Line, FormOf(ask.Step, ask.Line, name.Line.Step == ask.Step), ask.Step.Is.Kind, NumberOf(ask.Step));

    /// <summary>The variable that a line sets.</summary>
    [Rule]
    static Facts<LineOperand> Variables(Table<KernelLine> lines, Table<Called> names) =>
        from line in lines.Rows
        where (line.Rank == LineRank.Result && line.Do == Act.Set) || line.Do == Act.UnlessBegin
        from q in line.Of
        join name in names on new { Of = q, line.Step } equals new { name.Of, name.Step }
        where name.Line.Do is Act.Declare or Act.Vary && IsSeenFrom(line.Area, name.Area)
        select new LineOperand(line, 0, null, name.Line, OperandForm.Text, Primitive.Bool, 0);

    [Rule]
    static Facts<LineOperand> Remembered(Table<KernelLine> lines, Table<Called> names) =>
        from line in lines.Rows
        where line.Rank == LineRank.Result && line.Area.Zone.Side == Side.All
        from step in line.Step
        join name in names on (Ref<Deed>?)(step.PartOfStep ?? step) equals name.Step
        where name.Area == line.Area
        select new LineOperand(line, 1, step, name.Line, FormOf(step, line, name.Line.Step == step), step.Is.Kind, NumberOf(step));

    // Numbers that a line says itself, and names that it has as operands.

    // Small constants are said by the step itself.
    [Rule]
    static Facts<LineOperand> OfConstants(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank == LineRank.Value && line.Piece == 0 && line.Do is not (Act.Vary or Act.Declare)
        from step in line.Step
        where !Lower.TakesList(step.Is.Do)
        from slot in step.Of.Body.All.Slots.Part(0, 3).Rows
        where Lower.IsConstant(Lower.OperandAt(step.Is, slot.Number))
        select new LineOperand(line, slot.Number, null, null, OperandForm.Number, step.Is.Do == Act.Choose ? step.Is.Kind : step.Is.From, Lower.ValueOf(Lower.OperandAt(step.Is, slot.Number)));

    [Rule]
    static Facts<LineOperand> AsVariableBegins(Table<KernelLine> lines) =>
        from line in lines.Rows where line.Rank == LineRank.Value && line.Do == Act.Vary select new LineOperand(line, 0, null, null, OperandForm.Number, line.Step is { } step ? step.Is.Kind : Primitive.Bool, 0);

    // Whether something is known.
    [Rule]
    static Facts<LineOperand> IsKnown(Table<KernelLine> lines) =>
        from line in lines.Rows where line.Rank == LineRank.Result && line.Step is null select new LineOperand(line, 1, null, null, OperandForm.Number, Primitive.Bool, 1);

    // A loop over rows names its variable first, and one over a count its limit after it.
    [Rule]
    static Facts<LineOperand> LoopVariables(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank != LineRank.Value && line.Do is Act.OverRows or Act.OverCount
        select new LineOperand(line, 0, null, line, OperandForm.Text, Primitive.Bool, 0);

    [Rule]
    static Facts<LineOperand> Limits(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank != LineRank.Value && line.Do == Act.OverCount
        from effect in line.Effect
        select new LineOperand(line, 1, null, null, OperandForm.Number, Primitive.I32, effect.X);

    [Rule]
    static Facts<LineOperand> Words(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank != LineRank.Value && line.Do is Act.SpreadLower or Act.SpreadRaise
        from effect in line.Effect
        select new LineOperand(line, 3, null, null, OperandForm.Number, Primitive.I32, effect.Z);

    // The numbers of the rows themselves are called something where there are several, and a line at the start says what.
    [Rule]
    static Facts<KernelLine> RowsOfVectors(Table<Due> dues, Table<Takes> operands, Table<Area> areas) =>
        from due in dues.Rows
        where due.Step.Of.Body.MayBeVectors && !due.Step.Of.Body.IsSingle
        join operand in operands on due.Step equals operand.Of
        where operand.Is.Is.Do == Act.Row
        join area in areas.Rows on new { due.Zone.Body, Side = Side.Vectors } equals new { area.Zone.Body, area.Zone.Side }
        select new KernelLine(area, -1, LineRank.Value, 0, null, 0, 0, Act.VectorRows, null, null, null);

    [Rule]
    static Facts<KernelLine> RowsOfEffects(Table<IsWanted> wanted, Table<Given> given, Table<Area> areas) =>
        from one in wanted
        where one.Effect.Block.Body.MayBeVectors && !one.Effect.Block.Body.IsSingle
        join operand in given on one.Effect equals operand.Of
        where operand.Is.Is.Do == Act.Row && !(operand.Place == 0 && VectorFormOf(one.Effect.Do) == Act.VectorStore)
        join area in areas.Rows on new { one.Effect.Block.Body, Side = Side.Vectors } equals new { area.Zone.Body, area.Zone.Side }
        select new KernelLine(area, -1, LineRank.Value, 0, null, 0, 0, Act.VectorRows, null, null, null);

    // What a line is besides.

    [Rule] static Facts<HasOperand> Any(Table<LineOperand> all) => from one in all select new HasOperand(one.Line);

    [Rule] static Facts<FirstKind> FirstOperandKind(Table<LineOperand> all) => from one in all where one.Place == 0 select new FirstKind(one.Line, one.Kind);

    static int Outwards(Act act) => act is Act.End or Act.ElseBegin ? -1 : 0;

    static int Inwards(Act act) => act is Act.Begin or Act.IfBegin or Act.UnlessBegin or Act.ElseBegin or Act.Forever or Act.OverCount ? 1 : 0;

    static int CallsOf(Act act) => act is Act.Call or Act.WriteCall ? 1 : act == Act.ReturnAll ? 2 : 0;

    // The line of a step. A variable has only its kind.
    [Rule]
    static Facts<LineCode> CodeOfSteps(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank == LineRank.Value
        from step in line.Step
        select line.Do == Act.Vary || line.Do == Act.Declare
            ? new LineCode(line, true, step.Is.Kind, Primitive.Bool, 0, 0, Outwards(line.Do), Inwards(line.Do), line.Do == Act.Give, CallsOf(line.Do))
            : new LineCode(line, true, step.Is.Kind, step.Is.Do == Act.Load || !line.HasOperand ? step.Is.From : line.FirstKind ?? Primitive.Bool, step.Is.A, step.Is.B, Outwards(line.Do), Inwards(line.Do), line.Do == Act.Give, CallsOf(line.Do));

    [Rule]
    static Facts<LineCode> CodeWithoutSteps(Table<KernelLine> lines) =>
        from line in lines.Rows where line.Rank == LineRank.Value && line.Step is null select new LineCode(line, line.Do == Act.Vary, Primitive.Bool, Primitive.Bool, 0, 0, Outwards(line.Do), Inwards(line.Do), line.Do == Act.Give, CallsOf(line.Do));

    static int CalledBy(Ref<KernelLine> line, Ref<Effect> effect) =>
        effect.Do == Act.ReturnAll && (line.Do == Act.ReturnField || line.Do == Act.EndOfLine) ? line.Do == Act.EndOfLine ? 1 : line.Piece - 1 : effect.X;

    [Rule]
    static Facts<LineCode> CodeOfEffects(Table<KernelLine> lines) =>
        from line in lines.Rows
        where line.Rank != LineRank.Value
        from effect in line.Effect
        select new LineCode(line, true, effect.Kind, effect.From, CalledBy(line, effect), effect.Y, Outwards(line.Do), Inwards(line.Do), line.Do == Act.Give, CallsOf(line.Do));

    [Rule]
    static Facts<LineCode> CodeOfChoices(Table<KernelLine> lines) =>
        from line in lines.Rows where line.Rank != LineRank.Value && line.Effect is null select new LineCode(line, false, Primitive.Bool, Primitive.Bool, 0, 0, Outwards(line.Do), Inwards(line.Do), line.Do == Act.Give, CallsOf(line.Do));

    // Places.

    [Rule] static Facts<LineNumber> Numbered(Table<KernelLine> lines) => from one in (from line in lines.Rows orderby line select line).Number() select new LineNumber(one.Row, one.Position);

    [Rule] static Facts<FirstLine> First(Table<KernelLine> lines) => from line in lines.Rows select new FirstLine(line.Area, line);

    [Rule] static Facts<OwnLines> Counted(Table<KernelLine> lines) => from line in lines.Rows group line by line.Area into all select new OwnLines(all.Key, all.Count());

    [Rule] static Facts<AllLines> OfItself(Table<Area> areas) => from area in areas.Rows select new AllLines(area, area.OwnLines);

    [Rule] static Facts<AllLines> OfInner(Table<Area> areas) => from area in areas.Rows from outer in area.AreaIn select new AllLines(outer, area.OwnLines);

    [Rule]
    static Facts<InnerBefore> Inner(Table<KernelLine> lines) =>
        from one in (from line in lines.Rows orderby line select line).RunningTotal(line => line.Opens is { } area ? area.AllLines : 0) select new InnerBefore(one.Row, one.Before);

    [Rule]
    static Facts<PlaceInArea> InArea(Table<KernelLine> lines) =>
        from line in lines.Rows
        from first in line.Area.FirstLine
        from number in line.LineNumber
        from begin in first.LineNumber
        from inner in line.InnerBefore
        from before in first.InnerBefore
        select new PlaceInArea(line, number - begin + (int)(inner - before));

    [Rule] static Facts<OpenedAt> Openings(Table<KernelLine> lines) => from line in lines.Rows from area in line.Opens from place in line.PlaceInArea select new OpenedAt(area, place + 1);

    [Rule] static Facts<AreaBegin> Begin(Table<OpenedAt> all) => from one in all select new AreaBegin(one.Area, one.Place);

    [Rule] static Facts<AreaBegin> BeginInside(Table<Area> areas) => from area in areas.Rows from outer in area.AreaIn from place in outer.OpenedAt select new AreaBegin(area, place);

    // What only opens an area is no line of the text.
    [Rule]
    static Facts<BodyLine> InBodies(Table<KernelLine> lines) =>
        from line in lines.Rows where line.Do != Act.Enter from place in line.PlaceInArea select new BodyLine(line.Area.Zone.Body, line.Area.Zone.Side == Side.Vectors, line.Area.AreaBegin + place, line);
}

[Repeat(BoundedBy = "how deep zones are")]
static class Nesting
{
    [Rule] static Facts<Area> Outermost(Table<Zone> zones) => from zone in zones.Rows where zone.Side == Side.Block from block in zone.Block where block.Outer is null select new Area(null, zone);

    [Rule] static Facts<Area> OfVectors(Table<Zone> zones) => from zone in zones.Rows where zone.Side == Side.Vectors && !zone.Body.IsSingle select new Area(null, zone);

    [Rule]
    static Facts<Area> OfBlocks(Table<Area> areas, Table<Outer> outers) =>
        from area in areas.Rows join outer in outers on area.Zone equals outer.Is where outer.Zone.Side == Side.Block select new Area(area, outer.Zone);

    [Rule]
    static Facts<Area> OfSites(Table<Area> areas, Table<Site> sites) =>
        from area in areas.Rows join site in sites.Rows on area.Zone equals site.Zone where !site.IsSiteCovered from all in site.Of.AllOf select new Area(area, all);

    [Rule]
    static Facts<Area> OfFirst(Table<Area> areas) =>
        from area in areas.Rows where area.Zone.Side == Side.All from q in area.Zone.Of where q.IsBranching from first in q.FirstOf select new Area(area, first);

    [Rule]
    static Facts<Area> OfSecond(Table<Area> areas) =>
        from area in areas.Rows where area.Zone.Side == Side.All from q in area.Zone.Of where q.IsBranching from second in q.SecondOf select new Area(area, second);
}

[Repeat(BoundedBy = "how deep zones are")]
static class AreasIn
{
    [Rule] static Facts<AreaIn> Directly(Table<Area> areas) => from area in areas.Rows from outer in area.In select new AreaIn(area, outer);

    [Rule] static Facts<AreaIn> Further(Table<Area> areas) => from area in areas.Rows from outer in area.In from other in outer.AreaIn select new AreaIn(area, other);
}

/// <summary>Finds how each body does what it does, line by line.</summary>
[Pipeline(
    Inputs = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded), typeof(byte),
        typeof(SaidLookup), typeof(SteadyColumn), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name),
        typeof(SaidSetting), typeof(SaidStanding), typeof(SaidDefinition), typeof(SaidRow), typeof(Placement), typeof(PlacedColumn), typeof(SaidPlacement), typeof(SaidCallee), typeof(SaidGrowing), typeof(TypeShape), typeof(FieldPlace)],
    Stages = [typeof(Questions), typeof(Quantities), typeof(Operating), typeof(Placing), typeof(KeepingBeside), typeof(Lining), typeof(ReadingBodies)],
    Outputs = [typeof(Quantity), typeof(Effect), typeof(Deed), typeof(KernelLine), typeof(LineOperand), typeof(LineCode), typeof(BodyLine), typeof(BodyReads), typeof(BodyCounts), typeof(KeepsBeside)])]
public static partial class BodyLowering;
