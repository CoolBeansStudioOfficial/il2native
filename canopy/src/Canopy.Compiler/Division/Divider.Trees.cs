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
    /// <summary>The values a state can have, numbered as <see cref="StateNumbering"/> says.</summary>
    internal sealed class States(Layouts layouts, PlanType type)
    {
        /// <summary>The values of each leaf, in the order of their digits, the most significant leaf first.</summary>
        readonly IReadOnlyList<(Primitive Kind, IReadOnlyList<string> Values, int Stride)> leaves = layouts.Numbered(type);

        public int Count => leaves.Count == 0 ? 1 : leaves[0].Stride * leaves[0].Values.Count;

        /// <summary>Every value, as the 64-bit numbers of its leaves.</summary>
        public IReadOnlyList<IReadOnlyList<string>> Values => All((leaf, v) => v switch { "true" => "1L", "false" => "0L", _ => leaf == Primitive.U64 ? $"unchecked((long){v}ul)" : v + "L" });

        /// <summary>Every value, as the numbers of its leaves. A bool is 0 or 1. A number that is too large for that is left out.</summary>
        public IReadOnlyList<IReadOnlyList<long?>> Known() => All((_, v) =>
            v == "true" ? 1 : v == "false" ? 0 : long.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : (long?)null);

        IReadOnlyList<IReadOnlyList<T>> All<T>(Func<Primitive, string, T> of) =>
            [.. Enumerable.Range(0, Count).Select(number => (IReadOnlyList<T>)[.. leaves.Select(leaf => of(leaf.Kind, leaf.Values[number / leaf.Stride % leaf.Values.Count]))])];

        /// <summary>
        /// The first of several values that follow each other, if they do. Then a value and its number are told from each other by where they begin, and not by
        /// comparing with one after the other: a processor often guesses wrong which one it is.
        /// </summary>
        static int? FirstInRow(Primitive kind, IReadOnlyList<string> values) =>
            values.Count > 2 && kind is Primitive.I8 or Primitive.U8 or Primitive.I16 or Primitive.U16 or Primitive.I32 or Primitive.U32
            && int.TryParse(values[0], System.Globalization.CultureInfo.InvariantCulture, out var first)
            && values.Index().All(v => int.TryParse(v.Item, System.Globalization.CultureInfo.InvariantCulture, out var number) && number == (long)first + v.Index) ? first : null;

        public Leaf NumberOf(KernelWriter w, Value value)
        {
            var number = w.Int(0);
            for (var i = 0; i < leaves.Count; i++)
            {
                var digit = w.Int(0);
                if (FirstInRow(leaves[i].Kind, leaves[i].Values) is { } first)
                {
                    // What is none of them counts as the first one, as below.
                    var from = first == 0 ? w.As(Primitive.I32, value.Leaves[i]) : w.Op(BinaryKind.Subtract, w.As(Primitive.I32, value.Leaves[i]), w.Int(first));
                    digit = w.If(w.Op(BinaryKind.Less, w.As(Primitive.U32, from), w.Constant(Primitive.U32, $"{leaves[i].Values.Count}")), from, digit);
                }
                else for (var j = 1; j < leaves[i].Values.Count; j++)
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
                var (kind, all, _) = leaves[i];
                var digit = i == 0 ? number : w.Op(BinaryKind.Remainder, number, w.Int(all.Count));
                if (i > 0) number = w.Op(BinaryKind.Divide, number, w.Int(all.Count));
                values[i] = w.Constant(kind, all[0]);
                if (FirstInRow(kind, all) is { } first) values[i] = w.As(kind, first == 0 ? digit : w.Op(BinaryKind.Add, digit, w.Int(first)));
                else for (var j = 1; j < all.Count; j++) values[i] = w.If(w.Op(BinaryKind.Equal, digit, w.Int(j)), w.Constant(kind, all[j]), values[i]);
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
