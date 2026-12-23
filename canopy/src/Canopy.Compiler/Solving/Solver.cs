using Canopy.Compiler.Checks;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Solves the rules of a pipeline, as one system of equations over its facts, into the general form. The result is a
/// pipeline with the same outputs. Facts that only passed between rules are gone, and rules over the same rows are one.
/// </summary>
sealed class Solver
{
    /// <summary>The name of a solution's only stage. C# has no type with such a name.</summary>
    public const string StageName = "(solved)";

    static readonly PrimitiveType Bool = new(Primitive.Bool);
    static readonly PrimitiveType I64 = new(Primitive.I64);

    /// <summary>The most nodes that a definition may have to be computed again wherever it is read.</summary>
    const int Small = 48;

    /// <summary>The most columns that a definition may read, if it is read at other rows than its reader's own.</summary>
    const int FewColumns = 2;

    /// <summary>A step of the pipeline: a rule in the general form, or one that cannot have it.</summary>
    sealed class Step(PlanStep plan, General? general)
    {
        public PlanStep Plan { get; set; } = plan;

        public General? General { get; set; } = general;

        public int Level { get; set; }
    }

    readonly Pipeline plan;
    readonly Dictionary<string, TableDeclaration> tables;
    readonly Dictionary<string, RowFunction> functions;
    readonly List<Tiling> assumed = [];
    List<Step> steps;

    /// <summary>Facts that a rule reads although it could compute them itself.</summary>
    readonly HashSet<(string Rule, string Fact)> kept;

    /// <summary>What was put into rules in place of facts, and how often that looks at memory.</summary>
    readonly Dictionary<(string Rule, string Fact), int> replaced = [];

    Solver(Pipeline plan, HashSet<(string, string)> kept)
    {
        (this.plan, this.kept) = (plan, kept);
        tables = plan.Contents.Tables.ToDictionary(t => t.Name);
        functions = plan.Contents.Functions.Concat<RowFunction>(plan.Contents.Descriptions).ToDictionary(f => f.Name);
        var shortest = new Shortest(t => tables[t], plan.Outputs).Of(plan.Contents.Stages.SelectMany(s => s.Steps));
        steps = [.. shortest.Select(s => new Step(s, s is RunRule run ? General.From(run.Rule, t => tables[t]) : null))];
    }

    public static Pipeline Solve(Pipeline plan)
    {
        var (solver, solved) = Solve(plan, []);

        // Computing a fact again joins the pass that makes it with the one that uses it. Where they are apart all the same, and it
        // is stored for others anyway, reading it is less.
        HashSet<(string, string)> stored = [.. solver.replaced.Where(r => r.Value >= FewReads && solver.IsAtHand(r.Key.Rule, r.Key.Fact)).Select(r => r.Key)];
        if (stored.Count == 0) return solved;
        var reading = Solve(plan, stored).Solved;
        return StepsOf(reading) <= StepsOf(solved) ? reading : solved;

        static int StepsOf(Pipeline plan) => plan.Contents.Stages.Sum(s => s.Steps.Count);
    }

    static (Solver Solver, Pipeline Solved) Solve(Pipeline plan, HashSet<(string, string)> kept)
    {
        var solver = new Solver(plan, kept);
        solver.Tile();
        solver.Eliminate();
        solver.PassThrough();
        solver.Share();
        return (solver, solver.Combined());
    }

    /// <summary>From how many looks at memory on a fact is worth reading.</summary>
    const int FewReads = 2;

    /// <summary>Whether a fact is finished before the pass that a rule is in.</summary>
    bool IsAtHand(string rule, string fact) =>
        steps.Where(s => Produces(s).Contains(fact)).ToList() is { Count: > 0 } producers && steps.Where(s => s.General?.Rule == rule).ToList() is { Count: > 0 } readers
        && readers.All(r => producers.All(p => p.Level < r.Level));

    // What steps read and produce.

