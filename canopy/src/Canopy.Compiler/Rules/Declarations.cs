using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Rules;

// What a program declares, in two halves. The first is what C# knows of its types, before any rule has looked at it. The second is what they
// are in a plan: Name, Typed, Field and Declared of Tables.cs, and the numbers of enums. FlatTables fills it once the first has been decided on.
// Expressions refer to the second half alone.

/// <summary>A value that an enum declares.</summary>
/// <param name="Of">The enum.</param>
/// <param name="Number">Its number. One of 64 bits without a sign has the same bits.</param>
[Table] public readonly partial record struct EnumNumber(Ref<Typed> Of, Ref<Name> Name, long Number);

/// <summary>What C# calls a type.</summary>
public enum SymbolForm
{
    /// <summary>One of the numbers, or a bool.</summary>
    Primitive,

    /// <summary>An optional value of another type.</summary>
    Nullable,

    /// <summary>The types of Canopy that are about others.</summary>
    Ref, Range, Set,

    Enum, Struct,

    /// <summary>One that the C# compiler reports itself, or that something was already said of.</summary>
    Error,

    Other,
}

/// <summary>A type as C# knows it, once for each that is different. Those that a type is about or has members of are there too.</summary>
/// <param name="Number">Its number among all.</param>
/// <param name="Short">Its own name alone.</param>
/// <param name="Shown">What a message calls it.</param>
/// <param name="Primitive">For a number or a bool: which one.</param>
/// <param name="Of">For an optional value, a Ref, a Range or a Set: the type it is about.</param>
/// <param name="In">The type that it is declared in.</param>
/// <param name="IsAsked">Whether something other than another type needs it.</param>
/// <param name="WasSeen">Whether it is a table that was looked at before. Its columns are left out.</param>
/// <param name="IsAnnotated">Whether it has a question mark that is no type of its own, as after a Ref.</param>
/// <param name="HasSource">Whether it is declared in this project.</param>
/// <param name="HasTable">Whether it is marked with [Table], or is the bytes.</param>
/// <param name="HasFact">Whether it is marked with [Fact].</param>
/// <param name="HasCombine">Whether C# understands what [Fact] says.</param>
/// <param name="Columns">The properties that its positional constructor declares.</param>
[Table] public readonly partial record struct Symbol(
    int Number, SymbolForm Form, Ref<Name> Short, Ref<Name> Shown, Primitive Primitive, Ref<Symbol>? Of, Ref<Symbol>? In, bool IsAsked, bool WasSeen, bool IsAnnotated, bool HasSource, bool IsRecord, bool IsReadOnly,
    bool IsPartial, bool IsGeneric, bool IsVisible, bool IsTuple, bool HasTable, bool HasFact, bool HasCombine, Combining Combine, int Limit, int Nesting, Range<SymbolColumn> Columns);

/// <summary>A property of a positional record struct.</summary>
/// <param name="Number">Its number among all.</param>
/// <param name="IsLast">Whether it is the last one of its type.</param>
/// <param name="IsNesting">Whether it is called like the property that says how deep a row is nested.</param>
[Table] public readonly partial record struct SymbolColumn(int Number, Ref<Name> Name, Ref<Symbol> Type, bool IsLast, bool IsNesting);

/// <summary>What a type stands for in rules.</summary>
public enum TypeUse
{
    /// <summary>Nothing, and that is not for Canopy to say.</summary>
    Silent,

    /// <summary>Nothing, because rules do not have it.</summary>
    Refused,

    /// <summary>A Ref or a Range of something that is no table.</summary>
    NoTable,

    Primitive, Optional, Ref, Range, Set,

    /// <summary>A row of a table, by the name of the table alone.</summary>
    Row,

    Enum, Struct,
}

[Fact(Combine.Only)] public readonly partial record struct SymbolUse(Ref<Symbol> Symbol, TypeUse Use);

/// <summary>A type that a program needs.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUsedSymbol(Ref<Symbol> Symbol);

/// <summary>What there is to say where a type is used, and of which type inside it.</summary>
[Fact(Combine.Any)] public readonly partial record struct UseFault(Ref<Symbol> Symbol, FaultKind Kind, Ref<Symbol> Culprit);

/// <summary>That a type cannot be used, whether or not there is something to say.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsUnusable(Ref<Symbol> Symbol);

/// <summary>That a type is or has a floating-point number, whose equality is not identity.</summary>
[Fact(Combine.Any)] public readonly partial record struct HasFloating(Ref<Symbol> Symbol);

/// <summary>A type that another one is declared in, however deep.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsDeclaredIn(Ref<Symbol> Symbol, Ref<Symbol> Outer);

