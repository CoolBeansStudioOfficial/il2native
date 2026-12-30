using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// Steps that look for rows of another relation by some keys: joins, and conditions that ask whether there are any or how many. If the keys are
// the first columns of a table of facts, rows are found by where those about each row begin, and among them by halves, because facts are kept
// in the order of their columns. Otherwise the rows are put into buckets by their keys. Either is done once, before the step runs.

// Joins that meet, see Join.Meets. Each of them, and the first, the near one, whose rows they meet, look for rows by the keys that are there
// before, in buckets whose rows are in the order of what the last keys are equal to. Where the near join begins, all these lists are met.

/// <summary>A join that meets, and the near one.</summary>
[Fact(Combine.Only)] public readonly partial record struct MetWith(Ref<Node> Far, Ref<Node> Near);

[Fact(Combine.Any)] public readonly partial record struct IsMeeting(Ref<Node> Near);

/// <summary>Which of the lists of its near join a join that meets has. That of the near one is 0.</summary>
[Fact(Combine.Sum)] public readonly partial record struct MetPlace(Ref<Node> Far, long Number);

/// <summary>How many lists are met where a near join begins.</summary>
[Fact(Combine.Sum)] public readonly partial record struct MetSides(Ref<Node> Near, long Number);

[Fact(Combine.Min)] public readonly partial record struct FirstMet(Ref<Node> Near, int Number);

/// <summary>Where the last key of a join that meets is.</summary>
[Fact(Combine.Max)] public readonly partial record struct LastKey(Ref<Node> Join, int Place);

/// <summary>What the rows that a join looks for are in the order of, where lists are met.</summary>
[Fact(Combine.Only)] public readonly partial record struct MetOrder(Ref<Node> User, Ref<Node> Key);

// Lists that stay. Where rows are only counted and an inner loop goes around the place where they are met, a list whose keys use nothing that
// the loop gives is the same for all its rows. If all lists but one are, they are given once before the loop, what they have in common is marked,
// and each row of the loop only looks the values of its own list up there.

/// <summary>The loop that goes around a step most closely: the step that opens it.</summary>
[Fact(Combine.Only)] public readonly partial record struct LoopBelow(Ref<Node> Step, Ref<Node> Loop);

/// <summary>That the keys by which a step looks for the list that it has where lists are met use what the loop around the meeting gives.</summary>
[Fact(Combine.Any)] public readonly partial record struct ListVaries(Ref<Node> User);

/// <summary>How many lists of a meeting vary, and which one, if it is one.</summary>
[Fact(Combine.Sum)] public readonly partial record struct VaryingLists(Ref<Node> Near, long Number);

/// <summary>That all lists but one of a near join stay while the loop around it goes on.</summary>
[Fact(Combine.Any)] public readonly partial record struct KeepsLists(Ref<Node> Near);

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(MetWith), typeof(IsMeeting), typeof(LastKey), typeof(OnlyCounted), typeof(Has), typeof(UsesVariable)], Rules = [typeof(Looping)])]
public static class KeptLists
{
    static bool IsLoop(Ref<Node> node) => Shaping.GoesOver(node.Kind) && !MetJoins.IsOfMeet(node);

    [Rule]
    static Facts<ListVaries> OfNear(Table<Node> nodes, Table<Inside> parts) =>
        from near in nodes.Rows
        where near.IsMeeting
        from loop in near.LoopBelow
        from input in loop.First
        join part in parts.Rows on near equals part.Of
        where part.Role == 2
        from variable in part.Part.UsesVariable
        where !input.Has.Contains(variable)
        select new ListVaries(near);

    [Rule]
    static Facts<ListVaries> OfFar(Table<MetWith> all, Table<Inside> parts) =>
        from one in all
        from loop in one.Near.LoopBelow
        from input in loop.First
        join part in parts.Rows on one.Far equals part.Of
        where part.Role == 2 && part.Place != (one.Far.LastKey ?? -1)
        from variable in part.Part.UsesVariable
        where !input.Has.Contains(variable)
        select new ListVaries(one.Far);

    [Rule] static Facts<VaryingLists> Near(Table<Node> nodes) => from near in nodes.Rows where near.IsMeeting && near.ListVaries select new VaryingLists(near, 1L);

    [Rule] static Facts<VaryingLists> Far(Table<MetWith> all) => from one in all where one.Far.ListVaries select new VaryingLists(one.Near, 1L);

    [Rule]
    static Facts<KeepsLists> Keeps(Table<Node> nodes) =>
        from near in nodes.Rows
        where near.OnlyCounted && near.VaryingLists == 1L
        from loop in near.LoopBelow
        select new KeepsLists(near);
}