    static IEnumerable<Rule> RulesOf(PlanStep step) => step switch
    {
        Repeat repeat => repeat.Rules,
        RunRule run => [run.Rule],
        _ => [],
    };

    static IEnumerable<object> PartsOf(Step step) =>
        step.General is { } general ? [general.Rows, .. general.Parts, general.Condition, general.Output] : RulesOf(step.Plan).SelectMany(r => new object[] { r.Rows, r.Output });

    IEnumerable<string> Produces(Step step) =>
        (step.General is { } general ? [general.Output] : RulesOf(step.Plan).Select(r => r.Output)).OfType<Emit>().Select(e => e.Fact).Distinct();

    IEnumerable<string> Reads(Step step) => PartsOf(step).SelectMany(p => Dependencies.TablesReadBy(p, f => functions[f], t => tables[t])).Distinct();

    // Rows.

    /// <summary>
    /// Where rules go through each range of a column and others go through the whole table, lets all of them do the first.
    /// That is the same if the ranges cover the table exactly, which is then assumed.
    /// </summary>
    void Tile()
    {
        foreach (var table in tables.Values.OfType<InputTable>())
        {
            if (steps.Select(s => s.General?.Rows).OfType<Expand>().FirstOrDefault(e => TilingOf(e) is { } t && t.Table == table.Name) is not { } along) continue;
            var whole = steps.Where(s => s.General is { Rows: Scan scan } && scan.Table == table.Name).ToList();
            if (whole.Count == 0 && !steps.Any(s => Reads(s).Any(f => tables[f] is FactTable fact && fact.AtMostOnePerRow && ((RefType)fact.Columns[0].Type).Table == table.Name))) continue;
            var tiling = TilingOf(along)!;
            assumed.Add(tiling);
            foreach (var step in whole)
            {
                var general = step.General!;
                var owner = new Numbers([general.Rows, .. general.Parts, general.Condition, general.Output]).New(new RefType(tiling.Owner));
                general.Rows = new Expand(new Scan(tiling.Owner, owner), ((ColumnOf)along.Range) with { Row = owner }, ((Scan)general.Rows).Row);
            }
        }
    }

    Tiling? TilingOf(Expand along) =>
        along is { Input: Scan owner, Range: ColumnOf { Row: Local row, Type: RangeType { Table: var rows } } column } && row.Equals(owner.Row) && tables[owner.Table] is InputTable && tables[rows] is InputTable
            ? new(owner.Table, column.Name, rows)
            : null;

    /// <summary>The variable that goes through each row of a table once and in order, and the table, if there is one.</summary>
    (Local Row, string Table)? Whole(Relation rows) => rows switch
    {
        Scan scan => (scan.Row, scan.Table),
        Expand expand when TilingOf(expand) is { } tiling && assumed.Contains(tiling) => (expand.Row, tiling.Table),
        _ => null,
    };

    // Elimination.

    void Eliminate()
    {
        // Producers come before their readers, so a definition that is put into a reader needs nothing more itself.
        foreach (var fact in steps.SelectMany(Produces).Distinct().Select(f => (FactTable)tables[f]).ToList())
        {
            var producers = steps.Where(s => Produces(s).Contains(fact.Name)).ToList();
            if (producers.Any(p => p.General is null)) continue;
            var definitions = producers.ConvertAll(p => p.General!);
            foreach (var step in steps)
                if (step.General is { } general && !producers.Contains(step) && WithoutScan(general, fact, definitions) is { IsClosed: true } direct) step.General = direct;

            var isStored = plan.Outputs.Contains(fact.Name) || steps.Any(s => !producers.Contains(s) && !CanReplaceAll(s, fact, definitions));
            foreach (var step in steps)
                if (step.General is { } general && !producers.Contains(step)) Replace(general, fact, definitions, isStored);
            if (!isStored) steps = [.. steps.Except(producers)];
        }
    }

    /// <summary>Whether each definition gives at most one fact for each row of the table the fact is about, in that order.</summary>
    bool IsAboutOwnRow(General definition) =>
        Whole(definition.Rows) is var (row, _) && definition.Output is Emit { Columns: [var key, ..] } && (key.Equals(row) || (definition.Inline(key)?.Equals(row) ?? false));

