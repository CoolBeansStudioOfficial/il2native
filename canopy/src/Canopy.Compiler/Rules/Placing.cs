using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Where in a kernel each step is done. A step is due where something needs it directly: an effect, or a step that is done there. If it is
// due both in a block and in one inside of that, it is done once, in the outer one. So nothing is computed that no row of a block needs,
// and nothing twice for a row.
//
// Some quantities have blocks of their own: a choice has one for each side, and a call and all that only it needs is done in one that can
// be left out. Which other zones such a block is inside of follows from who needs the quantity. It is the innermost zone that everyone who
// needs it is in: its dominator in the graph of who needs what.

/// <summary>Which part of what it belongs to a zone is.</summary>
public enum Side
{
    /// <summary>A block of the body, or nothing special.</summary>
    Block,

    /// <summary>All that is done for a quantity.</summary>
    All,

    /// <summary>What is done if the condition holds, or if it does not.</summary>
    First, Second,

    /// <summary>The whole body for several rows at a time.</summary>
    Vectors,
}

/// <summary>A place where steps are done: a block, or one that a quantity has of its own.</summary>
[Fact(Combine.Any)] public readonly partial record struct Zone(Ref<Body> Body, Ref<Block>? Block, Ref<Quantity>? Of, Side Side);

[Fact(Combine.Only)] public readonly partial record struct ZoneOf(Ref<Block> Block, Ref<Zone> Zone);

[Fact(Combine.Only)] public readonly partial record struct AllOf(Ref<Quantity> Of, Ref<Zone> Zone);

[Fact(Combine.Only)] public readonly partial record struct FirstOf(Ref<Quantity> Of, Ref<Zone> Zone);

[Fact(Combine.Only)] public readonly partial record struct SecondOf(Ref<Quantity> Of, Ref<Zone> Zone);

/// <summary>
/// How many operations something takes with all that it is made of, if they are so few and simple that doing them takes less than to find
/// out whether they are needed.
/// </summary>
[Fact(Combine.Only)] public readonly partial record struct Effort(Ref<Quantity> Of, int Steps);

/// <summary>That a quantity has zones of its own, or has a part that does.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasZones(Ref<Quantity> Of);

/// <summary>That an effect or another quantity has something with zones as a part.</summary>
[Fact(Combine.Any)] public readonly partial record struct Use(Ref<Quantity> Part, Ref<Effect>? By, Ref<Quantity>? In, Side Side);

/// <summary>One of the uses. All zones that everyone is in are among those that this one is in.</summary>
[Fact(Combine.Min)] public readonly partial record struct MainUse(Ref<Quantity> Part, Ref<Use> Use);

/// <summary>The zones that a block is in, with its own.</summary>
[Fact(Combine.Union)] public readonly partial record struct BlockIn(Ref<Block> Block, Ref<Zone> Zone);

/// <summary>The zones that the main use is in.</summary>
[Fact(Combine.Union)] public readonly partial record struct MaybeIn(Ref<Quantity> Part, Ref<Zone> Zone);

/// <summary>Those of them that another use is not in.</summary>
[Fact(Combine.Union)] public readonly partial record struct NotIn(Ref<Quantity> Part, Ref<Zone> Zone);

/// <summary>In how many others a zone is at most.</summary>
[Fact(Combine.Max)] public readonly partial record struct ZoneDepth(Ref<Zone> Zone, int Depth);

[Fact(Combine.Max)] public readonly partial record struct HomeDepth(Ref<Quantity> Of, int Depth);

/// <summary>The innermost zone that everyone is in who needs a quantity with zones of its own.</summary>
[Fact(Combine.Only)] public readonly partial record struct Home(Ref<Quantity> Of, Ref<Zone> Zone);

/// <summary>The zone that one is directly in.</summary>
[Fact(Combine.Only)] public readonly partial record struct Outer(Ref<Zone> Zone, Ref<Zone> Is);

/// <summary>All zones that one is in.</summary>
[Fact(Combine.Union)] public readonly partial record struct Above(Ref<Zone> Zone, Ref<Zone> Other);

/// <summary>In how many loops something must be, because of what it uses.</summary>
[Fact(Combine.Max)] public readonly partial record struct Turns(Ref<Quantity> Of, int Loops);

[Fact(Combine.Max)] public readonly partial record struct ZoneTurns(Ref<Zone> Zone, int Loops);

/// <summary>That something takes long and is the same for all turns of a loop that it is needed in.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsHoisted(Ref<Quantity> Of);

/// <summary>That an effect has to happen, or something needs what it gives.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsWanted(Ref<Effect> Effect);