// Which loop is around a step: the last step before it that goes over rows. Lists that are only counted are no loop, and lists that are met
// otherwise are one, which the near join opens.
[Repeat(BoundedBy = "how many steps a relation has")]
static class Looping
{
    static bool IsStep(Ref<Node> node) => Shaping.IsStep(node.Kind) && !MetJoins.Meets(node);

    [Rule]
    static Facts<LoopBelow> Plain(Table<Node> nodes) =>
        from node in nodes.Rows
        where IsStep(node)
        from below in node.First
        where Shaping.GoesOver(below.Kind) && !MetJoins.IsOfMeet(below)
        select new LoopBelow(node, below);

    [Rule]
    static Facts<LoopBelow> Met(Table<Node> nodes) =>
        from node in nodes.Rows
        where IsStep(node)
        from below in node.First
        where MetJoins.Meets(below)
        from near in below.MetWith
        where !near.OnlyCounted
        select new LoopBelow(node, near);

    [Rule]
    static Facts<LoopBelow> PastCounted(Table<Node> nodes) =>
        from node in nodes.Rows
        where IsStep(node)
        from below in node.First
        where MetJoins.Meets(below)
        from near in below.MetWith
        where near.OnlyCounted
        from loop in near.LoopBelow
        select new LoopBelow(node, loop);

    [Rule]
    static Facts<LoopBelow> Past(Table<Node> nodes) =>
        from node in nodes.Rows
        where IsStep(node)
        from below in node.First
        where !Shaping.GoesOver(below.Kind)
        from loop in below.LoopBelow
        select new LoopBelow(node, loop);
}

/// <summary>Rows that a step looks for.</summary>
/// <param name="Number">Which of them, if the step looks for several.</param>
[Fact(Combine.Any)] public readonly partial record struct Seek(Ref<Node> User, int Number, Ref<Node> Relation);

/// <summary>A key by which it does: an expression over those rows.</summary>
[Fact(Combine.Any)] public readonly partial record struct SideKey(Ref<Seek> Side, int Place, Ref<Node> Key);

[Fact(Combine.Sum)] public readonly partial record struct KeysOfSide(Ref<Seek> Side, long Number);

/// <summary>How many words all keys together have.</summary>
[Fact(Combine.Sum)] public readonly partial record struct WordsOfSide(Ref<Seek> Side, long Number);

/// <summary>That one of the keys is a column of a table of facts whose rows these are.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsKeyed(Ref<Seek> Side, int Column);

/// <summary>How many of the first columns are keys, of as many as there are keys.</summary>
[Fact(Combine.Sum)] public readonly partial record struct FirstKeyed(Ref<Seek> Side, long Number);

/// <summary>That the rows are found in the order of their table.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSearched(Ref<Seek> Side);

/// <summary>
/// That a list that is met is in its table as it is: the keys that are there before are the table's first columns, and the next one is what the lists are met by. Then no list is made, and the rows of
/// the keys are searched for as those of any join are.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct IsMetInOrder(Ref<Seek> Side);

/// <summary>That what a relation has are rows of a table, whoever needs them.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOfTable(Ref<Node> Relation);

/// <param name="ByBuckets">Whether they must be put into buckets even if they are in the order of their table. See <see cref="Meeting.MustHaveBuckets"/>.</param>
[Fact(Combine.Min)] public readonly partial record struct FirstSameSide(int Rows, bool ByBuckets, Ref<SideOfStep> Side);

/// <summary>That a step looks for the same rows by the same keys as one before it.</summary>
[Fact(Combine.Any)] public readonly partial record struct SameSide(Ref<Node> User, int Number, Ref<Node> First, int FirstNumber);

/// <summary>That the buckets of a side are those that another step, the first to look for the same rows, has put them into.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsesBucketsOf(Ref<Node> User, int Number, Ref<Node> First, int FirstNumber);

/// <summary>That another step has put the rows into buckets.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsSharedSide(Ref<Seek> Side);

/// <summary>That a join may leave out rows that it goes over.</summary>
[Fact(Combine.Any)] public readonly partial record struct MeetsSome(Ref<Node> Join);

/// <summary>The same for one that looks for rows of its first side.</summary>
[Fact(Combine.Any)] public readonly partial record struct MeetsSomeOfFirst(Ref<Node> Join);

/// <summary>That a side is looked for in a repeat. The other side of a join may only ever be come from.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsLookedFor(Ref<Seek> Side);

/// <summary>That a route may leave out rows after the last step that goes over others.</summary>
[Fact(Combine.Any)] public readonly partial record struct LeavesOutLast(Ref<Node> Relation);

