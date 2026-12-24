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
    sealed class States(Layouts layouts, PlanType type)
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

        /// <summary>Every value, for computing with it while compiling. Null if a number is too large for that.</summary>
        public IReadOnlyList<object>? Known(Layouts layouts)
        {
            IReadOnlyList<object>? Of(PlanType part)
            {
                if (layouts.Structure(part) is { } structure)
                {
                    IReadOnlyList<object[]>? all = [[]];
                    foreach (var field in structure.Fields)
                    {
                        var values = Of(field.Type);
                        all = values is null || all is null ? null : [.. all.SelectMany(a => values.Select(v => (object[])[.. a, v]))];
                    }

                    return all;
                }

                if (part is not NamedType named) return [false, true];
                var numbers = layouts.Enumeration(named).Values.Select(v => v.Number).Distinct().ToList();
                return numbers.All(n => long.TryParse(n, out _)) ? [.. numbers.Select(n => (object)long.Parse(n, System.Globalization.CultureInfo.InvariantCulture))] : null;
            }

            return Of(type);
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

    Frame Table(string table, params Local[] rows) =>
        new(layouts.Tables[table].Rows, rows.ToDictionary(r => r.Id, r => new Source(r.Type, [])));

    int Links(Frame rows, Expr next)
    {
        var link = Column();
        Apply(rows, [link], w => w.Store([link], w.Evaluate(next)));
        return link;
    }

    void Loop(int limit, Rounds rounds, Action body)
    {
        var before = commands;
        (commands, outside) = ([], before);
        body();
        var round = commands;
        (commands, outside) = (before, null);
        commands.Add(new(CommandKind.Loop, -1, now, [limit, rounds], round));
    }

    /// <summary>How many rows have a flag that is true of them.</summary>
    int CountOf(int rows, Func<KernelWriter, Leaf> flag)
    {
        return CountOf([(rows, w => flag(w))])[0];
    }

    /// <summary>The same for several parts at once.</summary>
    IReadOnlyList<int> CountOf(IReadOnlyList<(int Rows, Func<KernelWriter, Leaf> Flag)> parts)
    {
        // A workgroup has 64 members to add up its numbers.
        if (parts.Count > 64) return [.. CountOf([.. parts.Take(64)]), .. CountOf([.. parts.Skip(64)])];
        var (all, numbers, results) = (parts.Count == 1 ? parts[0].Rows : Count(), Column(), parts.Select(_ => Count()).ToList());
        if (parts.Count > 1)
            foreach (var part in parts) Command(CommandKind.Tally, all, part.Rows);
        var bodies = parts.Select((p, i) => (p.Rows, (Action<KernelWriter>)(w => w.CountRow(p.Flag(w), numbers, i)))).ToList();
        var (reads, looked) = isGpu ? card.AddCount(bodies, numbers, all) : cpu.AddSweep(bodies, [numbers], isCount: true);
        Command(CommandKind.Count, kernels++, all, reads, looked, numbers, results);
        return results;
    }

    static Leaf IsRow(KernelWriter w, Leaf row) => w.Op(BinaryKind.GreaterOrEqual, row, w.Int(0));

    static string FormsLoop(string table) => $"References between rows of {Reading.ProgramReader.LastName(table)} form a loop.";

    void RequireNone(int rows, Func<KernelWriter, Leaf> isBroken, string problem) => Command(CommandKind.MustEqual, never, CountOf(rows, isBroken), problem);

    static Leaf Entry(KernelWriter w, Leaf row, int scale, Leaf state) =>
        w.Op(BinaryKind.Add, w.Op(BinaryKind.Multiply, row, w.Int(scale)), state);

    /// <summary>
    /// What two states of children are together, by their numbers, and the number of the start. Null if there are too many, or if it cannot be
    /// computed here.
    /// </summary>
    internal static (int States, int Start, IReadOnlyList<int> All)? Together(Layouts layouts, SolveUp up)
    {
        var (states, finite) = (new States(layouts, up.Start.Type), new Solving.Finite(layouts));
        if (states.Count > Rules.Tree.Few || states.Known(layouts) is not { } values || finite.Of(up.Start) is not { } first) return null;
        int NumberOf(object? value) => value is null ? -1 : values.ToList().FindIndex(v => Solving.Finite.AreEqual(v, value));
        var start = NumberOf(first);
        int[] all = [.. values.SelectMany(a => values.Select(b => NumberOf(finite.Of(up.Combined, (up.SoFar.Id, a), (up.Child.Id, b)))))];
        return start < 0 || all.Contains(-1) ? null : (values.Count, start, all);
    }
}
