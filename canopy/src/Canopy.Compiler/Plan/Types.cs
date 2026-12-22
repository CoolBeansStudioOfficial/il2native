namespace Canopy.Compiler.Plan;

/// <summary>The type of a value in a plan. Types are exact: nothing is narrowed for a device.</summary>
public abstract record PlanType;

public enum Primitive { Bool, I8, U8, I16, U16, I32, U32, I64, U64, F32, F64 }

public sealed record PrimitiveType(Primitive Kind) : PlanType;

/// <summary>An enum or a small struct, declared once in the plan.</summary>
public sealed record NamedType(string Name) : PlanType;

/// <summary>A row of a table.</summary>
public sealed record RefType(string Table) : PlanType;

/// <summary>Consecutive rows of a table.</summary>
public sealed record RangeType(string Table) : PlanType;

/// <summary>A value that may be missing.</summary>
public sealed record OptionalType(PlanType Of) : PlanType;

/// <summary>The value of a fact that is a set.</summary>
public sealed record SetType(PlanType Of) : PlanType;

/// <summary>The declaration of a named type.</summary>
public abstract record TypeDeclaration(string Name);

public sealed record EnumDeclaration(string Name, Primitive Underlying, Seq<EnumValue> Values) : TypeDeclaration(Name);

public sealed record EnumValue(string Name, string Number);

public sealed record StructDeclaration(string Name, Seq<Column> Fields) : TypeDeclaration(Name);

/// <summary>A column of a table, or a field of a struct.</summary>
public sealed record Column(string Name, PlanType Type);

/// <summary>How facts with one key are combined. The same names as in the language.</summary>
public enum Combining { Any, All, Min, Max, Union, Sum, Only }

/// <summary>A table. The host supplies its rows, or rules produce them.</summary>
public abstract record TableDeclaration(string Name, Seq<Column> Columns);

public sealed record InputTable(string Name, Seq<Column> Columns) : TableDeclaration(Name, Columns);

/// <summary>
/// A table of facts. The first <paramref name="Keys"/> columns are the key and the rest, if any, the value. Its rows
/// are unique on the key (for sets, on the key and member) and sorted by their columns.
/// </summary>
/// <param name="Limit">The most members a set may have before it is unknown, or zero.</param>
/// <param name="Nesting">
/// How deep rows may refer to each other, or zero if rows cannot be referred to while a repeat still produces them. If
/// there is a depth, rows are sorted by how deep they are nested, and then by their columns.
/// </param>
public sealed record FactTable(string Name, Seq<Column> Columns, int Keys, Combining Combine, int Limit, int Nesting)
    : TableDeclaration(Name, Columns)
{
    /// <summary>Whether there is at most one row for each row of another table.</summary>
    public bool AtMostOnePerRow => Combine != Combining.Union && Keys == 1 && Columns[0].Type is RefType;

    public bool HasValue => Keys < Columns.Count;
}