/// <summary>Rows that are put into buckets for a step.</summary>
/// <param name="Place">The place of the first command for that. The next one is that after it.</param>
/// <param name="From">What the route of the rows begins with, or the rows themselves if they are stored.</param>
/// <param name="Words">How many words the keys have.</param>
/// <param name="Ordered">1 if lists are met: the word that the rows are put in order by comes after those of the keys. 2 if the table has them so, and only that word is needed.</param>
[Fact(Combine.Any)] public readonly partial record struct Bucketing(Ref<Partition> In, int Step, int Place, Ref<Seek> Side, Ref<Node> From, int Words, int Ordered, Ref<Owner> Rule);

/// <summary>That a step needs the rows that are found with some keys, or how many they are, and does not only ask whether there is one.</summary>
[Fact(Combine.Any)] public readonly partial record struct NeedsRowsOf(Ref<Seek> Side);

/// <summary>Buckets whose rows must be in order, because a join that looks in them makes pairs in order.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsOrderedBucket(Ref<Partition> In, int Step, int Place);

/// <summary>For whoever records what kernels do: what the rows are that a step looks for, and how it finds them.</summary>
/// <summary>How rows that are in order are found by the values of their first columns.</summary>
public enum Finding
{
    /// <summary>By one value: the table has where the rows of each begin, and how many there are.</summary>
    Directly,

    /// <summary>By more: the ones after the first are searched for among those rows, by halves.</summary>
    ByHalves,

    /// <summary>By so many that there is one row at most.</summary>
    ByHalvesForOne,
}

[Fact(Combine.Any)] public readonly partial record struct SearchedBy(Ref<Node> User, int Number, Finding How);

[Fact(Combine.Any)] public readonly partial record struct SideRows(Ref<Owner> Rule, Ref<Node> User, int Number, Ref<Node> From, bool IsSearched);

/// <summary>What is still to be done with a row of them that was found.</summary>
[Fact(Combine.Any)] public readonly partial record struct SideStep(Ref<Node> User, int Number, Ref<Node> Step);

/// <summary>The last of the joins that meet a near one.</summary>
[Fact(Combine.Max)] public readonly partial record struct TopMet(Ref<Node> Near, int Number);

/// <summary>That something after the lists are met uses what the rows of one of them have.</summary>
[Fact(Combine.Any)] public readonly partial record struct UsesMetRows(Ref<Node> Near);

/// <summary>Rules whose rows are gathered before they make facts.</summary>
[Fact(Combine.Any)] public readonly partial record struct Gathers(Ref<Owner> Rule);

/// <summary>
/// Lists whose rows are only counted: nothing uses them, and the rule adds what it makes of each to a sum, so all rows with a value add as much
/// as one, so many times over. No row of the lists is gone over then, which is what a count by hand does.
/// </summary>
[Fact(Combine.Any)] public readonly partial record struct OnlyCounted(Ref<Node> Near);

[Stage(Reads = [typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Declared), typeof(Field), typeof(Typed), typeof(Name), typeof(Has), typeof(NeededAfter)], Rules = [typeof(MetChains)])]
public static class MetJoins
{
    /// <summary>Whether a step is a join that meets.</summary>
    internal static bool Meets(Ref<Node> node) => node.Kind == NodeKind.Join && node.Operator == 1;

    /// <summary>Whether lists are met for a join: it meets, or others meet it.</summary>
    internal static bool IsOfMeet(Ref<Node> node) => Meets(node) || node.IsMeeting;

    [Rule] static Facts<IsMeeting> Near(Table<MetWith> all) => from one in all select new IsMeeting(one.Near);

    [Rule] static Facts<MetPlace> Itself(Table<MetWith> all) => from one in all select new MetPlace(one.Far, 1L);

    [Rule]
    static Facts<MetPlace> Before(Table<MetWith> all, Table<MetWith> others) =>
        from one in all join other in others on one.Near equals other.Near where other.Far.Number < one.Far.Number select new MetPlace(one.Far, 1L);

    [Rule] static Facts<FirstMet> First(Table<MetWith> all) => from one in all select new FirstMet(one.Near, one.Far.Number);

    [Rule] static Facts<MetSides> Far(Table<MetWith> all) => from one in all select new MetSides(one.Near, 1L);

    [Rule] static Facts<MetSides> OfNear(Table<MetWith> all) => from one in all where one.Far.Number == one.Near.FirstMet select new MetSides(one.Near, 1L);

    [Rule] static Facts<TopMet> Top(Table<MetWith> all) => from one in all select new TopMet(one.Near, one.Far.Number);

