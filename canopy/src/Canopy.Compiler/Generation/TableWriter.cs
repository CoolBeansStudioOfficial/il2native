using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Generation;

/// <summary>
/// Has Canopy's own rules write what Canopy adds to tables: what scalar execution needs to know about each, the columns of a
/// referenced row, and the fact of a referenced row.
/// </summary>
static class TableWriter
{
    static readonly SymbolDisplayFormat Global = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>The code for each table, in their order.</summary>
    public static IReadOnlyList<byte[]> Write(IReadOnlyList<(INamedTypeSymbol Symbol, TableDeclaration Table)> tables, Model model)
    {
        if (tables.Count == 0) return [];
        var input = new TableWriting.Input();
        var flat = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, model.Table, name => model.Declaration(new(name)));
        foreach (var (_, table) in tables) flat.LearnTable(table.Name);
        flat.Fill();
        var steps = input.LineStep.AddRange([.. Enum.GetValues<Line>().SelectMany(line => Enum.GetValues<Step>().Select(step => new LineStep(line, step)))]);
        foreach (var (symbol, table) in tables)
        {
            var containers = Containers(symbol).Reverse().ToList();
            input.Source.Add(new(
                flat.TableOf(table.Name), flat.Bytes(symbol.ContainingNamespace.IsGlobalNamespace ? "" : symbol.ContainingNamespace.ToDisplayString()),
                flat.Bytes(symbol.ToDisplayString(Global)), flat.Bytes(symbol.Name), flat.Bytes(GeneratedNames.Local(symbol)), flat.Bytes(GeneratedNames.Access(table.Name)),
                containers.Append(symbol).All(c => c.DeclaredAccessibility == Accessibility.Public),
                input.Container.AddRange([.. containers.Select(c => new Container(flat.Bytes(Keyword(c)), flat.Bytes(c.Name)))]),
                input.SourceColumn.AddRange([.. table.Columns.Select(c => TypeOf(symbol, c.Name)).ToList()
                    .Select(t => new SourceColumn(flat.Bytes(t.ToDisplayString(Global)), flat.Bytes(RowOf(t)?.ToDisplayString(Global) ?? "")))]), steps));
        }

        var result = OwnRules.Finish(options => TableWriting.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var (texts, at) = (new List<byte[]>(), 0);
        foreach (var size in output.CodeSize)
        {
            texts.Add(output.Text.Slice(at, (int)size.Bytes).ToArray());
            at += (int)size.Bytes;
        }

        return texts;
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

    static ITypeSymbol TypeOf(INamedTypeSymbol symbol, string column) => symbol.GetMembers(column).OfType<IPropertySymbol>().First().Type;

    static ITypeSymbol? RowOf(ITypeSymbol type) => type.Is("Ref") ? ((INamedTypeSymbol)type).TypeArguments[0] : null;
}