    bool CanReplaceAll(Step step, FactTable fact, List<General> definitions)
    {
        var parts = PartsOf(step).ToList();
        if (!parts.SelectMany(p => Dependencies.TablesReadBy(p, f => functions[f], t => tables[t])).Contains(fact.Name) && !RefersTo(parts, fact.Name)) return true;
        if (step.General is not { } general || RefersTo(parts, fact.Name)) return false;
        if (parts.SelectMany(p => Dependencies.FunctionsCalledBy(p, f => functions[f])).Any(f => Nodes.All(functions[f]).Any(n => IsRead(n, fact.Name)))) return false;
        if (Nodes.All(general.Rows).Any(n => IsRead(n, fact.Name))) return false;
        return ReadsOf(general, fact.Name).All(r => CanReplace(general, r.Read, r.Carrier, fact, definitions, true));
    }

    static bool IsRead(object node, string fact) => node is FactOf of ? of.Fact == fact : node is Scan scan && scan.Table == fact;

    /// <summary>Whether something refers to a fact's rows themselves, which must then exist.</summary>
    static bool RefersTo(IEnumerable<object> parts, string fact) =>
        parts.SelectMany(Nodes.All).OfType<Expr>().Any(e => (e.Type is OptionalType optional ? optional.Of : e.Type) is RefType row && row.Table == fact);

    /// <summary>Where a rule reads a fact through a row, and the part it does that in.</summary>
    static IEnumerable<(FactOf Read, Part? Carrier)> ReadsOf(General general, string fact) =>
        general.Parts.SelectMany(p => Nodes.All(p).OfType<FactOf>().Select(f => (Read: f, Carrier: (Part?)p)))
            .Concat(new object[] { general.Condition, general.Output }.SelectMany(Nodes.All).OfType<FactOf>().Select(f => (Read: f, Carrier: (Part?)null)))
            .Where(r => r.Read.Fact == fact);

    bool CanReplace(General reader, FactOf read, Part? carrier, FactTable fact, List<General> definitions, bool endsStorage)
    {
        if (fact.Combine == Combining.Union || !definitions.All(IsAboutOwnRow) || kept.Contains((reader.Rule, fact.Name))) return false;
        if (definitions.Count > 1 && fact.Combine switch
        {
            Combining.Only => true,
            Combining.Min or Combining.Max => fact.Columns[fact.Keys].Type is not PrimitiveType,
            _ => false,
        }) return false;

        // A tree reads facts of rows that nothing is computed for yet.
        if (carrier is Climbed) return false;

        // A state cannot use what is computed from itself before it is there.
        if (carrier is CarriedState carried && Nodes.All(read.Row).Contains(carried.Before)) return false;

        // What is carried must not depend on a total, so a fact that does can only be used by results.
        if (definitions.Any(d => d.Output is Emit emit && emit.Columns.Append(d.Condition).Any(c => General.DependsOnTotal(d.Parts, c)))
            && reader.Parts.Any(p => p switch
            {
                CarriedState state => Uses(reader.Parts, state.Next, read),
                CarriedTotal total => Uses(reader.Parts, total.Amount, read),
                _ => false,
            })) return false;
        var size = definitions.Sum(d => d.Parts.Concat<object>([d.Condition, d.Output]).Sum(p => Nodes.All(p).Count(n => n is Expr) + Nodes.All(p).Count(n => n is Call) * Small));
        if (IsOwn(reader, read) && definitions.All(d => HaveSameRows(d, reader))) return true;

        // Computed at another row, it can use nothing but that row.
        return endsStorage && definitions.All(d => d.Rows is Scan || !d.Parts.Concat<object>([d.Condition, d.Output]).SelectMany(Nodes.All).Contains(d.RowVariables[0]))
            && definitions.All(d => !d.Carries) && size <= Small
            && definitions.SelectMany(d => d.Parts.Concat<object>([d.Condition, d.Output]).SelectMany(Nodes.All)).Where(n => n is ColumnOf or FactOf).Distinct().Count() <= FewColumns;
    }