/// <summary>That a step is needed directly in a zone, first for the effect with a number.</summary>
[Fact(Combine.Min)] public readonly partial record struct Due(Ref<Deed> Step, Ref<Zone> Zone, int At);

/// <summary>The same for a quantity with zones of its own.</summary>
[Fact(Combine.Min)] public readonly partial record struct Site(Ref<Quantity> Of, Ref<Zone> Zone, int At);

/// <summary>That a step is done already in a zone that this one is in. What has zones of its own has a site there instead.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsCovered(Ref<Due> Due);

[Fact(Combine.Any)] public readonly partial record struct IsSiteCovered(Ref<Site> Site);

/// <summary>That some zones have a step from another one.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsShared(Ref<Deed> Step);

/// <summary>The first effect of a zone for which a step is needed, there or inside of it.</summary>
[Fact(Combine.Min)] public readonly partial record struct Seen(Ref<Deed> Step, Ref<Zone> Zone, int At);

[Fact(Combine.Min)] public readonly partial record struct SeenSite(Ref<Quantity> Of, Ref<Zone> Zone, int At);

/// <summary>The zone of which a row does what is in it exactly where it does not do what is in this one.</summary>
[Fact(Combine.Only)] public readonly partial record struct Opposite(Ref<Zone> Zone, Ref<Zone> Other);

/// <summary>That no row comes to both of two places where something is needed.</summary>
[Fact(Combine.Union)] public readonly partial record struct Excludes(Ref<Site> Site, Ref<Site> Other);

/// <summary>
/// That something takes long and is computed where it is first needed, and remembered. It is needed in a loop that it does not depend on,
/// or a row may come to several places that need it, but need not come to any.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsRemembered(Ref<Quantity> Of);

[Fact(Combine.Max)] public readonly partial record struct MemoryDepth(Ref<Quantity> Of, int Depth);

/// <summary>The zone from which on it is remembered.</summary>
[Fact(Combine.Only)] public readonly partial record struct Memory(Ref<Quantity> Of, Ref<Zone> Zone);

/// <summary>That something is done in one of the sides of a choice.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBranching(Ref<Quantity> Of);

/// <summary>That a body has something that cannot be done for several rows at a time.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSingle(Ref<Body> Body);

/// <summary>
/// That an effect has something, or a part of it. A list of arguments can be left of a call that nothing has: its parts are needed
/// nowhere because of it.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsHeld(Ref<Quantity> Of);

/// <summary>Finds where steps are done.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(Body), typeof(Block), typeof(Effect), typeof(Holds), typeof(Listing), typeof(HasTurns), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded), typeof(Quantity), typeof(Stands), typeof(FirstSaid),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(SaidSetting), typeof(Setting),
        typeof(Deed), typeof(Takes), typeof(Given)],
    Rules = [typeof(Weighting), typeof(BeingHeld), typeof(HavingZones), typeof(BlocksIn), typeof(MaybeBeingIn), typeof(NotBeingIn), typeof(Deepening), typeof(Rising), typeof(Turning), typeof(BeingDue), typeof(Seeing)])]
public static class Placing
{
    /// <summary>Whether something is worth remembering rather than computing it again.</summary>
    internal static bool TakesLong(Ref<Quantity> q) => q.Form is QuantityKind.Call or QuantityKind.Contains;

    static bool IsLight(Ref<Quantity>? q) => q is { } part && part.Effort is not null;

    internal static bool HasOwnZones(Ref<Quantity> q) => TakesLong(q) || (q.Form == QuantityKind.Choose && !(IsLight(q.B) && IsLight(q.C)));

    /// <summary>The zone of a quantity that something is needed in for one of its operands, or for one of its parts.</summary>
    internal static Side SideFor(Ref<Quantity> q, int place) => q.Form != QuantityKind.Choose ? Side.All : place switch { 0 => Side.All, 1 => Side.First, _ => Side.Second };

    internal static Ref<Zone>? ZoneFor(Ref<Quantity> q, int place) => SideFor(q, place) switch { Side.First => q.FirstOf, Side.Second => q.SecondOf, _ => q.AllOf };

    // Zones.

    [Rule] static Facts<Zone> OfBlocks(Table<Block> blocks) => from block in blocks.Rows select new Zone(block.Body, block, null, Side.Block);

    [Rule]
    static Facts<Zone> OfQuantities(Table<Quantity> all) =>
        from q in all.Rows
        where HasOwnZones(q)
        from slot in q.Body.All.Slots.Part(0, q.Form == QuantityKind.Choose ? 3 : 1).Rows
        select new Zone(q.Body, null, q, SideFor(q, slot.Number));

