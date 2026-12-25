using System.Globalization;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Gives each step over a finite state the fewest states. Rules say what of an expression is asked of a state (<see cref="StateAsking"/>),
/// <see cref="StateWorking"/> computes each of these for every state and every answer of a row, and rules say which states can be one
/// (<see cref="StateUniting"/>). This part fills their tables and writes a plan with the fewer states. A state that no longer stands for one
/// value has a type of its own, whose values are the states that are left, and whatever else is computed with it gets the first value that
/// each of them stands for. So facts and outputs keep the values that they had.
/// </summary>
sealed class StateMinimizing
{
    /// <summary>
    /// The most ways in which all that an expression asks is tried. With more, its states stay as they are. Measured on the examples and the
    /// random programs of the tests: the largest number that a question had was 12, finding the states of one program took 84 ms at most and all
    /// of them 378 ms, and no file that they make differs with 65,536.
    /// </summary>
    const int MostCases = 4096;

    /// <summary>
    /// The most answers that a step is written out for, state by state. It then costs a row no more comparisons than that, where turning a
    /// state back into its value and the result into a state costs as many as there are states and values.
    /// </summary>
    const int MostWritten = 64;

    static readonly PrimitiveType Bool = new(Primitive.Bool);

    /// <summary>A step over states: a state that rows carry, or a tree.</summary>
    sealed class Machine(PlanType type)
    {
        public PlanType Type { get; } = type;

        /// <summary>All that is computed with its states: what it begins with, its steps and everything else.</summary>
        public List<Computation> Computations { get; } = [];

        /// <summary>The scopes that have a variable of it.</summary>
        public List<object> In { get; } = [];

        /// <summary>The values that a state can have, as the numbers of their leaves.</summary>
        public IReadOnlyList<IReadOnlyList<long?>> Values = [];

        /// <summary>For each value the number of the state that is left of it, if there are fewer.</summary>
        public int[]? Class;

        /// <summary>For each state that is left the first value that it stands for.</summary>
        public int[] First = [];

        public NamedType Left = null!;

        /// <summary>What a part that asks a state and nothing else comes to, for each value of the state, as the numbers of its leaves.</summary>
        public Dictionary<Expr, long[]?[]> Known { get; } = [];

        /// <summary>What a step comes to for each answer to what it asks, as the number of a value of the state.</summary>
        public Dictionary<Expr, (IReadOnlyList<Question> Asked, Dictionary<string, int> Results)> Steps { get; } = [];
    }

    readonly Pipeline plan;
    readonly Layouts layouts;
    readonly List<Machine> machines = [];

    /// <summary>The columns of facts that only pass states on, once their readers have been read.</summary>
    readonly HashSet<(Machine, string, int)> passed = [];

    /// <summary>
    /// For each scope the machine that each variable of a state belongs to. A step is one, and so is what rows climb in it, whose variables
    /// have numbers of their own.
    /// </summary>
    readonly Dictionary<object, Dictionary<int, Machine>> held = new(ReferenceEqualityComparer.Instance);

    /// <summary>What is in a scope: not what rows climb in it.</summary>
    static IEnumerable<object> Within(object scope)
    {
        var waiting = new Stack<object>([scope]);
        while (waiting.TryPop(out var node))
        {
            yield return node;
            if (node is Climbed) continue;
            foreach (var part in Nodes.Children(node)) waiting.Push(part);
        }
    }

    /// <summary>A step, and what rows climb in it.</summary>
    static IEnumerable<object> Scopes(PlanStep step) => Within(step).OfType<Climbed>().Select(c => (object)c.From).Prepend(step);

    StateMinimizing(Pipeline plan) => (this.plan, layouts) = (plan, new Layouts(plan.Contents));

    public static Pipeline Apply(Pipeline plan)
    {
        var all = new StateMinimizing(plan);
        all.Find();
        if (all.machines.Count == 0) return plan;
        all.Unite();
        return all.machines.Any(m => m.Class is not null) ? all.Written() : plan;
    }

    IEnumerable<PlanStep> StepsOfPlan => plan.Contents.Stages.SelectMany(s => s.Steps);

    // What the steps over states are.