    /// <summary>Whether an expression reads a fact, itself or through what is named before it.</summary>
    static bool Uses(IReadOnlyList<Part> parts, Expr expr, FactOf read)
    {
        var nodes = Nodes.All(expr).ToList();
        return nodes.Contains(read)
            || nodes.OfType<Local>().Any(l => parts.OfType<Named>().FirstOrDefault(n => n.Variable.Id == l.Id) is { } named && Uses(parts, named.Value, read));
    }

    /// <summary>Whether a rule reads a fact of the row it is at.</summary>
    bool IsOwn(General reader, FactOf read) => Whole(reader.Rows) is var (row, _) && read.Row.Equals(row);

    /// <summary>Puts a fact's definition wherever a rule reads it through a row.</summary>
    void Replace(General reader, FactTable fact, List<General> definitions, bool isStored)
    {
        if (!ReadsOf(reader, fact.Name).Any()) return;
        var numbers = new Numbers([reader.Rows, .. reader.Parts, reader.Condition, reader.Output]);
        var known = new Dictionary<Expr, Expr>();
        var (before, parts) = (reader.Parts, new List<Part>());
        foreach (var part in before) parts.Add(In(part, part));
        reader.Parts = parts;
        reader.Condition = In(reader.Condition, null);
        reader.Output = In(reader.Output, null);

        T In<T>(T node, Part? carrier) where T : notnull => Nodes.Rewrite(node, inner =>
            inner is FactOf read && read.Fact == fact.Name && CanReplace(reader, read, carrier, fact, definitions, !isStored)
                ? known.TryGetValue(read.Row, out var value) ? value : known[read.Row] = Define(read)
                : inner);

        Expr Define(FactOf read)
        {
            replaced[(reader.Rule, fact.Name)] = definitions.SelectMany(d => d.Parts.Concat<object>([d.Condition, d.Output]).SelectMany(Nodes.All)).Where(n => n is ColumnOf or FactOf).Distinct().Count();
            var row = read.Row as Local ?? Name(read.Row);
            var isOwn = IsOwn(reader, read);
            var all = definitions.ConvertAll(d => d.Renamed(numbers, isOwn && HaveSameRows(d, reader) ? [.. reader.RowVariables] : d.Rows is Scan ? [row] : [numbers.New(d.RowVariables[0].Type), row]));
            foreach (var definition in all) parts.AddRange(definition.Parts);
            var values = all.ConvertAll(d => (Exists: d.Condition, Value: fact.HasValue ? ((Emit)d.Output).Columns[fact.Keys] : General.True));
            var type = fact.HasValue ? fact.Columns[fact.Keys].Type : Bool;
            Expr Not(Expr value) => new Unary(Bool, UnaryKind.Not, value);
            Expr Both(BinaryKind kind, Expr a, Expr b) => new Binary(a.Type, kind, a, b);
            return Known(Simplify.All(fact.Combine switch
            {
                Combining.Any => values.Select(v => General.And(v.Exists, v.Value)).Aggregate((a, b) => Both(BinaryKind.Or, a, b)),
                Combining.All => values.Select(v => Both(BinaryKind.Or, Not(v.Exists), v.Value)).Aggregate((a, b) => Both(BinaryKind.And, a, b)),
                Combining.Sum => new Plan.Convert(type, values.Select(v => (Expr)new Choose(I64, v.Exists, Wide(v.Value), new Const(I64, "0"))).Aggregate((a, b) => Both(BinaryKind.Add, a, b))),
                _ => values.Select(v => (Expr)new Choose(read.Type, v.Exists, new Some(read.Type, v.Value), new None(read.Type))).Aggregate((a, b) => Either(a, b, type)),
            }));

            Expr Either(Expr a, Expr b, PlanType of)
            {
                var (first, second) = (Name(a), Name(b));
                Expr Value(Local optional) => new ValueOf(of, optional);
                return new Choose(
                    read.Type, new HasValue(Bool, first),
                    new Choose(read.Type, new HasValue(Bool, second), new Some(read.Type, Both(fact.Combine == Combining.Min ? BinaryKind.Min : BinaryKind.Max, Value(first), Value(second))), first),
                    second);
            }
        }

        // What is certain about a value stays visible to whoever uses it.
        Expr Known(Expr value) => value is Const or Local or None ? value : value is Some some ? some with { Value = Known(some.Value) } : Name(value);

        static Expr Wide(Expr value) => value.Type.Equals(I64) ? value : new Plan.Convert(I64, value);

        Local Name(Expr value)
        {
            var variable = numbers.New(value.Type);
            parts.Add(new Named(variable, value));
            return variable;
        }
    }