    [Rule] static Facts<ZoneOf> Named(Table<Zone> zones) => from zone in zones.Rows from block in zone.Block select new ZoneOf(block, zone);

    [Rule] static Facts<AllOf> NamedAll(Table<Zone> zones) => from zone in zones.Rows where zone.Side == Side.All from q in zone.Of select new AllOf(q, zone);

    [Rule] static Facts<FirstOf> NamedFirst(Table<Zone> zones) => from zone in zones.Rows where zone.Side == Side.First from q in zone.Of select new FirstOf(q, zone);

    [Rule] static Facts<SecondOf> NamedSecond(Table<Zone> zones) => from zone in zones.Rows where zone.Side == Side.Second from q in zone.Of select new SecondOf(q, zone);

    // Who needs a quantity with zones, or with a part that has some.

    [Rule] static Facts<Use> ByEffects(Table<Holds> all) => from one in all where one.Is.HasZones select new Use(one.Is, one.Of, null, Side.Block);

    static Ref<Quantity>? PartOf(Ref<Quantity> q, int place) => place switch { 0 => q.A, 1 => q.B, _ => q.C };

    [Rule]
    static Facts<Use> ByQuantities(Table<Quantity> all) =>
        from q in all.Rows
        where q.HasZones && q.IsHeld
        from slot in q.Body.All.Slots.Part(0, 3).Rows
        from part in PartOf(q, slot.Number)
        where part.HasZones
        select new Use(part, null, q, HasOwnZones(q) ? SideFor(q, slot.Number) : Side.Block);

    [Rule] static Facts<MainUse> Main(Table<Use> uses) => from use in uses.Rows select new MainUse(use.Part, use);

    /// <summary>Whether a zone is one that a use itself opens.</summary>
    internal static bool Opens(Ref<Use> use, Ref<Zone> zone) => use.In is { } q && zone.Of == q && use.Side != Side.Block && (zone.Side == Side.All || zone.Side == use.Side);

    // The innermost zone that everyone is in.

    [Rule]
    static Facts<HomeDepth> Innermost(Table<Quantity> all) =>
        from q in all.Rows
        where HasOwnZones(q)
        from zone in q.MaybeIn
        where !q.NotIn.Contains(zone)
        from depth in zone.ZoneDepth
        select new HomeDepth(q, depth);

    [Rule]
    static Facts<Home> Homes(Table<Quantity> all) =>
        from q in all.Rows
        from depth in q.HomeDepth
        from zone in q.MaybeIn
        where !q.NotIn.Contains(zone) && zone.ZoneDepth == depth
        select new Home(q, zone);

    [Rule] static Facts<Outer> OfInnerBlocks(Table<Zone> zones) => from zone in zones.Rows from block in zone.Block from outer in block.Outer from other in outer.ZoneOf select new Outer(zone, other);

    [Rule] static Facts<Outer> OfAll(Table<Home> homes) => from home in homes from zone in home.Of.AllOf select new Outer(zone, home.Zone);

    [Rule]
    static Facts<Outer> OfSides(Table<Zone> zones) =>
        from zone in zones.Rows where zone.Side is Side.First or Side.Second from q in zone.Of from all in q.AllOf select new Outer(zone, all);

    // Loops.

    [Rule] static Facts<ZoneTurns> OwnTurns(Table<Zone> zones) => from zone in zones.Rows from block in zone.Block where block.Loops > 0 select new ZoneTurns(zone, block.Loops);

    [Rule]
    static Facts<ZoneTurns> TurnsAbove(Table<Zone> zones) =>
        from zone in zones.Rows from other in zone.Above from block in other.Block where block.Loops > 0 select new ZoneTurns(zone, block.Loops);

    [Rule]
    static Facts<IsHoisted> Hoisted(Table<Home> homes) => from home in homes where TakesLong(home.Of) && (home.Of.Turns ?? 0) < (home.Zone.ZoneTurns ?? 0) select new IsHoisted(home.Of);

    // Where steps are done.

    [Rule]
    static Facts<IsCovered> Covered(Table<Due> dues, Table<Due> others) =>
        from due in dues.Rows where !HasOwnZones(due.Step.Of) join other in others.Rows on due.Step equals other.Step where due.Zone.Above.Contains(other.Zone) select new IsCovered(due);

    [Rule]
    static Facts<IsSiteCovered> SiteCovered(Table<Site> sites, Table<Site> others) =>
        from site in sites.Rows join other in others.Rows on site.Of equals other.Of where site.Zone.Above.Contains(other.Zone) select new IsSiteCovered(site);