    [Rule]
    static Facts<UsesMetRows> ByRowsOfFar(Table<MetWith> all, Table<MetWith> others, Table<Inside> parts) =>
        from one in all
        join other in others on one.Near equals other.Near
        where one.Far.Number == one.Near.TopMet
        join part in parts.Rows on other.Far equals part.Of
        where part.Role == 1
        from variable in part.Part.Has
        where one.Far.NeededAfter.Contains(variable)
        select new UsesMetRows(one.Near);

    [Rule]
    static Facts<UsesMetRows> ByRowsOfNear(Table<MetWith> all, Table<Inside> parts) =>
        from one in all
        where one.Far.Number == one.Near.TopMet
        join part in parts.Rows on one.Near equals part.Of
        where part.Role == 1
        from variable in part.Part.Has
        where one.Far.NeededAfter.Contains(variable)
        select new UsesMetRows(one.Near);

    [Rule]
    static Facts<Gathers> Gathering(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind == NodeKind.Group || node.Kind == NodeKind.Number || node.Kind == NodeKind.RunningTotal select new Gathers(node.Owner);

    static bool IsSum(Ref<Declared> fact) => fact.Combine == Combining.Sum && fact.Columns.At(fact.Keys) is { } value && value.Type.Form == TypeForm.Primitive && value.Type.Primitive == Primitive.I64;

    [Rule]
    static Facts<OnlyCounted> Tallied(Table<MetWith> all) =>
        from one in all
        where !one.Near.UsesMetRows && !one.Near.Owner.Gathers && !one.Near.Owner.In.IsRepeat
        from output in one.Near.Owner.Root.Second
        where output.Kind == NodeKind.Emit
        from fact in output.Declared
        where IsSum(fact)
        select new OnlyCounted(one.Near);

    [Rule] static Facts<LastKey> Last(Table<Inside> parts) => from part in parts.Rows where Meets(part.Of) && part.Role == 3 select new LastKey(part.Of, part.Place);

    [Rule]
    static Facts<MetOrder> OfFar(Table<MetWith> all, Table<Inside> parts) =>
        from one in all
        join part in parts.Rows on one.Far equals part.Of
        where part.Role == 3 && part.Place == one.Far.LastKey
        select new MetOrder(one.Far, part.Part);

    // The key of the near join's rows is what those that meet it look for, which is the same for all of them.
    [Rule]
    static Facts<MetOrder> OfNearOne(Table<MetWith> all, Table<Inside> parts) =>
        from one in all
        where one.Far.Number == one.Near.FirstMet
        join part in parts.Rows on one.Far equals part.Of
        where part.Role == 2 && part.Place == one.Far.LastKey
        select new MetOrder(one.Near, part.Part);
}

[Repeat(BoundedBy = "how many joins follow each other")]
static class MetChains
{
    [Rule]
    static Facts<MetWith> Near(Table<Node> nodes) =>
        from far in nodes.Rows where MetJoins.Meets(far) from below in far.First where !MetJoins.Meets(below) select new MetWith(far, below);

    [Rule]
    static Facts<MetWith> Further(Table<Node> nodes) =>
        from far in nodes.Rows where MetJoins.Meets(far) from below in far.First from near in below.MetWith select new MetWith(far, near);
}

[Stage(Reads = [typeof(MetWith), typeof(IsMeeting), typeof(LastKey), typeof(MetOrder), typeof(KeepsLists),
    typeof(Partition), typeof(OwnerIn), typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(TypeColumn), typeof(SideOfStep), typeof(Slot),
    typeof(RouteOf), typeof(RouteFrom), typeof(LastOver), typeof(LeavesOut), typeof(DividedRepeat), typeof(GrownFact), typeof(StillGrows), typeof(IsKnownBefore), typeof(IsInForeign), typeof(RunsInRounds), typeof(ComesFrom), typeof(ComesFromSecond), typeof(IsPaired), typeof(IsOrderedJoin)], Rules = [typeof(OfTables)])]
public static class Meeting
{
    /// <summary>Which side a part of a step is, or -1.</summary>
    static int SideOf(NodeKind kind, int role) => kind is NodeKind.Join or NodeKind.Exists or NodeKind.Fewer && role == 1 ? 0 : kind == NodeKind.Fewer && role == 4 ? 1 : -1;

    [Rule] static Facts<Seek> Sides(Table<Inside> parts) => from part in parts.Rows where SideOf(part.Of.Kind, part.Role) >= 0 select new Seek(part.Of, SideOf(part.Of.Kind, part.Role), part.Part);

