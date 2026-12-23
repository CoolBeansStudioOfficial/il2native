using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>
/// Which values of a repeat are best gone on with first. If no rule can make a better value from the values it reads, the
/// best one of all that wait can never be replaced. So with these first, hardly any is gone on with twice (Dijkstra 1959;
/// for many at a time, Meyer and Sanders 2003).
/// </summary>
sealed partial class Divider
{
    /// <summary>Whether larger values are better, and a row count that is zero if no value leads to a better one. Null if some may.</summary>
    (bool IsLargest, int Improving)? PreferenceOf(Repeat repeat, Dictionary<string, Growing> growing)
    {
        var facts = growing.Values.Select(g => g.Fact).ToList();
        var isLargest = facts[0].Combine == Combining.Max;
        if (facts.Any(f => f.Combine != (isLargest ? Combining.Max : Combining.Min) || f.Nesting > 0 || !IsReducible(f.Combine, f.Columns[f.Keys].Type))) return null;
        var amounts = new List<(int Rows, Func<KernelWriter, Leaf> IsBroken)>();
        foreach (var step in repeat.Rules)
        {
            if (!Reads(step, growing)) continue;
            var definitions = Nodes.All(step.Rows).OfType<Let>().ToDictionary(l => l.Variable.Id, l => l.Value);
            foreach (var present in Nodes.All(step.Rows).OfType<Present>()) definitions[present.Value.Id] = new ValueOf(present.Value.Type, present.Optional);
            var emit = (Emit)step.Output;
            var fact = growing[emit.Fact].Fact;
            if (!IsNoBetter(emit.Columns[fact.Keys], definitions)) return null;

            // Every value that the rule reads must be one that its result is no better than.
            var read = Nodes.All(step).Where(IsGrowingValue).Distinct().ToList();
            if (read.Any(r => !Bounds(emit.Columns[fact.Keys], definitions).Contains(r))) return null;
        }

        return (isLargest, amounts.Count == 0 ? never : Before(() =>
        {
            var all = Count();
            foreach (var count in CountOf(amounts)) Command(CommandKind.Tally, all, count);
            return all;
        }));

        bool IsGrowingValue(object node) => node switch
        {
            FactOf fact => growing.ContainsKey(fact.Fact),
            ColumnOf column => growing.TryGetValue(column.Table, out var of) && column.Name == of.Fact.Columns[of.Fact.Keys].Name,
            _ => false,
        };

        // The values that a result is no better than.
        IEnumerable<object> Bounds(Expr value, Dictionary<int, Expr> definitions) => value switch
        {
            Local local when definitions.TryGetValue(local.Id, out var definition) => Bounds(definition, definitions),
            ValueOf of => Bounds(of.Optional, definitions),
            Some some => Bounds(some.Value, definitions),
            Binary { Kind: BinaryKind.Min or BinaryKind.Max } both => Bounds(both.Left, definitions).Concat(Bounds(both.Right, definitions)),
            Binary { Kind: BinaryKind.AddSaturating or BinaryKind.SubtractSaturating } both => Bounds(both.Left, definitions),
            _ when IsGrowingValue(value) => [value],
            _ => [],
        };

        bool IsNoBetter(Expr value, Dictionary<int, Expr> definitions)
        {
            switch (value)
            {
                case Local local when definitions.TryGetValue(local.Id, out var definition): return IsNoBetter(definition, definitions);
                case ValueOf of: return IsNoBetter(of.Optional, definitions);
                case Some some: return IsNoBetter(some.Value, definitions);
                case Binary { Kind: var kind } both when kind == (isLargest ? BinaryKind.Min : BinaryKind.Max):
                    // The worse of two is no better than either.
                    return IsNoBetter(both.Left, definitions) || IsNoBetter(both.Right, definitions);
                case Binary { Kind: var kind } both when kind == (isLargest ? BinaryKind.SubtractSaturating : BinaryKind.AddSaturating):
                    return IsNoBetter(both.Left, definitions) && NeverNegative(both.Right, definitions);
                default: return IsGrowingValue(value);
            }
        }

        // Whether an amount can only be negative in some row of one table, which is then looked at.
        bool NeverNegative(Expr amount, Dictionary<int, Expr> definitions)
        {
            for (var i = 0; i < definitions.Count && Nodes.All(amount).OfType<Local>().Any(l => definitions.ContainsKey(l.Id)); i++) amount = Nodes.Replace(amount, definitions);
            if (amount.Type is not PrimitiveType { Kind: var kind } || Nodes.All(amount).Any(IsGrowingValue)) return false;
            if (kind is Primitive.U8 or Primitive.U16 or Primitive.U32 or Primitive.U64) return true;
            var rows = Nodes.All(amount).OfType<Local>().Distinct().ToList();
            if (rows.Count > 1 || rows.Any(r => r.Type is not RefType || growing.ContainsKey(((RefType)r.Type).Table)) || Nodes.All(amount).Any(n => n is ValueOf)) return false;
            var frame = rows.Count == 0 ? new Frame(One, NoVariables) : new(layouts.Tables[((RefType)rows[0].Type).Table].Rows, new() { [rows[0].Id] = new(rows[0].Type, []) });
            amounts.Add((frame.Rows, w =>
            {
                w.Bind(frame.Variables);
                return w.Op(BinaryKind.Less, w.Evaluate(amount).Only, w.Constant(kind, "0"));
            }));
            return true;
        }
    }
}
