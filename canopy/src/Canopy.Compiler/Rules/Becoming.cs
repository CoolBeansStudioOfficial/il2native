using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

/// <summary>A quantity that has to be there: for something recorded, or for a node in a setting.</summary>
/// <param name="Piece">0 for the value of the node. Others are only on the way to it.</param>
[Fact(Combine.Any)] public readonly partial record struct Forming(
    Ref<Recorded>? Of, Ref<Setting>? In, Ref<Node>? Node, int Piece,
    Ref<Body> Body, QuantityKind Form, Ref<Shape>? Shape, int Size, Primitive Kind, int Number, Ref<Kept>? Kept, Ref<FactPlace>? Place, Ref<Name>? Said, Ref<Effect>? Pin,
    Ref<Quantity>? A, Ref<Quantity>? B, Ref<Quantity>? C);

/// <summary>The quantity that something recorded is.</summary>
[Fact(Combine.Only)] public readonly partial record struct Stands(Ref<Recorded> Of, Ref<Quantity> Is);

/// <summary>The quantity that a node is in a setting, or a piece of it.</summary>
[Fact(Combine.Only)] public readonly partial record struct Valued(Ref<Setting> In, Ref<Node> Node, int Piece, Ref<Quantity> Is);

/// <summary>The first parts of a node as one list, by how many they are.</summary>
[Fact(Combine.Only)] public readonly partial record struct Chained(Ref<Setting> In, Ref<Node> Node, int Count, Ref<Quantity> Is);

/// <summary>When a quantity was first said. What it is made of was said before. Lines that nothing else puts in an order have this one.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstSaid(Ref<Quantity> Of, long Number);

/// <summary>How many operands an effect has that takes any number of them.</summary>
[Fact(Combine.Only)] public readonly partial record struct Listing(Ref<Effect> Of, int Count);

/// <summary>Finds which quantities there are.</summary>
[Stage(
    Reads = [
        typeof(Slot), typeof(Digits), typeof(SaidBody), typeof(SaidBlock), typeof(SaidEffect), typeof(LeafKind), typeof(Shape), typeof(KeptColumn), typeof(Kept), typeof(FactPlace), typeof(Recorded),
        typeof(Node), typeof(Inside), typeof(Owner), typeof(Together), typeof(Typed), typeof(Field), typeof(Declared), typeof(Name), typeof(byte),
        typeof(SaidSetting), typeof(SaidStanding), typeof(SaidDefinition), typeof(SaidRow), typeof(Placement), typeof(PlacedColumn), typeof(SaidPlacement), typeof(SaidCallee), typeof(SaidGrowing), typeof(TypeShape), typeof(FieldPlace),
        typeof(Body), typeof(Block), typeof(Effect), typeof(Setting), typeof(IsBody), typeof(IsBlock), typeof(IsEffect), typeof(IsSetting), typeof(Defines), typeof(CallsTo), typeof(LooksAt),
        typeof(LaidOut), typeof(FieldFrom), typeof(PartCount), typeof(IsGivenIn), typeof(IsOwnIn), typeof(SeenAt), typeof(NeededIn)],
    Rules = [typeof(Becoming)])]
public static class Quantities
{
    [Rule]
    static Facts<Holds> OfEffects(Table<SaidEffect> all) =>
        from one in all.Rows
        from effect in one.IsEffect
        from slot in effect.Block.Body.All.Slots.Part(0, 4).Rows
        from said in slot.Number switch { 0 => one.A, 1 => one.B, 2 => one.C, _ => one.D }
        from q in said.Stands
        select new Holds(effect, slot.Number, q);

    [Rule] static Facts<Listing> Lists(Table<Holds> all) => from one in all where one.Place == 0 && Lower.TakesList(one.Of.Do) select new Listing(one.Of, one.Is.Size);

    [Rule] static Facts<FirstSaid> OfRecorded(Table<Recorded> all) => from one in all.Rows where one.In is null from q in one.Stands select new FirstSaid(q, (long)one.Order << 34);