    // Where a rule comes to a join from its second side, it looks for rows of the first.
    [Rule] static Facts<Seek> Turned(Table<ComesFromSecond> ways) => from way in ways from first in way.Join.First select new Seek(way.Join, 1, first);

    /// <summary>Which part of a step has the keys of a side.</summary>
    static int RoleOfKeys(Ref<Seek> side) => side.User.Kind == NodeKind.Join ? 3 - side.Number : 3 + 3 * side.Number;

    [Rule]
    static Facts<SideKey> Keys(Table<Seek> sides, Table<Inside> parts) =>
        from side in sides.Rows
        join part in parts.Rows on new { Of = side.User, Role = RoleOfKeys(side) } equals new { part.Of, part.Role }
        where part.Place != (side.User.LastKey ?? -1)
        select new SideKey(side, part.Place, part.Part);

    [Rule] static Facts<KeysOfSide> CountKeys(Table<SideKey> keys) => from key in keys select new KeysOfSide(key.Side, 1);

    [Rule]
    static Facts<WordsOfSide> CountWords(Table<SideKey> keys, Table<TypeColumn> columns) =>
        from key in keys from type in key.Key.Type join column in columns.Rows on type equals column.Type select new WordsOfSide(key.Side, column.As == Stored.Wide ? 2 : 1);

    // Which rows are found in their order.

    static bool IsInOrder(Ref<Declared> table) =>
        table.IsFact && table.Nesting == 0 && table.Limit == 0 && table.Columns.At(0) is { } first && first.Type.Form == TypeForm.Ref;

    [Rule]
    static Facts<IsKeyed> Columns(Table<SideKey> keys) =>
        from key in keys
        where key.Key.Kind == NodeKind.ColumnOf && !key.Side.Relation.IsKnownBefore && key.Side.Relation.LastOver is null
        from first in key.Side.Relation.RouteFrom
        where first.Kind == NodeKind.Scan && !first.StillGrows && key.Key.First == first.First
        from table in first.Declared
        where IsInOrder(table)
        from field in table.Columns.Rows
        where field.Name == key.Key.Name
        select new IsKeyed(key.Side, table.Columns.IndexOf(field) ?? 0);

    [Rule] static Facts<FirstKeyed> CountColumns(Table<IsKeyed> keyed) => from one in keyed where one.Column < one.Side.KeysOfSide select new FirstKeyed(one.Side, 1);

    /// <summary>Whether the lists that are met with that of a join, and its own, are given anew each time. One that is no near join has one.</summary>
    static bool GivesAnew(Ref<Node> join) => join.MetWith is { } near ? !near.KeepsLists : !join.KeepsLists;

    // Lists that stay are given where the loop around them begins, which is before anything is searched for.
    [Rule]
    static Facts<IsMetInOrder> MetAsItIs(Table<Seek> sides) =>
        from side in sides.Rows
        where MetJoins.IsOfMeet(side.User) && side.Number == 0 && side.Relation.Kind == NodeKind.Scan && !side.Relation.StillGrows && side.KeysOfSide > 0 && side.FirstKeyed == side.KeysOfSide
        where GivesAnew(side.User)
        from order in side.User.MetOrder
        where order.Kind == NodeKind.ColumnOf && order.First == side.Relation.First
        from table in side.Relation.Declared
        where IsInOrder(table)
        from field in table.Columns.Rows
        where field.Name == order.Name && (table.Columns.IndexOf(field) ?? -1) == side.KeysOfSide
        select new IsMetInOrder(side);

    static int MostKeys(Ref<Declared> table) => table.Combine == Combining.Union ? table.Columns.Count : table.Keys;

    // Whether there are any is asked of the table itself, or in a bucket that has only rows that meet their conditions.
    [Rule]
    static Facts<IsSearched> Searched(Table<Seek> sides) =>
        from side in sides.Rows
        where side.KeysOfSide > 0 && side.FirstKeyed == side.KeysOfSide && (side.User.Kind != NodeKind.Exists || side.Relation.Kind == NodeKind.Scan) && (!MetJoins.IsOfMeet(side.User) || side.IsMetInOrder)
        from first in side.Relation.RouteFrom
        from table in first.Declared
        where side.KeysOfSide <= MostKeys(table)
        select new IsSearched(side);

    [Rule]
    static Facts<SearchedBy> Ways(Table<Seek> sides) =>
        from side in sides.Rows
        where side.IsSearched
        from first in side.Relation.RouteFrom
        from table in first.Declared
        select new SearchedBy(side.User, side.Number, side.KeysOfSide == 1 ? Finding.Directly : side.KeysOfSide == MostKeys(table) ? Finding.ByHalvesForOne : Finding.ByHalves);

