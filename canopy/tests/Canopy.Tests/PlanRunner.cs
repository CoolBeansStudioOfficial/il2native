using System.Numerics;
using Canopy.Compiler.Plan;

namespace CanopyTests;

/// <summary>A struct, or the columns of a row, equal to another with equal parts.</summary>
sealed class Cells(object?[] items) : IEquatable<Cells>
{
    public object?[] Items { get; } = items;

    public bool Equals(Cells? other) => other is not null && Items.SequenceEqual(other.Items);

    public override bool Equals(object? other) => Equals(other as Cells);

    public override int GetHashCode() => Items.Aggregate(17, (hash, item) => hash * 31 + (item?.GetHashCode() ?? 0));

    public override string ToString() => $"({string.Join(", ", Items.Select(i => i ?? "none"))})";
}

readonly record struct Span(long Start, long Count);

/// <summary>
/// Runs a plan by its definition, slowly. It shares nothing with scalar execution, so when both agree the plan means
/// what the rules mean. It computes both sides of every choice, as a device may, and takes rows in a random order. It also requires everything
/// that the plan says is known of its tables. What is said of the order in which rows are given holds where rows are gone over in theirs, so
/// for that it takes them in order.
/// </summary>
sealed class PlanRunner(Pipeline plan, Dictionary<string, List<Cells>> inputs, int seed, bool inOrder = false)
{
    sealed class FactStore(FactTable table)
    {
        public Dictionary<Cells, object?> Values { get; } = [];
        public Dictionary<Cells, HashSet<object?>> Sets { get; } = [];
        public List<Cells>? Finished { get; set; }

        public bool IsUnknown(HashSet<object?> set) => table.Limit > 0 && set.Count > table.Limit;

        public List<Cells> Rows() => table.Combine == Combining.Union
            ? [.. Sets.Where(s => !IsUnknown(s.Value)).SelectMany(s => s.Value.Select(m => new Cells([.. s.Key.Items, m])))]
            : [.. Values.Select(v => table.HasValue ? new Cells([.. v.Key.Items, v.Value]) : v.Key)];
    }

    sealed record SetValue(HashSet<object?> Members, bool Unknown, string? Table);

    readonly Random random = new(seed);
    readonly Dictionary<string, TableDeclaration> tables = plan.Contents.Tables.ToDictionary(t => t.Name);
    readonly Dictionary<string, TypeDeclaration> types = plan.Contents.Types.ToDictionary(t => t.Name);
    readonly Dictionary<string, Function> functions = plan.Contents.Functions.ToDictionary(f => f.Name);
    readonly Dictionary<string, FactStore> facts = [];

    /// <summary>For nested facts of the last repeat: their rows in their final order.</summary>
    readonly Dictionary<string, List<Cells>> settled = [];
    readonly Dictionary<Const, object> constants = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<(string, string), int> columns = [];

    public Dictionary<string, byte[]> Written { get; } = [];

    public IReadOnlyList<Cells> Facts(string name) => facts[name].Finished!;

    public IReadOnlyList<Cells> Unknown(string name) =>
        [.. facts[name].Sets.Where(s => facts[name].IsUnknown(s.Value)).Select(s => s.Key).Order(ByColumns(name))];