    // What something is made of is less deep. After that comes the order of the plan.
    [Rule]
    static Facts<FirstSaid> OfNodes(Table<Valued> all) => from one in all select new FirstSaid(one.Is, ((long)one.In.Order << 34) + ((long)one.Is.Nesting << 22) + one.Node.Number);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Becoming
{
    /// <summary>More words than any value has.</summary>
    const int MostSize = 1 << 30;

    // What C# recorded.

    static Ref<Effect>? PinOf(Ref<Recorded> one) => one.Pin is { } pin ? pin.IsEffect : null;

    [Rule]
    static Facts<Forming> OfNothing(Table<Recorded> all) =>
        from one in all.Rows
        where one.In is null && one.A is null && one.B is null && one.C is null
        from body in one.Body.IsBody
        select new Forming(one, null, null, 0, body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, PinOf(one), null, null, null);

    [Rule]
    static Facts<Forming> OfOne(Table<Recorded> all) =>
        from one in all.Rows
        where one.B is null && one.C is null
        from body in one.Body.IsBody
        from part in one.A from a in part.Stands
        select new Forming(one, null, null, 0, body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, PinOf(one), a, null, null);

    [Rule]
    static Facts<Forming> OfTwo(Table<Recorded> all) =>
        from one in all.Rows
        where one.C is null
        from body in one.Body.IsBody
        from first in one.A from second in one.B from a in first.Stands from b in second.Stands
        select new Forming(one, null, null, 0, body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, PinOf(one), a, b, null);

    [Rule]
    static Facts<Forming> OfThree(Table<Recorded> all) =>
        from one in all.Rows
        from body in one.Body.IsBody
        from first in one.A from second in one.B from third in one.C from a in first.Stands from b in second.Stands from c in third.Stands
        select new Forming(one, null, null, 0, body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, PinOf(one), a, b, c);

    // Which row a quantity is.

    [Rule]
    static Facts<Quantity> Made(Table<Forming> all) =>
        from one in all select new Quantity(one.Body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, one.Pin, one.A, one.B, one.C);

    [Rule]
    static Facts<Stands> Found(Table<Forming> all, Table<Quantity> quantities) =>
        from one in all
        from of in one.Of
        join q in quantities.Rows
            on new { one.Body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, one.Pin, one.A, one.B, one.C }
            equals new { q.Body, q.Form, q.Shape, q.Size, q.Kind, q.Number, q.Kept, q.Place, q.Said, q.Pin, q.A, q.B, q.C }
        select new Stands(of, q);

    [Rule]
    static Facts<Valued> Evaluated(Table<Forming> all, Table<Quantity> quantities) =>
        from one in all
        from setting in one.In
        from node in one.Node
        join q in quantities.Rows
            on new { one.Body, one.Form, one.Shape, one.Size, one.Kind, one.Number, one.Kept, one.Place, one.Said, one.Pin, one.A, one.B, one.C }
            equals new { q.Body, q.Form, q.Shape, q.Size, q.Kind, q.Number, q.Kept, q.Place, q.Said, q.Pin, q.A, q.B, q.C }
        select new Valued(setting, node, one.Piece, q);

    [Rule]
    static Facts<Stands> Asked(Table<Recorded> all, Table<Valued> values) =>
        from one in all.Rows
        from said in one.In from setting in said.IsSetting
        from node in one.Node
        join value in values on new { In = setting, Node = node, Piece = 0 } equals new { value.In, value.Node, value.Piece }
        select new Stands(one, value.Is);

    // Variables.

    [Rule] static Facts<Valued> Given(Table<SaidStanding> all) => from one in all.Rows from setting in one.In.IsSetting from q in one.Is.Stands select new Valued(setting, one.Node, 0, q);

    [Rule]
    static Facts<Valued> Defined(Table<Defines> all, Table<Valued> values) =>
        from one in all join value in values on new { one.In, Node = one.Is, Piece = 0 } equals new { value.In, value.Node, value.Piece } select new Valued(one.In, one.Variable, 0, value.Is);

    // Most expressions are the same with other parts.

    static int PartsOf(NodeKind kind) => kind switch
    {
        NodeKind.Const or NodeKind.None => 0,
        NodeKind.FieldOf or NodeKind.Unary or NodeKind.Convert or NodeKind.Some or NodeKind.HasValue or NodeKind.ValueOf or NodeKind.RangeCount or NodeKind.SetIsUnknown => 1,
        NodeKind.Binary or NodeKind.RangeAt or NodeKind.RangeContains or NodeKind.RangeIndex => 2,
        NodeKind.SafeDivide or NodeKind.Choose or NodeKind.RangePart => 3,
        _ => -1,
    };

    static QuantityKind FormOf(NodeKind kind) => kind switch
    {
        NodeKind.Const => QuantityKind.Const,
        NodeKind.None => QuantityKind.None,
        NodeKind.FieldOf => QuantityKind.FieldOf,
        NodeKind.Unary => QuantityKind.Unary,
        NodeKind.Convert => QuantityKind.Convert,
        NodeKind.Some => QuantityKind.Some,
        NodeKind.HasValue => QuantityKind.HasValue,
        NodeKind.ValueOf => QuantityKind.ValueOf,
        NodeKind.RangeCount => QuantityKind.RangeCount,
        NodeKind.SetIsUnknown => QuantityKind.SetIsUnknown,
        NodeKind.Binary => QuantityKind.Binary,
        NodeKind.RangeAt => QuantityKind.RangeAt,
        NodeKind.RangeContains => QuantityKind.RangeContains,
        NodeKind.RangeIndex => QuantityKind.RangeIndex,
        NodeKind.SafeDivide => QuantityKind.SafeDivide,
        NodeKind.Choose => QuantityKind.Choose,
        _ => QuantityKind.RangePart,
    };

    /// <summary>What a constant is: 1 for true, 2 for false and 3 for a zero.</summary>
    static int KnownAs(Ref<Node> node, Primitive kind) =>
        node.Operator != 0 ? node.Operator : kind == Primitive.Bool ? 2 : node.Name is { } said && said.Text.Count == 1 && said.Text.At(0) is { } digit && digit.Value == (byte)'0' ? 3 : 0;

    static int NumberOf(Ref<Node> node, Primitive kind) => node.Kind switch
    {
        NodeKind.Const => KnownAs(node, kind),
        NodeKind.FieldOf => node.FieldFrom ?? 0,
        NodeKind.Unary or NodeKind.Binary or NodeKind.SafeDivide => node.Operator,
        _ => 0,
    };

    [Rule]
    static Facts<Forming> WithoutParts(Table<NeededIn> all) =>
        from need in all
        where PartsOf(need.Node.Kind) == 0
        from type in need.Node.Type from known in type.LaidOut
        select new Forming(null, need.In, need.Node, 0, need.In.Body, FormOf(need.Node.Kind), known.Shape, known.Size, known.Kind, NumberOf(need.Node, known.Kind), null, null, need.Node.Kind == NodeKind.Const ? need.Node.Name : null, null, null, null, null);

    [Rule]
    static Facts<Forming> WithOne(Table<NeededIn> all, Table<Valued> values) =>
        from need in all
        where PartsOf(need.Node.Kind) == 1
        from type in need.Node.Type from known in type.LaidOut
        from first in need.Node.First
        join a in values on new { need.In, Node = first, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, 0, need.In.Body, FormOf(need.Node.Kind), known.Shape, known.Size, known.Kind, NumberOf(need.Node, known.Kind), null, null, null, null, a.Is, null, null);

    [Rule]
    static Facts<Forming> WithTwo(Table<NeededIn> all, Table<Valued> values, Table<Valued> others) =>
        from need in all
        where PartsOf(need.Node.Kind) == 2
        from type in need.Node.Type from known in type.LaidOut
        from first in need.Node.First from second in need.Node.Second
        join a in values on new { need.In, Node = first, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        join b in others on new { need.In, Node = second, Piece = 0 } equals new { b.In, b.Node, b.Piece }
        select new Forming(null, need.In, need.Node, 0, need.In.Body, FormOf(need.Node.Kind), known.Shape, known.Size, known.Kind, NumberOf(need.Node, known.Kind), null, null, null, null, a.Is, b.Is, null);

    [Rule]
    static Facts<Forming> WithThree(Table<NeededIn> all, Table<Valued> values, Table<Valued> others, Table<Valued> last) =>
        from need in all
        where PartsOf(need.Node.Kind) == 3
        from type in need.Node.Type from known in type.LaidOut
        from first in need.Node.First from second in need.Node.Second from third in need.Node.Third
        join a in values on new { need.In, Node = first, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        join b in others on new { need.In, Node = second, Piece = 0 } equals new { b.In, b.Node, b.Piece }
        join c in last on new { need.In, Node = third, Piece = 0 } equals new { c.In, c.Node, c.Piece }
        select new Forming(null, need.In, need.Node, 0, need.In.Body, FormOf(need.Node.Kind), known.Shape, known.Size, known.Kind, NumberOf(need.Node, known.Kind), null, null, null, null, a.Is, b.Is, c.Is);

    // Tables. A row that the kernel does not go over may be missing.

    static int MayBeMissing(Ref<Setting> setting, Ref<Node> row) => setting.IsOwnIn.Contains(row) ? 0 : 1;

    [Rule]
    static Facts<Forming> Columns(Table<NeededIn> all, Table<SeenAt> places, Table<PlacedColumn> columns, Table<Valued> values) =>
        from need in all
        where need.Node.Kind == NodeKind.ColumnOf
        from type in need.Node.Type from known in type.LaidOut
        from table in need.Node.Declared from name in need.Node.Name from row in need.Node.First
        join place in places on new { need.In, Table = table } equals new { place.In, place.Table }
        join column in columns.Rows on new { In = place.At, Name = name } equals new { column.In, column.Name }
        where column.Kept is not null
        join a in values on new { need.In, Node = row, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, column.IsWord ? 1 : 0, need.In.Body, QuantityKind.Load, column.IsWord ? null : known.Shape, column.IsWord ? 1 : known.Size, column.IsWord ? Primitive.U32 : known.Kind, column.IsWord ? 1 : MayBeMissing(need.In, row), column.Kept, null, null, null, a.Is, null, null);

    // A column that is not kept has the number of the row.
    [Rule]
    static Facts<Valued> Rows(Table<NeededIn> all, Table<SeenAt> places, Table<PlacedColumn> columns, Table<Valued> values) =>
        from need in all
        where need.Node.Kind == NodeKind.ColumnOf
        from table in need.Node.Declared from name in need.Node.Name from row in need.Node.First
        join place in places on new { need.In, Table = table } equals new { place.In, place.Table }
        join column in columns.Rows on new { In = place.At, Name = name } equals new { column.In, column.Name }
        where column.Kept is null
        join a in values on new { need.In, Node = row, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Valued(need.In, need.Node, 0, a.Is);

    [Rule]
    static Facts<Forming> FromWords(Table<Valued> values) =>
        from word in values
        where word.Piece == 1 && word.Node.Kind == NodeKind.ColumnOf
        from type in word.Node.Type from known in type.LaidOut
        select new Forming(null, word.In, word.Node, 0, word.In.Body, QuantityKind.FromWord, null, 1, known.Kind, 0, null, null, null, null, word.Is, null, null);

    [Rule]
    static Facts<Forming> FactsOfRows(Table<NeededIn> all, Table<SeenAt> places, Table<Valued> values) =>
        from need in all
        where need.Node.Kind == NodeKind.FactOf
        from type in need.Node.Type from known in type.LaidOut
        from table in need.Node.Declared from row in need.Node.First
        join place in places on new { need.In, Table = table } equals new { place.In, place.Table }
        join a in values on new { need.In, Node = row, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, 0, need.In.Body, place.At.Members is null ? QuantityKind.FactOf : QuantityKind.Load, known.Shape, known.Size, known.Kind, MayBeMissing(need.In, row), place.At.Members, place.At.Members is null ? place.At.Fact : null, null, null, a.Is, null, null);

    [Rule]
    static Facts<Forming> Nestings(Table<NeededIn> all, Table<SeenAt> places, Table<Valued> values) =>
        from need in all
        where need.Node.Kind == NodeKind.NestingOf
        from table in need.Node.Declared from row in need.Node.First
        join place in places on new { need.In, Table = table } equals new { place.In, place.Table }
        join a in values on new { need.In, Node = row, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, 0, need.In.Body, QuantityKind.Load, null, 1, Primitive.I32, MayBeMissing(need.In, row), place.At.Nesting, null, null, null, a.Is, null, null);

    // What has any number of parts takes them as one list. The pieces from 2 on are the lists of so many.

    static bool TakesList(NodeKind kind) => kind is NodeKind.Call or NodeKind.Make;

    [Rule]
    static Facts<Forming> EmptyLists(Table<NeededIn> all) =>
        from need in all where TakesList(need.Node.Kind) && need.Node.PartCount is null select new Forming(null, need.In, need.Node, 1, need.In.Body, QuantityKind.None, null, 0, Primitive.Bool, 0, null, null, null, null, null, null, null);

    [Rule]
    static Facts<Chained> Empty(Table<Valued> values) => from value in values where value.Piece == 1 && TakesList(value.Node.Kind) select new Chained(value.In, value.Node, 0, value.Is);

    [Rule]
    static Facts<Chained> Begun(Table<NeededIn> all, Table<Inside> parts, Table<Valued> values) =>
        from need in all
        where TakesList(need.Node.Kind)
        join part in parts.Rows on new { Of = need.Node, Place = 0 } equals new { part.Of, part.Place }
        join a in values on new { need.In, Node = part.Part, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Chained(need.In, need.Node, 1, a.Is);

    [Rule]
    static Facts<Forming> Longer(Table<Chained> lists, Table<Inside> parts, Table<Valued> values) =>
        from list in lists
        where list.Count > 0
        join part in parts.Rows on new { Of = list.Node, Place = list.Count } equals new { part.Of, part.Place }
        join b in values on new { list.In, Node = part.Part, Piece = 0 } equals new { b.In, b.Node, b.Piece }
        let size = list.Is.Size + b.Is.Size
        where size >= 0 && size <= MostSize
        select new Forming(null, list.In, list.Node, list.Count + 1, list.In.Body, QuantityKind.Both, null, size, Primitive.Bool, 0, null, null, null, null, list.Is, b.Is, null);

    [Rule]
    static Facts<Chained> Grown(Table<Valued> values) => from value in values where value.Piece > 1 && TakesList(value.Node.Kind) select new Chained(value.In, value.Node, value.Piece, value.Is);

    [Rule]
    static Facts<Forming> Structs(Table<Chained> lists) =>
        from list in lists
        where list.Node.Kind == NodeKind.Make && list.Count == (list.Node.PartCount ?? 0)
        from type in list.Node.Type from known in type.LaidOut
        select new Forming(null, list.In, list.Node, 0, list.In.Body, QuantityKind.Make, known.Shape, known.Size, known.Kind, 0, null, null, null, null, list.Is, null, null);

    [Rule]
    static Facts<Forming> Calls(Table<Chained> lists, Table<CallsTo> functions) =>
        from list in lists
        where list.Node.Kind == NodeKind.Call && list.Count == (list.Node.PartCount ?? 0)
        join function in functions on new { list.In, list.Node } equals new { function.In, Node = function.Call }
        from type in list.Node.Type from known in type.LaidOut
        select new Forming(null, list.In, list.Node, 0, list.In.Body, QuantityKind.Call, known.Size == 1 ? null : known.Shape, known.Size, known.Kind, function.Number, null, null, null, null, list.Is, null, null);

    // Sets. Whether one that is finished has a member says a function.

    [Rule]
    static Facts<Forming> Both(Table<NeededIn> all, Table<CallsTo> functions, Table<Valued> values, Table<Valued> others) =>
        from need in all
        where need.Node.Kind == NodeKind.SetContains
        join function in functions on new { need.In, need.Node } equals new { function.In, Node = function.Call }
        from set in need.Node.First from member in need.Node.Second
        join a in values on new { need.In, Node = set, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        join b in others on new { need.In, Node = member, Piece = 0 } equals new { b.In, b.Node, b.Piece }
        let size = a.Is.Size + b.Is.Size
        where size >= 0 && size <= MostSize
        select new Forming(null, need.In, need.Node, 2, need.In.Body, QuantityKind.Both, null, size, Primitive.Bool, 0, null, null, null, null, a.Is, b.Is, null);

    [Rule]
    static Facts<Forming> Searches(Table<Valued> values, Table<CallsTo> functions) =>
        from both in values
        where both.Piece == 2 && both.Node.Kind == NodeKind.SetContains
        join function in functions on new { both.In, both.Node } equals new { function.In, Node = function.Call }
        select new Forming(null, both.In, both.Node, 0, both.In.Body, QuantityKind.Call, null, 1, Primitive.Bool, function.Number, null, null, null, null, both.Is, null, null);

    // The members of one that still grows are not in order yet. The first one says whose they are.

    [Rule]
    static Facts<Forming> FirstMembers(Table<LooksAt> all, Table<Valued> values) =>
        from need in all
        from set in need.Node.First
        join a in values on new { need.In, Node = set, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, 3, need.In.Body, QuantityKind.Part, null, 1, Primitive.I32, 0, null, null, null, null, a.Is, null, null);

    [Rule]
    static Facts<Forming> OwnersOfSets(Table<LooksAt> all, Table<Valued> values) =>
        from need in all
        join a in values on new { need.In, Node = need.Node, Piece = 3 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, 4, need.In.Body, QuantityKind.Load, null, 1, Primitive.I32, 1, need.At.Owners, null, null, null, a.Is, null, null);

    [Rule]
    static Facts<Forming> WordsOfOwners(Table<LooksAt> all, Table<Valued> values) =>
        from need in all
        from type in need.At.OwnedBy from known in type.LaidOut
        join a in values on new { need.In, Node = need.Node, Piece = 4 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, 5, need.In.Body, QuantityKind.Words, known.WordShape, known.Words, known.WordKind, 0, null, null, null, null, a.Is, null, null);

    [Rule]
    static Facts<Forming> WordsOfMembers(Table<LooksAt> all, Table<Valued> values) =>
        from need in all
        from member in need.Node.Second from type in member.Type from known in type.LaidOut
        join a in values on new { need.In, Node = member, Piece = 0 } equals new { a.In, a.Node, a.Piece }
        select new Forming(null, need.In, need.Node, 6, need.In.Body, QuantityKind.Words, known.WordShape, known.Words, known.WordKind, 0, null, null, null, null, a.Is, null, null);

    [Rule]
    static Facts<Forming> WordsSought(Table<LooksAt> all, Table<Valued> values, Table<Valued> others) =>
        from need in all
        join a in values on new { need.In, Node = need.Node, Piece = 5 } equals new { a.In, a.Node, a.Piece }
        join b in others on new { need.In, Node = need.Node, Piece = 6 } equals new { b.In, b.Node, b.Piece }
        let size = a.Is.Size + b.Is.Size
        where size >= 0 && size <= MostSize
        select new Forming(null, need.In, need.Node, 7, need.In.Body, QuantityKind.Both, null, size, Primitive.Bool, 0, null, null, null, null, a.Is, b.Is, null);

    [Rule]
    static Facts<Forming> InGrowing(Table<LooksAt> all, Table<Valued> values, Table<Valued> others) =>
        from need in all
        from set in need.Node.First
        join a in values on new { need.In, Node = need.Node, Piece = 7 } equals new { a.In, a.Node, a.Piece }
        join b in others on new { need.In, Node = set, Piece = 0 } equals new { b.In, b.Node, b.Piece }
        select new Forming(null, need.In, need.Node, 0, need.In.Body, QuantityKind.Contains, null, 1, Primitive.Bool, need.At.Grown, need.At.Finding, null, null, null, a.Is, b.Is, null);
}