    /// <summary>Rows that meet conditions are found in the order of their table by all but those who only ask whether there are any. So these share with each other alone.</summary>
    internal static bool MustHaveBuckets(Ref<Seek> side) => side.User.Kind == NodeKind.Exists && side.Relation.Kind != NodeKind.Scan;

    [Rule]
    static Facts<FirstSameSide> FirstOfSame(Table<SideOfStep> all, Table<Seek> sides) =>
        from one in all.Rows
        join side in sides.Rows on new { one.User, one.Number } equals new { side.User, side.Number }
        where side.Relation.IsOfTable
        select new FirstSameSide(one.Rows, MustHaveBuckets(side), one);

    [Rule]
    static Facts<SameSide> Same(Table<SideOfStep> all, Table<FirstSameSide> firsts, Table<Seek> sides) =>
        from one in all.Rows
        join side in sides.Rows on new { one.User, one.Number } equals new { side.User, side.Number }
        where side.Relation.IsOfTable
        join first in firsts on new { one.Rows, ByBuckets = MustHaveBuckets(side) } equals new { first.Rows, first.ByBuckets }
        where first.Side != one
        select new SameSide(one.User, one.Number, first.Side.User, first.Side.Number);

    [Rule]
    static Facts<IsSharedSide> Shared(Table<Seek> sides, Table<SameSide> same) =>
        from side in sides.Rows
        join one in same on new { side.User, side.Number } equals new { one.User, one.Number }
        join first in sides.Rows on new { User = one.First, Number = one.FirstNumber } equals new { first.User, first.Number }
        where !first.IsSearched
        select new IsSharedSide(side);

    [Rule]
    static Facts<UsesBucketsOf> Theirs(Table<SameSide> same, Table<Seek> sides) =>
        from one in same
        join first in sides.Rows on new { User = one.First, Number = one.FirstNumber } equals new { first.User, first.Number }
        where !first.IsSearched
        select new UsesBucketsOf(one.User, one.Number, one.First, one.FirstNumber);

    [Rule] static Facts<IsGivenOn> GivenOn(Table<SameSide> same) => from one in same select new IsGivenOn(one.First);

    // What is left out.

    [Rule]
    static Facts<MeetsSome> Meets(Table<Seek> sides) => from side in sides.Rows where side.User.Kind == NodeKind.Join && side.Number == 0 && (!side.IsSearched || side.IsMetInOrder || side.Relation.LeavesOut) select new MeetsSome(side.User);

    [Rule]
    static Facts<MeetsSomeOfFirst> MeetsOfFirst(Table<Seek> sides) =>
        from side in sides.Rows where side.User.Kind == NodeKind.Join && side.Number == 1 && (!side.IsSearched || side.Relation.LeavesOut) select new MeetsSomeOfFirst(side.User);

    [Rule]
    static Facts<LeavesOutLast> Leaving(Table<Node> nodes) =>
        from node in nodes.Rows where node.LeavesOut from step in node.RouteOf where Shaping.Tests(step.Kind) && Shaping.IsAfter(step, node.LastOver) select new LeavesOutLast(node);

    [Rule] static Facts<LeavesOutLast> LeavingLast(Table<Node> nodes) => from node in nodes.Rows from step in node.LastOver where step.MeetsSome select new LeavesOutLast(node);

    // For the kernels.

    /// <summary>Whether the rows are stored first, because a step of theirs goes over others.</summary>
    static bool IsStored(Ref<Seek> side) => side.Relation.IsKnownBefore || side.Relation.LastOver is not null;

    [Rule]
    static Facts<SideRows> Rows(Table<Seek> sides) =>
        from side in sides.Rows from first in side.Relation.RouteFrom select new SideRows(side.User.Owner, side.User, side.Number, IsStored(side) ? side.Relation : first, side.IsSearched);

    [Rule] static Facts<SideStep> Steps(Table<Seek> sides) => from side in sides.Rows where !IsStored(side) from step in side.Relation.RouteOf select new SideStep(side.User, side.Number, step);

    // Buckets.

    /// <summary>For a list that is met as it is: only the word that it is in the order of is made, and nothing is put into buckets.</summary>
    const int AsItIs = 2;