    /// <summary>A rule over a fact's rows as one over the rows that the fact is made from, or null if that is another thing.</summary>
    General? WithoutScan(General reader, FactTable fact, List<General> definitions)
    {
        if (reader.Rows is not Scan scan || scan.Table != fact.Name || definitions is not [var single]) return null;
        var isUnique = IsAboutOwnRow(single) && fact.Combine != Combining.Union;
        var isSet = fact.Limit == 0 && (fact.Combine == Combining.Union || !fact.HasValue);
        var doesNotCount = !reader.Carries && reader.Output is Emit emit && ((FactTable)tables[emit.Fact]).Combine != Combining.Sum;
        if (!isUnique && !(isSet && doesNotCount)) return null;

        // The row itself must not be used, because there will be none.
        var uses = reader.Parts.Concat<object>([reader.Condition, reader.Output]).ToList();
        if (uses.SelectMany(Nodes.All).Any(n => n is not ColumnOf && Nodes.Children(n).Any(c => c.Equals(scan.Row))) || uses.Any(u => u.Equals(scan.Row))) return null;

        var numbers = new Numbers([reader.Rows, .. uses]);
        var from = single.Renamed(numbers);
        var columns = new Dictionary<string, Local>();
        var result = new General(from.Rows, t => tables[t]) { Rule = reader.Rule, Parts = from.Parts };
        for (var i = 0; i < fact.Columns.Count; i++)
        {
            var column = numbers.New(fact.Columns[i].Type);
            columns.Add(fact.Columns[i].Name, column);
            result.Parts.Add(new Named(column, ((Emit)from.Output).Columns[i]));
        }

        // A row that gives no fact leaves everything that is carried as it was.
        foreach (var part in reader.Parts)
            result.Parts.Add(In(part) switch
            {
                CarriedState state => state with { Next = Simplify.All(new Choose(state.Next.Type, from.Condition, state.Next, state.Before)) },
                CarriedTotal total => total with { Amount = Simplify.All(new Choose(I64, from.Condition, total.Amount, new Const(I64, "0"))) },
                var other => other,
            });
        result.Condition = General.And(from.Condition, In(reader.Condition));
        result.Output = In(reader.Output);
        return result;

        T In<T>(T node) where T : notnull => Nodes.Rewrite(node, inner => inner is ColumnOf column && column.Row.Equals(scan.Row) ? columns[column.Name] : inner);
    }

