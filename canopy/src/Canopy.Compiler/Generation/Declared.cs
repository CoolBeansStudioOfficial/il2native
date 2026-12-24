using System.Security.Cryptography;
using System.Text;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Generation;

/// <summary>A rule of a class, with what a caller of it is written with.</summary>
sealed record DeclaredRule(string Name, string Returns, IReadOnlyList<string> Rows, Rule Plan);

/// <summary>A class with rules.</summary>
/// <param name="Exact">For each rule with a copy that converts as .NET does, what scalar calls in its place.</param>
/// <param name="Name">Its full name.</param>
/// <param name="Metadata">What the C# compiler knows it by.</param>
sealed record DeclaredClass(string Name, string Metadata, IReadOnlyList<DeclaredRule> Rules, IReadOnlyList<(string Rule, string Call)> Exact);

/// <param name="Name">Its name without its namespace.</param>
/// <param name="Namespace">Empty for the global one.</param>
sealed record DeclaredPipeline(string Namespace, string Name, Pipeline Plan);

/// <summary>
/// All that the writer of the pipelines reads of a project. Nothing of the C# compiler is in it, and two are equal if the
/// same is written from them, which their hashes say. So a change to a project that leaves them equal writes nothing again.
/// </summary>
sealed class Declared : IEquatable<Declared>
{
    readonly Dictionary<string, TableDeclaration> tables;
    readonly Dictionary<string, TypeDeclaration> types;
    readonly Dictionary<string, RowFunction> functions = [];
    /// <summary>A hash of the text of all of it. The text is not kept, because it is as large as all the plans together.</summary>
    readonly string hash;

    Declared(Library parts, Library? library, IReadOnlyList<DeclaredClass> classes, IReadOnlyList<DeclaredPipeline> pipelines, bool isMerged, bool hasCards, Budget budget)
    {
        (Classes, Pipelines, IsMerged, HasCards, Budget, Library) = (classes, pipelines, isMerged, hasCards, budget, library);
        tables = parts.Tables.ToDictionary(t => t.Name);
        types = parts.Types.ToDictionary(t => t.Name);
        foreach (var description in parts.Descriptions) functions.Add(description.Name, description);
        foreach (var function in parts.Functions) functions[function.Name] = function;
        using var sum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Take(params object?[] part) => sum.AppendData(Encoding.UTF8.GetBytes(PlanText.Write(part)));
        Take(isMerged, hasCards, budget.Kernels, budget.Size, budget.IsShown);
        Take(parts);
        Take(library);
        foreach (var c in classes) Take(c.Name, c.Metadata, c.Exact.Select(e => new object?[] { e.Rule, e.Call }).ToList(), c.Rules.Select(r => new object?[] { r.Name, r.Returns, r.Rows, r.Plan }).ToList());
        foreach (var p in pipelines) Take(p.Namespace, p.Name, p.Plan);
        hash = System.Convert.ToHexString(sum.GetHashAndReset());
    }

    public IReadOnlyList<DeclaredClass> Classes { get; }

    public IReadOnlyList<DeclaredPipeline> Pipelines { get; }

    public bool IsMerged { get; }

    public bool HasCards { get; }

    public Budget Budget { get; }

    /// <summary>The plan the project's assembly carries, or null if it declares no stages.</summary>
    public Library? Library { get; }

    public TableDeclaration Table(string name) => name == Model.Bytes.Name ? Model.Bytes : tables[name];

    public TypeDeclaration Declaration(NamedType type) => types[type.Name];

    public RowFunction RowFunction(string name) => functions[name];

    public static Declared Of(ProgramReader program, bool isMerged, bool hasCards, Budget budget, IReadOnlyList<IMethodSymbol> exact)
    {
        var classes = program.Rules.GroupBy(r => r.Symbol.ContainingType, (type, rules) => (Type: type, Rules: rules.ToList()), SymbolEqualityComparer.Default)
            .Select(c => new DeclaredClass(
                Names.Of((INamedTypeSymbol)c.Type!), MetadataName((INamedTypeSymbol)c.Type!),
                [.. c.Rules.Select(r => new DeclaredRule(
                    r.Symbol.Name, r.Symbol.ReturnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    [.. r.Symbol.Parameters.Select(p => ((INamedTypeSymbol)p.Type).TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat))], r.Rule))],
                [.. c.Rules.Where(r => exact.Contains(r.Symbol, SymbolEqualityComparer.Default)).Select(r => (r.Symbol.Name, ExactRules.Dispatcher(r.Symbol)))]))
            .ToList();
        var pipelines = program.Pipelines.Select(p => new DeclaredPipeline(
            p.Symbol.ContainingNamespace.IsGlobalNamespace ? "" : p.Symbol.ContainingNamespace.ToDisplayString(), p.Symbol.Name, p.Plan)).ToList();
        return new(program.Model.Everything(), program.Library, classes, pipelines, isMerged, hasCards, budget);
    }

    static string MetadataName(INamedTypeSymbol type) =>
        type.ContainingType is { } outer ? $"{MetadataName(outer)}+{type.MetadataName}"
        : type.ContainingNamespace.IsGlobalNamespace ? type.MetadataName
        : $"{type.ContainingNamespace.ToDisplayString()}.{type.MetadataName}";

    public bool Equals(Declared? other) => other is not null && other.hash == hash;

    public override bool Equals(object? other) => Equals(other as Declared);

    public override int GetHashCode() => hash.GetHashCode();
}
