using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Division;

/// <summary>
/// The CPU back end's merged kernels. Steps that look at one row after another become one loop, with a loop inside it
/// wherever a row meets several others. Nothing that passes between them is stored. A kernel ends only at a sort, a
/// total or a tree, which need all of their input.
/// </summary>
sealed partial class Divider
{
    /// <summary>Whether steps are merged. Without that, each step is a kernel of its own, for debugging and comparison.</summary>
    readonly bool isMerged;

    /// <summary>One step inside a merged kernel.</summary>
    /// <param name="Run">Writes the step, which may begin a loop or go on to the next row.</param>
    /// <param name="Define">Only gives its variables their meaning, without dropping rows. Null if it goes over other rows.</param>
    sealed record Step(Action<KernelWriter> Run, Action<KernelWriter>? Define);

    /// <summary>The rows a merged kernel goes over, and what it does with each.</summary>
    /// <param name="Variables">Those that the steps define.</param>
    sealed record Route(Frame From, List<Step> Steps, List<Local> Variables);

    /// <summary>Rows that others look up by a key.</summary>
    /// <param name="Steps">What happens to a row that was found. None of it goes over other rows.</param>
    sealed record Side(Route Route, IReadOnlyList<int> Words, int Heads, int Next);

    /// <summary>One way to begin a rule in a round: with something new, and the rows it concerns.</summary>
    /// <param name="Leaf">The part of the rule's rows that gives only those, or null to go over everything.</param>
    /// <param name="Member">The step that goes over a growing set, if only its new members count.</param>
    sealed record Drive(Relation? Leaf, Func<Route> Begin, Members? Member = null, Action<KernelWriter, Local>? DefineMember = null);

    /// <summary>The facts of the repeat being divided.</summary>
    Dictionary<string, Growing> repeating = [];

    /// <summary>The commands before the loop being divided.</summary>
    List<string>? outside;

    Drive? drive;
    readonly List<(Relation Relation, Seq<Expr> Keys, Side Side)> sides = [];
    readonly Dictionary<(Relation, Expr), (int Start, int Members)> concerned = [];
    readonly Dictionary<(Relation, Expr), (int Word, int Heads, int Next)> concernedGrowing = [];

    /// <summary>Whether a relation is steps that can be merged, and not only names for values.</summary>
    static bool IsRoute(Relation relation) => relation switch
    {
        Let let => IsRoute(let.Input),
        Filter or Present or Plan.Expand or Members or Join => true,
        _ => false,
    };

    /// <summary>Adds commands before the loop being divided, if there is one. They must not depend on its rounds.</summary>
    T Before<T>(Func<T> add)
    {
        if (outside is null) return add();
        var (inside, before) = (commands, outside);
        (commands, outside) = (before, null);
        var result = add();
        (commands, outside) = (inside, before);
        return result;
    }

    bool Contains(Relation relation, Relation part) => Nodes.All(relation).Any(n => ReferenceEquals(n, part));

