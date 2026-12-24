using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis.Operations;

namespace Canopy.Compiler.Reading;

/// <summary>The type of what is of this type and may be missing.</summary>
[Fact(Combine.Only)] public readonly partial record struct OptionalOf(Ref<Typed> Type, Ref<Typed> Optional);

/// <summary>The type of sets of this type.</summary>
[Fact(Combine.Only)] public readonly partial record struct SetOf(Ref<Typed> Type, Ref<Typed> Set);

/// <summary>The type of references to the rows of a table.</summary>
[Fact(Combine.Only)] public readonly partial record struct ReferenceTo(Ref<Rules.Declared> Table, Ref<Typed> Type);

/// <summary>What the property of a row gives that asks for a fact.</summary>
[Fact(Combine.Only)] public readonly partial record struct GivenAs(Ref<Rules.Declared> Fact, Ref<Typed> Type);

[Fact(Combine.Any)] public readonly partial record struct HasFloat(Ref<Typed> Type);

/// <summary>How many columns are ranges of a table.</summary>
[Fact(Combine.Sum)] public readonly partial record struct Sequences(Ref<Rules.Declared> Of, int Count);

/// <summary>The first of them.</summary>
[Fact(Combine.Min)] public readonly partial record struct FirstRange(Ref<Rules.Declared> Of, Ref<RangeColumn> Column);

/// <summary>How many values an enum has that are different.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsNumberOf(Ref<Typed> Enum, long Number);

[Fact(Combine.Sum)] public readonly partial record struct CountOfNumbers(Ref<Typed> Enum, int Count);

[Fact(Combine.Union)] public readonly partial record struct NumbersOf(Ref<Typed> Enum, long Number);

/// <summary>How many values a type has if it can be the state of a tree, and otherwise 0.</summary>
[Fact(Combine.Only)] public readonly partial record struct StatesOf(Ref<Typed> Type, long Count);

/// <summary>The same for the first fields of a struct.</summary>
[Fact(Combine.Only)] public readonly partial record struct StatesUpTo(Ref<Typed> Type, int Fields, long Count);

/// <summary>The types that values of a type are made of.</summary>
[Fact(Combine.Union)] public readonly partial record struct MadeOf(Ref<Typed> Type, Ref<Typed> Part);

/// <summary>What a copy of a struct has other values for.</summary>
[Fact(Combine.Union)] public readonly partial record struct Changed(Ref<Operation> Copy, Ref<Name> Name);

/// <summary>What comes after a statement of a row function that describes bytes, whichever braces it is in.</summary>
[Fact(Combine.Only)] public readonly partial record struct Follower(Ref<Operation> Statement, Ref<Operation> Next);

/// <summary>That each computed part of an anonymous object gets a variable, because a query goes on with it.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsCarried(Ref<Operation> Object);

/// <summary>That something in a loop changes its variable.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsChanged(Ref<Operation> Loop);

/// <summary>Row functions that call each other are in one group.</summary>
[Fact(Combine.Only)] public readonly partial record struct CallGroup(Ref<Body> Body, Ref<Body> First);

/// <summary>What is known before anything is read.</summary>
[Stage(
    Reads = [typeof(Name), typeof(Typed), typeof(Field), typeof(Rules.Declared), typeof(Body), typeof(Variable), typeof(Referent), typeof(RangeColumn), typeof(EnumNumber), typeof(Operation)],
    Rules = [typeof(Floating), typeof(Stating), typeof(Continuing), typeof(Carrying)])]
