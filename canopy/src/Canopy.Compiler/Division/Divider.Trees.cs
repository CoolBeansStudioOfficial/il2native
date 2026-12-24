using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;
using Rounds = Canopy.Parallel.Rounds;

namespace Canopy.Compiler.Division;

/// <summary>
/// Trees and sequences. What a row does to a state is stored as a map: the state it makes from each state there is.
/// Maps of neighbouring rows are joined into maps of twice as many, so the number of rounds grows with the logarithm of
/// the number of rows and not with the depth of the tree.
/// </summary>
sealed partial class Divider
{
    /// <summary>The values a state can have, numbered.</summary>
    internal sealed class States(Layouts layouts, PlanType type)
    {
        /// <summary>The values of each leaf.</summary>
        readonly IReadOnlyList<(Primitive Kind, IReadOnlyList<string> Values)> leaves = [.. LeavesOf(layouts, type)];

        public int Count => leaves.Aggregate(1, (count, leaf) => count * leaf.Values.Count);

        /// <summary>Every value, as the 64-bit numbers of its leaves.</summary>
        public IReadOnlyList<IReadOnlyList<string>> Values => leaves.Aggregate(
            (IReadOnlyList<IReadOnlyList<string>>)[[]],
            (before, leaf) => [.. before.SelectMany(b => leaf.Values.Select(v => (IReadOnlyList<string>)[.. b, v switch { "true" => "1L", "false" => "0L", _ => leaf.Kind == Primitive.U64 ? $"unchecked((long){v}ul)" : v + "L" }]))]);

        static IEnumerable<(Primitive, IReadOnlyList<string>)> LeavesOf(Layouts layouts, PlanType type) =>
            layouts.Structure(type) is { } structure ? structure.Fields.SelectMany(f => LeavesOf(layouts, f.Type))
            : type is NamedType named ? [(layouts.Leaves(type)[0], [.. layouts.Enumeration(named).Values.Select(v => v.Number).Distinct()])]
            : [(Primitive.Bool, ["false", "true"])];

        /// <summary>Every value, as the numbers of its leaves. A bool is 0 or 1. Null if a number is too large for that.</summary>
        public IReadOnlyList<IReadOnlyList<long>>? Known(Layouts layouts)
        {
            var numbers = LeavesOf(layouts, type).Select(leaf => leaf.Item2.Select(v => v == "true" ? 1 : v == "false" ? 0 : long.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : (long?)null).ToList()).ToList();
            return numbers.Any(leaf => leaf.Contains(null)) ? null
                : numbers.Aggregate((IReadOnlyList<IReadOnlyList<long>>)[[]], (before, leaf) => [.. before.SelectMany(b => leaf.Select(v => (IReadOnlyList<long>)[.. b, v!.Value]))]);
        }

        public Leaf NumberOf(KernelWriter w, Value value)
        {
            var number = w.Int(0);
            for (var i = 0; i < leaves.Count; i++)
            {
                var digit = w.Int(0);
                for (var j = 1; j < leaves[i].Values.Count; j++)
                    digit = w.If(w.Op(BinaryKind.Equal, value.Leaves[i], w.Constant(leaves[i].Kind, leaves[i].Values[j])), w.Int(j), digit);
                number = i == 0 ? digit : w.Op(BinaryKind.Add, w.Op(BinaryKind.Multiply, number, w.Int(leaves[i].Values.Count)), digit);
            }

            return number;
        }

        public Value ValueOf(KernelWriter w, Leaf number)
        {
            var values = new Leaf[leaves.Count];
            for (var i = leaves.Count - 1; i >= 0; i--)
            {
                var (kind, all) = leaves[i];
                var digit = i == 0 ? number : w.Op(BinaryKind.Remainder, number, w.Int(all.Count));
                if (i > 0) number = w.Op(BinaryKind.Divide, number, w.Int(all.Count));
                values[i] = w.Constant(kind, all[0]);
                for (var j = 1; j < all.Count; j++) values[i] = w.If(w.Op(BinaryKind.Equal, digit, w.Int(j)), w.Constant(kind, all[j]), values[i]);
            }

            return new(type, values);
        }
    }

    int Links(Frame rows, Expr next)
    {
        var link = Column();
        Apply(rows, [link], w => w.Store([link], w.Evaluate(next)));
        return link;
    }

    /// <summary>The same for several parts at once.</summary>
    static Leaf IsRow(KernelWriter w, Leaf row) => w.Op(BinaryKind.GreaterOrEqual, row, w.Int(0));

    static string FormsLoop(string table) => $"References between rows of {Reading.ProgramReader.LastName(table)} form a loop.";

    static Leaf Entry(KernelWriter w, Leaf row, int scale, Leaf state) =>
        w.Op(BinaryKind.Add, w.Op(BinaryKind.Multiply, row, w.Int(scale)), state);
}
