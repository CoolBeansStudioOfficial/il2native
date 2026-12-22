using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Generation;

/// <summary>
/// Writes what Canopy adds to a table: what scalar execution needs to know about it, the columns of a referenced row,
/// and the fact of a referenced row.
/// </summary>
static class TableWriter
{
    static readonly SymbolDisplayFormat Global = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    public static string Write(INamedTypeSymbol symbol, TableDeclaration table, Model model)
    {
        var code = new CodeWriter();
        var type = symbol.ToDisplayString(Global);
        var access = symbol.DeclaredAccessibility == Accessibility.Public
            && Containers(symbol).All(c => c.DeclaredAccessibility == Accessibility.Public) ? "public" : "internal";
        var inNamespace = !symbol.ContainingNamespace.IsGlobalNamespace;
        if (inNamespace) code.Open($"namespace {symbol.ContainingNamespace.ToDisplayString()}");

        var containers = Containers(symbol).Reverse().ToList();
        foreach (var container in containers) code.Open($"partial {Keyword(container)} {container.Name}");
        code.Open($"partial record struct {symbol.Name} : global::Canopy.Scalar.ITable<{type}>");
        WriteInfo(code, type, table, model);
        code.Close();
        foreach (var _ in containers) code.Close();

        code.Line();
        code.Line($"/// <summary>The columns of a referenced {symbol.Name}.</summary>");
        code.Open($"{access} static class {GeneratedNames.Columns(symbol)}");
        code.Open($"extension(global::Canopy.Ref<{type}> row)");
        foreach (var column in table.Columns)
            code.Line($"public {TypeOf(symbol, column.Name)} {column.Name} => global::Canopy.Scalar.Access.Load(row).{column.Name};");
        if (table is FactTable { Nesting: > 0 })
        {
            code.Line();
            code.Line("/// <summary>How deep the row is nested. One that refers to no such row has nesting 0.</summary>");
            code.Line("public int Nesting => global::Canopy.Scalar.Access.Nesting(row);");
        }

        code.Close();
        code.Close();

        if (table is FactTable fact)
        {
            if (fact.Keys == 1 && fact.Columns[0].Type is RefType) WriteFactOfRow(code, symbol, type, fact, access);
            if (inNamespace) code.Close();
            code.Open($"namespace {GeneratedNames.Namespace}");
            code.Line("[global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
            code.Open($"public static class {GeneratedNames.Access(table.Name)}");
            code.Line($"public static void Declare(global::Canopy.Scalar.ScalarRun run) => run.Declare<{type}>();");
            code.Line($"public static object Rows(global::Canopy.Scalar.ScalarRun run) => run.Rows<{type}>();");
            code.Line($"public static void Finish(global::Canopy.Scalar.ScalarRun run) => run.Finish<{type}>();");
            code.Close();
            code.Close();
        }
        else if (inNamespace)
        {
            code.Close();
        }

        return code.ToString();
    }

    static void WriteInfo(CodeWriter code, string type, TableDeclaration table, Model model)
    {
        code.Line($"static global::Canopy.Scalar.TableInfo<{type}> global::Canopy.Scalar.ITable<{type}>.Info {{ get; }} = new()");
        code.Line("{");
        code.Line($"Name = \"{ProgramReader.LastName(table.Name)}\",");
        code.Line($"RowSize = {table.Columns.Sum(c => Size(c.Type, model))},");
        var moved = table.Columns.Where(c => c.Type is RefType or RangeType or OptionalType).ToList();
        code.Line(moved.Count == 0
            ? "Import = static (row, _) => row,"
            : $"Import = static (row, importer) => row with {{ {string.Join(", ", moved.Select(c => $"{c.Name} = importer.{(c.Type is OptionalType ? "MoveOptional" : "Move")}(row.{c.Name})"))} }},");
        WriteColumns(code, type, table, model);
        if (table is FactTable fact)
        {
            var keys = fact.Columns.Take(fact.Keys).ToList();
            code.Line($"Order = static (a, b) => {Comparison(fact.Columns.SelectMany(c => Leaves(c.Name, c.Type, model)), "a", "b")},");
            var equal = keys.Count == 0 ? "true" : string.Join(" && ", keys.Select(k => $"a.{k.Name} == b.{k.Name}"));
            var hash = keys.Aggregate("0", (inner, k) => $"global::System.HashCode.Combine({inner}, row.{k.Name})");
            code.Line($"Keys = new global::Canopy.Scalar.KeyComparer<{type}>(static (a, b) => {equal}, static row => {hash}),");
            code.Line($"Combine = global::Canopy.Combine.{fact.Combine},");
            code.Line($"Limit = {fact.Limit},");
            if (fact.Nesting > 0)
            {
                var nested = fact.Columns.Where(c => (c.Type is OptionalType o ? o.Of : c.Type) is RefType r && model.Table(r.Table) is FactTable { Nesting: > 0 }).ToList();
                code.Line($"Nesting = {fact.Nesting},");
                code.Line($"NestingOf = static row => {nested.Aggregate("0", (deepest, c) => $"global::System.Math.Max({deepest}, global::Canopy.Scalar.Access.Inside(row.{c.Name}))")},");
            }

            var value = fact.HasValue ? fact.Columns[fact.Keys] : null;
            var merge = fact.Combine switch
            {
                Combining.Any when value is not null => $"held with {{ {value.Name} = held.{value.Name} | next.{value.Name} }}",
                Combining.All => $"held with {{ {value!.Name} = held.{value.Name} & next.{value.Name} }}",
                Combining.Min => $"{Comparison(Leaves(value!.Name, value.Type, model), "next", "held")} < 0 ? next : held",
                Combining.Max => $"{Comparison(Leaves(value!.Name, value.Type, model), "next", "held")} > 0 ? next : held",
                Combining.Sum => $"held with {{ {value!.Name} = unchecked(({Keyword(((PrimitiveType)value.Type).Kind)})(held.{value.Name} + next.{value.Name})) }}",
                _ => "held",
            };
            code.Line($"Merge = static (held, next) => {merge},");
        }

        code.Close("};");
    }

    /// <summary>Writes how a row goes to columns and back, as <see cref="Division.Layouts"/> stores it.</summary>
    static void WriteColumns(CodeWriter code, string type, TableDeclaration table, Model model)
    {
        var kinds = "";
        var saves = new List<string>();
        var loads = new List<string>();
        for (var i = 0; i < table.Columns.Count; i++)
        {
            var isTotal = table is FactTable { Combine: Combining.Sum } fact && i == fact.Keys;
            loads.Add(Column($"row.{table.Columns[i].Name}", table.Columns[i].Type, isTotal));
        }

        code.Line($"Columns = \"{kinds}\",");
        code.Line($"Save = static (row, at, to) => {{ {string.Join(" ", saves)} }},");
        code.Line($"Load = static (from, at) => new {type}({string.Join(", ", loads)}),");

        string Column(string path, PlanType columnType, bool isWide)
        {
            var at = kinds.Length;
            switch (columnType)
            {
                case RefType row:
                    kinds += "n";
                    saves.Add($"to.Set({at}, at, {path});");
                    return $"from.Ref<{Name(row.Table)}>({at}, at)";
                case OptionalType { Of: RefType row }:
                    kinds += "n";
                    saves.Add($"to.SetOptional({at}, at, {path});");
                    return $"from.OptionalRef<{Name(row.Table)}>({at}, at)";
                case RangeType range:
                    kinds += "nn";
                    saves.Add($"to.Set({at}, at, {path});");
                    return $"from.Range<{Name(range.Table)}>({at}, at)";
                case NamedType named when model.Declaration(named) is StructDeclaration s:
                    return $"new global::{named.Name}({string.Join(", ", s.Fields.Select(f => Column($"{path}.{f.Name}", f.Type, false)))})";
            }

            var cast = columnType is NamedType name ? $"(global::{name.Name})" : "";
            var kind = columnType is NamedType e ? ((EnumDeclaration)model.Declaration(e)).Underlying : ((PrimitiveType)columnType).Kind;
            var wide = isWide || kind is Primitive.I64 or Primitive.U64 or Primitive.F64;
            var isSmall = table is InputTable && Division.Layouts.IsSmall(kind, columnType is NamedType declared ? (EnumDeclaration)model.Declaration(declared) : null);
            kinds += wide ? "w" : isSmall ? "s" : "n";
            var stored = kind switch
            {
                Primitive.Bool => $"{path} ? 1 : 0",
                Primitive.F32 => $"global::System.BitConverter.SingleToInt32Bits({path})",
                Primitive.F64 => $"global::System.BitConverter.DoubleToInt64Bits({path})",
                _ => $"unchecked(({(wide ? "long" : "int")}){path})",
            };
            saves.Add($"to.{(isSmall ? "SetSmall" : "Set")}({at}, at, {stored});");
            var value = $"from.{(wide ? "Wide" : isSmall ? "Small" : "Narrow")}({at}, at)";
            return kind switch
            {
                Primitive.Bool => $"{value} != 0",
                Primitive.F32 => $"global::System.BitConverter.Int32BitsToSingle({value})",
                Primitive.F64 => $"global::System.BitConverter.Int64BitsToDouble({value})",
                _ => $"{cast}unchecked(({Keyword(kind)}){value})",
            };
        }

        static string Name(string rows) => rows == Model.Bytes.Name ? "byte" : $"global::{rows}";
    }

    static void WriteFactOfRow(CodeWriter code, INamedTypeSymbol symbol, string type, FactTable fact, string access)
    {
        const string Scalar = "global::Canopy.Scalar.Access";
        var target = ((INamedTypeSymbol)Property(symbol, fact.Columns[0].Name).Type).TypeArguments[0].ToDisplayString(Global);
        var key = fact.HasValue ? $"new {type}(row, default!)" : $"new {type}(row)";
        var value = fact.HasValue ? fact.Columns[fact.Keys].Name : null;
        var valueType = value is null ? "bool" : TypeOf(symbol, value);
        var find = $"{Scalar}.Find(row, {key}, out var fact)";
        var (result, body) = fact.Combine switch
        {
            Combining.Any => ("bool", value is null ? $"{Scalar}.Find(row, {key}, out _)" : $"{find} && fact.{value}"),
            Combining.All => ("bool", $"!{find} || fact.{value}"),
            Combining.Sum => (valueType, $"{find} ? fact.{value} : default"),
            Combining.Union => ($"global::Canopy.Set<{valueType}>", $"{Scalar}.FindSet(row, {key}, static fact => fact.{value}, {Everything()})"),
            _ => ($"{valueType}?", $"{find} ? fact.{value} : null"),
        };

        code.Line();
        code.Line($"/// <summary>The fact {symbol.Name} of a referenced row.</summary>");
        code.Open($"{access} static class {GeneratedNames.Fact(symbol)}");
        code.Open($"extension(global::Canopy.Ref<{target}> row)");
        code.Line($"public {result} {symbol.Name} => {body};");
        code.Close();
        code.Close();

        string Everything() =>
            fact.Limit > 0 && fact.Columns[1].Type is RefType
                ? $"static row => {Scalar}.AllRows<{target}, {((INamedTypeSymbol)Property(symbol, value!).Type).TypeArguments[0].ToDisplayString(Global)}>(row)"
                : "null";
    }

    static IEnumerable<INamedTypeSymbol> Containers(INamedTypeSymbol symbol)
    {
        for (var outer = symbol.ContainingType; outer is not null; outer = outer.ContainingType) yield return outer;
    }

    static string Keyword(INamedTypeSymbol type) => (type.TypeKind, type.IsRecord) switch
    {
        (TypeKind.Struct, true) => "record struct",
        (TypeKind.Struct, false) => "struct",
        (TypeKind.Interface, _) => "interface",
        (_, true) => "record",
        _ => "class",
    };

    static IPropertySymbol Property(INamedTypeSymbol symbol, string name) => symbol.GetMembers(name).OfType<IPropertySymbol>().First();

    static string TypeOf(INamedTypeSymbol symbol, string column) => Property(symbol, column).Type.ToDisplayString(Global);

    static int Size(PlanType type, Model model) => type switch
    {
        PrimitiveType primitive => primitive.Kind switch
        {
            Primitive.Bool or Primitive.I8 or Primitive.U8 => 1,
            Primitive.I16 or Primitive.U16 => 2,
            Primitive.I64 or Primitive.U64 or Primitive.F64 => 8,
            _ => 4,
        },
        NamedType named => model.Declaration(named) switch
        {
            EnumDeclaration e => Size(new PrimitiveType(e.Underlying), model),
            StructDeclaration s => s.Fields.Sum(f => Size(f.Type, model)),
            _ => 0,
        },
        RangeType => 8,
        _ => 4,
    };

    /// <summary>The comparisons of one column, with <c>{0}</c> and <c>{1}</c> for the rows.</summary>
    static IEnumerable<string> Leaves(string path, PlanType type, Model model)
    {
        switch (type)
        {
            case OptionalType: return [$"global::Canopy.Scalar.Access.Compare({{0}}.{path}, {{1}}.{path})"];
            case NamedType named when model.Declaration(named) is StructDeclaration s:
                return s.Fields.SelectMany(f => Leaves($"{path}.{f.Name}", f.Type, model));
            case NamedType named when model.Declaration(named) is EnumDeclaration e:
                var number = Keyword(e.Underlying);
                return [$"(({number}){{0}}.{path}).CompareTo(({number}){{1}}.{path})"];
            case PrimitiveType { Kind: Primitive.F32 }: return [Bits("SingleToInt32Bits")];
            case PrimitiveType { Kind: Primitive.F64 }: return [Bits("DoubleToInt64Bits")];
            default: return [$"{{0}}.{path}.CompareTo({{1}}.{path})"];
        }

        string Bits(string convert) =>
            $"global::System.BitConverter.{convert}({{0}}.{path}).CompareTo(global::System.BitConverter.{convert}({{1}}.{path}))";
    }

    /// <summary>Compares column by column. The first difference decides.</summary>
    static string Comparison(IEnumerable<string> leaves, string left, string right)
    {
        var parts = leaves.Select(leaf => string.Format(leaf, left, right)).ToList();
        var result = parts[parts.Count - 1];
        for (var i = parts.Count - 2; i >= 0; i--) result = $"{parts[i]} is var c{i} and not 0 ? c{i} : {result}";
        return parts.Count == 1 ? result : $"({result})";
    }

    static string Keyword(Primitive primitive) => primitive switch
    {
        Primitive.Bool => "bool",
        Primitive.I8 => "sbyte",
        Primitive.U8 => "byte",
        Primitive.I16 => "short",
        Primitive.U16 => "ushort",
        Primitive.I32 => "int",
        Primitive.U32 => "uint",
        Primitive.I64 => "long",
        Primitive.U64 => "ulong",
        Primitive.F32 => "float",
        _ => "double",
    };
}