/// <summary>That the columns of a table are not worth looking at, because it is no table to begin with.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsMisshapen(Ref<Symbol> Symbol);

[Fact(Combine.Any)] public readonly partial record struct HasUnfitColumn(Ref<Symbol> Symbol);

[Fact(Combine.Any)] public readonly partial record struct SymbolFault(Ref<Symbol> Symbol, FaultKind Kind, Ref<Name>? One, Ref<Name>? Other);

[Fact(Combine.Min)] public readonly partial record struct FirstSymbolFault(Ref<Symbol> Symbol, Ref<SymbolFault> Fault);

/// <summary>That a table cannot be used.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsBadTable(Ref<Symbol> Symbol);

/// <summary>How many of its first columns identify a fact.</summary>
[Fact(Combine.Only)] public readonly partial record struct KeyCount(Ref<Symbol> Symbol, int Keys);

/// <summary>Finds what the types of a program stand for, and what is wrong with its tables.</summary>
[Stage(Reads = [typeof(Symbol), typeof(SymbolColumn), typeof(Name), typeof(byte)], Rules = [typeof(Requiring), typeof(Failing), typeof(Nested)])]
public static class Declaring
{
    static bool IsTable(Ref<Symbol> type) => type.HasTable || type.HasFact;

    internal static TypeUse StandingOf(Ref<Symbol> type) => type.Form switch
    {
        SymbolForm.Primitive => TypeUse.Primitive,
        SymbolForm.Error => TypeUse.Silent,
        SymbolForm.Nullable => TypeUse.Optional,
        SymbolForm.Ref => About(type, TypeUse.Ref),
        SymbolForm.Range => type.IsAnnotated ? TypeUse.Refused : About(type, TypeUse.Range),
        SymbolForm.Set => TypeUse.Set,
        _ => IsTable(type) ? TypeUse.Row
            : type.Form == SymbolForm.Enum ? TypeUse.Enum
            : type.Form == SymbolForm.Struct && !type.IsTuple && !type.IsGeneric && (!type.HasSource || type.IsRecord) ? TypeUse.Struct
            : TypeUse.Refused,
    };

    static TypeUse About(Ref<Symbol> type, TypeUse standing) => type.Of is not { } rows || rows.Form == SymbolForm.Error ? TypeUse.Silent : IsTable(rows) ? standing : TypeUse.NoTable;

    [Rule] static Facts<SymbolUse> Standings(Table<Symbol> types) => from type in types.Rows select new SymbolUse(type, StandingOf(type));

    // Types.

    [Rule]
    static Facts<Fault> OfUses(Table<UseFault> all) =>
        from one in all where one.Symbol.IsAsked select new Fault(FaultSite.Type, one.Symbol.Number, one.Kind, one.Kind == FaultKind.NoSuchType ? one.Culprit.Shown : one.Culprit.Short, null, null);

    [Rule]
    static Facts<Fault> OfColumns(Table<IsUsedSymbol> used, Table<UseFault> faults) =>
        from one in used
        where IsLookedAt(one.Symbol) && !one.Symbol.IsMisshapen
        from column in one.Symbol.Columns.Rows
        join fault in faults on column.Type equals fault.Symbol
        select new Fault(FaultSite.Column, column.Number, fault.Kind, fault.Kind == FaultKind.NoSuchType ? fault.Culprit.Shown : fault.Culprit.Short, null, null);

    static bool IsLookedAt(Ref<Symbol> type) => StandingOf(type) == TypeUse.Struct || IsNewTable(type);

    static bool IsNewTable(Ref<Symbol> type) => StandingOf(type) == TypeUse.Row && !type.WasSeen;

    [Rule] static Facts<HasUnfitColumn> Unfit(Table<Symbol> types) => from type in types.Rows from column in type.Columns.Rows where column.Type.IsUnusable select new HasUnfitColumn(type);

    [Rule]
    static Facts<SymbolFault> EmptyStructs(Table<IsUsedSymbol> used) =>
        from one in used where StandingOf(one.Symbol) == TypeUse.Struct && one.Symbol.Columns.Count == 0 select new SymbolFault(one.Symbol, FaultKind.StructShape, one.Symbol.Short, null);

    [Rule]
    static Facts<SymbolFault> Structs(Table<IsUsedSymbol> used) =>
        from one in used
        where StandingOf(one.Symbol) == TypeUse.Struct && !one.Symbol.HasUnfitColumn
        from column in one.Symbol.Columns.Rows
        where !IsPlain(StandingOf(column.Type))
        select new SymbolFault(one.Symbol, FaultKind.StructShape, one.Symbol.Short, null);