    [Rule] static Facts<IsShared> Shared(Table<Due> dues) => from due in dues.Rows where due.IsCovered select new IsShared(due.Step);

    // What is remembered.

    [Rule] static Facts<IsRemembered> OfLoops(Table<IsHoisted> all) => from one in all select new IsRemembered(one.Of);

    [Rule]
    static Facts<Opposite> OfChoices(Table<Zone> zones) =>
        from zone in zones.Rows where zone.Side is Side.First or Side.Second from q in zone.Of from other in zone.Side == Side.First ? q.SecondOf : q.FirstOf select new Opposite(zone, other);

    // Only the two sides of an effect that chooses begin with the same one.
    [Rule]
    static Facts<Opposite> OfEffects(Table<Block> blocks, Table<Block> others) =>
        from block in blocks.Rows
        join other in others.Rows on new { block.Body, block.Outer, block.From } equals new { other.Body, other.Outer, other.From }
        where block != other
        from zone in block.ZoneOf
        from opposite in other.ZoneOf
        select new Opposite(zone, opposite);

    [Rule]
    static Facts<Excludes> Directly(Table<Site> sites, Table<Site> others) =>
        from site in sites.Rows
        where TakesLong(site.Of)
        from opposite in site.Zone.Opposite
        join other in others.Rows on site.Of equals other.Of
        where other.Zone == opposite || other.Zone.Above.Contains(opposite)
        select new Excludes(site, other);

    [Rule]
    static Facts<Excludes> Around(Table<Site> sites, Table<Site> others) =>
        from site in sites.Rows
        where TakesLong(site.Of)
        from zone in site.Zone.Above
        from opposite in zone.Opposite
        join other in others.Rows on site.Of equals other.Of
        where other.Zone == opposite || other.Zone.Above.Contains(opposite)
        select new Excludes(site, other);

    [Rule]
    static Facts<IsRemembered> OfSeveral(Table<Site> sites, Table<Site> others) =>
        from site in sites.Rows
        where TakesLong(site.Of) && !site.IsSiteCovered
        join other in others.Rows on site.Of equals other.Of
        where site != other && !other.IsSiteCovered && !site.Excludes.Contains(other)
        select new IsRemembered(site.Of);

    [Rule]
    static Facts<MemoryDepth> AtHome(Table<IsRemembered> all) =>
        from one in all where !one.Of.IsHoisted from home in one.Of.Home from depth in home.ZoneDepth select new MemoryDepth(one.Of, depth);

    [Rule]
    static Facts<MemoryDepth> BeforeLoops(Table<IsHoisted> all) =>
        from one in all
        from home in one.Of.Home
        from zone in home.Above
        where (zone.ZoneTurns ?? 0) <= (one.Of.Turns ?? 0)
        from depth in zone.ZoneDepth
        select new MemoryDepth(one.Of, depth);

    [Rule] static Facts<Memory> MemoryAtHome(Table<IsRemembered> all) => from one in all where !one.Of.IsHoisted from home in one.Of.Home select new Memory(one.Of, home);

    [Rule]
    static Facts<Memory> MemoryBeforeLoops(Table<IsHoisted> all) =>
        from one in all from home in one.Of.Home from zone in home.Above where zone.ZoneDepth == one.Of.MemoryDepth select new Memory(one.Of, zone);

    // Choices with something to do in a side. For others, both values are there.

    [Rule]
    static Facts<IsBranching> ByStep(Table<Due> dues) =>
        from due in dues.Rows where due.Zone.Side is Side.First or Side.Second && !due.IsCovered && !HasOwnZones(due.Step.Of) && due.Step.Is.Do != Act.Result from q in due.Zone.Of select new IsBranching(q);

    [Rule]
    static Facts<IsBranching> BySite(Table<Site> sites) =>
        from site in sites.Rows where site.Zone.Side is Side.First or Side.Second && !site.IsSiteCovered from q in site.Zone.Of select new IsBranching(q);

    // Several rows at a time.

    public static bool FitsVector(Primitive kind) => kind is not (Primitive.I64 or Primitive.U64 or Primitive.F64 or Primitive.F32);

    /// <summary>
    /// Whether a step gives a number of 64 bits that is one of 32 as well, as few digits are. Only totals take such numbers from vectors, which are wide themselves.
    /// </summary>
    static bool IsNarrowInside(Ref<Deed> step) =>
        step.Is.Kind == Primitive.I64 && (step.Is.Do == Act.Literal ? step.Of.Said is { } said && said.Text.Count is > 0 and <= 9
            : step.Is.Do == Act.Convert && FitsVector(step.Is.From) && step.Is.From is not (Primitive.U32 or Primitive.Bool));