    /// <summary>
    /// Lets repeats go over the rows that facts are made from, and not over the facts, where that leaves the facts without a
    /// use. A repeat whose facts only say that something is so looks at each row once, so rows that say the same twice cost
    /// less than finding them.
    /// </summary>
    void PassThrough()
    {
        foreach (var fact in steps.SelectMany(Produces).Distinct().Select(f => (FactTable)tables[f]).ToList())
        {
            if (plan.Outputs.Contains(fact.Name) || fact.Limit > 0 || fact.Nesting > 0 || (fact.HasValue && fact.Combine != Combining.Union)) continue;
            var producers = steps.Where(s => Produces(s).Contains(fact.Name)).ToList();
            var readers = steps.Where(s => Reads(s).Contains(fact.Name) || RefersTo(PartsOf(s), fact.Name)).ToList();
            if (producers.Any(p => p.General is not { Carries: false }) || readers.Any(r => r.Plan is not Repeat repeat || !repeat.Grows.All(IsFlag) || !repeat.Rules.All(CanPass))) continue;
            foreach (var reader in readers)
            {
                var repeat = (Repeat)reader.Plan;
                reader.Plan = repeat with { Rules = repeat.Rules.SelectMany(rule => producers.Select(p => Through(rule, p.General!)).Distinct()).ToSeq() };
            }

            steps = [.. steps.Except(producers)];

            // The fact is read once and by its columns alone.
            bool CanPass(Rule rule)
            {
                var nodes = Nodes.All(rule).ToList();
                if (nodes.OfType<Scan>().Where(s => s.Table == fact.Name).ToList() is not { Count: > 0 } scans) return !nodes.Any(n => IsRead(n, fact.Name));
                return scans is [var scan] && !nodes.Any(n => n is FactOf of && of.Fact == fact.Name)
                    && !nodes.Any(n => n is not (ColumnOf or Scan) && Nodes.Children(n).Any(c => c.Equals(scan.Row)))
                    && !Dependencies.FunctionsCalledBy(rule, f => functions[f]).Any(f => Nodes.All(functions[f]).Any(n => IsRead(n, fact.Name)));
            }

            Rule Through(Rule rule, General general)
            {
                if (Nodes.All(rule).OfType<Scan>().FirstOrDefault(s => s.Table == fact.Name) is not { } scan) return rule;
                var numbers = new Numbers(rule);
                var from = general.Renamed(numbers);
                var rows = from.Parts.Cast<Named>().Aggregate(from.Rows, (r, named) => new Let(r, named.Variable, named.Value));
                if (!from.Condition.Equals(General.True)) rows = new Filter(rows, from.Condition);
                var columns = new Dictionary<string, Expr>();
                for (var i = 0; i < fact.Columns.Count; i++)
                {
                    var column = numbers.New(fact.Columns[i].Type);
                    columns.Add(fact.Columns[i].Name, column);
                    rows = new Let(rows, column, ((Emit)from.Output).Columns[i]);
                }

                return Nodes.Rewrite(rule, node => node is ColumnOf column && column.Row.Equals(scan.Row) ? columns[column.Name] : node.Equals(scan) ? rows : node);
            }
        }

        bool IsFlag(string fact) => tables[fact] is FactTable { HasValue: false, Nesting: 0, AtMostOnePerRow: true };
    }

    // Repeats.