    [Rule]
    static Facts<Bucketing> Buckets(Table<OwnerIn> rules, Table<Seek> sides) =>
        from one in rules.Rows
        join side in sides.Rows on one.Rule equals side.User.Owner
        where (side.IsMetInOrder || (!side.IsSearched && !side.IsSharedSide)) && (!one.In.RunsInRounds.Contains(one.Rule.In) || side.User.IsInForeign) && !(one.IsPaired && one.Rule.Root.First == side.User && !side.User.IsGivenOn)
        from first in side.Relation.RouteFrom
        select new Bucketing(one.In, one.Step, Times.Of(side.User.Number, 2 * side.Number), side, IsStored(side) ? side.Relation : first, (int)side.WordsOfSide, side.IsMetInOrder ? AsItIs : MetJoins.IsOfMeet(side.User) ? 1 : 0, one.Rule);

    // In a repeat.

    // What is known before is come to from its first side.
    [Rule]
    static Facts<IsLookedFor> ByAll(Table<Seek> sides) =>
        from side in sides.Rows
        where side.User.Owner.In.IsRepeat && !(side.User.Kind == NodeKind.Join && side.Number == 1) && !side.User.StillGrows && !side.User.IsInForeign
        select new IsLookedFor(side);

    [Rule]
    static Facts<IsLookedFor> FromNew(Table<Seek> sides) =>
        from side in sides.Rows
        from leaf in side.User.ComesFrom
        where side.User.ComesFromSecond.Contains(leaf) == (side.User.Kind == NodeKind.Join && side.Number == 1)
        select new IsLookedFor(side);

    [Rule]
    static Facts<Bucketing> BucketsOfRepeats(Table<DividedRepeat> repeats, Table<Seek> sides) =>
        from repeat in repeats.Rows
        join side in sides.Rows on repeat.Rules equals side.User.Owner.In
        where side.IsLookedFor && !side.IsSearched && !side.Relation.StillGrows
        from first in side.Relation.RouteFrom
        select new Bucketing(
            repeat.In, repeat.Step, Times.Of(side.User.Number, 2 * side.Number), side, IsStored(side) ? side.Relation : first, (int)side.WordsOfSide, 0, side.User.Owner);

    [Rule]
    static Facts<Running> Storing(Table<Bucketing> all) =>
        from one in all
        select new Running(
            one.In, new Time(one.Step, one.Place, 0), 0, CommandKind.Apply, LeavesSome(one) ? KernelForm.Some : KernelForm.Each, Routing.BodyAt(one.Place), Labels.RowsOf(one.From), null,
            IsStored(one.Side) ? null : Shaping.RouteOrNone(one.Side.Relation), one.From, Purpose.Keys, one.Side.User, one.Side.Number);

    /// <summary>Whether some of the rows are left out of the buckets.</summary>
    static bool LeavesSome(Bucketing one) => !IsStored(one.Side) && one.Side.Relation.LeavesOut;