    public static bool HasVector(BinaryKind kind) =>
        kind is not (BinaryKind.Divide or BinaryKind.Remainder or BinaryKind.RotateLeft or BinaryKind.RotateRight or BinaryKind.AddSaturating or BinaryKind.SubtractSaturating);

    /// <summary>What several rows at a time can do only if it is as far for all of them.</summary>
    public static bool IsShift(BinaryKind kind) => kind is BinaryKind.ShiftLeft or BinaryKind.ShiftRight or BinaryKind.ShiftRightUnsigned;

    static bool HasVector(Op op) => FitsVector(op.Kind) && op.Do switch
    {
        Act.Literal or Act.Row or Act.RowCount or Act.Choose => true,
        Act.Load => op.B == 0 && op.From != Primitive.I64,
        Act.Unary => FitsVector(op.From) && (UnaryKind)op.A is UnaryKind.Not or UnaryKind.Negate or UnaryKind.Complement,
        Act.Binary => FitsVector(op.From) && HasVector((BinaryKind)op.A) && (!IsShift((BinaryKind)op.A) || op.Kind is Primitive.I32 or Primitive.U32),
        Act.Convert or Act.Word => FitsVector(op.From),
        _ => false,
    };

    // What a kernel makes of only some of its rows is put together, whichever those are.
    static bool HasVector(Ref<Effect> effect) => effect.Do switch
    {
        Act.Store => effect.Y != 1,
        Act.GrowColumn or Act.StoreMade => effect.From == Primitive.I32,
        Act.SkipUnless or Act.Grow or Act.EndOfGrow or Act.CountMade => true,
        Act.PutTogether => effect.Y >= 2,
        _ => false,
    };

    [Rule] static Facts<IsSingle> BySteps(Table<Due> dues) => from due in dues.Rows where due.Zone.Body.MayBeVectors && !HasVector(due.Step.Is) && !IsNarrowInside(due.Step) select new IsSingle(due.Zone.Body);

    [Rule]
    static Facts<IsSingle> ByShifts(Table<Takes> operands) =>
        from operand in operands
        where operand.Of.Of.Body.MayBeVectors && operand.Place == 1 && operand.Of.Is.Do == Act.Binary && IsShift((BinaryKind)operand.Of.Is.A) && operand.Is.Is.Do != Act.Literal
        select new IsSingle(operand.Of.Of.Body);

    [Rule]
    static Facts<IsSingle> ByColumns(Table<Takes> operands) =>
        from operand in operands where operand.Of.Of.Body.MayBeVectors && operand.Of.Is.Do == Act.Load && operand.Is.Is.Do != Act.Row select new IsSingle(operand.Of.Of.Body);

    [Rule]
    static Facts<IsSingle> ByEffect(Table<Effect> effects) =>
        from effect in effects.Rows where effect.Block.Body.MayBeVectors && !HasVector(effect) select new IsSingle(effect.Block.Body);

    [Rule]
    static Facts<IsSingle> ByOperands(Table<Given> all) =>
        from one in all
        where one.Of.Block.Body.MayBeVectors && ((one.Of.Do == Act.Store && one.Place == 0 && one.Is.Is.Do != Act.Row) || !(FitsVector(one.Is.Is.Kind) || (one.Of.Do == Act.PutTogether && IsNarrowInside(one.Is))))
        select new IsSingle(one.Of.Block.Body);