    Route RouteOf(Relation relation, HashSet<int> needed)
    {
        if (drive?.Leaf is { } leaf && ReferenceEquals(leaf, relation)) return drive.Begin();
        if (ready.TryGetValue(relation, out var known)) return new(known, [], []);
        switch (relation)
        {
            case Filter filter:
            {
                var route = RouteOf(filter.Input, With(needed, filter.Condition));
                route.Steps.Add(new(w => w.Require(w.Evaluate(filter.Condition).Only), _ => { }));
                return route;
            }

            case Let let:
            {
                var route = RouteOf(let.Input, With(needed, let.Value));
                void Define(KernelWriter w) => w.DefineLater(let.Variable.Id, let.Value);
                route.Steps.Add(new(Define, Define));
                route.Variables.Add(let.Variable);
                return route;
            }

            case Present present:
            {
                var route = RouteOf(present.Input, With(needed, present.Optional));
                Value Define(KernelWriter w)
                {
                    var optional = w.Evaluate(present.Optional);
                    w.Define(present.Value.Id, optional.Part(1, present.Value.Type, optional.Leaves.Count - 1));
                    return optional;
                }

                route.Steps.Add(new(w => w.Require(Define(w).Leaves[0]), w => Define(w)));
                route.Variables.Add(present.Value);
                return route;
            }

            case Expand expand:
            {
                var route = RouteOf(expand.Input, With(needed, expand.Range));
                route.Steps.Add(new(w =>
                {
                    var range = w.Evaluate(expand.Range);
                    w.Define(expand.Row.Id, new(expand.Row.Type, [w.Over(range.Leaves[0], range.Leaves[1])]));
                }, null));
                route.Variables.Add(expand.Row);
                return route;
            }

            case Members members:
            {
                var route = RouteOf(members.Input, With(needed, members.Set));
                var isDriven = drive is { DefineMember: not null } && ReferenceEquals(drive.Member, members);
                var define = drive?.DefineMember;
                route.Steps.Add(new(w =>
                {
                    if (isDriven) define!(w, members.Member);
                    else GoOver(w, members);
                }, null));
                route.Variables.Add(members.Member);
                return route;
            }

            case Join join:
            {
                // What is new drives, and looks the other side up.
                var isSwapped = drive?.Leaf is { } begin && Contains(join.Right, begin);
                var (driver, other) = isSwapped ? (join.Right, join.Left) : (join.Left, join.Right);
                var (driverKeys, otherKeys) = isSwapped ? (join.RightKeys, join.LeftKeys) : (join.LeftKeys, join.RightKeys);
                var route = RouteOf(driver, With(needed, [.. driverKeys]));
                var side = SideOf(other, otherKeys, With(needed, [.. otherKeys]));
                route.Steps.Add(new(w =>
                {
                    var words = driverKeys.SelectMany(k => w.Words(w.Evaluate(k))).ToList();
                    var row = w.Along(side.Heads, side.Next, words);
                    for (var i = 0; i < words.Count; i++) w.Require(w.Op(BinaryKind.Equal, w.ColumnAt(side.Words[i], row), w.As(Primitive.I32, words[i])));
                    w.Attach(side.Route.From.Variables, row);
                    foreach (var step in side.Route.Steps) step.Run(w);
                }, null));
                route.Variables.AddRange(side.Route.Variables);
                route.Variables.AddRange(side.Route.From.Variables.Select(v => new Local(v.Value.Type, v.Key)));
                return route;
            }

            default: return new(Rows(relation, needed), [], []);
        }
    }

    void GoOver(KernelWriter w, Members members)
    {
        var set = w.Evaluate(members.Set);
        var layout = layouts.Tables[set.Set!];
        var fact = (FactTable)layout.Table;
        var stored = layout.Members ?? layout.Columns[fact.Keys];
        if (fact.Limit == 0)
        {
            var place = w.Over(set.Leaves[0], set.Leaves[1]);
            w.Define(members.Member.Id, w.ReadAt(new(members.Member.Type, stored), place));
            return;
        }

        // An unknown set has every row as a member.
        var isUnknown = w.Op(BinaryKind.Less, set.Leaves[1], w.Int(0));
        var everything = members.Member.Type is RefType row ? w.RowCount(layouts.Tables[row.Table].Rows) : w.Int(0);
        var at = w.Over(w.If(isUnknown, w.Int(0), set.Leaves[0]), w.If(isUnknown, everything, set.Leaves[1]));
        w.Define(members.Member.Id, new(members.Member.Type, [w.If(isUnknown, at, w.ColumnAtOrNothing(stored[0], at))]));
    }

    /// <summary>Makes rows findable by a key. In a repeat that is done once, and then only for rows that were added.</summary>
    Side SideOf(Relation relation, Seq<Expr> keys, HashSet<int> needed)
    {
        foreach (var known in sides)
            if (ReferenceEquals(known.Relation, relation) && known.Keys.Equals(keys))
                return known.Side;
        var isFixed = !Reads(relation, repeating);
        var side = isFixed ? Before(Make) : Make();
        sides.Add((relation, keys, side));
        return side;

        Side Make()
        {
            // The other side of a join never begins with something new.
            var begun = drive;
            drive = null;
            var route = RouteOf(relation, needed);
            if (route.Steps.Any(s => s.Define is null)) route = new(Rows(relation, needed), [], []);
            drive = begun;
            var (words, heads, next) = Chain(route.From, w =>
            {
                foreach (var step in route.Steps) step.Define!(w);
                return [.. keys.SelectMany(k => w.Words(w.Evaluate(k)))];
            }, keys.Sum(k => WordCount(k.Type)));
            return new(route, words, heads, next);
        }
    }

