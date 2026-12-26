using System.Text;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Canopy.Compiler.Reading;

/// <summary>Puts what C# knows of some types, and of all that these are about, into the tables that Canopy's own rules read.</summary>
sealed class SymbolTables
{
    readonly Model model;
    readonly Dictionary<ITypeSymbol, int> numbers = new(SymbolEqualityComparer.IncludeNullability);
    readonly List<ITypeSymbol> found = [];
    readonly List<IReadOnlyList<IPropertySymbol>> columns = [];
    readonly List<(int Of, IPropertySymbol Property)> numbered = [];
    readonly int askedCount;

    public DeclarationCheck.Input Input { get; } = new();

    /// <summary>The types, by their numbers.</summary>
    public IReadOnlyList<ITypeSymbol> Found => found;

    public SymbolTables(Model model, IEnumerable<ITypeSymbol> asked)
    {
        this.model = model;
        foreach (var type in asked) Number(type);
        askedCount = found.Count;
        var outers = new HashSet<int>();
        for (var i = 0; i < found.Count; i++)
        {
            var own = found[i] is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsTupleType: false } plain && About(plain) is null && Model.PrimitiveOf(plain) is null && !WasSeen(plain) ? Model.Positional(plain) : [];
            columns.Add(own);
            if (About(found[i]) is { } inside) Number(inside);
            if (HasSource(found[i]) && (Model.IsTable(found[i]) || outers.Contains(i)) && found[i].ContainingType is { } outer) outers.Add(Number(outer));
            foreach (var property in own) Number(property.Type);
        }

        var names = new Dictionary<string, Ref<Name>>(StringComparer.Ordinal);
        var places = Input.Symbol.Reserve(found.Count);
        for (var i = 0; i < found.Count; i++)
        {
            var (type, at) = (found[i], i);
            var fact = FactOf(i);
            if (WasSeen(type)) seen.Add(i);
            var marked = type.Attribute("FactAttribute");
            var parts = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(model.Cancel)).OfType<TypeDeclarationSyntax>().ToList();
            var own = columns[i].Select((c, place) => new SymbolColumn(numbered.Count + place, NameOf(c.Name), places[numbers[c.Type]], place == columns[at].Count - 1, c.Name == "Nesting")).ToList();
            numbered.AddRange(columns[i].Select(c => (at, c)));
            Input.Symbol[places[i]] = new(
                i, FormOf(type), NameOf(type.Name), NameOf(type.ToDisplayString()), Model.PrimitiveOf(type) ?? default, About(type) is { } inside ? places[numbers[inside]] : null,
                type.ContainingType is { } outer && numbers.TryGetValue(outer, out var around) ? places[around] : null, i < askedCount, seen.Contains(i),
                type.NullableAnnotation == NullableAnnotation.Annotated, HasSource(type), type.IsRecord, type.IsReadOnly, parts.Any(p => p.Modifiers.Any(m => m.Text == "partial")),
                type is INamedTypeSymbol { IsGenericType: true }, type.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal, type.IsTupleType,
                type.SpecialType == SpecialType.System_Byte || type.Attribute("TableAttribute") is not null, marked is not null, fact is not null, fact?.Combine ?? default, fact?.Limit ?? 0, fact?.Nesting ?? 0,
                Input.SymbolColumn.AddRange([.. own]));
        }

        Ref<Name> NameOf(string text) => names.TryGetValue(text, out var known) ? known : names[text] = Input.Name.Add(new(Input.Bytes.AddRange(Encoding.UTF8.GetBytes(text))));
    }

    int Number(ITypeSymbol type)
    {
        if (numbers.TryGetValue(type, out var known)) return known;
        found.Add(type);
        return numbers[type] = found.Count - 1;
    }

    static bool HasSource(ITypeSymbol type) => type.DeclaringSyntaxReferences.Length > 0;

    /// <summary>Whether a type is a table that was looked at before.</summary>
    bool WasSeen(ITypeSymbol type) => Model.IsTable(type) && model.IsFit(type) is not null;

    /// <summary>Whether a type was a table that was looked at before, when it was put in.</summary>
    public bool WasSeen(int number) => seen.Contains(number);

    readonly HashSet<int> seen = [];

    SymbolForm FormOf(ITypeSymbol type) =>
        Model.PrimitiveOf(type) is not null ? SymbolForm.Primitive
        : type.TypeKind == TypeKind.Error ? SymbolForm.Error
        : type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? SymbolForm.Nullable
        : type.Is("Ref") ? SymbolForm.Ref
        : type.Is("Range") ? SymbolForm.Range
        : type.Is("Set") ? SymbolForm.Set
        : type.TypeKind == TypeKind.Enum ? SymbolForm.Enum
        : type.TypeKind != TypeKind.Struct ? SymbolForm.Other
        : model.IsFit(type) == false ? SymbolForm.Error
        : SymbolForm.Struct;

    /// <summary>The type that an optional value, a Ref, a Range or a Set is about.</summary>
    static ITypeSymbol? About(ITypeSymbol type) =>
        type is INamedTypeSymbol named && (type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T || type.Is("Ref") || type.Is("Range") || type.Is("Set")) ? named.TypeArguments[0] : null;

    public bool IsAsked(int number) => number < askedCount;

    public int InsideOf(int number) => numbers[About(found[number])!];

    /// <summary>The same, or nothing if the type is about no other.</summary>
    public int? InsideOrNone(int number) => About(found[number]) is { } inside ? numbers[inside] : null;

    public IEnumerable<IPropertySymbol> ColumnsOf(int number) => columns[number];

    /// <summary>The number of the type of a column.</summary>
    public int TypeOf(IPropertySymbol column) => numbers[column.Type];

    /// <summary>The type that has a column.</summary>
    public int OwnerOf(int column) => numbered[column].Of;

    public Location? PlaceOfColumn(int number) => numbered[number].Property.Place() ?? found[numbered[number].Of].Place();

    /// <summary>What [Fact] says of a type, or null if it says nothing that C# understands.</summary>
    public (Combining Combine, int Limit, int Nesting)? FactOf(int number) =>
        found[number].Attribute("FactAttribute") is { ConstructorArguments: [{ Value: int combine }] } fact
            ? ((Combining)combine, fact.Named("Limit")?.Value is int limit ? limit : 0, fact.Named("Nesting")?.Value is int nesting ? nesting : 0)
            : null;
}