    internal static bool IsPlain(TypeUse standing) => standing is TypeUse.Primitive or TypeUse.Enum or TypeUse.Struct;

    // Tables, and what they are declared in.

    [Rule]
    static Facts<SymbolFault> Shapes(Table<IsUsedSymbol> used) =>
        from one in used
        where IsNewTable(one.Symbol) && one.Symbol.HasSource && (!one.Symbol.IsRecord || !one.Symbol.IsReadOnly || !one.Symbol.IsPartial || one.Symbol.IsGeneric)
        select new SymbolFault(one.Symbol, FaultKind.TableShape, one.Symbol.Short, null);

    [Rule]
    static Facts<SymbolFault> Around(Table<IsDeclaredIn> all) =>
        from one in all
        where one.Symbol.IsUsedSymbol && IsNewTable(one.Symbol) && one.Symbol.HasSource && one.Symbol != one.Outer && (one.Outer.IsGeneric || !one.Outer.IsPartial)
        select new SymbolFault(one.Symbol, FaultKind.OuterShape, one.Outer.Short, one.Symbol.Short);

    [Rule]
    static Facts<SymbolFault> Hidden(Table<IsDeclaredIn> all) =>
        from one in all
        where one.Symbol.IsUsedSymbol && IsNewTable(one.Symbol) && one.Symbol.HasSource && !one.Outer.IsVisible
        select new SymbolFault(one.Symbol, FaultKind.HiddenTable, one.Symbol.Short, null);

    [Rule]
    static Facts<IsMisshapen> Misshapen(Table<IsDeclaredIn> all) =>
        from one in all
        where IsNewTable(one.Symbol) && one.Symbol.HasSource
            && (!one.Outer.IsVisible || !one.Outer.IsPartial || one.Outer.IsGeneric || !one.Symbol.IsRecord || !one.Symbol.IsReadOnly)
        select new IsMisshapen(one.Symbol);

    /// <summary>Whether the columns of a table are there and can be used, so that it is worth saying what else is wrong.</summary>
    static bool IsJudged(Ref<Symbol> type) => type.IsUsedSymbol && IsNewTable(type) && !type.IsMisshapen && !type.HasUnfitColumn;

    [Rule] static Facts<SymbolFault> NoColumns(Table<Symbol> types) => from type in types.Rows where IsJudged(type) && type.Columns.Count == 0 select new SymbolFault(type, FaultKind.NoColumns, type.Short, null);

    static bool IsRowOrNone(Ref<Symbol> type) => type.Form != SymbolForm.Nullable || (type.Of is { } inside && StandingOf(inside) is TypeUse.Row or TypeUse.Ref);

    [Rule]
    static Facts<SymbolFault> ColumnTypes(Table<Symbol> types) =>
        from type in types.Rows
        where IsJudged(type)
        from column in type.Columns.Rows
        where StandingOf(column.Type) == TypeUse.Set || !IsRowOrNone(column.Type)
        select new SymbolFault(type, FaultKind.ColumnType, column.Name, null);

    // Facts.

    static bool IsJudgedFact(Ref<Symbol> type) => IsJudged(type) && type.HasFact && type.HasCombine;

    static Ref<Symbol>? LastOf(Ref<Symbol> type) => type.Columns.At(type.Columns.Count - 1) is { } last ? last.Type : null;

    static bool IsBool(Ref<Symbol>? type) => type is { } known && known.Form == SymbolForm.Primitive && known.Primitive == Primitive.Bool;

    static bool IsInteger(Ref<Symbol> type) => type.Form == SymbolForm.Primitive && type.Primitive is not (Primitive.Bool or Primitive.F32 or Primitive.F64);

    static bool IsOptional(Ref<Symbol> type) => type.Form == SymbolForm.Nullable || (type.Form == SymbolForm.Ref && type.IsAnnotated);

    static bool HasValue(Ref<Symbol> type) => type.Combine != Combining.Any || IsBool(LastOf(type));

    static bool IsOrdered(Ref<Symbol> type) =>
        IsInteger(type) || IsBool(type) || StandingOf(type) is TypeUse.Ref or TypeUse.Row or TypeUse.Enum || (type.Form == SymbolForm.Nullable && type.Of is { } inside && StandingOf(inside) is TypeUse.Row or TypeUse.Ref);

    [Rule] static Facts<KeyCount> Keys(Table<Symbol> types) => from type in types.Rows where IsJudgedFact(type) select new KeyCount(type, type.Columns.Count - (HasValue(type) ? 1 : 0));