    (IReadOnlyList<int> Words, int Heads, int Next) Chain(Frame rows, Func<KernelWriter, IReadOnlyList<Leaf>> words, int count)
    {
        var columns = Enumerable.Range(0, count).Select(_ => Column()).ToList();
        var (heads, next) = (Column(), Column());
        var (reads, looked) = cpu.Add(w =>
        {
            w.Bind(rows.Variables);
            var values = words(w);
            for (var i = 0; i < values.Count; i++) w.Store(columns[i], values[i]);
        }, columns);
        Command("Chain", kernels++, rows.Rows, reads, looked, columns, heads, next);
        return (columns, heads, next);
    }

    /// <summary>Runs a route as one kernel that makes some columns.</summary>
    int Make(Route route, IReadOnlyList<int> writes, Func<KernelWriter, IEnumerable<Leaf>> values)
    {
        var made = Count();
        var (reads, looked) = cpu.AddStream(w =>
        {
            w.Bind(route.From.Variables);
            foreach (var step in route.Steps) step.Run(w);
            return [.. values(w)];
        }, writes);
        Command("Produce", kernels++, route.From.Rows, reads, looked, made, writes);
        return made;
    }

    Frame Merged(Relation relation, HashSet<int> needed)
    {
        var route = RouteOf(relation, needed);
        var kept = route.Variables.Concat(route.From.Variables.Select(v => new Local(v.Value.Type, v.Key))).Where(v => needed.Contains(v.Id)).Distinct().ToList();
        var columns = kept.Select(v => ColumnsFor(v.Type)).ToList();
        var sets = new string?[kept.Count];
        var rows = Make(route, [.. columns.SelectMany(c => c)], w => [.. kept.SelectMany((v, i) =>
        {
            var value = w.Evaluate(v);
            sets[i] = value.Set;
            return w.Parts(value);
        })]);
        return new(rows, kept.Select((v, i) => (v.Id, Source: new Source(v.Type, columns[i], sets[i]))).ToDictionary(v => v.Id, v => v.Source));
    }

    // Repeats.

    /// <summary>One way to begin for each place where a rule reads a growing fact.</summary>
    IReadOnlyList<Drive> DrivesOf(Rule step, IReadOnlyList<Relation> leaves)
    {
        var nodes = Nodes.All(step).ToList();
        var scans = nodes.OfType<Scan>().Where(s => repeating.ContainsKey(s.Table)).ToList();
        var drives = scans.ConvertAll(s => new Drive(s, () =>
            new(new(repeating[s.Table].New.Rows, new() { [s.Row.Id] = new(s.Row.Type, [repeating[s.Table].New.Place]) }), [], [])));
        foreach (var read in nodes.OfType<FactOf>().Where(f => repeating.ContainsKey(f.Fact)).Distinct())
        {
            var fact = repeating[read.Fact];
            var leaf = LeafOf(read.Row, step.Rows, leaves, scans);
            if (leaf is null) return [new(null, null!)];

            // A set that is only gone through gives nothing new but its new members.
            var going = nodes.OfType<Members>().Where(m => m.Set.Equals(read)).ToList();
            var isGoneThrough = fact.Fact.Combine == Combining.Union && fact.Fact.Limit == 0 && going.Count == 1
                && nodes.Count(n => n.Equals(read)) == 1;
            var columns = layouts.Tables[read.Fact].Columns;
            var from = isGoneThrough
                ? new Frame(fact.New.Rows, [])
                : new Frame(fact.Changed.Rows, []);
            drives.Add(new(
                leaf,
                () => Concerned(leaf, read.Row, step.Rows, from, w => isGoneThrough ? w.ColumnAt(columns[0][0], w.Column(fact.New.Place)) : w.Column(fact.Changed.Row)),
                isGoneThrough ? going[0] : null,
                isGoneThrough ? (w, member) => w.Define(member.Id, w.ReadAt(new(member.Type, columns[fact.Fact.Keys]), w.Column(fact.New.Place))) : null));
        }

        return drives;
    }

