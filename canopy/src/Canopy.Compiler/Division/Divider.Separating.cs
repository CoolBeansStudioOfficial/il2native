using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;

namespace Canopy.Compiler.Division;

sealed partial class Divider
{
    /// <summary>The facts that only pass rows from one part of a rule to the next.</summary>
    readonly Dictionary<string, FactTable> helpers = [];

    FactTable Fact(string name) => helpers.TryGetValue(name, out var helper) ? helper : (FactTable)plan.Contents.Tables.First(t => t.Name == name);
}