    [Rule] static Facts<SymbolFault> Both(Table<Symbol> types) => from type in types.Rows where IsJudged(type) && type.HasTable && type.HasFact select new SymbolFault(type, FaultKind.TableAndFact, type.Short, null);

    [Rule]
    static Facts<SymbolFault> Limits(Table<Symbol> types) =>
        from type in types.Rows where IsJudgedFact(type) && (type.Limit < 0 || (type.Limit > 0 && type.Combine != Combining.Union)) select new SymbolFault(type, FaultKind.WrongLimit, null, null);

    [Rule]
    static Facts<SymbolFault> Nestings(Table<Symbol> types) =>
        from type in types.Rows
        where IsJudgedFact(type) && (type.Nesting < 0 || (type.Nesting > 0 && type.Combine is Combining.Union or Combining.Sum))
        select new SymbolFault(type, FaultKind.WrongNesting, null, null);

    [Rule]
    static Facts<SymbolFault> NestingColumns(Table<Symbol> types) =>
        from type in types.Rows where IsJudgedFact(type) && type.Nesting > 0 from column in type.Columns.Rows where column.IsNesting select new SymbolFault(type, FaultKind.NestingColumn, type.Short, null);

    [Rule]
    static Facts<SymbolFault> Values(Table<Symbol> types) =>
        from type in types.Rows
        where IsJudgedFact(type) && HasValue(type)
        from column in type.Columns.Rows
        where column.IsLast && IsOptional(column.Type)
        select new SymbolFault(type, FaultKind.OptionalValue, column.Name, null);

    [Rule] static Facts<SymbolFault> Alls(Table<Symbol> types) => from type in types.Rows where IsJudgedFact(type) && type.Combine == Combining.All && !IsBool(LastOf(type)) select new SymbolFault(type, FaultKind.AllOfOther, null, null);

    [Rule]
    static Facts<SymbolFault> Sums(Table<Symbol> types) =>
        from type in types.Rows where IsJudgedFact(type) && type.Combine == Combining.Sum from last in LastOf(type) where !IsInteger(last) select new SymbolFault(type, FaultKind.SumOfOther, null, null);

    [Rule]
    static Facts<SymbolFault> Extremes(Table<Symbol> types) =>
        from type in types.Rows
        where IsJudgedFact(type) && type.Combine is Combining.Min or Combining.Max
        from last in LastOf(type)
        where !IsOrdered(last)
        select new SymbolFault(type, type.Combine == Combining.Min ? FaultKind.MinOfOther : FaultKind.MaxOfOther, null, null);

    [Rule]
    static Facts<SymbolFault> Floats(Table<Symbol> types) =>
        from type in types.Rows
        where IsJudgedFact(type)
        from column in type.Columns.Rows
        where column.Type.HasFloating && (!column.IsLast || !HasValue(type) || type.Combine == Combining.Union)
        select new SymbolFault(type, FaultKind.FloatKey, column.Name, null);

    /// <summary>The table whose rows get a property for a fact, because they alone identify it.</summary>
    static Ref<Symbol>? OnlyKey(Ref<Symbol> type) =>
        type.KeyCount == 1 && type.Columns.At(0) is { } key && !IsOptional(key.Type) ? StandingOf(key.Type) == TypeUse.Ref ? key.Type.Of : StandingOf(key.Type) == TypeUse.Row ? key.Type : null : null;

    [Rule]
    static Facts<SymbolFault> SameNames(Table<Symbol> types) =>
        from type in types.Rows
        where IsJudgedFact(type)
        from row in OnlyKey(type)
        from column in row.Columns.Rows
        where column.Name == type.Short
        select new SymbolFault(type, FaultKind.NameOfColumn, row.Short, type.Short);

    // What is said, one thing of each.

    [Rule] static Facts<FirstSymbolFault> First(Table<SymbolFault> all) => from one in all.Rows select new FirstSymbolFault(one.Symbol, one);

    [Rule]
    static Facts<Fault> OfSymbols(Table<FirstSymbolFault> all) =>
        from one in all select new Fault(one.Fault.Kind >= FaultKind.WrongLimit ? FaultSite.Mark : FaultSite.Symbol, one.Symbol.Number, one.Fault.Kind, one.Fault.One, one.Fault.Other, null);

    [Rule] static Facts<IsBadTable> WithFault(Table<SymbolFault> all) => from one in all select new IsBadTable(one.Symbol);

    [Rule] static Facts<IsBadTable> Unsaid(Table<Symbol> types) => from type in types.Rows where IsNewTable(type) && (type.HasUnfitColumn || (type.HasFact && !type.HasCombine)) select new IsBadTable(type);
}

