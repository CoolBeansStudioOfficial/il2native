using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Reading;

/// <summary>
/// What the generator found wrong in a project, so that the analyzer beside it in the same C# compiler need not read the
/// project a second time. It is found by the first file of the project, and it is used only for a compilation that has exactly
/// the same files and references beside what Canopy's generator added. Without it the analyzer reads the project itself.
/// </summary>
static class SharedReading
{
    static readonly ConditionalWeakTable<SyntaxTree, Entry> readings = new();

    sealed record Entry(IReadOnlyList<SyntaxTree> Trees, IReadOnlyList<MetadataReference> References, IReadOnlyList<Diagnostic> Problems);

    /// <param name="compilation">As the generator is given it, without anything that it adds.</param>
    public static void Keep(Compilation compilation, IReadOnlyList<Diagnostic> problems)
    {
        var trees = compilation.SyntaxTrees.ToList();
        if (trees.Count == 0) return;
        lock (readings)
        {
            readings.Remove(trees[0]);
            readings.Add(trees[0], new(trees, [.. compilation.References], problems));
        }
    }

    /// <summary>What was found wrong with the project of this compilation, or null if it has not been read.</summary>
    public static IReadOnlyList<Diagnostic>? Find(Compilation compilation)
    {
        var trees = compilation.SyntaxTrees.Where(t => !IsGenerated(t)).ToList();
        if (trees.Count == 0) return null;
        lock (readings)
            return readings.TryGetValue(trees[0], out var known) && known.Trees.SequenceEqual(trees) && known.References.SequenceEqual(compilation.References)
                ? known.Problems
                : null;
    }

    /// <summary>Whether Canopy's generator wrote a file, which the C# compiler names after the generator.</summary>
    static bool IsGenerated(SyntaxTree tree) => tree.FilePath.Contains("Canopy.Compiler.CanopyGenerator");
}
