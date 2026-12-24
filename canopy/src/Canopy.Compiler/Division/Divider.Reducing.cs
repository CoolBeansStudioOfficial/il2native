using Canopy.Compiler.Plan;
using CommandKind = Canopy.Compiler.Rules.CommandKind;

namespace Canopy.Compiler.Division;

/// <summary>
/// What is known of each row of a table altogether: the largest, the smallest or the sum of what refers to it. Every row
/// has a place of its own for that from the start, so what refers to it is added there and nothing has to be put in order.
/// </summary>
sealed partial class Divider
{
    /// <summary>One value for each row of a table.</summary>
    /// <param name="Column">Its word, or its sum in 64 bits. Without one, all there is to know is whether the row has any.</param>
    /// <param name="Stored">If there must be only one value: its columns in place of that.</param>
    sealed record Reduced(Combining Combine, PlanType Type, int Column, IReadOnlyList<int>? Stored = null, string Problem = "")
    {
        public IReadOnlyList<int> Columns => Stored ?? (Column < 0 ? [] : [Column]);
    }

    bool IsReducible(Combining combine, PlanType? type) => uses.IsReducible(combine, type);

    bool IsReducible(FactTable fact) => isMerged && uses.IsReducible(fact);

    public static bool HasOneWord(Layouts layouts, PlanType type) => FactUses.HasOneWord(layouts, type);

    /// <summary>Makes a place for each value of each row, and one that says whether the row has any.</summary>
    (int IsThere, IReadOnlyList<Reduced> Values) Places(int rows, IReadOnlyList<(Combining Combine, PlanType? Type)> values)
    {
        var isThere = Column();
        var places = values.Select(v => new Reduced(v.Combine, v.Type!, v.Type is null ? -1 : Column(v.Combine == Combining.Sum ? 'w' : 'n'))).ToList();
        Apply(new(rows, NoVariables), [isThere, .. places.Select(p => p.Column).Where(c => c >= 0)], w =>
        {
            w.Store(isThere, w.Int(0));
            foreach (var place in places.Where(p => p.Column >= 0))
                w.Store(place.Column, Beginning(w, place.Combine));
        });
        return (isThere, places);
    }

    /// <summary>What a place has before anything is given to it.</summary>
    static Leaf Beginning(KernelWriter w, Combining combine) => combine == Combining.Sum ? w.Constant(Primitive.I64, "0") : w.Int(combine is Combining.Min or Combining.All ? -1 : 0);

    static int[] ChangedBy(int isThere, IReadOnlyList<Reduced> places) => [.. places.SelectMany(p => p.Columns).Append(isThere).Where(c => c >= 0)];

    /// <summary>Adds what one row has to say about another one.</summary>
    /// <param name="isOnce">Whether it is the only one that has.</param>
    static void Reduce(KernelWriter w, int isThere, IReadOnlyList<Reduced> places, Leaf row, IReadOnlyList<Value> values, bool isOnce = false)
    {
        if (places is [{ Stored: { } stored } one])
        {
            w.Claim(isThere, stored, row, w.Parts(values[0]), isOnce, one.Problem);
            return;
        }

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
        return w.FromWord(place.Type, w.ColumnAt(place.Column, row, Primitive.U32));
    }

    /// <summary>What the plan does with its facts.</summary>
    readonly FactUses uses;

    bool IsDirect(FactTable fact) => uses.IsDirect(fact);

    bool GoesToPlaces(FactTable fact) => uses.GoesToPlaces(fact);

    /// <summary>The places of facts that some rules have already given something.</summary>
    readonly Dictionary<string, (int IsThere, IReadOnlyList<Reduced> Values)> reduced = [];

    (int IsThere, IReadOnlyList<Reduced> Values) ReducedOf(FactTable fact)
    {
        if (!reduced.TryGetValue(fact.Name, out var known))
            reduced.Add(fact.Name, known = fact.Combine == Combining.Only ? PlacesOfOne(fact) : Places(KeyRows(fact), [(fact.Combine, fact.HasValue ? fact.Columns[fact.Keys].Type : null)]));
        return known;
    }

    /// <summary>Makes a place for the one value of each row. A reference says by itself whether it is there.</summary>
    (int IsThere, IReadOnlyList<Reduced> Values) PlacesOfOne(FactTable fact)
    {
        var type = fact.Columns[fact.Keys].Type;
        var columns = ColumnsFor(type);
        var isThere = type is RefType ? -1 : Column();
        foreach (var column in isThere < 0 ? columns : [isThere, .. columns]) Command(CommandKind.Scatter, RowNumber, RowNumber, never, KeyRows(fact), column, isThere < 0 ? -1 : 0);
        return (isThere, [new(Combining.Only, type, -1, columns, $"\"{OnlyOne(fact)}\"")]);
    }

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
            Command(CommandKind.Update, AddUpdate(
                new(rows, NoVariables), ChangedBy(isThere, places), w => Reduce(w, isThere, places, w.Read(sources[0]).Only, type is null ? [] : [w.Read(sources[1])]), isShared: true));
        }

        if (IsDirect(fact))
        {
            layouts.Tables.Add(fact.Name, new(fact, never, ColumnsFor(fact)) { Direct = new(isThere, [.. places.SelectMany(p => p.Columns)], IsWord: fact.Combine != Combining.Only) });
            return;
        }

        var (count, index) = Keep(isThere, keys);
        IReadOnlyList<int> values = type is null ? [] : ColumnsFor(fact)[fact.Keys];
        if (type is not null) Apply(new(count, NoVariables), values, w => w.Store(values, Read(w, places[0], w.Column(index))));
        Find(Place(fact, count, [index, .. values]), index);
    }
}
