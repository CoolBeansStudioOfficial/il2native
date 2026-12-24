using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>Records what rules say that a body does.</summary>
sealed partial class Divider
{
    /// <returns>What the body gives.</returns>
    IReadOnlyList<Leaf> Tell(KernelWriter w, int partition, PlanDivision.Told told)
    {
        // What a loop gives is known once it is open. All else is found where it is first asked for.
        var known = new Dictionary<Mark, Leaf> { [Marks.Kernel()] = w.Current };
        var given = new List<Leaf>();
        var next = 0;
        foreach (var one in told.All)
        {
            // What a variable means is said before anything that comes after it.
            for (; next < told.Bound.Count && PlanDivision.WhenIs(told.Bound[next].At).CompareTo(PlanDivision.WhenIs(one.At)) < 0; next++) Bind(told.Bound[next]);
            switch (one.Do)
            {
                case Happening.Require: w.Require(Of(one.A)); break;
                case Happening.Over: known[one.C] = w.Over(Of(one.A), Of(one.B)); break;
                case Happening.Chain: known[one.C] = w.Along(NumberOf(partition, one.Column), NumberOf(partition, one.Kept), WordsOf(w, WantedBy(divided.Parts[one.Node!.Index], 0))); break;
                case Happening.Search:
                    var (step, side) = (one.Node!.Index, one.Number);
                    (known[one.A], known[one.B]) = Found(partition, step, KeysOf(divided.Parts[step], side), WantedBy(divided.Parts[step], side), side).Range!(w);
                    break;
                case Happening.RequireAny:
                    var exists = (Exists)divided.Parts[one.Node!.Index];
                    HasSome(SideOf(partition, one.Node.Index, 0, exists.OtherKeys), exists.Keys).Run!(w);
                    break;
                case Happening.Give: given.Add(Of(one.A)); break;
                case Happening.GiveValue:
                    var value = w.Evaluate((Expr)divided.Parts[one.Node!.Index]);
                    if (divided.Parts[one.Node.Index] is Local variable) setsOf[variable.Id] = value.Set;
                    given.AddRange(w.Parts(value));
                    break;
                case Happening.GiveWords or Happening.GiveInverted: given.AddRange(w.Words(ValueOf(one), one.Do == Happening.GiveInverted)); break;
                case Happening.GiveTotal: given.Add(w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.I64)); break;
                case Happening.GiveBest: given.AddRange(w.Parts(w.FromWord(one.Field is { } kept ? divided.TypeOf(kept) : ((Expr)divided.Parts[one.Node!.Index]).Type, w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.U32)))); break;
                case Happening.Note: w.Mark(NumberOf(partition, one.Column), Of(one.A)); break;
                case Happening.AddTo: w.AddTo(NumberOf(partition, one.Column), Of(one.A), w.As(Primitive.I64, ValueOf(one).Only)); break;
                case Happening.Raise or Happening.Lower:
                    w.Raise(NumberOf(partition, one.Column), Of(one.A), w.Words(ValueOf(one))[0], isSmallest: one.Do == Happening.Lower);
                    break;
                case Happening.Claim:
                    var (isThere, places) = ReducedOf(Fact(divided.Tables[one.Column.Of]));
                    Reduce(w, isThere, places, Of(one.A), [ValueOf(one)]);
                    break;
                default: throw new NotSupportedException(one.Do.ToString());
            }
        }

        for (; next < told.Bound.Count; next++) Bind(told.Bound[next]);
        return given;

        void Bind(Rules.Binding one)
        {
            var variable = (Local)divided.Parts[one.Variable.Index];
            switch (one.As)
            {
                case BoundAs.Read: w.Define(variable.Id, w.ReadAt(new(variable.Type, [.. layouts.Storage(variable.Type).Select((_, leaf) => NumberOf(partition, one.Column with { Part = one.Column.Part + leaf }))]), Of(one.Row))); break;
                case BoundAs.Row: w.Attach(new Dictionary<int, Source> { [variable.Id] = new(variable.Type, []) }, Of(one.Row)); break;
                case BoundAs.Kept:
                    if (FrameOf(partition, one.Node!.Index).Variables.TryGetValue(variable.Id, out var source)) w.Attach(new Dictionary<int, Source> { [variable.Id] = source }, Of(one.Row));
                    break;
                case BoundAs.Value: w.DefineLater(variable.Id, (Expr)divided.Parts[one.Node!.Index]); break;
                case BoundAs.Inner:
                    var optional = w.Evaluate((Expr)divided.Parts[one.Node!.Index]);
                    w.Define(variable.Id, optional.Part(1, variable.Type, optional.Leaves.Count - 1));
                    break;
                default: throw new NotSupportedException(one.As.ToString());
            }
        }

        Leaf Of(Mark mark)
        {
            if (known.TryGetValue(mark, out var leaf)) return leaf;
            var one = told.Reckoned[mark];
            return known[mark] = one.As switch
            {
                Reckoned.Leaf => w.Evaluate((Expr)divided.Parts[one.Node!.Index]).Leaves[one.Number],
                Reckoned.Column => w.ColumnAt(NumberOf(partition, one.Column), Of(one.A)),
                Reckoned.ColumnOrNothing => w.ColumnAtOrNothing(NumberOf(partition, one.Column), Of(one.A)),
                Reckoned.WideColumn => w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.I64),
                Reckoned.Flag => w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.Bool),
                Reckoned.Stored => NumberOf(partition, one.Column) is var column ? w.ColumnAt(column, Of(one.A), recorder.StoredAs(column)) : default,
                Reckoned.Choice => w.If(Of(one.A), Of(one.B), Of(one.C)),
                Reckoned.Number => w.Int(one.Number),
                Reckoned.WideNumber => w.Constant(Primitive.I64, one.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Reckoned.Not => w.Not(Of(one.A)),
                Reckoned.Wide => w.As(Primitive.I64, Of(one.A)),
                Reckoned.Narrow => w.As(Primitive.I32, Of(one.A)),
                Reckoned.Rows => w.RowCount(NumberOf(partition, one.Column)),
                Reckoned.Here => w.Here,
                Reckoned.Operation => w.Op((BinaryKind)one.Number, Of(one.A), Of(one.B)),
                Reckoned.Word => w.As(Primitive.I32, WordsOf(w, WantedBy(StepAt(one), 0))[one.Number]),
                Reckoned.Bucket => w.BucketIn(NumberOf(partition, one.Column), WordsOf(w, WantedBy(StepAt(one), one.Number)), Of(one.A)),
                Reckoned.OwnBucket => w.Bucket(WordsOf(w, KeysOf(StepAt(one), one.Number)), Of(one.A)),
                Reckoned.HasKey => w.HasKey(NumberOf(partition, one.Column), NumberOf(partition, one.Other), Of(one.A), WordsOf(w, WantedBy(StepAt(one), 0))),
                Reckoned.RowOf => w.RowOf(NumberOf(partition, one.Column), NumberOf(partition, one.Other), Of(one.A)),
                _ => throw new NotSupportedException(one.As.ToString()),
            };
        }
        // The value of a node, or what is kept for a column of a table.
        Value ValueOf(Happens one)
        {
            if (one.Field is not { } field) return w.Evaluate((Expr)divided.Parts[one.Node!.Index]);
            var type = divided.TypeOf(field);
            return w.ReadAt(new(type, [.. layouts.Storage(type).Select((_, leaf) => NumberOf(partition, one.Kept with { Part = one.Kept.Part + leaf }))]), w.Current);
        }

        object StepAt(Reckoning one) => divided.Parts[one.Node!.Index];
    }

    /// <summary>The keys of the rows that a step looks for.</summary>
    static Seq<Expr> KeysOf(object step, int side) => step switch
    {
        Join join => side == 0 ? join.RightKeys : join.LeftKeys,
        Exists exists => exists.OtherKeys,
        _ => side == 0 ? ((Fewer)step).KeysOfOne : ((Fewer)step).KeysOfTwo,
    };

    /// <summary>What they have to be.</summary>
    static Seq<Expr> WantedBy(object step, int side) => step switch
    {
        Join join => side == 0 ? join.LeftKeys : join.RightKeys,
        Exists exists => exists.Keys,
        _ => side == 0 ? ((Fewer)step).OneKeys : ((Fewer)step).TwoKeys,
    };
}
