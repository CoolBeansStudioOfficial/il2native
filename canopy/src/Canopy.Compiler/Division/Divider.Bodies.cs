using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>Records what rules say that a body does.</summary>
sealed partial class Divider
{
    /// <summary>Writes a body.</summary>
    /// <param name="part">For a body that has parts, each with something that it is given: which one. Otherwise -1.</param>
    /// <returns>What the body gives.</returns>
    IReadOnlyList<Leaf> Tell(KernelWriter w, int partition, PlanDivision.Told told, int part = -1, params Value[] handed)
    {
        // What a loop gives is known once it is open. All else is found where it is first asked for.
        var known = new Dictionary<Mark, Leaf> { [Marks.Kernel()] = w.Current };
        var whole = handed.Select((value, i) => (Of: Say.MarkOf(told.Node, Say.Given + i, 0), value)).ToDictionary(h => h.Of, h => h.value);
        var given = new List<Leaf>();
        var next = 0;
        var (all, bound) = part < 0 ? (told.All, told.Bound) : ([.. told.All.Where(h => h.At.Place == part)], [.. told.Bound.Where(b => b.At.Place == part)]);
        var lists = new List<Happens>();

        // The meetings whose lists that stay were given before a loop, by their near joins, and the numbers of those lists.
        var kept = new Dictionary<int, (Leaf Meeting, HashSet<int> Lists)>();
        Leaf? times = null;
        var isMultiplied = false;
        Run(0);
        for (; next < bound.Count; next++) Bind(bound[next]);
        if (times is not null && !isMultiplied) throw new InvalidOperationException("Rows were counted that no sum takes.");
        return given;

        // Does what comes from somewhere on, up to where what it is in ends or asks whether to go on. Gives where that is.
        int Run(int at)
        {
            for (; at < all.Count && all[at].Do is not (Happening.End or Happening.While); at++)
            {
                var from = at + 1;

                // What a variable means is said before anything that comes after it.
                for (; next < bound.Count && PlanDivision.WhenIs(bound[next].At).CompareTo(PlanDivision.WhenIs(all[at].At)) < 0; next++) Bind(bound[next]);
                switch (all[at].Do)
                {
                    case Happening.Loop:
                        w.Repeat(() => Of(all[at = Run(from)].A), () => at = Run(at + 1));
                        break;
                    case Happening.When:
                        var isDone = false;
                        w.When(Of(all[at].A), () => (at, isDone) = (Run(from), true));
                        if (!isDone) at = EndOf(at);
                        break;
                    default: Do(all[at]); break;
                }
            }

            return at;
        }

        int EndOf(int at)
        {
            for (var depth = 1; depth > 0;) depth += all[++at].Do switch { Happening.When or Happening.Loop => 1, Happening.End => -1, _ => 0 };
            return at;
        }

        void Do(Happens one)
        {
            switch (one.Do)
            {
                case Happening.Require: w.Require(Of(one.A)); break;
                case Happening.Over: known[one.C] = w.Over(Of(one.A), Of(one.B)); break;
                case Happening.MeetSide: lists.Add(one); break;
                case Happening.Meet: Meet(one.Number); break;
                case Happening.CountMeet: CountMeet(one.Node!.Index, one.Number); break;
                case Happening.KeepList: KeepList(one); break;
                case Happening.Chain: known[one.C] = w.Along(NumberOf(partition, one.Column), NumberOf(partition, one.Kept), one.Node is { } chained ? WordsOf(w, WantedBy(divided.Parts[chained.Index], one.Number)) : [Of(one.A)]); break;
                case Happening.Go: w.Go(Of(one.A), Of(one.B)); break;
                case Happening.AlongSet: known[new(one.A.Of, Marks.Member)] = w.AlongSet(NumberOf(partition, one.Column), Of(one.A), Of(one.B), Of(one.C)); break;
                case Happening.FollowFrom: w.Follow(Of(one.A)); break;
                case Happening.Follow: w.Follow(w.FirstOf(NumberOf(partition, one.Column), one.Node is { } looked ? WordsOf(w, WantedBy(divided.Parts[looked.Index], one.Number)) : [Of(one.A)])); break;
                case Happening.Insert: PutIn(w, (Emit)divided.Parts[one.Node!.Index], one.Node.Index); break;
                case Happening.RequireUnknown: RequireUnknown(w, (Emit)divided.Parts[one.Node!.Index]); break;
                case Happening.Search:
                    var (step, side) = (one.Node!.Index, one.Number);
                    (known[one.A], known[one.B]) = Found(partition, step, KeysOf(divided.Parts[step], side), WantedBy(divided.Parts[step], side), side)(w);
                    break;
                case Happening.RequireAny:
                    var exists = (Exists)divided.Parts[one.Node!.Index];
                    RequireAny(w, SideOf(partition, one.Node.Index, 0, exists.OtherKeys), exists.Keys);
                    break;
                case Happening.Give: given.Add(Of(one.A)); break;
                case Happening.GiveValue:
                    var value = w.Evaluate((Expr)divided.Parts[one.Node!.Index]);
                    if (one.Do == Happening.GiveValue && one.Number == 1 && times is { } many) value = new(value.Type, [Times(value.Only, many)]);
                    if (divided.Parts[one.Node.Index] is Local variable) setsOf[variable.Id] = value.Set;
                    given.AddRange(w.Parts(value));
                    break;
                case Happening.GiveWords or Happening.GiveInverted: given.AddRange(w.Words(ValueOf(one), one.Do == Happening.GiveInverted)); break;
                case Happening.GiveTotal: given.Add(w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.I64)); break;
                case Happening.GiveBest: given.AddRange(w.Parts(w.FromWord(one.Field is { } kept ? divided.TypeOf(kept) : ((Expr)divided.Parts[one.Node!.Index]).Type, w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.U32)))); break;
                case Happening.Note: w.Mark(NumberOf(partition, one.Column), Of(one.A)); break;
                case Happening.AddTo:
                    var added = w.As(Primitive.I64, ValueOf(one).Only);
                    w.AddTo(NumberOf(partition, one.Column), Of(one.A), times is { } over ? Times(added, over) : added);
                    break;
                case Happening.Raise or Happening.Lower:
                    w.Raise(NumberOf(partition, one.Column), Of(one.A), w.Words(ValueOf(one))[0], isSmallest: one.Do == Happening.Lower);
                    break;
                case Happening.Claim:
                    var only = Fact(divided.Tables[one.Column.Of]);
                    var (isThere, stored) = PlacesOf(only);
                    w.Claim(isThere, stored, Of(one.A), w.Parts(ValueOf(one)), isOnce: one.Number == 1, $"\"{OnlyOne(only)}\"");
                    break;
                case Happening.GiveAll: given.AddRange(Whole(one.A).Leaves); break;
                case Happening.Put: w.StoreAt([NumberOf(partition, one.Column)], [Of(one.A)], Of(one.B)); break;
                case Happening.PutAll: PutAll(one, Whole(one.A), Of(one.B)); break;
                case Happening.PutVariable:
                    var handedOn = (Local)divided.Parts[one.Node!.Index];
                    var its = w.Evaluate(handedOn);
                    setsOf[handedOn.Id] = its.Set;
                    PutAll(one, its, w.Current);
                    break;
                case Happening.See:
                    var (column, row) = (NumberOf(partition, one.Column), Of(one.A));
                    known[one.C] = one.Number switch { 0 => w.ColumnAt(column, row), 1 => w.ColumnAtOrNothing(column, row), _ => w.ColumnAt(column, row, Primitive.Bool) };
                    break;
                case Happening.Await: known[one.C] = w.Await(NumberOf(partition, one.Column), Of(one.A)); break;
                case Happening.Unite: w.Unite(NumberOf(partition, one.Column), Of(one.A), Of(one.B)); break;
                case Happening.Gain: known[one.C] = w.Gain(NumberOf(partition, one.Column), Of(one.A), Of(one.B), isOrdered: one.Number == 1); break;
                case Happening.TakeOne: known[one.C] = w.TakeOne(NumberOf(partition, one.Column), Of(one.A)); break;
                case Happening.Vary: known[one.C] = w.Declare(Of(one.A)); break;
                case Happening.Set: w.Assign(Of(one.A), Of(one.B)); break;
                case Happening.Look: known[one.C] = w.Keep(Of(one.A)); break;
                case Happening.VaryAll: whole[one.C] = Each(Whole(one.A), w.Declare); break;
                case Happening.LookAll: whole[one.C] = Each(Whole(one.A), w.Keep); break;
                case Happening.SetAll:
                    // All of the value is known before any of it changes.
                    var (held, becomes) = (Whole(one.A).Leaves, Each(Whole(one.B), w.Keep).Leaves);
                    for (var i = 0; i < held.Count; i++) w.Assign(held[i], becomes[i]);
                    break;
                case Happening.Room: known[one.C] = w.NewArray(one.Number); break;
                case Happening.From: known[one.C] = w.LoadArray(Of(one.A), Of(one.B)); break;
                case Happening.Into: w.StoreArray(Of(one.A), Of(one.B), Of(one.C)); break;
                case Happening.Stop: w.StopRow(); break;
                case Happening.Assume:
                    var assumed = (Expr)divided.Parts[one.Node!.Index];
                    if (one.Number == 0) w.Suppose(assumed);
                    else if (one.Number == 2) w.Suppose(assumed, new(assumed.Type, [Of(one.A)]));
                    else w.Suppose(assumed, w.ReadAt(new(assumed.Type, [.. layouts.Storage(assumed.Type).Select((_, leaf) => NumberOf(partition, one.Column with { Part = one.Column.Part + leaf }))]), Of(one.A)));
                    break;
                case Happening.SetBit: w.SetBit(Of(one.A), NumberOf(partition, one.Column), Of(one.B)); break;
                case Happening.SetWord: w.SetWord(Of(one.A), NumberOf(partition, one.Column), Of(one.B), w.Words(ValueOf(one))[0]); break;
                case Happening.Start: w.Start(Of(one.A), Of(one.C), Of(one.B), w.Words(ValueOf(one))[0]); break;
                case Happening.Count: w.CountRow(Of(one.A), NumberOf(partition, one.Column), one.Number); break;
                case Happening.PutTogether: w.PutTogether(one.Number % 1024 / 4, one.Number / 1024, Of(one.A), [.. ((Emit)divided.Parts[one.Node!.Index]).Columns.SelectMany(c => w.Parts(w.Evaluate(c)))]); break;
                case Happening.Make or Happening.MakeIf:
                    var emitted = ((Emit)divided.Parts[one.Node!.Index]).Columns;
                    List<Leaf> values = [.. emitted.SelectMany(c => w.Parts(w.Evaluate(c)))];
                    List<int> to = [.. emitted.SelectMany((c, i) => layouts.Storage(c.Type).Select((_, leaf) => NumberOf(partition, one.Column with { Part = one.Column.Part + Labels.PartOf(i, leaf) })))];
                    if (one.Do == Happening.Make) w.Make(one.Number, values, to);
                    else w.MakeIf(Of(one.A), one.Number, values, to);
                    break;
                case Happening.Write: w.Write(one.Number, ((WriteBytes)divided.Parts[one.Node!.Index]).Pieces); break;
                case Happening.PutPieces:
                    var pieces = divided.Pieces[one.Node!.Index];
                    List<int> four = [.. Enumerable.Range(0, 4).Select(i => NumberOf(partition, one.Column with { Part = one.Column.Part + i }))];
                    var written = new Dictionary<Slot, IReadOnlyList<Leaf>>(ReferenceEqualityComparer.Instance);
                    for (var i = 0; i < pieces.Count; i++)
                    {
                        var leaves = LeavesOf(w, pieces[i], written).ToList();
                        if (one.Number == 1) leaves[0] = w.If(Of(one.B), leaves[0], w.Int(0));
                        w.StoreAt(four, leaves, Entry(w, Of(one.A), pieces.Count, w.Int(i)));
                    }

                    break;
                default: throw new NotSupportedException(one.Do.ToString());
            }
        }

        // What so many rows add that each add as much.
        Leaf Times(Leaf value, Leaf many)
        {
            isMultiplied = true;
            return w.Op(BinaryKind.Multiply, w.As(Primitive.I64, value), many);
        }

        // Counts the rows of the lists that are met, without going over them.
        void CountMeet(int near, int count)
        {
            List<Happens> ordered;
            Leaf found;
            if (kept.Remove(near, out var earlier))
            {
                // Only the one list that changes is given, as the count is asked.
                ordered = [.. lists.OrderBy(l => l.Number)];
                lists.Clear();
                var changing = ordered.Single(l => !earlier.Lists.Contains(l.Number));
                found = w.MeetLook(earlier.Meeting, changing.Number, NumberOf(partition, changing.Column), Of(changing.A), Of(changing.B));
            }
            else
            {
                found = w.MeetCount(Gather(count, out ordered));
            }

            w.Require(w.Op(BinaryKind.Greater, found, w.Constant(Primitive.I64, "0")));
            times = times is { } before ? w.Op(BinaryKind.Multiply, before, found) : found;

            // What is found of a row is bound all the same, though nothing asks for it.
            foreach (var one in ordered) known[one.C] = w.Int(0);
        }

        // Gives a list that stays to the meeting of its near join, which is made for the first of them.
        void KeepList(Happens one)
        {
            var (near, side) = (one.Node!.Index, one.Number % 256);
            if (!kept.TryGetValue(near, out var meeting)) kept[near] = meeting = (w.NewMeeting(one.Number / 256), []);
            meeting.Lists.Add(side);
            w.MeetKeep(meeting.Meeting, side, NumberOf(partition, one.Column), Of(one.A), Of(one.B));
        }

        Leaf Gather(int count, out List<Happens> ordered)
        {
            var meeting = w.NewMeeting(count);
            ordered = [.. lists.OrderBy(l => l.Number)];
            lists.Clear();
            foreach (var (one, i) in ordered.Select((one, i) => (one, i)).ToList()) w.MeetSide(meeting, i, NumberOf(partition, one.Column), Of(one.A), Of(one.B));
            return meeting;
        }

        // Meets the lists, and goes over the rows that each has with what all have.
        void Meet(int count)
        {
            var meeting = Gather(count, out var ordered);
            w.OverMeet(meeting);
            for (var i = 0; i < ordered.Count; i++)
            {
                var from = w.MeetFrom(meeting, i);
                known[ordered[i].C] = w.Over(from, w.Op(BinaryKind.Subtract, w.MeetTo(meeting, i), from));
            }
        }

        static Value Each(Value value, Func<Leaf, Leaf> of) => new(value.Type, [.. value.Leaves.Select(of)], value.Set);

        void PutAll(Happens one, Value value, Leaf row)
        {
            var parts = w.Parts(value);
            w.StoreAt([.. parts.Select((_, i) => NumberOf(partition, one.Column with { Part = one.Column.Part + i }))], parts, row);
        }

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
                case BoundAs.Held:
                    if (HeldFor(partition, one.Node!.Index).TryGetValue(variable.Id, out var held)) w.Attach(new Dictionary<int, Source> { [variable.Id] = held }, Of(one.Row));
                    break;
                case BoundAs.Marked: w.Define(variable.Id, IsWhole(one.Row) ? Whole(one.Row) with { Type = variable.Type } : new(variable.Type, [Of(one.Row)])); break;
                case BoundAs.Value: w.DefineLater(variable.Id, (Expr)divided.Parts[one.Node!.Index]); break;
                case BoundAs.Taken: w.DefineLater(variable.Id, new ValueOf(variable.Type, (Expr)divided.Parts[one.Node!.Index])); break;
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
            if (mark.Of == Marks.Literal) return w.Int(mark.Role);
            if (whole.TryGetValue(mark, out var value)) return value.Only;
            var one = told.Reckoned[mark];
            if (one.As is Reckoned.Under or Reckoned.State) return Whole(mark).Only;
            if (one.As == Reckoned.Same) return Of(one.A);
            return known[mark] = one.As switch
            {
                Reckoned.Leaf => w.Evaluate((Expr)divided.Parts[one.Node!.Index]).Leaves[one.Number],
                Reckoned.Column => w.ColumnAt(NumberOf(partition, one.Column), Of(one.A)),
                Reckoned.SharedOwner => w.OwnerAt(NumberOf(partition, one.Column), Of(one.A)),
                Reckoned.ColumnOrNothing => w.ColumnAtOrNothing(NumberOf(partition, one.Column), Of(one.A)),
                Reckoned.WideColumn => w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.I64),
                Reckoned.Flag => w.ColumnAt(NumberOf(partition, one.Column), Of(one.A), Primitive.Bool),
                Reckoned.Stored => NumberOf(partition, one.Column) is var column ? w.ColumnAt(column, Of(one.A), recorder.StoredAs(column)) : default,
                Reckoned.Choice => w.If(Of(one.A), Of(one.B), Of(one.C)),
                Reckoned.Number => w.Int(one.Number),
                Reckoned.Nought => w.Constant(((PrimitiveType)((Expr)divided.Parts[one.Node!.Index]).Type).Kind, "0"),
                Reckoned.WideNumber => w.Constant(Primitive.I64, one.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Reckoned.Not => w.Not(Of(one.A)),
                Reckoned.Wide => w.As(Primitive.I64, Of(one.A)),
                Reckoned.Narrow => w.As(Primitive.I32, Of(one.A)),
                Reckoned.Rows => w.RowCount(NumberOf(partition, one.Column)),
                Reckoned.Here => w.Here,
                Reckoned.Walked => w.Walked,
                Reckoned.Met => handed[one.Number].Leaves[0],
                Reckoned.Operation => w.Op((BinaryKind)one.Number, Of(one.A), Of(one.B)),
                Reckoned.Word => w.As(Primitive.I32, WordsOf(w, WantedBy(StepAt(one), one.Number % 2))[one.Number / 2]),
                Reckoned.Bucket => w.BucketIn(NumberOf(partition, one.Column), WordsOf(w, WantedBy(StepAt(one), one.Number)), Of(one.A)),
                Reckoned.OwnBucket => w.Bucket(WordsOf(w, KeysOf(StepAt(one), one.Number)), Of(one.A)),
                Reckoned.HasKey => w.HasKey(NumberOf(partition, one.Column), NumberOf(partition, one.Other), Of(one.A), WordsOf(w, WantedBy(StepAt(one), one.Number))),
                Reckoned.KeyFirst or Reckoned.KeyAfter => w.KeyBound(
                    NumberOf(partition, one.Column), NumberOf(partition, one.Other), Of(one.A), Of(one.B), WordsOf(w, WantedBy(StepAt(one), 0)), one.As == Reckoned.KeyAfter),
                Reckoned.RowOf => w.RowOf(NumberOf(partition, one.Column), NumberOf(partition, one.Other), Of(one.A)),
                Reckoned.IsRow => IsRow(w, Of(one.A)),
                Reckoned.IsSampled => w.IsSampled(Of(one.A)),
                Reckoned.True => w.Bool(true),
                Reckoned.False => w.Bool(false),
                Reckoned.Bit => w.Bit(NumberOf(partition, one.Column), Of(one.A)),
                Reckoned.Unsigned => w.As(Primitive.U32, Of(one.A)),
                Reckoned.Word32 => w.Constant(Primitive.U32, ((uint)one.Number).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                Reckoned.Order => w.Words(w.Evaluate((Expr)divided.Parts[one.Node!.Index]))[one.Number],
                Reckoned.Member => w.Member,
                Reckoned.Entry => Entry(w, Of(one.A), one.Number, Of(one.B)),
                Reckoned.NumberOfState => Whole(one.A) is var state ? new States(layouts, state.Type).NumberOf(w, state) : default,
                _ => throw new NotSupportedException(one.As.ToString()),
            };
        }

        // The same for what has several leaves.
        Value Whole(Mark mark)
        {
            if (whole.TryGetValue(mark, out var value)) return value;
            if (!told.Reckoned.TryGetValue(mark, out var one)) return new(new PrimitiveType(Of(mark).Kind), [Of(mark)]);
            if (one.As == Reckoned.Same) return Whole(one.A);
            if (one.As is not (Reckoned.Under or Reckoned.State)) return new(new PrimitiveType(Of(mark).Kind), [Of(mark)]);
            var node = (Expr)divided.Parts[one.Node!.Index];
            return whole[mark] = one.As == Reckoned.State ? new States(layouts, node.Type).ValueOf(w, Of(one.A)) : one.Number == 0 ? w.Evaluate(node) : w.Assume([.. told.Supposed[mark].Select(Suppose)], node);
        }

        bool IsWhole(Mark mark) => whole.ContainsKey(mark) || (told.Reckoned.TryGetValue(mark, out var one) && (one.As is Reckoned.Under or Reckoned.State || (one.As == Reckoned.Same && IsWhole(one.A))));

        (int, Value) Suppose(Supposed one)
        {
            var variable = (Local)divided.Parts[one.Variable.Index];
            return (variable.Id, IsWhole(one.Is) ? Whole(one.Is) : new(variable.Type, [Of(one.Is)]));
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
        Join join => side == 0 ? Early(join, join.RightKeys) : join.LeftKeys,
        Exists exists => exists.OtherKeys,
        _ => side == 0 ? ((Fewer)step).KeysOfOne : ((Fewer)step).KeysOfTwo,
    };

    /// <summary>The keys that are there before the rows are looked for: all but the last one of a join that meets.</summary>
    static Seq<Expr> Early(Join join, Seq<Expr> keys) => join.Meets ? keys.Take(keys.Count - 1).ToSeq() : keys;

    /// <summary>What they have to be.</summary>
    static Seq<Expr> WantedBy(object step, int side) => step switch
    {
        Join join => side == 0 ? Early(join, join.LeftKeys) : join.RightKeys,
        Exists exists => exists.Keys,
        _ => side == 0 ? ((Fewer)step).OneKeys : ((Fewer)step).TwoKeys,
    };
}