    [Rule] static Facts<Zone> ForVectors(Table<Body> bodies) => from body in bodies.Rows where body.MayBeVectors select new Zone(body, null, null, Side.Vectors);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Weighting
{
    /// <summary>The most operations that are done in vain rather than to choose. A wrong guess of a processor costs as much as about fifteen.</summary>
    const int Most = 3;

    /// <summary>
    /// The limit for what takes part in a quantity. Code that jumps where it chooses jumps for a choice between two values in a loop as
    /// it does for a branch, so there only what takes no operation is computed ahead: the rest is computed for nothing.
    /// </summary>
    /// <remarks>
    /// Measured at 7e72006d5 with .NET 10 on an Intel Core Ultra 9 285H. A choice and a branch that each need k operations of one side
    /// took, per row, where it is seldom or never taken, 0.29 against 0.25 ns for k = 1 and 0.61 against 0.24 ns for k = 8; where it is
    /// taken at random they are within 5 % up to k = 8, and the branch is better from 16 on; where it is always taken they are the same.
    /// </remarks>
    static int MostFor(Ref<Quantity> q) => q.Body.Jumps ? 0 : Most;

    static bool IsAtHand(QuantityKind kind) => kind is QuantityKind.Const or QuantityKind.Named or QuantityKind.Result or QuantityKind.Row or QuantityKind.Member or QuantityKind.Walked or QuantityKind.None;

    /// <summary>What something takes besides its parts, or more than the most.</summary>
    static int Own(Ref<Quantity> q) => q.Form switch
    {
        QuantityKind.HasValue or QuantityKind.ValueOf or QuantityKind.RangeCount or QuantityKind.Part or QuantityKind.FieldOf or QuantityKind.Some or QuantityKind.Make or QuantityKind.Both => 0,
        QuantityKind.Unary or QuantityKind.Convert or QuantityKind.Select or QuantityKind.Choose or QuantityKind.SetIsUnknown or QuantityKind.RowCount or QuantityKind.HasBit or QuantityKind.FromWord => q.Size,
        QuantityKind.Binary => (BinaryKind)q.Number is BinaryKind.Divide or BinaryKind.Remainder ? Most + 1 : q.A is { } part ? 2 * part.Size - 1 : 1,

        // Rows that are gone over one after another are read ahead by the processor. Others may be far away.
        QuantityKind.Load => q.A is { } row && IsAtHand(row.Form) ? q.Size : Most + 1,
        _ => Most + 1,
    };

    [Rule] static Facts<Effort> Nothing(Table<Quantity> all) => from q in all.Rows where IsAtHand(q.Form) select new Effort(q, 0);

    [Rule]
    static Facts<Effort> OfOne(Table<Quantity> all) =>
        from q in all.Rows where !IsAtHand(q.Form) && q.B is null && Own(q) <= MostFor(q) from a in q.A from x in a.Effort where Own(q) + x <= MostFor(q) select new Effort(q, Own(q) + x);

    [Rule]
    static Facts<Effort> OfTwo(Table<Quantity> all) =>
        from q in all.Rows
        where q.C is null && Own(q) <= MostFor(q)
        from a in q.A from b in q.B from x in a.Effort from y in b.Effort
        where Own(q) + x + y <= MostFor(q)
        select new Effort(q, Own(q) + x + y);

    [Rule]
    static Facts<Effort> OfThree(Table<Quantity> all) =>
        from q in all.Rows
        where Own(q) <= MostFor(q)
        from a in q.A from b in q.B from c in q.C from x in a.Effort from y in b.Effort from z in c.Effort
        where Own(q) + x + y + z <= MostFor(q)
        select new Effort(q, Own(q) + x + y + z);

    [Rule] static Facts<Effort> OfCounts(Table<Quantity> all) => from q in all.Rows where q.Form == QuantityKind.RowCount && MostFor(q) > 0 select new Effort(q, 1);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class BeingHeld
{
    [Rule] static Facts<IsHeld> ByEffects(Table<Holds> all) => from one in all select new IsHeld(one.Is);

    [Rule] static Facts<IsHeld> First(Table<Quantity> all) => from q in all.Rows where q.IsHeld from part in q.A select new IsHeld(part);

    [Rule] static Facts<IsHeld> Second(Table<Quantity> all) => from q in all.Rows where q.IsHeld from part in q.B select new IsHeld(part);

    [Rule] static Facts<IsHeld> Third(Table<Quantity> all) => from q in all.Rows where q.IsHeld from part in q.C select new IsHeld(part);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class HavingZones
{
    [Rule] static Facts<HasZones> Itself(Table<Quantity> all) => from q in all.Rows where Placing.HasOwnZones(q) select new HasZones(q);

    [Rule] static Facts<HasZones> First(Table<Quantity> all) => from q in all.Rows from part in q.A where part.HasZones select new HasZones(q);

    [Rule] static Facts<HasZones> Second(Table<Quantity> all) => from q in all.Rows from part in q.B where part.HasZones select new HasZones(q);

    [Rule] static Facts<HasZones> Third(Table<Quantity> all) => from q in all.Rows from part in q.C where part.HasZones select new HasZones(q);
}

[Repeat(BoundedBy = "how deep blocks are")]
static class BlocksIn
{
    [Rule] static Facts<BlockIn> Itself(Table<Block> blocks) => from block in blocks.Rows from zone in block.ZoneOf select new BlockIn(block, zone);

    [Rule] static Facts<BlockIn> Around(Table<Block> blocks) => from block in blocks.Rows from outer in block.Outer from zone in outer.BlockIn select new BlockIn(block, zone);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class MaybeBeingIn
{
    [Rule] static Facts<MaybeIn> OfEffects(Table<MainUse> uses) => from main in uses from effect in main.Use.By from zone in effect.Block.BlockIn select new MaybeIn(main.Part, zone);

    [Rule] static Facts<MaybeIn> OfOthers(Table<MainUse> uses) => from main in uses from q in main.Use.In from zone in q.MaybeIn select new MaybeIn(main.Part, zone);

    [Rule] static Facts<MaybeIn> InAll(Table<MainUse> uses) => from main in uses where main.Use.Side != Side.Block from q in main.Use.In from zone in q.AllOf select new MaybeIn(main.Part, zone);

    [Rule]
    static Facts<MaybeIn> InSide(Table<MainUse> uses) =>
        from main in uses
        where main.Use.Side is Side.First or Side.Second
        from q in main.Use.In
        from zone in main.Use.Side == Side.First ? q.FirstOf : q.SecondOf
        select new MaybeIn(main.Part, zone);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class NotBeingIn
{
    static bool IsIn(Ref<Use> use, Ref<Zone> zone) =>
        use.By is { } effect ? effect.Block.BlockIn.Contains(zone) : Placing.Opens(use, zone) || (use.In is { } q && q.MaybeIn.Contains(zone));

    [Rule]
    static Facts<NotIn> Directly(Table<Use> uses) => from use in uses.Rows from zone in use.Part.MaybeIn where !IsIn(use, zone) select new NotIn(use.Part, zone);

    [Rule]
    static Facts<NotIn> Through(Table<Use> uses) =>
        from use in uses.Rows from q in use.In from zone in q.NotIn where use.Part.MaybeIn.Contains(zone) && !Placing.Opens(use, zone) select new NotIn(use.Part, zone);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Deepening
{
    [Rule] static Facts<ZoneDepth> OfBlocks(Table<Zone> zones) => from zone in zones.Rows from block in zone.Block select new ZoneDepth(zone, block.Depth);

    [Rule]
    static Facts<ZoneDepth> InOthers(Table<Zone> zones) =>
        from zone in zones.Rows where zone.Side == Side.All from q in zone.Of from other in q.MaybeIn from depth in other.ZoneDepth select new ZoneDepth(zone, Arithmetic.AddSaturating(depth, 1));

    [Rule]
    static Facts<ZoneDepth> OfSides(Table<Zone> zones) =>
        from zone in zones.Rows where zone.Side is Side.First or Side.Second from q in zone.Of from all in q.AllOf from depth in all.ZoneDepth select new ZoneDepth(zone, Arithmetic.AddSaturating(depth, 1));
}

[Repeat(BoundedBy = "how deep zones are")]
static class Rising
{
    [Rule] static Facts<Above> Directly(Table<Outer> outers) => from outer in outers select new Above(outer.Zone, outer.Is);

    [Rule] static Facts<Above> Further(Table<Outer> outers) => from outer in outers from other in outer.Is.Above select new Above(outer.Zone, other);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Turning
{
    static bool IsLoop(Act act) => act is Act.OverRows or Act.OverChain or Act.OverSet or Act.OverCount or Act.OverMeet;

    [Rule]
    static Facts<Turns> OfEffects(Table<Quantity> all) =>
        from q in all.Rows from effect in q.Pin let loops = effect.Block.Loops + (IsLoop(effect.Do) ? 1 : 0) where loops > 0 select new Turns(q, loops);

    [Rule] static Facts<Turns> First(Table<Quantity> all) => from q in all.Rows from part in q.A from loops in part.Turns select new Turns(q, loops);

    [Rule] static Facts<Turns> Second(Table<Quantity> all) => from q in all.Rows from part in q.B from loops in part.Turns select new Turns(q, loops);

    [Rule] static Facts<Turns> Third(Table<Quantity> all) => from q in all.Rows from part in q.C from loops in part.Turns select new Turns(q, loops);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class BeingDue
{
    /// <summary>Whether an effect only gives something, and need not happen if no one wants that.</summary>
    static bool OnlyGives(Act act) => act is Act.Copy or Act.Vary or Act.Declare or Act.LoadArray or Act.NewArray or Act.MeetNew or Act.Load;

    [Rule] static Facts<IsWanted> Kept(Table<Effect> effects) => from effect in effects.Rows where !OnlyGives(effect.Do) select new IsWanted(effect);

    [Rule] static Facts<IsWanted> ForSteps(Table<Due> dues) => from due in dues.Rows from effect in due.Step.Of.Pin select new IsWanted(effect);

    [Rule]
    static Facts<Due> ByEffects(Table<IsWanted> wanted, Table<Given> given) =>
        from one in wanted
        join operand in given on one.Effect equals operand.Of
        where !Lower.IsInline(operand.Is.Is.Do)
        from zone in one.Effect.Block.ZoneOf
        select new Due(operand.Is, zone, one.Effect.Head);

    [Rule]
    static Facts<Due> BySteps(Table<Due> dues, Table<Takes> operands) =>
        from due in dues.Rows
        where !Placing.HasOwnZones(due.Step.Of)
        join operand in operands on due.Step equals operand.Of
        where !Lower.IsInline(operand.Is.Is.Do)
        select new Due(operand.Is, due.Zone, due.At);

    // All that is done for a quantity with zones is done in these.

    [Rule] static Facts<Site> Sites(Table<Due> dues) => from due in dues.Rows where Placing.HasOwnZones(due.Step.Of) && due.Zone.Of != due.Step.Of select new Site(due.Step.Of, due.Zone, due.At);

    [Rule]
    static Facts<Due> OfSites(Table<Due> dues) =>
        from due in dues.Rows where Placing.HasOwnZones(due.Step.Of) && due.Zone.Of != due.Step.Of from all in due.Step.Of.AllOf select new Due(due.Step, all, 0);

    [Rule]
    static Facts<Due> InZones(Table<Due> dues, Table<Takes> operands) =>
        from due in dues.Rows
        where Placing.HasOwnZones(due.Step.Of) && due.Zone.Of == due.Step.Of
        join operand in operands on due.Step equals operand.Of
        where !Lower.IsInline(operand.Is.Is.Do)
        from zone in Placing.ZoneFor(due.Step.Of, operand.Place)
        select new Due(operand.Is, zone, 0);

    // What both sides of a choice need is needed for the choice, and what a quantity needs is needed where that certainly is.

    [Rule]
    static Facts<Due> InBothSides(Table<Due> dues, Table<Due> others) =>
        from due in dues.Rows
        where due.Zone.Side == Side.First
        from q in due.Zone.Of
        from second in q.SecondOf
        join other in others.Rows on new { due.Step, Zone = second } equals new { other.Step, other.Zone }
        from all in q.AllOf
        select new Due(due.Step, all, 0);

    [Rule]
    static Facts<Due> AtHome(Table<Due> dues, Table<Site> sites) =>
        from due in dues.Rows
        where due.Zone.Side == Side.All
        from q in due.Zone.Of
        where due.Step.Of != q && !q.IsHoisted
        from home in q.Home
        join site in sites.Rows on new { Of = q, Zone = home } equals new { site.Of, site.Zone }
        select new Due(due.Step, home, site.At);
}

[Repeat(BoundedBy = "how deep zones are")]
static class Seeing
{
    [Rule] static Facts<Seen> Itself(Table<Due> dues) => from due in dues.Rows where due.Step.IsShared select new Seen(due.Step, due.Zone, due.At);

    [Rule] static Facts<SeenSite> SiteItself(Table<Site> sites) => from site in sites.Rows select new SeenSite(site.Of, site.Zone, site.At);

    /// <summary>The number of the effect that a zone begins with in the one that it is in.</summary>
    static int Entry(Ref<Zone> zone) => zone.Block is { } block ? block.From : 0;

    [Rule] static Facts<Seen> Outside(Table<Seen> all) => from one in all.Rows where one.Zone.Side != Side.All from outer in one.Zone.Outer select new Seen(one.Step, outer, Entry(one.Zone));

    [Rule] static Facts<SeenSite> SiteOutside(Table<SeenSite> all) => from one in all.Rows where one.Zone.Side != Side.All from outer in one.Zone.Outer select new SeenSite(one.Of, outer, Entry(one.Zone));

    [Rule]
    static Facts<Seen> AroundQuantity(Table<Seen> all, Table<SeenSite> sites) =>
        from one in all.Rows
        where one.Zone.Side == Side.All
        from q in one.Zone.Of
        from home in q.Home
        join site in sites.Rows on new { Of = q, Zone = home } equals new { site.Of, site.Zone }
        select new Seen(one.Step, home, site.At);

    [Rule]
    static Facts<SeenSite> SiteAroundQuantity(Table<SeenSite> all, Table<SeenSite> sites) =>
        from one in all.Rows
        where one.Zone.Side == Side.All
        from q in one.Zone.Of
        from home in q.Home
        join site in sites.Rows on new { Of = q, Zone = home } equals new { site.Of, site.Zone }
        select new SeenSite(one.Of, home, site.At);
}
