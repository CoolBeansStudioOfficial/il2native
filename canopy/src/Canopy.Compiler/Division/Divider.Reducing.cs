using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>
/// What is known of each row of a table altogether: the largest, the smallest or the sum of what refers to it. Every row
/// has a place of its own for that from the start, so what refers to it is added there and nothing has to be put in order.
/// </summary>
sealed partial class Divider
{
    /// <summary>One value for each row of a table.</summary>
    /// <param name="Column">Its word, or its sum in 64 bits. Without one, all there is to know is whether the row has any.</param>
    sealed record Reduced(Combining Combine, PlanType Type, int Column);

    /// <summary>Whether values of a type can be combined in place, because one word orders them.</summary>
    bool IsReducible(Combining combine, PlanType? type) => combine switch
    {
        Combining.Sum => true,
        Combining.Any when type is null => true,
        Combining.Any or Combining.All or Combining.Min or Combining.Max =>
            type is not null and not OptionalType && layouts.Leaves(type) is [not (Primitive.I64 or Primitive.U64 or Primitive.F32 or Primitive.F64)],
        _ => false,
    };

    bool IsReducible(FactTable fact) =>
        isMerged && fact.AtMostOnePerRow && fact.Nesting == 0 && IsReducible(fact.Combine, fact.HasValue ? fact.Columns[fact.Keys].Type : null);

    /// <summary>Makes a place for each value of each row, and one that says whether the row has any.</summary>
    (int IsThere, IReadOnlyList<Reduced> Values) Places(int rows, IReadOnlyList<(Combining Combine, PlanType? Type)> values)
    {
        var isThere = Column();
        var places = values.Select(v => new Reduced(v.Combine, v.Type!, v.Type is null ? -1 : Column(v.Combine == Combining.Sum ? 'w' : 'n'))).ToList();
        Apply(new(rows, NoVariables), [isThere, .. places.Select(p => p.Column).Where(c => c >= 0)], w =>
        {
            w.Store(isThere, w.Int(0));
            foreach (var place in places.Where(p => p.Column >= 0))
                w.Store(place.Column, place.Combine == Combining.Sum ? w.Constant(Primitive.I64, "0") : w.Int(place.Combine is Combining.Min or Combining.All ? -1 : 0));
        });
        return (isThere, places);
    }

    static int[] ChangedBy(int isThere, IReadOnlyList<Reduced> places) => [isThere, .. places.Select(p => p.Column).Where(c => c >= 0)];

    /// <summary>Adds what one row has to say about another one.</summary>
    static void Reduce(KernelWriter w, int isThere, IReadOnlyList<Reduced> places, Leaf row, IReadOnlyList<Value> values)
    {
        w.Mark(isThere, row);
        for (var i = 0; i < places.Count; i++)
        {
            if (places[i].Column < 0) continue;
            if (places[i].Combine == Combining.Sum) w.AddTo(places[i].Column, row, w.As(Primitive.I64, values[i].Only));
            else w.Raise(places[i].Column, row, w.Words(values[i])[0], isSmallest: places[i].Combine is Combining.Min or Combining.All);
        }
    }

    /// <summary>The value at a row's place.</summary>
    Value Read(KernelWriter w, Reduced place, Leaf row)
    {
        if (place.Combine == Combining.Sum) return new(new PrimitiveType(Primitive.I64), [w.ColumnAt(place.Column, row, Primitive.I64)]);
        var (kind, word) = (layouts.Leaves(place.Type)[0], w.ColumnAt(place.Column, row, Primitive.U32));
        return new(place.Type,
        [
            kind switch
            {
                Primitive.Bool => w.Op(BinaryKind.NotEqual, word, w.Constant(Primitive.U32, "0")),
                Primitive.I8 or Primitive.I16 or Primitive.I32 => w.As(kind, w.As(Primitive.I32, w.Op(BinaryKind.Xor, word, w.Constant(Primitive.U32, "2147483648")))),
                _ => w.As(kind, word),
            },
        ]);
    }

    /// <summary>The places of facts that some rules have already given something.</summary>
    readonly Dictionary<string, (int IsThere, IReadOnlyList<Reduced> Values)> reduced = [];