    void Find()
    {
        var trees = new Dictionary<Relation, Machine>();
        foreach (var step in StepsOfPlan.SelectMany(Scopes))
            foreach (var node in Within(step))
                switch (node)
                {
                    case CarriedState carried when IsFew(carried.Before.Type):
                        var along = Add(carried.Before.Type);
                        Hold(step, along, carried.Before.Id);
                        Hold(step, along, carried.After.Id);
                        along.Computations.Add(new(along, carried.Start, 0, Held(step, along)));
                        along.Computations.Add(new(along, carried.Next, 1, Held(step, along)));
                        break;
                    case SolveSequence sequence when IsFew(sequence.Step.State.Type):
                        Tree(step, sequence, sequence.Start, sequence.Step, [sequence.Before, sequence.After]);
                        break;
                    case SolveDown down when IsFew(down.Step.State.Type):
                        Tree(step, down, down.Start, down.Step, [down.Before, down.After]);
                        break;
                    case SolveUp up when IsFew(up.Step.State.Type):
                        var (joined, isNew) = Tree(step, up, up.Start, up.Step, [up.Before, up.After, up.SoFar, up.Child]);
                        if (isNew) joined.Computations.Add(new(joined, up.Combined, 2, [up.SoFar.Id, up.Child.Id]) { One = up.SoFar.Id, Other = up.Child.Id });
                        break;
                }

        // What rows have of a tree that was solved before them.
        foreach (var step in StepsOfPlan)
            foreach (var climbed in Within(step).OfType<Climbed>())
                foreach (var tree in Nodes.All(climbed.From).OfType<Relation>())
                    if (trees.TryGetValue(tree, out var machine))
                        foreach (var value in climbed.Values.Where(v => v.Type.Equals(machine.Type)))
                            Hold(step, machine, value.Id);

        foreach (var machine in machines)
            foreach (var step in machine.In.ToList())
                Read(machine, step, Held(step, machine));

        Machine Add(PlanType type)
        {
            var machine = new Machine(type) { Values = new Divider.States(layouts, type).Known() };
            machines.Add(machine);
            return machine;
        }

        // A tree that is in several steps is the same one in all of them.
        (Machine, bool) Tree(object step, Relation tree, Expr start, Transition transition, IReadOnlyList<Local> variables)
        {
            var isNew = !trees.TryGetValue(tree, out var machine);
            if (isNew) trees.Add(tree, machine = Add(transition.State.Type));
            foreach (var variable in variables.Append(transition.State)) Hold(step, machine!, variable.Id);
            if (isNew)
            {
                machine!.Computations.Add(new(machine, start, 0, Held(step, machine)));
                machine.Computations.Add(new(machine, transition.Result, 1, Held(step, machine)));
            }

            return (machine!, isNew);
        }
    }

    bool IsFew(PlanType type) => type is PrimitiveType { Kind: Primitive.Bool } or NamedType
        && Leaves(type).All(l => l is PrimitiveType { Kind: Primitive.Bool } || l is NamedType named && layouts.Structure(named) is null)
        && new Divider.States(layouts, type).Count is > 1 and <= Reading.Reasons.StateLimit;

    IEnumerable<PlanType> Leaves(PlanType type) => layouts.Structure(type) is { } structure ? structure.Fields.SelectMany(f => Leaves(f.Type)) : [type];

    void Hold(object step, Machine machine, int id)
    {
        if (!held.TryGetValue(step, out var variables)) held[step] = variables = [];
        variables[id] = machine;
        if (!machine.In.Contains(step, ReferenceEqualityComparer.Instance)) machine.In.Add(step);
    }

    HashSet<int> Held(object step, Machine machine) => held[step].Where(v => v.Value == machine).Select(v => v.Key).ToHashSet();

