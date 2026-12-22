using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Reading;

static class Names
{
    static readonly SymbolDisplayFormat Full = new(
        SymbolDisplayGlobalNamespaceStyle.Omitted,
        SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        SymbolDisplayGenericsOptions.IncludeTypeParameters,
        SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType);

    /// <summary>The name a type or function has in a plan.</summary>
    public static string Of(ISymbol symbol) => symbol.ToDisplayString(Full);

    public static string Of(IMethodSymbol rule, bool isRule) => isRule ? $"{Of(rule.ContainingType)}.{rule.Name}" : Of(rule);

    /// <summary>A name as part of an identifier. Different names give different identifiers.</summary>
    public static string Mangle(string name) => name.Replace("_", "__").Replace('.', '_');

    public static bool Is(this ITypeSymbol? type, string canopyName) =>
        type is not null && type.Name == canopyName
        && type.ContainingNamespace is { Name: "Canopy", ContainingNamespace.IsGlobalNamespace: true };

    public static AttributeData? Attribute(this ISymbol symbol, string canopyName) =>
        symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass.Is(canopyName));

    public static TypedConstant? Named(this AttributeData attribute, string name)
    {
        foreach (var argument in attribute.NamedArguments)
            if (argument.Key == name)
                return argument.Value;
        return null;
    }

    public static IEnumerable<INamedTypeSymbol> Types(this AttributeData attribute, string name) =>
        attribute.Named(name) is { IsNull: false } list ? list.Values.Select(v => v.Value).OfType<INamedTypeSymbol>() : [];

    public static Location? Location(this AttributeData attribute) =>
        attribute.ApplicationSyntaxReference is { } syntax
            ? Microsoft.CodeAnalysis.Location.Create(syntax.SyntaxTree, syntax.Span)
            : null;

    public static Location? Place(this ISymbol symbol) => symbol.Locations.FirstOrDefault();
}