    (int IsThere, IReadOnlyList<Reduced> Values) ReducedOf(FactTable fact)
    {
        if (!reduced.TryGetValue(fact.Name, out var known))
            reduced.Add(fact.Name, known = Places(KeyRows(fact), [(fact.Combine, fact.HasValue ? fact.Columns[fact.Keys].Type : null)]));
        return known;
    }

    /// <summary>
    /// Whether rules give what they make of a fact straight to its places. In a program that is not solved they do not, so
    /// that how much each rule made can be counted.
    /// </summary>
    bool GoesToPlaces(FactTable fact) =>
        IsSolved && IsReducible(fact) && !plan.Contents.Stages.SelectMany(s => s.Steps).OfType<Repeat>().Any(r => r.Grows.Contains(fact.Name));

    /// <summary>Runs a rule whose fact has places.</summary>
    void RunToPlaces(Rule step, FactTable fact)
    {
        var emit = (Emit)step.Output;
        var (isThere, places) = ReducedOf(fact);
        rules.Add((step.Name, ToPlaces(step.Rows, isThere, places, emit.Columns[0], [.. emit.Columns.Skip(fact.Keys)]), RowNumber, One));
    }

    /// <summary>Lets each row of a relation give something to another row's places. Returns the count of rows that do, or -1.</summary>
    int ToPlaces(Relation from, int isThere, IReadOnlyList<Reduced> places, Expr row, IReadOnlyList<Expr> values)
    {
        var changes = ChangedBy(isThere, places);
        var needed = VariablesOf([row, .. values]);
        var route = IsRoute(from) ? RouteOf(from, needed) : new(Rows(from, needed), [], []);
        void Give(KernelWriter w) => Reduce(w, isThere, places, w.Evaluate(row).Only, [.. values.Select(w.Evaluate)]);
        return isGpu ? MakeInStages(route, changes, null, Give) : Make(route, [], w =>
        {
            Give(w);
            return [];
        }, changes);
    }

    /// <summary>Groups of the rows that refer to the same row. The rows they refer to have an order, and so the groups do.</summary>
    Frame DivideByPlace(Group group, HashSet<int> needed)
    {
        var keys = layouts.Tables[((RefType)group.KeyValues[0].Type).Table].Rows;
        var totals = group.Totals.Where(t => needed.Contains(t.Result.Id)).ToList();
        var (isThere, places) = Places(keys, [.. totals.Select(t => (t.Combine, (PlanType?)t.Value.Type))]);
        ToPlaces(group.Input, isThere, places, group.KeyValues[0], [.. totals.Select(t => t.Value)]);
        var (count, index) = Keep(isThere, keys);
        var result = new Frame(count, new() { [group.Keys[0].Id] = new(group.Keys[0].Type, [index]) });
        if (totals.Count == 0) return result;
        var columns = totals.ConvertAll(t => (IReadOnlyList<int>)(t.Combine == Combining.Sum ? [Column('w')] : ColumnsFor(t.Result.Type)));
        Apply(new(count, NoVariables), [.. columns.SelectMany(c => c)], w =>
        {
            for (var i = 0; i < totals.Count; i++) w.Store(columns[i], Read(w, places[i], w.Column(index)));
        });
        for (var i = 0; i < totals.Count; i++) result.Variables[totals[i].Result.Id] = new(totals[i].Result.Type, columns[i]);
        return result;
    }

    /// <summary>Combines what rules made into a fact's table. The rows it is about have an order, and so its own.</summary>
    void FinishByPlace(FactTable fact)
    {
        var keys = KeyRows(fact);
        var type = fact.HasValue ? fact.Columns[fact.Keys].Type : null;
        var (isThere, places) = ReducedOf(fact);
        foreach (var (rows, flat) in produced[fact.Name])
        {
            var sources = SourcesOf(fact, flat);
            Command("Update", AddUpdate(
                new(rows, NoVariables), ChangedBy(isThere, places), w => Reduce(w, isThere, places, w.Read(sources[0]).Only, type is null ? [] : [w.Read(sources[1])]), isShared: true));
        }

        var (count, index) = Keep(isThere, keys);
        IReadOnlyList<int> values = type is null ? [] : ColumnsFor(fact)[fact.Keys];
        if (type is not null) Apply(new(count, NoVariables), values, w => w.Store(values, Read(w, places[0], w.Column(index))));
        Find(Place(fact, count, [index, .. values]), index);
    }
}