    /// <summary>Goes from rows of another table to the rows of a leaf that refer to them.</summary>
    Route Concerned(Relation leaf, Expr reference, Relation rows, Frame from, Func<KernelWriter, Leaf> target)
    {
        if (leaf is Scan scan && repeating.ContainsKey(scan.Table))
        {
            var row = new Dictionary<int, Source> { [scan.Row.Id] = new(scan.Row.Type, []) };
            if (reference is Local own && own.Equals(scan.Row))
                return new(from, [new(w => w.Attach(row, target(w)), null)], [scan.Row]);

            if (!concernedGrowing.TryGetValue((leaf, reference), out var chain))
            {
                var (words, heads, next) = Chain(new(layouts.Tables[scan.Table].Rows, row), w =>
                {
                    DefineFor(w, reference, rows, row.Keys);
                    return [w.Evaluate(reference).Only];
                }, 1);
                concernedGrowing.Add((leaf, reference), chain = (words[0], heads, next));
            }

            return new(from, [new(w =>
            {
                var wanted = target(w);
                var at = w.Along(chain.Heads, chain.Next, [wanted]);
                w.Require(w.Op(BinaryKind.Equal, w.ColumnAt(chain.Word, at), wanted));
                w.Attach(row, at);
            }, null)], [scan.Row]);
        }

        var all = ready[leaf];
        if (!concerned.TryGetValue((leaf, reference), out var lists))
            concerned.Add((leaf, reference), lists = Before(() =>
            {
                var key = Column();
                Apply(all, [key], w =>
                {
                    // A reference that is missing may be anything here. The rule itself will drop its row.
                    DefineFor(w, reference, rows, all.Variables.Keys);
                    w.Store(key, w.Evaluate(reference).Only);
                });
                var (start, members) = (Column(), Column());
                Command("Gather", key, RowNumber, all.Rows, layouts.Tables[((RefType)reference.Type).Table].Rows, start, members);
                return (start, members);
            }));
        return new(from, [new(w =>
        {
            var wanted = target(w);
            var begin = w.ColumnAt(lists.Start, wanted);
            var end = w.ColumnAt(lists.Start, w.Op(BinaryKind.Add, wanted, w.Int(1)));
            w.Attach(all.Variables, w.ColumnAt(lists.Members, w.Over(begin, w.Op(BinaryKind.Subtract, end, begin))));
        }, null)], [.. all.Variables.Select(v => new Local(v.Value.Type, v.Key))]);
    }

    /// <summary>Defines what an expression needs besides the variables that are there.</summary>
    static void DefineFor(KernelWriter w, Expr value, Relation rows, IEnumerable<int> there)
    {
        foreach (var variable in VariablesOf([value]))
        {
            if (there.Contains(variable) || DefinitionOf(variable, rows) is not { } definition) continue;
            DefineFor(w, definition, rows, there);
            w.DefineLater(variable, definition);
        }
    }

    /// <summary>The one leaf, finished or growing, that decides a value which never changes. Null if there is none.</summary>
    Relation? LeafOf(Expr value, Relation rows, IReadOnlyList<Relation> leaves, IReadOnlyList<Scan> scans)
    {
        foreach (var node in Nodes.All(value))
        {
            if (node is FactOf fact && repeating.ContainsKey(fact.Fact)) return null;
            if (node is ColumnOf column && repeating.TryGetValue(column.Table, out var growing)
                && growing.Fact.HasValue && growing.Fact.Combine != Combining.Only && column.Name == growing.Fact.Columns[growing.Fact.Keys].Name) return null;
        }

        Relation? found = null;
        foreach (var variable in VariablesOf([value]))
        {
            var leaf = leaves.FirstOrDefault(l => ready[l].Variables.ContainsKey(variable))
                ?? scans.FirstOrDefault(s => s.Row.Id == variable)
                ?? (DefinitionOf(variable, rows) is { } definition ? LeafOf(definition, rows, leaves, scans) : null);
            if (leaf is null || (found is not null && !ReferenceEquals(found, leaf))) return null;
            found = leaf;
        }

        return found;
    }
}