    /// <summary>
    /// Lets repeats grow together. A repeat may see what another one has found so far if that can only add to what it finds
    /// itself. Both then need as many rounds as the longer one, and not as many as both.
    /// </summary>
    void Share()
    {
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].Plan is not Repeat first || !IsPlain(first)) continue;
            for (var j = i + 1; j < steps.Count; j++)
            {
                if (steps[j].Plan is not Repeat second || !IsPlain(second) || !IsReachedOnlyThrough(steps[i], steps[j])) continue;
                var rules = first.Rules.Concat(second.Rules).ToSeq();
                var grows = first.Grows.Concat(second.Grows).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToSeq();
                if (Findings.Of([(rules, true)], [], f => functions[f], t => tables[t], n => plan.Contents.Types.FirstOrDefault(t => t.Name == n)).Faults.Count > 0) continue;
                first = new Repeat(first.Name + " with " + second.Name, first.BoundedBy + "; " + second.BoundedBy, grows, rules);
                steps[i].Plan = first;
                steps.RemoveAt(j);
                j = i;
            }
        }

        Sort();

        // Values that still improve would be passed on again and again, so only facts without one are worth it.
        bool IsPlain(Repeat repeat) => repeat.Grows.All(f => tables[f] is FactTable { HasValue: false, Nesting: 0 } or FactTable { Combine: Combining.Union, Nesting: 0 });
    }

    /// <summary>Puts every step after those that produce what it reads.</summary>
    void Sort()
    {
        var (waiting, sorted) = (steps.ToList(), new List<Step>());
        while (waiting.Count > 0)
        {
            var next = waiting.First(step => !waiting.Any(other => other != step && Produces(other).Any(f => Reads(step).Contains(f))));
            sorted.Add(next);
            waiting.Remove(next);
        }

        steps = sorted;
    }

    /// <summary>Whether nothing between two steps needs the first and is needed by the second.</summary>
    bool IsReachedOnlyThrough(Step first, Step second)
    {
        var (from, to) = (steps.IndexOf(first), steps.IndexOf(second));
        var made = new HashSet<string>(Produces(first));
        for (var i = from + 1; i < to; i++)
        {
            if (!Reads(steps[i]).Any(made.Contains)) continue;
            var produced = Produces(steps[i]).ToList();
            if (produced.Any(f => Reads(second).Contains(f) || Produces(second).Contains(f))) return false;
            made.UnionWith(produced);
        }

        return true;
    }

    // Combination.

    /// <summary>
    /// Puts rules over the same rows into one step wherever neither needs anything that waits for the other.
    /// </summary>
    Pipeline Combined()
    {
        // The first level a step can be in is after all that produces what it reads.
        var producers = steps.SelectMany(s => Produces(s).Select(f => (Fact: f, Step: s))).ToLookup(p => p.Fact, p => p.Step);
        var needs = steps.ToDictionary(s => s, s => Reads(s).SelectMany(f => producers[f]).Where(p => p != s).Distinct().ToList());
        foreach (var step in steps) step.Level = needs[step].Select(n => n.Level + 1).Append(0).Max();

        // A step that nothing waits for yet can move to where others go over the same rows.
        foreach (var step in Enumerable.Reverse(steps).Where(s => s.General is not null))
        {
            var latest = steps.Where(s => needs[s].Contains(step)).Select(s => s.Level - 1).Append(steps.Max(s => s.Level)).Min();
            var others = steps.Where(s => s != step && s.General is { } g && s.Level > step.Level && s.Level <= latest && HaveSameRows(g, step.General!)).ToList();
            if (others.Count > 0 && !steps.Any(s => s != step && s.Level == step.Level && s.General is { } g && HaveSameRows(g, step.General!))) step.Level = others.Min(s => s.Level);
        }

        var solved = new List<PlanStep>();
        foreach (var level in steps.GroupBy(s => s.Level).OrderBy(g => g.Key))
        {
            var groups = new List<List<General>>();
            foreach (var step in level)
            {
                if (step.General is not { } general) solved.AddRange(step.Plan is RunRule run ? Joins.Plan(run.Rule, run.Rule.Output is Emit emit && ((FactTable)tables[emit.Fact]).Combine == Combining.Sum).Select(r => new RunRule(r)) : [step.Plan]);
                else if (groups.FirstOrDefault(g => HaveSameRows(g[0], general)) is { } group) group.Add(general);
                else groups.Add([general]);
            }

            solved.AddRange(groups.Select(Together));
        }

        var made = solved.SelectMany(s => s is Solved one ? one.Results.Select(r => r.Output) : RulesOf(s).Select(r => r.Output)).OfType<Emit>().Select(e => e.Fact).Distinct().ToList();
        var stage = new Stage(StageName, plan.Contents.Tables.Where(t => t is InputTable).Select(t => t.Name).ToSeq(), made.ToSeq(), solved.ToSeq());
        return plan with
        {
            Assumes = assumed.ToSeq(),
            Contents = plan.Contents with
            {
                Tables = plan.Contents.Tables.Where(t => t is InputTable || made.Contains(t.Name) || plan.Outputs.Contains(t.Name)).ToSeq(),
                Stages = Seq.Of(stage),
            },
        };
    }

    static bool HaveSameRows(General a, General b)
    {
        var (first, second) = (a.RowVariables, b.RowVariables);
        return first.Count == second.Count && Compared(a).Equals(Compared(b));

        // Variables numbered by where they are.
        static Relation Compared(General general)
        {
            var map = new Dictionary<int, Expr>();
            var variables = general.RowVariables;
            for (var i = 0; i < variables.Count; i++) map[variables[i].Id] = new Local(variables[i].Type, i);
            return Nodes.Replace(general.Rows, map);
        }
    }

    /// <summary>Several rules over the same rows as one operation. What they have in common is there once.</summary>
    static Solved Together(List<General> rules)
    {
        var numbers = new Numbers([rules[0].Rows]);
        var (rows, parts, results) = (rules[0].Rows, new List<Part>(), new List<Result>());
        foreach (var rule in rules)
        {
            // Lets the rule use the shared rows, and gives everything else numbers of its own.
            var own = rule.Renamed(numbers, [.. rules[0].RowVariables]);
            var same = new Dictionary<int, Expr>();
            foreach (var part in own.Parts.Select(p => Simplify.All(p)))
            {
                var next = General.RenamePart(part, same);
                if (parts.FirstOrDefault(p => IsSame(p, next)) is { } known)
                    foreach (var (a, b) in General.Defined(next).Zip(General.Defined(known), (a, b) => (a, b))) same[a.Id] = b;
                else if (next is Named { Value: Local alias } renamed) same[renamed.Variable.Id] = alias;
                else parts.Add(next);
            }

            results.Add(new(rule.Rule, Simplify.All(Nodes.Replace(own.Condition, same)), Simplify.All(Nodes.Replace(own.Output, same))));
        }

        // What a rule makes may be part of another one's value already, where that is there whenever the rule makes something.
        var optionals = parts.OfType<Named>().Where(n => n.Value is Choose { IfTrue: Some { Value: not (Local or Const) }, IfFalse: None }).ToList();
        for (var i = 0; i < results.Count; i++)
        {
            var asked = All(results[i].Condition).ToList();
            foreach (var optional in optionals)
                if ((Choose)optional.Value is { IfTrue: Some { Value: var value } } choose && All(choose.Condition).All(asked.Contains))
                    results[i] = results[i] with { Output = Nodes.Rewrite(results[i].Output, node => value.Equals(node) ? new ValueOf(value.Type, optional.Variable) : node) };
        }

        return new("rows of " + (rows is Scan scan ? scan.Table : ((Scan)((Expand)rows).Input).Table), rows, Needed(parts, results).ToSeq(), results.ToSeq());

        static IEnumerable<Expr> All(Expr condition) => condition is Binary { Kind: BinaryKind.And } both ? All(both.Left).Concat(All(both.Right)) : [condition];

        static bool IsSame(Part a, Part b) => (a, b) switch
        {
            (Named x, Named y) => x.Value.Equals(y.Value),
            (CarriedTotal x, CarriedTotal y) => x.Amount.Equals(y.Amount),
            (Climbed x, Climbed y) => x.From.Equals(y.From),
            (CarriedState x, CarriedState y) => x.Start.Equals(y.Start) && x.Restarts == y.Restarts && x.Before.Type.Equals(y.Before.Type)
                && x.Next.Equals(Nodes.Replace(y.Next, new Dictionary<int, Expr> { [y.Before.Id] = x.Before })),
            _ => false,
        };
    }

    /// <summary>Leaves out the parts that no result needs.</summary>
    static IEnumerable<Part> Needed(List<Part> parts, List<Result> results)
    {
        var needed = new HashSet<int>(results.SelectMany(Nodes.All).OfType<Local>().Select(l => l.Id));
        var kept = new List<Part>();
        foreach (var part in Enumerable.Reverse(parts))
        {
            if (!General.Defined(part).Any(v => needed.Contains(v.Id))) continue;
            kept.Insert(0, part);
            needed.UnionWith(Nodes.All(part).OfType<Local>().Select(l => l.Id));
        }

        return kept;
    }
}