public static class Knowing
{
    [Rule] static Facts<OptionalOf> Optionals(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Optional from inside in type.Of select new OptionalOf(inside, type);

    [Rule] static Facts<SetOf> Sets(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Set from inside in type.Of select new SetOf(inside, type);

    [Rule] static Facts<ReferenceTo> References(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Ref from table in type.Declared select new ReferenceTo(table, type);

    // A fact that is only there or not is a bool.
    [Rule]
    static Facts<GivenAs> Asked(Table<Rules.Declared> tables, Table<Typed> types) =>
        from table in tables.Rows
        where table.IsFact && table.Keys == table.Columns.Count
        join type in types.Rows on new { Form = TypeForm.Primitive, Primitive = Primitive.Bool } equals new { type.Form, type.Primitive }
        select new GivenAs(table, type);

    [Rule]
    static Facts<GivenAs> Given(Table<Rules.Declared> tables) =>
        from table in tables.Rows
        where table.IsFact
        from value in table.Columns.At(table.Keys)
        from type in table.Combine is Combining.Any or Combining.All or Combining.Sum ? value.Type : table.Combine == Combining.Union ? value.Type.SetOf : value.Type.OptionalOf
        select new GivenAs(table, type);

    [Rule] static Facts<Sequences> Count(Table<RangeColumn> columns) => from column in columns select new Sequences(column.Of, 1);

    [Rule] static Facts<FirstRange> First(Table<RangeColumn> columns) => from column in columns.Rows select new FirstRange(column.Of, column);

    [Rule] static Facts<IsNumberOf> Different(Table<EnumNumber> numbers) => from number in numbers select new IsNumberOf(number.Of, number.Number);

    [Rule] static Facts<CountOfNumbers> CountDifferent(Table<IsNumberOf> numbers) => from number in numbers select new CountOfNumbers(number.Enum, 1);

    [Rule] static Facts<NumbersOf> Numbers(Table<EnumNumber> numbers) => from number in numbers select new NumbersOf(number.Of, number.Number);

    [Rule]
    static Facts<Changed> Changes(Table<Operation> all) =>
        from part in all.Rows where part.Form == Form.Part from copy in part.Parent where copy.Form == Form.With from name in part.Text select new Changed(copy, name);

    internal static bool IsChange(Form form) => form is Form.Set or Form.SetWith or Form.Count;

    [Rule]
    static Facts<IsChanged> InLoops(Table<Operation> all) =>
        from change in all.Rows
        where IsChange(change.Form)
        from goal in change.A from variable in goal.Variable from loop in variable.By
        where loop.Form == Form.Loop && loop.C != change
        select new IsChanged(loop);

    [Rule]
    static Facts<CallGroup> CallEachOther(Table<Operation> all) =>
        from member in all.Collapse(one => one.Form == Form.Call ? one.In : null, one => one.Target is { } target ? target.Body : null) select new CallGroup(member.Row, member.Group);
}

[Repeat(BoundedBy = "how deep structs are nested")]
static class Floating
{
    [Rule] static Facts<HasFloat> Itself(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Primitive && type.Primitive is Primitive.F32 or Primitive.F64 select new HasFloat(type);

    [Rule] static Facts<HasFloat> Fields(Table<Typed> types) => from type in types.Rows from field in type.Fields.Rows where field.Type.HasFloat select new HasFloat(type);

    [Rule] static Facts<HasFloat> Optionals(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Optional from inside in type.Of where inside.HasFloat select new HasFloat(type);
}

[Repeat(BoundedBy = "how deep structs are nested")]
static class Stating
{
    static bool IsStruct(Ref<Typed> type) => type.Form == TypeForm.Named && type.Fields.Count > 0;

    [Rule]
    static Facts<StatesOf> Simple(Table<Typed> types) =>
        from type in types.Rows
        where !IsStruct(type)
        select new StatesOf(type, type.Form == TypeForm.Named ? type.CountOfNumbers : type.Form == TypeForm.Primitive && type.Primitive == Primitive.Bool ? 2 : 0);

    [Rule] static Facts<StatesUpTo> Begin(Table<Typed> types) => from type in types.Rows where IsStruct(type) select new StatesUpTo(type, 0, 1);

    [Rule]
    static Facts<StatesUpTo> Next(Table<StatesUpTo> all) =>
        from one in all from field in one.Type.Fields.At(one.Fields) from count in field.Type.StatesOf select new StatesUpTo(one.Type, one.Fields + 1, Math.Min(one.Count * count, int.MaxValue));

    [Rule] static Facts<StatesOf> End(Table<StatesUpTo> all) => from one in all where one.Fields == one.Type.Fields.Count select new StatesOf(one.Type, one.Count);

    [Rule] static Facts<MadeOf> Itself(Table<Typed> types) => from type in types.Rows select new MadeOf(type, type);

    [Rule] static Facts<MadeOf> Fields(Table<Typed> types) => from type in types.Rows where type.Form == TypeForm.Named from field in type.Fields.Rows from part in field.Type.MadeOf select new MadeOf(type, part);
}

[Repeat(BoundedBy = "how deep statements are nested")]
static class Continuing
{
    [Rule]
    static Facts<Follower> Next(Table<Operation> all) =>
        from one in all.Rows where one.In.Kind == BodyKind.Description && Reasons.IsStatement(one.Form) from next in one.Next select new Follower(one, next);

    [Rule]
    static Facts<Follower> Outside(Table<Operation> all) =>
        from one in all.Rows
        where one.In.Kind == BodyKind.Description && Reasons.IsStatement(one.Form) && one.Next is null
        from outer in one.Parent
        where outer.Form is Form.Block or Form.If
        from next in outer.Follower
        select new Follower(one, next);
}

[Repeat(BoundedBy = "how deep objects are nested")]
static class Carrying
{
    /// <summary>The lambda that says what a query goes on with.</summary>
    internal static Ref<Operation>? ResultOf(Ref<Operation> step) => step.Target is not { } target ? null : target.Member switch
    {
        Member.QuerySelect or Member.OrderedSelect => step.A,
        Member.QuerySelectMany => step.B,
        Member.QueryJoin => step.D,
        _ => null,
    };

    [Rule]
    static Facts<IsCarried> Results(Table<Operation> all) =>
        from step in all.Rows where step.Form == Form.Call from lambda in ResultOf(step) from result in lambda.A where result.Form == Form.Anonymous select new IsCarried(result);

    [Rule]
    static Facts<IsCarried> Inner(Table<Operation> all) =>
        from part in all.Rows
        where part.Form == Form.Part
        from whole in part.Parent from inner in part.A
        where whole.IsCarried && inner.Form == Form.Anonymous
        select new IsCarried(inner);
}
