using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>
/// Links along which values spread, for devices that can go along many of them at once. What a rule does to a value on its way is written
/// down as three words: it gives the least for all words up to some one, from there on as much more as they are more, and at the most the most. Adding,
/// subtracting, passing on, and the smaller or the larger of two are like that, and so is any number of them one after another.
/// </summary>
sealed partial class Divider
{
    const string MostWord = "4294967295";

    /// <summary>A link for each row of a rule that waits for only one fact, or null if what it does to a value is of another kind.</summary>
    Func<KernelWriter, IReadOnlyList<Leaf>>? LinkOf(Rule step, Wait wait, Frame frame, Dictionary<string, Growing> growing, Func<KernelWriter, bool, Leaf> walk)
    {
        var (emit, from, isFlag) = ((Emit)step.Output, growing[wait.Fact], growing[wait.Fact].IsFlag);
        var to = growing[emit.Fact];
        var steps = StepsOf(step.Rows, growing)!.Value.Steps;
        var open = OpenVariables(steps, growing);
        if (!isFlag && steps.Any(s => s is Filter filter && IsOpen(filter.Condition, open, growing))) return null;
        if (!isFlag && steps.OfType<Present>().Any(p => IsOpen(p.Optional, open, growing) && !p.Optional.Equals(wait.Read))) return null;
        var definitions = steps.OfType<Let>().ToDictionary(l => l.Variable.Id, l => l.Value);
        foreach (var present in steps.OfType<Present>()) definitions[present.Value.Id] = new ValueOf(present.Value.Type, present.Optional);
        Func<KernelWriter, Leaf[]?>? change = to.IsFlag ? w => Constant(w, w.Constant(Primitive.U32, "0")) : ChangeOf(emit.Columns[to.Fact.Keys]);
        if (change is null) return null;
        return w =>
        {
            w.Bind(frame.Variables);
            var holds = walk(w, isFlag);
            var (least, most) = (w.Constant(Primitive.U32, "0"), w.Constant(Primitive.U32, MostWord));
            var words = change(w) ?? [least, least, most];

            // Of facts whose largest value is the best all words are turned round, so that the smallest is.
            if (!isFlag && !to.IsFlag && from.Fact.Combine == Combining.Max)
                words = [Turned(w, w.Op(BinaryKind.Add, words[0], w.Op(BinaryKind.Subtract, words[2], words[1]))), Turned(w, words[2]), Turned(w, words[1])];
            else if (isFlag && !to.IsFlag && to.Fact.Combine == Combining.Max)
                words = [words[0], Turned(w, words[1]), Turned(w, words[2])];
            return [wait.Read is null ? w.Here : w.Evaluate(wait.Read.Row).Only, w.If(holds, w.Evaluate(emit.Columns[0]).Only, w.Int(-1)), .. words];
        };

        // What an expression does to the value that is waited for. The function gives null if that is nothing.
        Func<KernelWriter, Leaf[]?>? ChangeOf(Expr value)
        {
            if (!IsOpen(value, open, growing)) return w => Constant(w, w.Words(w.Evaluate(value))[0]);
            switch (value)
            {
                case FactOf fact when fact.Equals(wait.Read): return _ => null;
                case ColumnOf when wait.Read is null: return _ => null;
                case Local local when definitions.TryGetValue(local.Id, out var definition): return ChangeOf(definition);
                case ValueOf of: return ChangeOf(of.Optional);
                case Some some: return ChangeOf(some.Value);
                case Binary { Kind: BinaryKind.Min or BinaryKind.Max or BinaryKind.AddSaturating or BinaryKind.SubtractSaturating } both:
                    var isLeft = IsOpen(both.Left, open, growing);
                    var (inner, other) = isLeft ? (ChangeOf(both.Left), both.Right) : (ChangeOf(both.Right), both.Left);
                    if (inner is null || IsOpen(other, open, growing) || (!isLeft && both.Kind == BinaryKind.SubtractSaturating)) return null;
                    if (both.Kind is not (BinaryKind.Min or BinaryKind.Max) && both.Type is not PrimitiveType { Kind: Primitive.I32 or Primitive.U32 }) return null;
                    return w =>
                    {
                        var before = inner(w);
                        var after = ChangeBy(w, both.Kind, w.Evaluate(other), other);
                        return before is null ? after : Together(w, before, after);
                    };
                default: return null;
            }
        }

        static Leaf Turned(KernelWriter w, Leaf word) => w.Op(BinaryKind.Xor, word, w.Constant(Primitive.U32, MostWord));

        static Leaf[] Constant(KernelWriter w, Leaf word) => [w.Constant(Primitive.U32, "0"), word, word];

        static Leaf[] ChangeBy(KernelWriter w, BinaryKind kind, Value value, Expr other)
        {
            var (least, most) = (w.Constant(Primitive.U32, "0"), w.Constant(Primitive.U32, MostWord));
            if (kind is BinaryKind.Min or BinaryKind.Max)
            {
                var word = w.Words(value)[0];
                return kind == BinaryKind.Min ? [least, least, word] : [word, word, most];
            }

            // By how much a value gets more or less.
            var amount = w.As(Primitive.U32, value.Only);
            if (other.Type is PrimitiveType { Kind: Primitive.U32 }) return kind == BinaryKind.AddSaturating ? [least, amount, most] : [amount, least, Turned(w, amount)];
            var (isNegative, turned) = (w.Op(BinaryKind.Less, value.Only, w.Int(0)), w.Op(BinaryKind.Subtract, least, amount));
            var isLess = kind == BinaryKind.AddSaturating ? isNegative : w.Not(isNegative);
            var size = w.If(isNegative, turned, amount);
            return [w.If(isLess, size, least), w.If(isLess, least, size), w.If(isLess, Turned(w, size), most)];
        }

        static Leaf Changed(KernelWriter w, Leaf[] by, Leaf word)
        {
            var further = w.If(w.Op(BinaryKind.Greater, word, by[0]), w.Op(BinaryKind.Subtract, word, by[0]), w.Constant(Primitive.U32, "0"));
            return w.If(w.Op(BinaryKind.GreaterOrEqual, further, w.Op(BinaryKind.Subtract, by[2], by[1])), by[2], w.Op(BinaryKind.Add, by[1], further));
        }

        // One change after another. The second begins to matter where the first gives what it begins at.
        static Leaf[] Together(KernelWriter w, Leaf[] first, Leaf[] second)
        {
            var skipped = w.If(w.Op(BinaryKind.Greater, second[0], first[1]), w.Op(BinaryKind.Subtract, second[0], first[1]), w.Constant(Primitive.U32, "0"));
            var (least, most) = (Changed(w, second, first[1]), Changed(w, second, first[2]));
            return [w.If(w.Op(BinaryKind.Equal, least, most), w.Constant(Primitive.U32, "0"), w.Op(BinaryKind.Add, first[0], skipped)), least, most];
        }
    }
}
