using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Reading;

// What is written in place of a thing that says the same in more words: a conversion to the type that it has, what is in an optional that
// holds a value that was put there, a field of a value that was just made, and a choice between pieces that read alike.

/// <summary>That something is written as a part of something is, with or without the wrapping of that part.</summary>
[Fact(Combine.Only)] public readonly partial record struct WrittenInstead(Ref<Made> Node, Ref<Holds> Part, bool IsBare);

/// <summary>That what is written for something is a value that was put into an optional: the part that says which.</summary>
[Fact(Combine.Only)] public readonly partial record struct IsPutIn(Ref<Made> Node, Ref<Holds> Part, bool IsBare);

/// <summary>That what is written for something makes a value of a struct.</summary>
[Fact(Combine.Only)] public readonly partial record struct IsNewValue(Ref<Made> Node, Ref<Made> Make);

/// <summary>That what is written for something is what its type begins with, where that is a struct.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsZeroStruct(Ref<Made> Node);

/// <summary>That a field is read of what its type begins with: what that one begins with is written.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsZeroField(Ref<Made> Node);

/// <summary>A branch that is always taken, whose statements are written where it is.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsAlways(Ref<Made> If);

[Stage(Reads = [typeof(Made), typeof(Holds), typeof(Compared), typeof(Differs), typeof(Typed), typeof(Field)], Rules = [typeof(Putting)])]
public static class WritingShorter
{
    /// <summary>Whether a part is put into an optional where it is.</summary>
    internal static bool IsWrapped(Ref<Holds> part) => part.As is { } wanted && wanted.Form == TypeForm.Optional && wanted.Of == part.Part.Type;

    internal static bool IsStruct(Ref<Typed>? type) => type is { } one && one.Form == TypeForm.Named && one.Fields.Count > 0;

    internal static bool IsPlainZero(Ref<Made> made) => made.Kind == NodeKind.Const && made.Name == null && IsStruct(made.Type);

    [Rule]
    static Facts<IsAlways> Always(Table<Holds> parts) =>
        from part in parts.Rows where part.Of.Kind == NodeKind.If && part.Role == 0 && Making.IsTrue(part.Part) select new IsAlways(part.Of);
}

[Repeat(BoundedBy = "how deep expressions are")]
static class Putting
{
    // A conversion to the type that the value has as it is written.
    [Rule]
    static Facts<WrittenInstead> Conversions(Table<Holds> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.Convert && part.Role == 0 && (WritingShorter.IsWrapped(part) ? part.As : part.Part.Type) == part.Of.Type
        select new WrittenInstead(part.Of, part, false);

    [Rule] static Facts<IsPutIn> Somes(Table<Holds> parts) => from part in parts.Rows where part.Of.Kind == NodeKind.Some && part.Role == 0 select new IsPutIn(part.Of, part, false);

    [Rule]
    static Facts<IsPutIn> Wrapped(Table<WrittenInstead> all) =>
        from one in all where !one.IsBare && WritingShorter.IsWrapped(one.Part) select new IsPutIn(one.Node, one.Part, true);

    [Rule]
    static Facts<IsPutIn> Through(Table<WrittenInstead> all, Table<IsPutIn> put) =>
        from one in all
        where one.IsBare || !WritingShorter.IsWrapped(one.Part)
        join inner in put on one.Part.Part equals inner.Node
        select new IsPutIn(one.Node, inner.Part, inner.IsBare);

    // What is in a value that was put in is the value.
    [Rule]
    static Facts<WrittenInstead> Wrapping(Table<Holds> parts) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.ValueOf && part.Role == 0 && WritingShorter.IsWrapped(part)
        select new WrittenInstead(part.Of, part, true);

    [Rule]
    static Facts<WrittenInstead> Taken(Table<Holds> parts, Table<IsPutIn> put) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.ValueOf && part.Role == 0 && !WritingShorter.IsWrapped(part)
        join inner in put on part.Part equals inner.Node
        select new WrittenInstead(part.Of, inner.Part, inner.IsBare);

    // A field of a value that was just made is what was put into it.
    [Rule] static Facts<IsNewValue> Makes(Table<Made> made) => from one in made.Rows where one.Kind == NodeKind.Make select new IsNewValue(one, one);

    [Rule]
    static Facts<IsNewValue> StillMakes(Table<WrittenInstead> all, Table<IsNewValue> makes) =>
        from one in all
        where one.IsBare || !WritingShorter.IsWrapped(one.Part)
        join inner in makes on one.Part.Part equals inner.Node
        select new IsNewValue(one.Node, inner.Make);

    [Rule]
    static Facts<WrittenInstead> Fields(Table<Holds> parts, Table<IsNewValue> makes, Table<Holds> fields) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.FieldOf && part.Role == 0 && !WritingShorter.IsWrapped(part)
        join inner in makes on part.Part equals inner.Node
        join field in fields.Rows on inner.Make equals field.Of
        where field.Role == 0 && inner.Make.Type is { } type && type.Fields.At((int)field.Place) is { } column && column.Name == part.Of.Name
        select new WrittenInstead(part.Of, field, false);

    [Rule] static Facts<IsZeroStruct> Zeros(Table<Made> made) => from one in made.Rows where WritingShorter.IsPlainZero(one) select new IsZeroStruct(one);

    [Rule]
    static Facts<IsZeroStruct> StillZero(Table<WrittenInstead> all, Table<IsZeroStruct> zeros) =>
        from one in all
        where one.IsBare || !WritingShorter.IsWrapped(one.Part)
        join inner in zeros on one.Part.Part equals inner.Node
        select new IsZeroStruct(one.Node);

    [Rule]
    static Facts<IsZeroField> ZeroFields(Table<Holds> parts, Table<IsZeroStruct> zeros) =>
        from part in parts.Rows
        where part.Of.Kind == NodeKind.FieldOf && part.Role == 0 && !WritingShorter.IsWrapped(part)
        join zero in zeros on part.Part equals zero.Node
        select new IsZeroField(part.Of);

    [Rule]
    static Facts<IsZeroStruct> ZeroInside(Table<IsZeroField> all) => from one in all where WritingShorter.IsStruct(one.Node.Type) select new IsZeroStruct(one.Node);

    // A choice between pieces that read alike is either.
    [Rule]
    static Facts<WrittenInstead> Choices(Table<Holds> ones, Table<Holds> others) =>
        from one in ones.Rows
        where one.Of.Kind == NodeKind.ChoosePiece && one.Role == 1
        join other in others.Rows on one.Of equals other.Of
        where other.Role == 2 && !one.Part.Differs.Contains(other.Part)
        select new WrittenInstead(one.Of, one, false);
}