    /// <summary>The bucket comes after the words. The CPU chooses buckets when it runs, and only asks which rows are left out.</summary>
    [Rule]
    static Facts<Argument> KeysWritten(Table<Bucketing> all) =>
        from one in all
        from slot in one.In.Slots.Part(1, one.Words + Math.Min(one.Ordered, 1) + (one.In.Target != Target.Cpu || LeavesSome(one) ? 1 : 0)).Rows
        select new Argument(one.In, new Time(one.Step, one.Place, 0), Parameter.ApplyWrites, 0, 0, slot.Number, Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Command> Gathering(Table<Bucketing> all) => from one in all where one.Ordered != AsItIs select new Command(one.In, new Time(one.Step, one.Place + 1, 0), one.In.Target == Target.Cpu ? CommandKind.Lookup : CommandKind.Gather, one.Rule);

    static Handed ArgumentOf(int place, int words, Label rows, int number) => number switch
    {
        0 => Hand.Column(new Label(Parameter.ApplyWrites, place, words + 1)),
        1 => Hand.Column(Labels.RowNumber()),
        2 or 3 => Hand.Count(rows),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<Argument> Gathered(Table<Bucketing> all) =>
        from one in all
        where one.In.Target != Target.Cpu
        from slot in one.In.Slots.Part(0, 6).Rows
        select new Argument(
            one.In, new Time(one.Step, one.Place + 1, 0), Parameter.GatherKey + slot.Number, 0, 0, 0, ArgumentOf(one.Place, one.Words, Labels.RowsOf(one.From), slot.Number), null);

    [Rule]
    static Facts<IsOrderedBucket> OrderedOwn(Table<Bucketing> all, Table<IsOrderedJoin> joins) =>
        from one in all where one.Side.Number == 0 join join_ in joins on new { one.In, Join = one.Side.User } equals new { join_.In, join_.Join } select new IsOrderedBucket(one.In, one.Step, one.Place);

    // The buckets that another step made for the same rows are the ones that are looked in.
    [Rule]
    static Facts<IsOrderedBucket> OrderedShared(Table<Bucketing> all, Table<SameSide> same, Table<IsOrderedJoin> joins) =>
        from one in all
        join other in same on new { User = one.Side.User, one.Side.Number } equals new { User = other.First, Number = other.FirstNumber }
        where other.Number == 0
        join join_ in joins on new { one.In, Join = other.User } equals new { join_.In, join_.Join }
        select new IsOrderedBucket(one.In, one.Step, one.Place);

    [Rule]
    static Facts<Argument> GatheredInOrder(Table<IsOrderedBucket> all) =>
        // Only a card is told: a processor's Lookup lists the rows of each bucket in their order as it is.
        from one in all
        where one.In.Target != Target.Cpu
        from slot in one.In.Slots.Part(0, 1).Rows
        select new Argument(one.In, new Time(one.Step, one.Place + 1, 0), Parameter.GatherInOrder + slot.Number, 0, 0, 0, Hand.Flag(true), null);

    [Rule] static Facts<NeedsRowsOf> OwnRows(Table<Bucketing> all) => from one in all where one.Side.User.Kind != NodeKind.Exists select new NeedsRowsOf(one.Side);

    [Rule]
    static Facts<NeedsRowsOf> SharedRows(Table<Bucketing> all, Table<SameSide> same) =>
        from one in all
        join other in same on new { User = one.Side.User, one.Side.Number } equals new { User = other.First, Number = other.FirstNumber }
        where other.User.Kind != NodeKind.Exists
        select new NeedsRowsOf(one.Side);

    // Where one match is as good as all, rows that share a key may be one row of a table.
    [Rule]
    static Facts<Argument> OnlyAsked(Table<Bucketing> all) =>
        from one in all
        where one.In.Target == Target.Cpu && one.Ordered != AsItIs && !one.Side.NeedsRowsOf
        from slot in one.In.Slots.Part(0, 1).Rows
        select new Argument(one.In, new Time(one.Step, one.Place + 1, 0), Parameter.LookupIsAsked + slot.Number, 0, 0, 0, Hand.Flag(true), null);

    static Handed LookedUp(Bucketing one, int number) => number switch
    {
        0 => LeavesSome(one) ? Hand.Column(new Label(Parameter.ApplyWrites, one.Place, one.Words + one.Ordered + 1)) : Hand.Column(Labels.RowNumber()),
        2 => Hand.Count(Labels.RowsOf(one.From)),
        _ => Hand.NewColumn(Stored.Narrow),
    };

    [Rule]
    static Facts<Argument> LookedUpBy(Table<Bucketing> all) =>
        from one in all
        where one.In.Target == Target.Cpu && one.Ordered != AsItIs
        from slot in one.In.Slots.Part(0, 5).Rows
        where slot.Number != 1
        select new Argument(one.In, new Time(one.Step, one.Place + 1, 0), Parameter.LookupLeft + slot.Number, 0, 0, 0, LookedUp(one, slot.Number), null);

    [Rule]
    static Facts<Argument> OrderedBy(Table<Bucketing> all) =>
        from one in all
        where one.In.Target == Target.Cpu && one.Ordered == 1
        from slot in one.In.Slots.Part(0, 2).Rows
        select new Argument(
            one.In, new Time(one.Step, one.Place + 1, 0), Parameter.LookupOrder + slot.Number, 0, 0, 0,
            slot.Number == 0 ? Hand.Column(new Label(Parameter.ApplyWrites, one.Place, one.Words + 1)) : Hand.NewColumn(Stored.Narrow), null);

    [Rule]
    static Facts<Argument> WordsLookedUp(Table<Bucketing> all) =>
        from one in all
        where one.In.Target == Target.Cpu && one.Ordered != AsItIs
        from slot in one.In.Slots.Part(1, one.Words).Rows
        select new Argument(one.In, new Time(one.Step, one.Place + 1, 0), Parameter.LookupWords, 0, 0, slot.Number, Hand.Column(new Label(Parameter.ApplyWrites, one.Place, slot.Number)), null);
}

[Repeat(BoundedBy = "how many steps a relation has")]
static class OfTables
{
    [Rule] static Facts<IsOfTable> Itself(Table<Node> nodes) => from node in nodes.Rows where node.Kind == NodeKind.Scan select new IsOfTable(node);

    [Rule]
    static Facts<IsOfTable> Further(Table<Node> nodes) =>
        from node in nodes.Rows where node.Kind is NodeKind.Filter or NodeKind.Let or NodeKind.Present from input in node.First where input.IsOfTable select new IsOfTable(node);
}