    /// <summary>
    /// Adds what a step computes with a state. A fact that only passes a state on is read by whoever reads the fact, and as that is the first
    /// value of those that are one, the reader needs no change.
    /// </summary>
    void Read(Machine machine, object step, HashSet<int> variables)
    {
        // A name that stands for something with a state is put where it is used.
        var names = new Dictionary<int, Expr>();
        foreach (var node in Within(step))
            switch (node)
            {
                case Named named when Uses(named.Value): names[named.Variable.Id] = Nodes.Replace(named.Value, names); break;
                case Let let when Uses(let.Value): names[let.Variable.Id] = Nodes.Replace(let.Value, names); break;
            }

        bool Uses(Expr expr) => Nodes.All(expr).OfType<Local>().Any(l => variables.Contains(l.Id) || names.ContainsKey(l.Id));

        var roots = new List<Expr>();
        Collect(step);
        void Collect(object node)
        {
            // What the steps themselves compute is no reader.
            switch (node)
            {
                case CarriedState carried when variables.Contains(carried.Before.Id): return;
                case Transition transition when variables.Contains(transition.State.Id): return;
                case SolveSequence sequence when variables.Contains(sequence.Before.Id):
                    Collect(sequence.Input);
                    if (sequence.Range is { } range) roots.Add(Nodes.Replace(range, names));
                    return;
                case SolveDown down when variables.Contains(down.Before.Id):
                    roots.Add(down.Parent);
                    return;
                case SolveUp up when variables.Contains(up.Before.Id):
                    roots.Add(up.Parent);
                    return;
                case Emit emit:
                    for (var i = 0; i < emit.Columns.Count; i++)
                    {
                        var column = Nodes.Replace(emit.Columns[i], names);
                        if (column is Local local && variables.Contains(local.Id) && ToPass(emit.Fact, i) is { } fact && PassOn(fact, i, machine)) continue;
                        roots.Add(column);
                    }

                    return;
                // What is climbed is a scope of its own.
                case Climbed: return;
                case Named named when Uses(named.Value): return;
                case Let let when Uses(let.Value):
                    Collect(let.Input);
                    return;
            }

            foreach (var part in Nodes.Read(node))
                if (part is Expr expr) roots.Add(Nodes.Replace(expr, names));
                else Collect(part);
        }

        machine.Computations.AddRange(roots.Where(e => Nodes.All(e).OfType<Local>().Any(l => variables.Contains(l.Id))).Select(e => new Computation(machine, e, 3, variables)));
    }

    /// <summary>Reads what the readers of a column of a fact do with it, if they all only compute with its value.</summary>
    // The fact with a column that rules say may be passed on.
    FactTable? ToPass(string name, int column) =>
        plan.Contents.Tables.FirstOrDefault(t => t.Name == name) is FactTable fact && (mayPass ??= Passable()).Contains((name, fact.Columns[column].Name)) ? fact : null;

    HashSet<(string Fact, string Column)>? mayPass;