    public void Run()
    {
        foreach (var fact in plan.Contents.Tables.OfType<FactTable>()) facts[fact.Name] = new(fact);
        var steps = plan.Contents.Stages.SelectMany(s => s.Steps).ToList();
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is Repeat repeat)
            {
                while (Shuffled(repeat.Rules).Aggregate(false, (changed, rule) => Apply(rule) | changed))
                {
                }

                Settle(repeat);
            }
            else if (steps[i] is Solved solved)
                Apply(solved);
            else
                Apply(((RunRule)steps[i]).Rule);
            foreach (var (name, store) in facts)
                if (store.Finished is null && !steps.Skip(i + 1).SelectMany(RulesOf).Any(r => r.Output is Emit e && e.Fact == name))
                    store.Finished = settled.TryGetValue(name, out var known) && known.Count == store.Rows().Count ? known : [.. store.Rows().Order(ByColumns(name))];
        }

        CheckTables();
    }

    /// <summary>
    /// Until now a reference to a row that the repeat made was the row itself. Now each becomes the row's place, in the
    /// order of how deep rows are nested and then of their columns.
    /// </summary>
    void Settle(Repeat repeat)
    {
        settled.Clear();
        var nested = repeat.Grows.Where(f => ((FactTable)tables[f]).Nesting > 0).ToList();
        if (nested.Count == 0) return;
        var places = nested.ToDictionary(f => f, _ => new Dictionary<Cells, long>());
        var rows = nested.ToDictionary(f => f, f => facts[f].Rows());
        // Rows that are equally deep are in the order of their columns. How deep others are cannot be asked by places that are not all known.
        for (var depth = 0; nested.Any(f => places[f].Count < rows[f].Count); depth++)
            foreach (var fact in nested)
                foreach (var row in rows[fact].Where(r => NestingOf(fact, r) == depth).Select(r => (Row: r, Final: Final(fact, r))).Order(Comparer<(Cells Row, Cells Final)>.Create((a, b) => Compare(a.Final, b.Final, tables[fact].Columns))))
                    places[fact].Add(row.Row, places[fact].Count);
        foreach (var fact in nested) settled.Add(fact, [.. places[fact].OrderBy(p => p.Value).Select(p => Final(fact, p.Key))]);
        foreach (var fact in repeat.Grows)
        {
            var (store, keys) = (facts[fact], ((FactTable)tables[fact]).Keys);
            var values = store.Values.Select(v => (Final(fact, v.Key), Place(v.Value, tables[fact].Columns.Count > keys ? tables[fact].Columns[keys].Type : null))).ToList();
            var sets = store.Sets.Select(s => (Final(fact, s.Key), s.Value.Select(m => Place(m, tables[fact].Columns[keys].Type)).ToHashSet())).ToList();
            store.Values.Clear();
            store.Sets.Clear();
            foreach (var (key, value) in values) store.Values.Add(key, value);
            foreach (var (key, set) in sets) store.Sets.Add(key, set);
        }

        Cells Final(string fact, Cells row) => new([.. row.Items.Select((item, i) => Place(item, tables[fact].Columns[i].Type))]);

        object? Place(object? item, PlanType? type) =>
            item is Cells row && (type is OptionalType o ? o.Of : type) is RefType { Table: var table } && places.TryGetValue(table, out var known) ? known[row] : item;
    }

    long NestingOf(string fact, Cells row) => tables[fact].Columns.Take(row.Items.Length).Select((column, i) =>
        (column.Type is OptionalType o ? o.Of : column.Type) is RefType { Table: var table } && tables[table] is FactTable { Nesting: > 0 } && row.Items[i] is { } inner
            ? 1 + NestingOf(table, inner as Cells ?? RowsOf(table)[(int)(long)inner])
            : 0).Append(0).Max();

    static IEnumerable<Rule> RulesOf(PlanStep step) => step switch
    {
        Repeat repeat => repeat.Rules,
        Solved solved => solved.Results.Select(r => new Rule(r.Rule, solved.Rows, r.Output, Seq<string>.Empty)),
        _ => [((RunRule)step).Rule],
    };

    /// <summary>The general form by its definition: one row after another, with everything that is carried.</summary>
    void Apply(Solved solved)
    {
        var carried = new Dictionary<int, object?>();
        var made = solved.Results.ToDictionary(r => r, _ => new List<Dictionary<int, object?>>());
        var climbed = solved.Parts.OfType<Climbed>().ToDictionary(c => c, c =>
        {
            var own = c.From switch { SolveDown down => down.Row, SolveUp up => up.Row, Follow follow => follow.Row, Collapse collapse => collapse.Row, _ => ((Visit)c.From).Row };
            return Rows(c.From).ToDictionary(row => row[own.Id]!);
        });
        var last = solved.Rows is Expand expand ? expand.Row : ((Scan)solved.Rows).Row;
        foreach (var (row, isFirst) in InOrder(solved.Rows))
        {
            foreach (var part in solved.Parts)
                switch (part)
                {
                    case Named named: row[named.Variable.Id] = Eval(named.Value, row); break;
                    case Climbed tree:
                        var values = ValuesOf(tree.From);
                        var isThere = climbed[tree].TryGetValue(row[last.Id]!, out var given);
                        if (tree.From is Visit) row[tree.Values[0].Id] = isThere;
                        for (var i = 0; i < values.Count; i++) row[tree.Values[i].Id] = given![values[i].Id];
                        break;
                    case CarriedTotal total:
                        var before = (long)(carried.GetValueOrDefault(total.Before.Id) ?? 0L);
                        row[total.Before.Id] = before;
                        carried[total.Before.Id] = before + (long)Eval(total.Amount, row)!;
                        break;
                    case CarriedState state:
                        row[state.Before.Id] = carried.TryGetValue(state.Before.Id, out var held) && !(state.Restarts && isFirst) ? held : Eval(state.Start, row);
                        carried[state.Before.Id] = row[state.After.Id] = Eval(state.Next, row);
                        break;
                }

            foreach (var result in solved.Results)
                if ((bool)Eval(result.Condition, row)!)
                    made[result].Add(row);
        }

        foreach (var (result, rows) in made)
        {
            if (result.Output is WriteBytes write)
            {
                var bytes = new List<byte>();
                foreach (var row in rows)
                    foreach (var piece in write.Pieces) Write(piece, row, bytes);
                Written.Add(result.Rule, [.. bytes]);
                continue;
            }

            Add((Emit)result.Output, rows);
        }
    }

    /// <summary>The rows in their order, each with whether it begins a range.</summary>
    IEnumerable<(Dictionary<int, object?> Row, bool IsFirst)> InOrder(Relation rows)
    {
        if (rows is Scan scan)
        {
            for (var i = 0L; i < RowsOf(scan.Table).Count; i++) yield return (new() { [scan.Row.Id] = i }, i == 0);
            yield break;
        }

        var expand = (Expand)rows;
        foreach (var (outer, _) in InOrder(expand.Input))
        {
            var isFirst = true;
            foreach (var i in Positions(Eval(expand.Range, outer)))
            {
                yield return (With(outer, (expand.Row, i)), isFirst);
                isFirst = false;
            }
        }
    }

    IEnumerable<T> Shuffled<T>(IEnumerable<T> items)
    {
        var shuffled = items.ToArray();
        if (!inOrder) random.Shuffle(shuffled);
        return shuffled;
    }

    bool Apply(Rule rule)
    {
        var rows = Rows(rule.Rows).ToList();
        if (rule.Output is WriteBytes write)
        {
            var bytes = new List<byte>();
            foreach (var row in Sorted(rows, write.Order))
                foreach (var piece in write.Pieces) Write(piece, row, bytes);
            Written.Add(rule.Name, [.. bytes]);
            return false;
        }

        return Add((Emit)rule.Output, rows);
    }

    /// <summary>The values of the columns that claims are about, of all rows that rules have given them.</summary>
    readonly Dictionary<Known, HashSet<Cells>> given = [];
    readonly Dictionary<Known, Cells> last = [];

    ILookup<string, Known>? claims;

    /// <summary>What the rules give for a table, one row after another, against what is said of them.</summary>
    void Given(string fact, object?[] cells)
    {
        claims ??= plan.Contents.Knows.Where(k => k.Kind is KnownKind.AtMostOnce or KnownKind.Sorted).ToLookup(k => k.Table);
        foreach (var known in claims[fact])
        {
            var values = new Cells([.. known.Columns.Select(c => cells[c])]);
            if (known.Kind == KnownKind.AtMostOnce)
            {
                if (!given.TryGetValue(known, out var seen)) given[known] = seen = [];
                Assert.True(seen.Add(values), $"{fact}: {known.Kind} {string.Join(",", known.Columns)}, but {values} is given twice");
                continue;
            }

            if (!inOrder) continue;
            if (last.TryGetValue(known, out var before))
                Assert.True(Compare(before, values, new Seq<Column>(known.Columns.Select(c => tables[fact].Columns[c]))) <= 0, $"{fact}: {known.Kind} {string.Join(",", known.Columns)}, but {values} comes after {before}");
            last[known] = values;
        }
    }

    /// <summary>What is said of finished tables.</summary>
    void CheckTables()
    {
        foreach (var known in plan.Contents.Knows)
        {
            var rows = facts[known.Table].Finished!;
            var values = rows.Select(r => new Cells([.. known.Columns.Select(c => r.Items[c])])).ToList();
            Assert.True(values.Distinct().Count() == values.Count, $"{known.Table}: {known.Kind} {string.Join(",", known.Columns)}, but two rows of the table agree there");
            if (known.Kind != KnownKind.Complete) continue;
            var type = (RefType)tables[known.Table].Columns[known.Columns.Single()].Type;
            Assert.True(rows.Count == RowsOf(type.Table).Count, $"{known.Table}: {known.Kind}, but it has {rows.Count} rows for {RowsOf(type.Table).Count} of {type.Table}");
        }
    }

    bool Add(Emit emit, List<Dictionary<int, object?>> rows)
    {
        var table = (FactTable)tables[emit.Fact];
        var store = facts[emit.Fact];
        var changed = false;
        foreach (var cells in rows.ConvertAll(row => emit.Columns.Select(c => Eval(c, row)).ToArray()))
        {
            Given(emit.Fact, cells);
            var key = new Cells(cells[..table.Keys]);
            if (table.Combine == Combining.Union)
            {
                if (!store.Sets.TryGetValue(key, out var set)) store.Sets[key] = set = [];
                changed |= set.Add(cells[^1]) && set.Count <= (table.Limit == 0 ? int.MaxValue : table.Limit + 1);
                continue;
            }

            var next = table.HasValue ? cells[^1] : true;
            var merged = store.Values.TryGetValue(key, out var held)
                ? Merge(table.Combine, held, next, table.HasValue ? table.Columns[table.Keys].Type : new PrimitiveType(Primitive.Bool))
                : next;
            changed |= !store.Values.ContainsKey(key) || !Equals(held, merged);
            store.Values[key] = merged;
        }

        return changed;
    }

    object? Merge(Combining combine, object? held, object? next, PlanType type) => combine switch
    {
        Combining.Any => (bool)held! | (bool)next!,
        Combining.All => (bool)held! & (bool)next!,
        Combining.Min => Compare(next, held, type) < 0 ? next : held,
        Combining.Max => Compare(next, held, type) > 0 ? next : held,
        Combining.Sum => Fit((long)held! + (long)next!, type),
        _ => Equals(held, next) ? held : throw new InvalidOperationException("two values"),
    };

    List<Cells> RowsOf(string table) =>
        inputs.TryGetValue(table, out var rows) ? rows : facts[table].Finished ?? facts[table].Rows();

    IEnumerable<Dictionary<int, object?>> Rows(Relation relation)
    {
        switch (relation)
        {
            case Unit: return [[]];
            case Scan scan:
                // An unfinished table is read as it stands, so its rows are given by value.
                return facts.TryGetValue(scan.Table, out var store) && store.Finished is null
                    ? store.Rows().ConvertAll(row => new Dictionary<int, object?> { [scan.Row.Id] = row })
                    : Every(scan.Table).Select(i => new Dictionary<int, object?> { [scan.Row.Id] = i });
            case Filter filter: return Rows(filter.Input).Where(row => (bool)Eval(filter.Condition, row)!);
            case Let let: return Rows(let.Input).Select(row => With(row, (let.Variable, Eval(let.Value, row))));
            case Present present:
                return Rows(present.Input).Select(row => (row, value: Eval(present.Optional, row)))
                    .Where(p => p.value is not null).Select(p => With(p.row, (present.Value, p.value)));
            case Expand expand:
                return Rows(expand.Input).SelectMany(row => Shuffled(Positions(Eval(expand.Range, row))).Select(i => With(row, (expand.Row, i))));
            case Members members:
                return Rows(members.Input).SelectMany(row =>
                {
                    var set = (SetValue)Eval(members.Set, row)!;
                    return (set.Unknown ? Every(set.Table!).Select(i => (object?)i) : Shuffled(set.Members)).Select(m => With(row, (members.Member, m)));
                });
            case Join join:
                var right = Rows(join.Right).ToLookup(row => new Cells([.. join.RightKeys.Select(k => Eval(k, row))]));
                return Rows(join.Left).SelectMany(row => right[new([.. join.LeftKeys.Select(k => Eval(k, row))])].Select(other => new Dictionary<int, object?>(row.Concat(other))));
            case Exists exists:
                var others = Rows(exists.Other).Select(row => new Cells([.. exists.OtherKeys.Select(k => Eval(k, row))])).ToHashSet();
                return Rows(exists.Input).Where(row => others.Contains(new([.. exists.Keys.Select(k => Eval(k, row))])));
            case Fewer fewer:
                var (one, two) = (Rows(fewer.One).ToLookup(row => new Cells([.. fewer.KeysOfOne.Select(k => Eval(k, row))])), Rows(fewer.Two).ToLookup(row => new Cells([.. fewer.KeysOfTwo.Select(k => Eval(k, row))])));
                return Rows(fewer.Input).Where(row => one[new([.. fewer.OneKeys.Select(k => Eval(k, row))])].Count() <= two[new([.. fewer.TwoKeys.Select(k => Eval(k, row))])].Count() == fewer.IsFirst);
            case Group group:
                // Which order groups come in is said nowhere by the language. Every device gives them in that of their keys, which a claim that a
                // table is in order relies on.
                return Rows(group.Input).GroupBy(row => new Cells([.. group.KeyValues.Select(k => Eval(k, row))])).OrderBy(g => g.Key, ByKeys(group)).Select(g =>
                {
                    var result = new Dictionary<int, object?>();
                    for (var i = 0; i < group.Keys.Count; i++) result[group.Keys[i].Id] = g.Key.Items[i];
                    foreach (var total in group.Totals)
                        result[total.Result.Id] = g.Select(row => Eval(total.Value, row)).Aggregate((a, b) => Merge(total.Combine, a, b, total.Result.Type));
                    return result;
                });
            case Number number: return Sorted(Rows(number.Input), number.Order).Select((row, i) => With(row, (number.Position, (long)i)));
            case RunningTotal running:
                var before = 0L;
                return Sorted(Rows(running.Input), running.Order).Select(row =>
                {
                    var result = With(row, (running.Before, before));
                    before += (long)Eval(running.Amount, row)!;
                    return result;
                }).ToList();

            case SolveSequence sequence:
                return Rows(sequence.Input).SelectMany(row =>
                {
                    var state = Eval(sequence.Start, row);
                    var range = sequence.Range is null ? new Span(0, RowsOf(((RefType)sequence.Row.Type).Table).Count) : Eval(sequence.Range, row);
                    var results = new List<Dictionary<int, object?>>();
                    foreach (var i in Positions(range))
                    {
                        var next = Eval(sequence.Step.Result, With(row, (sequence.Step.Row, i), (sequence.Step.State, state)));
                        results.Add(With(row, (sequence.Row, i), (sequence.Before, state), (sequence.After, next)));
                        state = next;
                    }

                    return results;
                });

            case SolveDown down:
                object? DownFrom(object? i) => Parent(down.Parent, down.ParentRow, i) is { } above ? StepOf(down.Step, above, DownFrom(above)) : Eval(down.Start, []);
                return Every(down.Table).Select(i => (i, state: DownFrom(i))).Select(s => new Dictionary<int, object?>
                    { [down.Row.Id] = s.i, [down.Before.Id] = s.state, [down.After.Id] = StepOf(down.Step, s.i, s.state) });

            case SolveUp up:
                var children = Enumerable.Range(0, RowsOf(up.Table).Count).Select(i => (long)i).ToLookup(i => Parent(up.Parent, up.ParentRow, i));
                object? UpTo(object? i) => children[i].Aggregate(Eval(up.Start, []), (soFar, child) =>
                    Eval(up.Combined, new() { [up.SoFar.Id] = soFar, [up.Child.Id] = StepOf(up.Step, child, UpTo(child)) }));
                return Every(up.Table).Select(i => (i, state: UpTo(i))).Select(s => new Dictionary<int, object?>
                    { [up.Row.Id] = s.i, [up.Before.Id] = s.state, [up.After.Id] = StepOf(up.Step, s.i, s.state) });

            case Follow follow:
                return Every(follow.Table).Select(i =>
                {
                    var (end, steps) = ((object)i, 0L);
                    while (Parent(follow.Next, follow.From, end) is { } next) (end, steps) = (next, steps + 1);
                    return new Dictionary<int, object?> { [follow.Row.Id] = i, [follow.End.Id] = end, [follow.Steps.Id] = steps };
                });

            case Collapse collapse:
                var links = Every(collapse.Links).Select(i => (From: Parent(collapse.From, collapse.Link, i), To: Parent(collapse.To, collapse.Link, i)))
                    .Where(l => l.From is not null && l.To is not null).ToLookup(l => l.From!, l => l.To!);
                var leads = Every(collapse.Table).ToDictionary(i => (object)i, i =>
                {
                    var (all, waiting) = (new HashSet<object> { i }, new Stack<object>([i]));
                    while (waiting.TryPop(out var at))
                        foreach (var next in links[at])
                            if (all.Add(next))
                                waiting.Push(next);
                    return all;
                });
                return Every(collapse.Table).Select(i => new Dictionary<int, object?>
                    { [collapse.Row.Id] = i, [collapse.Group.Id] = leads[i].Where(j => leads[j].Contains(i)).Min() });

            case Visit visit:
                var visited = new HashSet<object>();
                foreach (var i in Every(visit.Table).Where(i => (bool)Eval(visit.Starts, new() { [visit.From.Id] = i })!))
                    for (object? at = i; at is not null && visited.Add(at); at = Parent(visit.Next, visit.From, at))
                    {
                    }

                // Like every tree it gives the rows of its table in their order, whatever way led to them.
                return Every(visit.Table).Where(i => visited.Contains(i)).Select(i => new Dictionary<int, object?> { [visit.Row.Id] = i });
        }

        throw new NotSupportedException(relation.GetType().Name);
    }

    object? Parent(Expr parent, Local row, object? index) => Eval(parent, new() { [row.Id] = index });

    object? StepOf(Transition step, object? row, object? state) =>
        Eval(step.Result, new() { [step.Row.Id] = row, [step.State.Id] = state });

    IEnumerable<long> Every(string table) => Shuffled(Enumerable.Range(0, RowsOf(table).Count).Select(i => (long)i));

    static IEnumerable<object?> Positions(object? range)
    {
        var (start, count) = (Span)range!;
        for (var i = start; i < start + count; i++) yield return i;
    }

    static Dictionary<int, object?> With(Dictionary<int, object?> row, params (Local Variable, object? Value)[] added)
    {
        var result = new Dictionary<int, object?>(row);
        foreach (var (variable, value) in added) result[variable.Id] = value;
        return result;
    }

    IEnumerable<Dictionary<int, object?>> Sorted(IEnumerable<Dictionary<int, object?>> rows, Seq<SortKey> order) =>
        rows.Order(Comparer<Dictionary<int, object?>>.Create((a, b) =>
        {
            foreach (var key in order)
                if (Compare(Eval(key.Value, a), Eval(key.Value, b), key.Value.Type) is var c and not 0)
                    return key.Descending ? -c : c;
            return 0;
        }));

    void Write(Piece piece, Dictionary<int, object?> row, List<byte> bytes)
    {
        switch (piece)
        {
            case FixedPiece number:
                for (var i = 0; i < number.Size; i++) bytes.Add((byte)((long)Eval(number.Value, row)! >> (8 * i)));
                break;
            case RangePiece range:
                foreach (var i in Positions(Eval(range.Bytes, row))) bytes.Add((byte)(long)RowsOf("byte")[(int)(long)i!].Items[0]!);
                break;
            case ChoosePiece choose:
                foreach (var part in (bool)Eval(choose.Condition, row)! ? choose.IfTrue : choose.IfFalse) Write(part, row, bytes);
                break;
            case TextPiece text: bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(text.Text)); break;
            case CallPiece call:
                var called = plan.Contents.Descriptions.First(d => d.Name == call.Description);
                var parameters = called.Parameters.Select((p, i) => (p.Id, Value: Eval(call.Arguments[i], row))).ToDictionary(p => p.Id, p => p.Value);
                foreach (var part in called.Pieces) Write(part, parameters, bytes);
                break;
            case LebPiece leb:
                var value = (long)Eval(leb.Value, row)!;
                while (true)
                {
                    var low = (byte)(value & 0x7F);
                    value = leb.Signed ? value >> 7 : value >>> 7;
                    var last = leb.Signed ? (value == 0 && (low & 0x40) == 0) || (value == -1 && (low & 0x40) != 0) : value == 0;
                    bytes.Add(last ? low : (byte)(low | 0x80));
                    if (last) break;
                }

                break;
        }
    }

    object? Eval(Expr expr, Dictionary<int, object?> row)
    {
        object? Of(Expr inner) => Eval(inner, row);
        bool True(Expr inner) => (bool)Eval(inner, row)!;
        switch (expr)
        {
            case Local local: return row[local.Id];
            case Const number:
                if (!constants.TryGetValue(number, out var constant)) constants[number] = constant = Parse(number);
                return constant;
            case ColumnOf column:
                if (!columns.TryGetValue((column.Table, column.Name), out var at))
                    columns[(column.Table, column.Name)] = at = tables[column.Table].Columns.ToList().FindIndex(c => c.Name == column.Name);
                var target = Of(column.Row);
                if (target is Cells cells) return cells.Items[at];
                var rows = RowsOf(column.Table);
                return (long)target! < rows.Count ? rows[(int)(long)target].Items[at] : Zero(column.Type);
            case NestingOf nesting:
                var deep = Of(nesting.Row);
                return deep is Cells whole ? NestingOf(nesting.Fact, whole)
                    : (long)deep! < RowsOf(nesting.Fact).Count ? NestingOf(nesting.Fact, RowsOf(nesting.Fact)[(int)(long)deep]) : 0L;
            case FactOf fact: return ReadFact(fact, Of(fact.Row));
            case FieldOf field:
                return ((Cells)Of(field.Value)!).Items[((StructDeclaration)types[((NamedType)field.Value.Type).Name]).Fields.ToList().FindIndex(f => f.Name == field.Name)];
            case Make make: return new Cells([.. make.Fields.Select(Of)]);
            case None: return null;
            case Some some: return Of(some.Value);
            case HasValue has: return Of(has.Optional) is not null;
            case ValueOf value: return Of(value.Optional) ?? Zero(value.Type);
            case RangeCount count: return ((Span)Of(count.Range)!).Count;
            case RangeAt position:
                var (span, index) = ((Span)Of(position.Range)!, (long)Of(position.Position)!);
                return index >= 0 && index < span.Count ? span.Start + index : null;
            case RangeContains contains:
                var (range, member) = ((Span)Of(contains.Range)!, (long)Of(contains.Row)!);
                return member >= range.Start && member < range.Start + range.Count;
            case RangeIndex place:
                var (within, one) = ((Span)Of(place.Range)!, (long)Of(place.Row)!);
                return one >= within.Start && one < within.Start + within.Count ? one - within.Start : null;
            case RangePart part:
                var (all, first) = ((Span)Of(part.Range)!, (long)Of(part.From)!);
                first = Math.Clamp(first, 0, all.Count);
                return new Span(all.Start + first, Math.Clamp((long)Of(part.Count)!, 0, all.Count - first));
            case SetIsUnknown set: return ((SetValue)Of(set.Set)!).Unknown;
            case SetContains set:
                var members = (SetValue)Of(set.Set)!;
                return members.Unknown | members.Members.Contains(Of(set.Member));
            case Choose choose:
                var (yes, no) = (Of(choose.IfTrue), Of(choose.IfFalse));
                return True(choose.Condition) ? yes : no;
            case Canopy.Compiler.Plan.Convert convert: return Converted(Of(convert.Value), convert.Value.Type, convert.Type);
            case SafeDivide divide:
                var (number1, divisor) = ((long)Of(divide.Value)!, (long)Of(divide.Divisor)!);
                return divisor == 0 ? Of(divide.IfZero) : Divided(number1, divisor, divide.Remainder, divide.Type);
            case Unary unary: return Eval(unary, Of(unary.Value));
            case Binary binary: return Eval(binary, Of(binary.Left), Of(binary.Right));
            case Call call:
                var function = functions[call.Function];
                var variables = new Dictionary<int, object?>();
                for (var i = 0; i < call.Arguments.Count; i++) variables[function.Parameters[i].Id] = Of(call.Arguments[i]);
                return Execute(function.Body, variables, out var result) == Next.Return ? result : throw new InvalidOperationException("no result");
        }

        throw new NotSupportedException(expr.GetType().Name);
    }

    object Parse(Const number) => KindOf(number.Type) switch
    {
        Primitive.Bool => number.Value == "true",
        Primitive.F32 => BitConverter.UInt32BitsToSingle(uint.Parse(number.Value)),
        Primitive.F64 => BitConverter.UInt64BitsToDouble(ulong.Parse(number.Value)),
        Primitive.U64 => (long)ulong.Parse(number.Value),
        _ => long.Parse(number.Value),
    };

    enum Next { Statement, Break, Continue, Return }

    Next Execute(Seq<Statement> body, Dictionary<int, object?> variables, out object? result)
    {
        result = null;
        foreach (var statement in body)
        {
            var next = Next.Statement;
            switch (statement)
            {
                case Assign assign: variables[assign.Variable.Id] = Eval(assign.Value, variables); break;
                case Return value: result = Eval(value.Value, variables); return Next.Return;
                case Break: return Next.Break;
                case Continue: return Next.Continue;
                case If choice: next = Execute((bool)Eval(choice.Condition, variables)! ? choice.Then : choice.Else, variables, out result); break;
                case Loop loop:
                    for (var i = 0; i < loop.Count && next is not (Next.Break or Next.Return); i++)
                    {
                        variables[loop.Variable.Id] = loop.Start + i * loop.Step;
                        next = Execute(loop.Body, variables, out result);
                    }

                    if (next != Next.Return) next = Next.Statement;
                    break;
            }

            if (next != Next.Statement) return next;
        }

        return Next.Statement;
    }

    object? ReadFact(FactOf read, object? row)
    {
        var table = (FactTable)tables[read.Fact];
        var store = facts[read.Fact];
        var key = new Cells([row]);
        if (table.Combine == Combining.Union)
        {
            var set = store.Sets.GetValueOrDefault(key) ?? [];
            return new SetValue(set, store.IsUnknown(set), (table.Columns[1].Type as RefType)?.Table);
        }

        return store.Values.TryGetValue(key, out var value) ? value : table.Combine switch
        {
            Combining.Any => false,
            Combining.All => true,
            Combining.Sum => 0L,
            _ => null,
        };
    }

    Primitive KindOf(PlanType type) => type switch
    {
        PrimitiveType primitive => primitive.Kind,
        NamedType named => ((EnumDeclaration)types[named.Name]).Underlying,
        _ => Primitive.I64,
    };

    static int Bits(Primitive kind) => kind switch
    {
        Primitive.I8 or Primitive.U8 => 8, Primitive.I16 or Primitive.U16 => 16, Primitive.I32 or Primitive.U32 => 32, _ => 64,
    };

    object Fit(long value, PlanType type) => KindOf(type) switch
    {
        Primitive.I8 => (long)(sbyte)value, Primitive.U8 => (long)(byte)value,
        Primitive.I16 => (long)(short)value, Primitive.U16 => (long)(ushort)value,
        Primitive.I32 => (long)(int)value, Primitive.U32 => (long)(uint)value,
        _ => value,
    };

    /// <summary>An integer without a limit, so that saturation and comparison need no cases of their own.</summary>
    BigInteger Whole(object? value, PlanType type) => KindOf(type) == Primitive.U64 ? (ulong)(long)value! : (long)value!;

    object Divided(long value, long divisor, bool remainder, PlanType type)
    {
        var (a, b) = (Whole(value, type), Whole(divisor, type));
        return Fit((long)(ulong)((remainder ? BigInteger.Remainder(a, b) : BigInteger.Divide(a, b)) & ulong.MaxValue), type);
    }

    object? Eval(Unary unary, object? value) => (unary.Kind, value) switch
    {
        (UnaryKind.Not, bool b) => !b,
        (UnaryKind.Negate, double d) => -d,
        (UnaryKind.Negate, float f) => -f,
        (UnaryKind.Negate, long n) => Fit(-n, unary.Type),
        (UnaryKind.Complement, long n) => Fit(~n, unary.Type),
        (UnaryKind.PopCount, long n) => (long)BitOperations.PopCount((ulong)n & Mask(unary.Value.Type)),
        (UnaryKind.LeadingZeros, long n) => (long)BitOperations.LeadingZeroCount((ulong)n & Mask(unary.Value.Type)) - (64 - Bits(KindOf(unary.Value.Type))),
        (UnaryKind.TrailingZeros, long n) => (long)Math.Min(BitOperations.TrailingZeroCount(n), Bits(KindOf(unary.Value.Type))),
        _ => throw new NotSupportedException(),
    };

    ulong Mask(PlanType type) => ulong.MaxValue >> (64 - Bits(KindOf(type)));

    object? Eval(Binary binary, object? left, object? right)
    {
        switch (binary.Kind)
        {
            case BinaryKind.Equal: return AreEqual(left, right);
            case BinaryKind.NotEqual: return !AreEqual(left, right);
        }

        if (left is bool p && right is bool q)
            return binary.Kind switch { BinaryKind.And => p & q, BinaryKind.Or => p | q, BinaryKind.Xor => p ^ q, _ => throw new NotSupportedException() };
        if (left is double x && right is double y) return Floating(binary.Kind, x, y);
        if (left is float s && right is float t) return Floating(binary.Kind, s, t);

        var type = binary.Left.Type;
        var (a, b) = ((long)left!, (long)right!);
        var (m, n) = (Whole(a, type), binary.Kind is BinaryKind.ShiftLeft or BinaryKind.ShiftRight or BinaryKind.ShiftRightUnsigned ? b : Whole(b, binary.Right.Type));
        var bits = Bits(KindOf(type));
        var by = (int)(b & (bits - 1));
        var raw = (ulong)a & Mask(type);
        return binary.Kind switch
        {
            BinaryKind.Add => Fit(a + b, binary.Type),
            BinaryKind.Subtract => Fit(a - b, binary.Type),
            BinaryKind.Multiply => Fit(a * b, binary.Type),
            BinaryKind.Divide => Divided(a, b, false, type),
            BinaryKind.Remainder => Divided(a, b, true, type),
            BinaryKind.And => a & b,
            BinaryKind.Or => a | b,
            BinaryKind.Xor => Fit(a ^ b, binary.Type),
            BinaryKind.ShiftLeft => Fit(a << by, binary.Type),
            BinaryKind.ShiftRight => Fit((long)(ulong)((m >> by) & ulong.MaxValue), binary.Type),
            BinaryKind.ShiftRightUnsigned => Fit((long)(raw >> by), binary.Type),
            BinaryKind.RotateLeft => Fit((long)((raw << by) | (by == 0 ? 0 : raw >> (bits - by))), binary.Type),
            BinaryKind.RotateRight => Fit((long)((raw >> by) | (by == 0 ? 0 : raw << (bits - by))), binary.Type),
            BinaryKind.Less => m < n,
            BinaryKind.LessOrEqual => m <= n,
            BinaryKind.Greater => m > n,
            BinaryKind.GreaterOrEqual => m >= n,
            BinaryKind.Min => m < n ? a : b,
            BinaryKind.Max => m > n ? a : b,
            BinaryKind.AddSaturating => Saturated(m + n, type),
            BinaryKind.SubtractSaturating => Saturated(m - n, type),
            _ => throw new NotSupportedException(),
        };
    }

    /// <summary>What == says. NaN differs from itself there, but not as part of a struct.</summary>
    static bool AreEqual(object? left, object? right) => (left, right) switch
    {
        (double a, double b) => a == b,
        (float a, float b) => a == b,
        _ => Equals(left, right),
    };

    object Saturated(BigInteger value, PlanType type)
    {
        var bits = Bits(KindOf(type));
        var signed = KindOf(type) is Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64;
        var least = signed ? -(BigInteger.One << (bits - 1)) : 0;
        var most = (BigInteger.One << (signed ? bits - 1 : bits)) - 1;
        return Fit((long)(ulong)(BigInteger.Clamp(value, least, most) & ulong.MaxValue), type);
    }

    static object Floating<T>(BinaryKind kind, T a, T b) where T : INumber<T> => kind switch
    {
        BinaryKind.Add => a + b,
        BinaryKind.Subtract => a - b,
        BinaryKind.Multiply => a * b,
        BinaryKind.Divide => a / b,
        BinaryKind.Less => a < b,
        BinaryKind.LessOrEqual => a <= b,
        BinaryKind.Greater => a > b,
        BinaryKind.GreaterOrEqual => a >= b,
        _ => throw new NotSupportedException(),
    };

    object? Converted(object? value, PlanType from, PlanType to)
    {
        var (source, target) = (KindOf(from), KindOf(to));
        if (value is long n && target is not (Primitive.F32 or Primitive.F64)) return Fit(n, to);
        if (value is long whole)
            return target == Primitive.F64
                ? (object)(source == Primitive.U64 ? (double)(ulong)whole : whole)
                : source == Primitive.U64 ? (float)(ulong)whole : (float)whole;
        var wide = value is float f ? f : (double)value!;
        return target switch
        {
            Primitive.F64 => (object)wide,
            Primitive.F32 => (float)wide,
            Primitive.U64 => (long)(ulong)wide,
            Primitive.I64 => (long)wide,
            Primitive.U32 => (long)(uint)wide,
            _ => Fit((int)wide, to),
        };
    }

    object? Zero(PlanType type) => type switch
    {
        OptionalType => null,
        RangeType => new Span(0, 0),
        RefType => 0L,
        NamedType named when types[named.Name] is StructDeclaration s => new Cells([.. s.Fields.Select(f => Zero(f.Type))]),
        _ => KindOf(type) switch { Primitive.Bool => false, Primitive.F32 => 0f, Primitive.F64 => 0d, _ => 0L },
    };

    int Compare(object? a, object? b, PlanType type) =>
        a is null || b is null ? (a is null ? 0 : 1) - (b is null ? 0 : 1)
        : a is long ? Whole(a, type is OptionalType o ? o.Of : type).CompareTo(Whole(b, type is OptionalType p ? p.Of : type))
        : Comparer<object>.Default.Compare(a, b);

    Comparer<Cells> ByColumns(string table) => Comparer<Cells>.Create((a, b) =>
        tables[table] is FactTable { Nesting: > 0 } && NestingOf(table, a).CompareTo(NestingOf(table, b)) is var byDepth and not 0 ? byDepth : Compare(a, b, tables[table].Columns));

    int Compare(Cells a, Cells b, Seq<Column> columns)
    {
        for (var i = 0; i < a.Items.Length; i++)
        {
            var c = (a.Items[i], b.Items[i]) switch
            {
                (Cells x, Cells y) => Compare(x, y, ((StructDeclaration)types[((NamedType)columns[i].Type).Name]).Fields),
                (Span x, Span y) => (x.Start, x.Count).CompareTo((y.Start, y.Count)),
                var (x, y) => Compare(x, y, columns[i].Type),
            };
            if (c != 0) return c;
        }

        return 0;
    }

    Comparer<Cells> ByKeys(Group group) => Comparer<Cells>.Create((a, b) =>
        Enumerable.Range(0, group.Keys.Count).Select(i => (a.Items[i], b.Items[i]) switch
        {
            (Cells x, Cells y) => Compare(x, y, ((StructDeclaration)types[((NamedType)group.Keys[i].Type).Name]).Fields),
            (Span x, Span y) => (x.Start, x.Count).CompareTo((y.Start, y.Count)),
            var (x, y) => Compare(x, y, group.Keys[i].Type),
        }).FirstOrDefault(c => c != 0));

    /// <summary>What a tree or a graph gives each row.</summary>
    static IReadOnlyList<Local> ValuesOf(Relation from) => from switch
    {
        SolveDown down => [down.Before, down.After],
        SolveUp up => [up.Before, up.After],
        Follow follow => [follow.End, follow.Steps],
        Collapse collapse => [collapse.Group],
        _ => [],
    };
}
