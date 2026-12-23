using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler;

/// <summary>The names of the classes Canopy generates.</summary>
static class GeneratedNames
{
    public const string Namespace = "Canopy.Generated";

    /// <summary>The class whose extension properties give the columns of a referenced row.</summary>
    public static string Columns(ITypeSymbol table) => $"{Local(table)}_Columns";

    /// <summary>The class whose extension property gives a fact of a referenced row.</summary>
    public static string Fact(ITypeSymbol fact) => $"{Local(fact)}_Fact";

    /// <summary>The class through which pipelines reach a table or the rules of a class, in any assembly.</summary>
    public static string Access(string name) => Names.Mangle(name);

    /// <summary>The name of a type after those that it is in.</summary>
    public static string Local(ITypeSymbol type) =>
        type.ContainingType is null ? type.Name : $"{Local(type.ContainingType)}_{type.Name}";
}