    HashSet<(string, string)> Passable()
    {
        var tables = plan.Contents.Tables.ToDictionary(t => t.Name);
        var types = plan.Contents.Types.ToDictionary(t => t.Name);
        var functions = plan.Contents.Functions.Concat<RowFunction>(plan.Contents.Descriptions).ToDictionary(f => f.Name);
        var input = new ColumnPassing.Input();
        var names = new FlatTables(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        foreach (var table in tables.Keys) names.LearnTable(table);
        _ = new Flat(
            names, (input.Node, input.Inside, input.Together, input.Owner),
            [.. StepsOfPlan.Where(s => s is not Solved).Select(s => ((IReadOnlyList<Rule>)[.. Reading.Model.RulesOf(s)], s is Repeat))], [.. StepsOfPlan.OfType<Solved>()], name => functions[name], out _);
        input.GivenOut.AddRange([.. plan.Outputs.Select(o => new GivenOut(names.TableOf(o)))]);
        var result = OwnRules.Finish(options => ColumnPassing.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        return [.. output.MayPass.Select(p => (names.Tables[p.Fact.Index].Name, names.Names[p.Column.Index]))];
    }

    bool PassOn(FactTable fact, int column, Machine machine)
    {
        if (!passed.Add((machine, fact.Name, column))) return true;
        var name = fact.Columns[column].Name;
        var readers = StepsOfPlan.Where(s => Nodes.All(s).Any(n => n is Scan scan && scan.Table == fact.Name || n is ColumnOf of && of.Table == fact.Name)).ToList();
        foreach (var reader in readers)
        {
            if (!Nodes.All(reader).Any(n => n is ColumnOf of && of.Table == fact.Name && of.Name == name)) continue;

            // The column is a variable of a state, in the step as it would be with it.
            var next = Nodes.All(reader).OfType<Local>().Select(l => l.Id).Append(0).Max() + 1;
            var made = Nodes.Rewrite(reader, n => n is ColumnOf of && of.Table == fact.Name && of.Name == name ? new Local(of.Type, next) : n);
            Read(machine, made, [next]);
        }

        return true;
    }

    // Which states are one.

    /// <summary>One expression that is computed with states.</summary>
    /// <param name="Role">0 for a start, 1 for a step, 2 for one that takes two states together, 3 for anything else.</param>
    /// <param name="Variables">The numbers of the variables in it that hold a state of the machine.</param>
    sealed record Computation(Machine Machine, Expr Expr, int Role, HashSet<int> Variables)
    {
        public int One { get; init; }

        public int Other { get; init; }

        public Computation(Machine machine, Expr expr, int role, IEnumerable<int> variables) : this(machine, expr, role, variables.ToHashSet()) { }
    }

    /// <param name="Part">What is asked, as it is in the expression.</param>
    sealed record Question(Ref<Node> Node, Expr Part, PlanType Type, IReadOnlyList<IReadOnlyList<long?>> Values, int State, int Id);

    void Unite()
    {
        var all = machines.SelectMany(m => m.Computations).ToList();
        var types = plan.Contents.Types.ToDictionary(t => t.Name);
        var tables = plan.Contents.Tables.ToDictionary(t => t.Name);
        var functions = plan.Contents.Functions.Concat<RowFunction>(plan.Contents.Descriptions).ToDictionary(f => f.Name);

        // What is computed and asked.
        var asking = new StateAsking.Input();
        var names = new FlatTables(asking.Bytes, asking.Name, asking.Typed, asking.Field, asking.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        var flat = new Flat(names, (asking.Node, asking.Inside, asking.Together, asking.Owner), [], [.. all.Select(c => c.Expr)], name => functions[name], out var owners);
        var first = owners.Count - all.Count;
        var ownerOf = new Dictionary<int, int>();
        foreach (var (i, computation) in all.Index())
        {
            asking.Asker.Add(new(owners[first + i], computation.Role < 3));
            var nodes = asking.Owner[owners[first + i]].Nodes;
            for (var n = 0; n < nodes.Count; n++)
            {
                ownerOf[nodes[n].Index] = i;
                if (flat.Parts[nodes[n].Index] is Local local && computation.Variables.Contains(local.Id)) asking.HeldState.Add(new(nodes[n]));
            }
        }

        var asked = OwnRules.Finish(options => StateAsking.Run(asking, Device.SingleCore, options));
        var said = asked.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {asked.Status} {asked.Problem}");
        var questions = said.AskedOf.ToLookup(a => a.Root.Index, a => a.Node);

        // Every case of each.
        var working = new StateWorking.Input();
        var again = new FlatTables(working.Bytes, working.Name, working.Typed, working.Field, working.Declared, name => tables[name], name => types.GetValueOrDefault(name));
        var second = new Flat(again, (working.Node, working.Inside, working.Together, working.Owner), [], [.. all.Select(c => c.Expr)], name => functions[name], out var places);
        Division.StatesTogether.Constants(working, second, places);
        var cases = new List<(Computation Of, int Tree, int Case, Ref<Node> Root, IReadOnlyList<Question> Asked, int[] Answers)>();
        var failed = new HashSet<Machine>();
        foreach (var computed in said.ComputedRoot)
        {
            var root = computed.Node;
            var i = ownerOf[root.Index];
            var computation = all[i];
            var machine = computation.Machine;
            if (failed.Contains(machine) || flat.Parts[root.Index] is not Expr expr) continue;
            var list = new List<Question>();
            long count = 1;
            foreach (var node in questions[root.Index].OrderBy(n => n.Index))
            {
                var part = (Expr)flat.Parts[node.Index];
                var isState = part is Local local && computation.Variables.Contains(local.Id);
                var values = isState ? machine.Values : new Divider.States(layouts, part.Type).Known();
                count *= values.Count;
                if (count > MostCases || values.Any(v => v.Any(leaf => leaf is null))) break;
                list.Add(new(node, part, part.Type, values, isState ? 1 : 0, part is Local l ? l.Id : -1));
            }

            if (count > MostCases || list.Count != questions[root.Index].Count())
            {
                failed.Add(machine);
                continue;
            }

            var leaves = layouts.Leaves(expr.Type).Count;
            var place = places[places.Count - all.Count + i];
            // Both times the nodes are the same, at the same places.
            var nodes = working.Owner[place].Nodes;
            Ref<Node> Again(Ref<Node> node) => nodes[node.Index - nodes[0].Index];
            var at = Again(root);
            var tree = working.WorkedTree.Add(new(place, place, at, -1, -1, leaves, Tree.Few + 1));
            for (var number = 0; number < count; number++)
            {
                var answers = new int[list.Count];
                for (var (q, left) = (0, number); q < list.Count; q++)
                {
                    (left, answers[q]) = (left / list[q].Values.Count, left % list[q].Values.Count);
                    var value = list[q].Values[answers[q]];
                    var node = Again(list[q].Node);
                    for (var leaf = 0; leaf < value.Count; leaf++) working.GivenValue.Add(new(tree, number, node, leaf, value[leaf]!.Value));
                }

                working.AskedCase.Add(new(tree, number));
                cases.Add((computation, tree.Index, number, root, list, answers));
            }
        }

        var worked = OwnRules.Finish(options => StateWorking.Run(working, Device.SingleCore, options));
        var output = worked.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {worked.Status} {worked.Problem}");
        var gave = output.Gave.ToLookup(g => (output.WorkedCase[g.Case.Index].Tree.Index, output.WorkedCase[g.Case.Index].One), g => (g.Leaf, g.Is));

        // The states of all machines, what moves between them, and what tells them apart.
        var uniting = new StateUniting.Input();
        var offset = new Dictionary<Machine, int>();
        var (total, letters, values_) = (0, new Dictionary<string, int>(), new Dictionary<string, int>());
        var ready = new List<(Machine, int Start)>();
        var answered = new List<(Computation Of, Ref<Node> Root, IReadOnlyList<Question> Asked, int[] Answers, string Value, int Result)>();
        foreach (var one in cases)
        {
            var machine = one.Of.Machine;
            var leaves = gave[(one.Tree, one.Case)].OrderBy(g => g.Leaf).Select(g => g.Is).ToList();
            var type = ((Expr)flat.Parts[one.Root.Index]).Type;
            var result = one.Of.Role == 3 ? 0 : Enumerable.Range(0, machine.Values.Count).FirstOrDefault(v => machine.Values[v].Select(l => l!.Value).SequenceEqual(leaves), -1);
            if (leaves.Count != layouts.Leaves(type).Count || result < 0) failed.Add(machine);
            else answered.Add((one.Of, one.Root, one.Asked, one.Answers, string.Join(' ', leaves), result));
        }

        var whole = machines.Where(m => !failed.Contains(m) && m.Values.All(v => v.All(l => l is not null))).ToList();
        var rows = new List<Ref<OneState>>();
        foreach (var machine in whole)
        {
            offset[machine] = rows.Count;
            var places_ = uniting.OneState.Reserve(machine.Values.Count);
            for (var v = 0; v < machine.Values.Count; v++)
            {
                rows.Add(places_[v]);
                uniting.OneState[places_[v]] = new(v);
            }

            for (var a = 0; a < machine.Values.Count; a++)
                for (var b = 0; b < machine.Values.Count; b++)
                    uniting.StatePair.Add(new(places_[a], places_[b]));
        }

        int LetterOf(string key) => letters.TryGetValue(key, out var letter) ? letter : letters[key] = letters.Count;

        foreach (var one in answered)
        {
            var machine = one.Of.Machine;
            if (!offset.TryGetValue(machine, out var start)) continue;
            var held_ = Enumerable.Range(0, one.Asked.Count).Where(q => one.Asked[q].State == 1).ToList();
            var other = string.Join(' ', Enumerable.Range(0, one.Asked.Count).Where(q => one.Asked[q].State == 0).Select(q => one.Answers[q]));
            var key = $"{one.Root.Index} {other}";
            if (one.Of.Role is 1 or 2)
            {
                if (!machine.Steps.TryGetValue(one.Of.Expr, out var step)) machine.Steps[one.Of.Expr] = step = (one.Asked, []);
                step.Results[string.Join(' ', one.Answers)] = one.Result;
            }
            switch (one.Of.Role)
            {
                case 0: uniting.BeginsAs.Add(new(rows[start + one.Result])); break;
                case 1 when held_.Count == 0:
                    for (var v = 0; v < machine.Values.Count; v++) uniting.StateMove.Add(new(rows[start + v], LetterOf(key), rows[start + one.Result]));
                    break;
                case 1:
                    uniting.StateMove.Add(new(rows[start + one.Answers[held_[0]]], LetterOf(key), rows[start + one.Result]));
                    break;
                case 2:
                    var join = one.Of;
                    int StateOf(int id) => held_.Where(q => one.Asked[q].Id == id).Select(q => one.Answers[q]).FirstOrDefault(-1);
                    var (x, y) = (StateOf(join.One), StateOf(join.Other));
                    for (var v = 0; v < machine.Values.Count; v++)
                        for (var w = 0; w < machine.Values.Count; w++)
                            if ((x < 0 || x == v) && (y < 0 || y == w))
                                uniting.TakenTogether.Add(new(rows[start + v], rows[start + w], LetterOf(key), rows[start + one.Result]));
                    break;
                default:
                    if (one.Asked.Count == 1 && held_.Count == 1)
                    {
                        var part = (Expr)flat.Parts[one.Root.Index];
                        if (!machine.Known.TryGetValue(part, out var comes)) machine.Known[part] = comes = new long[]?[machine.Values.Count];
                        comes[one.Answers[0]] = [.. one.Value.Split(' ').Select(l => long.Parse(l, CultureInfo.InvariantCulture))];
                    }

                    if (!values_.TryGetValue(one.Value, out var value)) values_[one.Value] = value = values_.Count;
                    foreach (var q in held_)
                    {
                        var beside = string.Join(' ', held_.Where(o => o != q).Select(o => one.Answers[o]));
                        uniting.ShownBy.Add(new(rows[start + one.Answers[q]], LetterOf($"{key} {q} {beside}"), value));
                    }

                    break;
            }
        }

        var united = OwnRules.Finish(options => StateUniting.Run(uniting, Device.SingleCore, options));
        var same = (united.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {united.Status} {united.Problem}")).SameState
            .ToDictionary(s => s.At.Index, s => s.Number);
        foreach (var (k, machine) in whole.Index())
        {
            var start = offset[machine];
            var reached = Enumerable.Range(0, machine.Values.Count).Where(v => same.ContainsKey(rows[start + v].Index)).ToList();
            var firsts = reached.Select(v => same[rows[start + v].Index]).Distinct().Order().ToList();
            if (firsts.Count == 0 || firsts.Count == machine.Values.Count) continue;
            machine.First = [.. firsts];
            machine.Class = [.. Enumerable.Range(0, machine.Values.Count).Select(v => same.TryGetValue(rows[start + v].Index, out var one) ? firsts.IndexOf(one) : firsts.Count - 1)];
            machine.Left = new($"(states {k})");
        }
    }

    // The plan with the states that are left.

    Pipeline Written()
    {
        var declared = machines.Where(m => m.Class is not null).Select(m => (TypeDeclaration)new EnumDeclaration(
            m.Left.Name, Primitive.U8, Enumerable.Range(0, m.First.Length).Select(i => new EnumValue($"S{i}", i.ToString(CultureInfo.InvariantCulture))).ToSeq()));
        return plan with
        {
            Contents = plan.Contents with
            {
                Types = plan.Contents.Types.Concat(declared).ToSeq(),
                Stages = plan.Contents.Stages.Select(stage => stage with { Steps = stage.Steps.Select(s => Written(s)).ToSeq() }).ToSeq(),
            },
        };
    }

    T Written<T>(T scope) where T : class
    {
        var variables = held.TryGetValue(scope, out var all) ? all.Where(v => v.Value.Class is not null).ToDictionary(v => v.Key, v => v.Value) : [];
        return variables.Count == 0 && !Within(scope).OfType<Climbed>().Any() ? scope : Nodes.Exchange(scope, Instead, Defined);

        Local Defined(Local local) => variables.TryGetValue(local.Id, out var machine) ? new Local(machine.Left, local.Id) : local;

        TPart Again<TPart>(TPart node) where TPart : notnull => Nodes.Exchange(node, Instead, Defined);

        object? Instead(object node) => node switch
        {
            Climbed climbed => new Climbed(Written(climbed.From), climbed.Values.Select(Defined).ToSeq()),
            Expr part when Told(part) is { } told => told,
            Local local when variables.TryGetValue(local.Id, out var machine) => ValueOf(machine, Defined(local)),
            Binary { Kind: BinaryKind.Equal or BinaryKind.NotEqual, Left: Local local, Right: Const constant } binary when variables.TryGetValue(local.Id, out var machine) =>
                Compared(binary, machine, Defined(local), constant),
            CarriedState state when variables.TryGetValue(state.Before.Id, out var machine) => new CarriedState(
                Defined(state.Before), Defined(state.After), StateFor(machine, state.Start), StateFor(machine, state.Next), machine.First.Length, state.Restarts),
            Transition transition when variables.TryGetValue(transition.State.Id, out var machine) =>
                new Transition(transition.Row, Defined(transition.State), StateFor(machine, transition.Result), machine.First.Length),
            SolveSequence tree when variables.TryGetValue(tree.Before.Id, out var machine) => new SolveSequence(
                Again(tree.Input), tree.Range is { } range ? Again(range) : null, StateFor(machine, tree.Start), Again(tree.Step), tree.Row, Defined(tree.Before), Defined(tree.After)),
            SolveDown tree when variables.TryGetValue(tree.Before.Id, out var machine) => new SolveDown(
                tree.Table, tree.ParentRow, Again(tree.Parent), StateFor(machine, tree.Start), Again(tree.Step), tree.Row, Defined(tree.Before), Defined(tree.After)),
            SolveUp tree when variables.TryGetValue(tree.Before.Id, out var machine) => new SolveUp(
                tree.Table, tree.ParentRow, Again(tree.Parent), StateFor(machine, tree.Start), Defined(tree.SoFar), Defined(tree.Child), StateFor(machine, tree.Combined), Again(tree.Step),
                tree.Row, Defined(tree.Before), Defined(tree.After)),
            _ => null,
        };

        // A part that asks only a state is told from the state that is left, with as few comparisons as there are answers but one.
        Expr? Told(Expr part)
        {
            if (part is Local) return null;
            foreach (var machine in variables.Values.Distinct())
            {
                if (!machine.Known.TryGetValue(part, out var comes) || Nodes.All(part).OfType<Local>().Distinct().ToList() is not [var state]
                    || !variables.TryGetValue(state.Id, out var of) || of != machine) continue;
                var answers = machine.First.Select(v => Value(part.Type, comes[v]!.Select(l => (long?)l).ToList())).ToList();
                var rest = answers.GroupBy(a => a).MaxBy(g => g.Count())!.Key;
                var result = rest;
                for (var i = answers.Count - 1; i >= 0; i--)
                    if (!answers[i].Equals(rest))
                        result = new Choose(part.Type, new Binary(Bool, BinaryKind.Equal, Defined(state), Number(machine, i)), answers[i], result);
                return result;
            }

            return null;
        }

        // The state that a value is one of. A choice chooses between states, and what is the state that is there already stays.
        Expr StateFor(Machine machine, Expr value)
        {
            if (!IsChoices(value) && machine.Steps.TryGetValue(value, out var step) && Answered(step.Asked) <= MostWritten) return Tabled(0, []);
            switch (value)
            {
                case Local local when variables.TryGetValue(local.Id, out var known) && known == machine: return Defined(local);
                case Const or Make when ConstantOf(value) is { } constant: return Number(machine, machine.Class![constant]);
                case Choose choice:
                    var (yes, no) = (StateFor(machine, choice.IfTrue), StateFor(machine, choice.IfFalse));
                    return yes.Equals(no) ? yes : new Choose(machine.Left, Again(choice.Condition), yes, no);
            }

            bool IsChoices(Expr expr) => expr switch
            {
                Local local => variables.TryGetValue(local.Id, out var known) && known == machine,
                Const or Make => true,
                Choose choice => IsChoices(choice.IfTrue) && IsChoices(choice.IfFalse),
                _ => false,
            };

            int Answered(IReadOnlyList<Question> asked) =>
                asked.Aggregate(1, (count, question) => Math.Min(MostWritten + 1, count * (question.State == 1 ? machine.First.Length : question.Values.Count)));

            // The step, written out by the answers to what it asks of the row first, and then by the state.
            Expr Tabled(int asked, int[] answers)
            {
                var (questions, results) = step;
                if (asked == questions.Count)
                    return Number(machine, machine.Class![results[string.Join(' ', Enumerable.Range(0, questions.Count).Select(q => answers[Array.IndexOf(Order(), q)]))]]);
                var order = Order();
                var question = questions[order[asked]];
                var isState = question.State == 1;
                var options = isState ? machine.First : [.. Enumerable.Range(0, question.Values.Count)];
                var comes = options.Select(option => Tabled(asked + 1, [.. answers, option])).ToList();
                var of = isState ? Defined((Local)question.Part) : Again(question.Part);

                // Most often a state stays what it was, or most answers lead to the same.
                var same = comes.GroupBy(c => c).MaxBy(g => g.Count())!;
                var stays = isState ? Enumerable.Range(0, comes.Count).Count(k => comes[k].Equals(Number(machine, k))) : 0;
                var result = stays > same.Count() ? of : same.Key;
                foreach (var group in Enumerable.Range(0, comes.Count).Where(k => !comes[k].Equals(stays > same.Count() ? Number(machine, k) : same.Key)).GroupBy(k => comes[k]))
                    result = new Choose(machine.Left, group.Select(Is).Aggregate((a, b) => new Binary(Bool, BinaryKind.Or, a, b)), group.Key, result);
                return result;

                Expr Is(int k) =>
                    isState ? new Binary(Bool, BinaryKind.Equal, of, Number(machine, k))
                    : question.Type is PrimitiveType ? question.Values[k][0] == 1 ? of : new Unary(Bool, UnaryKind.Not, of)
                    : new Binary(Bool, BinaryKind.Equal, of, Value(question.Type, question.Values[k]));

                int[] Order() => [.. Enumerable.Range(0, questions.Count).OrderBy(q => questions[q].State)];
            }

            var given = Again(value);
            Expr result = Number(machine, machine.Class![^1]);
            for (var v = machine.Values.Count - 2; v >= 0; v--)
                if (machine.Class[v] != machine.Class[^1])
                    result = new Choose(machine.Left, new Binary(Bool, BinaryKind.Equal, given, Value(machine.Type, machine.Values[v])), Number(machine, machine.Class[v]), result);
            return result;

            int? ConstantOf(Expr constant)
            {
                var leaves = LeavesOf(constant).ToList();
                if (leaves.Any(l => l is null)) return null;
                var found = Enumerable.Range(0, machine.Values.Count).FirstOrDefault(v => machine.Values[v].SequenceEqual(leaves), -1);
                return found < 0 ? null : found;
            }
        }
    }

    static IEnumerable<long?> LeavesOf(Expr constant) => constant switch
    {
        Make make => make.Fields.SelectMany(LeavesOf),
        Const { Value: "true" } => [1],
        Const { Value: "false" } => [0],
        Const known when long.TryParse(known.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => [number],
        _ => [null],
    };

    static Const Number(Machine machine, int state) => new(machine.Left, state.ToString(CultureInfo.InvariantCulture));

    /// <summary>A value of the type that a state had, from the numbers of its leaves.</summary>
    Expr Value(PlanType type, IReadOnlyList<long?> leaves)
    {
        var at = 0;
        return Make(type);

        Expr Make(PlanType of) => layouts.Structure(of) is { } structure
            ? new Make(of, structure.Fields.Select(f => Make(f.Type)).ToSeq())
            : leaves[at++]!.Value is var number && of is PrimitiveType ? new Const(of, number == 0 ? "false" : "true") : new Const(of, number.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>The first value that a state stands for.</summary>
    Expr ValueOf(Machine machine, Local state)
    {
        var result = Value(machine.Type, machine.Values[machine.First[^1]]);
        for (var i = machine.First.Length - 2; i >= 0; i--)
            result = new Choose(machine.Type, new Binary(Bool, BinaryKind.Equal, state, Number(machine, i)), Value(machine.Type, machine.Values[machine.First[i]]), result);
        return result;
    }

    /// <summary>Whether a state stands for a value that is compared with: which states do.</summary>
    Expr? Compared(Binary comparison, Machine machine, Local state, Const constant)
    {
        var leaves = LeavesOf(constant).ToList();
        var matching = Enumerable.Range(0, machine.First.Length).Where(i => machine.Values[machine.First[i]].SequenceEqual(leaves)).ToList();
        if (matching.Count != 1) return null;
        return new Binary(Bool, comparison.Kind, state, Number(machine, matching[0]));
    }
}