[Repeat(BoundedBy = "how many types refer to each other in a row")]
static class Requiring
{
    [Rule] static Facts<IsUsedSymbol> Asked(Table<Symbol> types) => from type in types.Rows where type.IsAsked select new IsUsedSymbol(type);

    [Rule]
    static Facts<IsUsedSymbol> Inside(Table<IsUsedSymbol> all) =>
        from one in all where Declaring.StandingOf(one.Symbol) is TypeUse.Optional or TypeUse.Set or TypeUse.Ref or TypeUse.Range from inside in one.Symbol.Of select new IsUsedSymbol(inside);

    [Rule]
    static Facts<IsUsedSymbol> OfColumns(Table<IsUsedSymbol> all) =>
        from one in all where Declaring.StandingOf(one.Symbol) is TypeUse.Struct or TypeUse.Row from column in one.Symbol.Columns.Rows select new IsUsedSymbol(column.Type);
}

[Repeat(BoundedBy = "how deep types are inside each other")]
static class Failing
{
    [Rule] static Facts<UseFault> Refused(Table<Symbol> types) => from type in types.Rows where Declaring.StandingOf(type) == TypeUse.Refused select new UseFault(type, FaultKind.NoSuchType, type);

    [Rule] static Facts<UseFault> NoTables(Table<Symbol> types) => from type in types.Rows where Declaring.StandingOf(type) == TypeUse.NoTable from rows in type.Of select new UseFault(type, FaultKind.NotATable, rows);

    static bool Passes(Ref<Symbol> type) => type.Form is SymbolForm.Nullable or SymbolForm.Set;

    [Rule]
    static Facts<UseFault> Around(Table<UseFault> all, Table<Symbol> types) =>
        from one in all join type in types.Rows on (Ref<Symbol>?)one.Symbol equals type.Of where Passes(type) select new UseFault(type, one.Kind, one.Culprit);

    [Rule] static Facts<IsUnusable> Itself(Table<Symbol> types) => from type in types.Rows where Declaring.StandingOf(type) is TypeUse.Silent or TypeUse.Refused or TypeUse.NoTable select new IsUnusable(type);

    [Rule] static Facts<IsUnusable> Empty(Table<Symbol> types) => from type in types.Rows where Declaring.StandingOf(type) == TypeUse.Struct && type.Columns.Count == 0 select new IsUnusable(type);

    [Rule] static Facts<IsUnusable> OfInside(Table<Symbol> types) => from type in types.Rows where Passes(type) from inside in type.Of where inside.IsUnusable select new IsUnusable(type);

    [Rule]
    static Facts<IsUnusable> OfColumn(Table<Symbol> types) =>
        from type in types.Rows
        where Declaring.StandingOf(type) == TypeUse.Struct
        from column in type.Columns.Rows
        where column.Type.IsUnusable || !Declaring.IsPlain(Declaring.StandingOf(column.Type))
        select new IsUnusable(type);

    [Rule] static Facts<HasFloating> Numbers(Table<Symbol> types) => from type in types.Rows where type.Form == SymbolForm.Primitive && type.Primitive is Primitive.F32 or Primitive.F64 select new HasFloating(type);

    [Rule]
    static Facts<HasFloating> Structs(Table<Symbol> types) =>
        from type in types.Rows where Declaring.StandingOf(type) == TypeUse.Struct from column in type.Columns.Rows where column.Type.HasFloating select new HasFloating(type);
}

[Repeat(BoundedBy = "how deep types are declared inside each other")]
static class Nested
{
    [Rule] static Facts<IsDeclaredIn> Itself(Table<Symbol> types) => from type in types.Rows where type.HasTable || type.HasFact select new IsDeclaredIn(type, type);

    [Rule] static Facts<IsDeclaredIn> Further(Table<IsDeclaredIn> all) => from one in all from outer in one.Outer.In select new IsDeclaredIn(one.Symbol, outer);
}

/// <summary>Reads the types that a program declares or uses.</summary>
[Pipeline(
    Inputs = [typeof(Symbol), typeof(SymbolColumn), typeof(Name), typeof(byte)],
    Stages = [typeof(Declaring), typeof(Faults)],
    Outputs = [typeof(SymbolUse), typeof(IsUsedSymbol), typeof(IsUnusable), typeof(IsBadTable), typeof(KeyCount), typeof(FirstFault), typeof(FaultNumber), typeof(FaultSize), typeof(Fault)])]
public static partial class DeclarationCheck;
