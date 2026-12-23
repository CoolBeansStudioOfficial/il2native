using Canopy.Compiler.Checks;
using Canopy.Compiler.Plan;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Reading;

/// <summary>A pipeline and the class that declares it.</summary>
sealed record PipelineSource(INamedTypeSymbol Symbol, Pipeline Plan);

/// <summary>Reads everything a project declares: tables, rules, repeats, stages and pipelines.</summary>
sealed class ProgramReader
{
    readonly Model model;
    readonly Dictionary<IMethodSymbol, Rule?> rules = new(SymbolEqualityComparer.Default);
    readonly Dictionary<INamedTypeSymbol, IReadOnlyList<PlanStep>?> steps = new(SymbolEqualityComparer.Default);
    readonly Dictionary<string, IMethodSymbol> methods = [];

    ProgramReader(Model model) => this.model = model;

    public IReadOnlyList<Diagnostic> Problems => model.Problems;

    /// <summary>The project's own tables that are well formed.</summary>
    public IReadOnlyList<(INamedTypeSymbol Symbol, TableDeclaration Table)> Tables { get; private set; } = [];

    /// <summary>The project's own rules.</summary>
    public IReadOnlyList<(IMethodSymbol Symbol, Rule Rule)> Rules { get; private set; } = [];

    public IReadOnlyList<PipelineSource> Pipelines { get; private set; } = [];

    /// <summary>The plan the project's assembly carries, or null if it declares no stages.</summary>
    public Library? Library { get; private set; }

    public Model Model => model;

    /// <summary>Reads only tables, which is all that generating their properties needs.</summary>
    public static ProgramReader ReadTables(Compilation compilation, CancellationToken cancel)
    {
        var reader = new ProgramReader(new Model(compilation, cancel));
        reader.Tables = [.. reader.model.TablesOf(compilation.Assembly)
            .Select(type => (type, reader.model.Try(() => reader.model.Table(type))!))
            .Where(table => table.Item2 is not null)];
        return reader;
    }

    public static ProgramReader Read(Compilation compilation, CancellationToken cancel)
    {
        var reader = ReadTables(compilation, cancel);
        var types = Model.TypesIn(compilation.Assembly.GlobalNamespace).ToList();
        foreach (var type in types) reader.ReadRules(type);
        reader.Check();
        foreach (var type in types) reader.StepsOf(type);
        reader.Rules = [.. reader.rules.Where(r => r.Value is not null).Select(r => (r.Key, r.Value!))];

        var stages = types.Where(t => t.Attribute("StageAttribute") is not null)
            .Select(t => reader.model.Try(() => reader.ReadStage(t))).ToList();
        var known = stages.OfType<Stage>().ToDictionary(s => s.Name);
        if (known.Count > 0) reader.Library = reader.model.Contents([.. known.Values], [], isLibrary: true);
        reader.Pipelines = [.. types.Where(t => t.Attribute("PipelineAttribute") is not null)
            .Select(t => reader.model.Try(() => reader.ReadPipeline(t, known))!).Where(p => p is not null)];
        return reader;
    }

    /// <summary>The rules of each class that has some, in their order, and what each puts in an order.</summary>
    readonly List<(INamedTypeSymbol Type, IMethodSymbol Method, List<(Number Order, Rejected Fault)> Orders)> read = [];

    /// <summary>What is wrong with rules of repeats.</summary>
    IReadOnlyDictionary<Rule, string> faults = new Dictionary<Rule, string>();

    /// <summary>Reads the rules a class holds itself.</summary>
    void ReadRules(INamedTypeSymbol type)
    {
        foreach (var method in type.GetMembers().OfType<IMethodSymbol>().Where(m => m.Attribute("RuleAttribute") is not null))
        {
            var name = Names.Of(method, isRule: true);
            var reader = new RuleReader(model, method);
            rules[method] = model.Try(() => methods.ContainsKey(name)
                ? throw new Rejected(Canopy.Compiler.Problems.Declaration, method.Place(), $"{type.Name} has two rules named {method.Name}.")
                : reader.ReadRule());
            methods[name] = method;
            read.Add((type, method, reader.Orders));
        }
    }

    /// <summary>Has Canopy's own rules look at all rules together.</summary>
    void Check()
    {
        var known = read.Where(r => rules[r.Method] is not null).ToList();
        if (known.Count == 0) return;
        bool IsRepeat(INamedTypeSymbol type) => type.Attribute("RepeatAttribute") is not null;
        var groups = known.GroupBy(r => IsRepeat(r.Type) ? r.Type : null, SymbolEqualityComparer.Default)
            .Select(g => ((IReadOnlyList<Rule>)[.. g.Select(r => rules[r.Method]!)], g.Key is not null)).ToList();
        var orders = known.SelectMany(r => r.Orders.Select(o => (r.Method, o.Order, o.Fault))).ToList();
        var found = Findings.Of(groups, [.. orders.Select(o => o.Order)], model.RowFunction, model.Table, name => model.Declaration(new(name)));
        var faultOf = new Dictionary<Rule, string>();
        foreach (var (_, method, _) in known)
        {
            var rule = rules[method]!;
            var complete = rule with { Reads = found.Reads.TryGetValue(rule, out var tables) ? tables : Seq<string>.Empty };
            if (found.Faults.TryGetValue(rule, out var fault)) faultOf.Add(complete, fault);
            rules[method] = complete;
        }

        faults = faultOf;
        for (var i = 0; i < orders.Count; i++)
            if (found.CanTie[i]) rules[orders[i].Method] = model.Try<Rule>(() => throw orders[i].Fault);
    }

    /// <summary>The rules a class holds itself, as one repeat or as separate steps. Null if any is wrong.</summary>
    IReadOnlyList<PlanStep>? StepsOf(INamedTypeSymbol type)
    {
        if (steps.TryGetValue(type, out var known)) return known;
        var own = read.Where(r => SymbolEqualityComparer.Default.Equals(r.Type, type)).Select(r => rules[r.Method]).ToList();
        var complete = own.All(r => r is not null);
        List<Rule> found = [.. own.OfType<Rule>()];
        if (!complete) return steps[type] = null;
        if (type.Attribute("RepeatAttribute") is not { } attribute) return steps[type] = [.. found.Select(r => new RunRule(r))];

        var repeat = model.Try(() =>
        {
            var bound = attribute.Named("BoundedBy")?.Value as string;
            if (string.IsNullOrWhiteSpace(bound))
                throw new Rejected(Canopy.Compiler.Problems.Declaration, attribute.Location(), "A repeat names what bounds its rounds, such as \"call depth\".");
            for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
                if (outer.Attribute("RepeatAttribute") is not null)
                    throw new Rejected(
                        Canopy.Compiler.Problems.Declaration, attribute.Location(),
                        $"A repeat inside another would run after it, not in each of its rounds. Put its rules into {outer.Name}, or declare it beside {outer.Name}.");
            var grows = Produces(found);
            return new Repeat(Names.Of(type), bound!, grows.ToSeq(), found.ToSeq());
        });
        if (repeat is null) return steps[type] = null;
        foreach (var rule in found.Where(faults.ContainsKey))
            complete &= model.Try<object>(() => throw new Rejected(Canopy.Compiler.Problems.Withdrawal, methods[rule.Name].Place(), faults[rule])) is not null;
        return steps[type] = complete ? [repeat] : null;
    }

    static IEnumerable<string> Produces(IEnumerable<Rule> rules) =>
        rules.Select(r => r.Output).OfType<Emit>().Select(e => e.Fact).Distinct().OrderBy(f => f, StringComparer.Ordinal);

    Stage ReadStage(INamedTypeSymbol type)
    {
        var attribute = type.Attribute("StageAttribute")!;
        var all = new List<PlanStep>();
        foreach (var holder in attribute.Types("Rules").Concat([type]).SelectMany(WithNested).Distinct(SymbolEqualityComparer.Default))
            all.AddRange(StepsOf((INamedTypeSymbol)holder!) ?? throw new NotCSharp());

        var reads = attribute.Types("Reads").Select(t => model.Table(t).Name).ToList();
        var produces = Produces(all.SelectMany(Model.RulesOf)).ToList();
        foreach (var rule in all.SelectMany(Model.RulesOf))
            if (rule.Reads.FirstOrDefault(r => !reads.Contains(r) && !produces.Contains(r)) is { } missing)
                throw new Rejected(
                    Canopy.Compiler.Problems.NotGiven, methods[rule.Name].Place(),
                    $"This reads {missing}, which the stage {type.Name} is not given. Add it to the stage's Reads if it should be.");
        foreach (var fact in produces)
            if (model.Table(fact) is FactTable { Nesting: > 0 } && all.Where(step => Produces(Model.RulesOf(step)).Contains(fact)).Skip(1).FirstOrDefault() is { } second)
                throw new Rejected(
                    Canopy.Compiler.Problems.Withdrawal, methods[Model.RulesOf(second).First(r => r.Output is Emit e && e.Fact == fact).Name].Place(),
                    $"Rows refer to the rows of {LastName(fact)}, so one repeat makes all of them. Move this rule into it.");
        return new(Names.Of(type), reads.ToSeq(), produces.ToSeq(), Schedule(all).ToSeq());
    }

    static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol type) =>
        type.GetTypeMembers().SelectMany(WithNested).Prepend(type);

    /// <summary>Puts every step after those that produce what it reads.</summary>
    List<PlanStep> Schedule(List<PlanStep> waiting)
    {
        waiting = [.. waiting];
        var order = new List<PlanStep>();
        while (waiting.Count > 0)
        {
            var next = waiting.FirstOrDefault(step => !waiting.Any(other => MustWait(step, other)));
            if (next is null)
            {
                // Any step on the loop will do, but one that only waits for the loop would mislead.
                var step = waiting[0];
                for (var i = 0; i < waiting.Count; i++) step = waiting.First(other => MustWait(step, other));
                var name = Model.RulesOf(step).First().Name;
                throw new Rejected(
                    Canopy.Compiler.Problems.Cycle, methods[name].Place(),
                    $"{methods[name].Name} needs facts that depend on its own. Rules that depend on each other belong in one [Repeat] class.");
            }

            order.Add(next);
            waiting.Remove(next);
        }

        return order;

        static bool MustWait(PlanStep step, PlanStep other) =>
            !(step is Repeat && ReferenceEquals(step, other))
            && Produces(Model.RulesOf(other)).Any(fact => Model.RulesOf(step).Any(rule => rule.Reads.Contains(fact)));
    }

    PipelineSource ReadPipeline(INamedTypeSymbol type, Dictionary<string, Stage> known)
    {
        var attribute = type.Attribute("PipelineAttribute")!;
        Rejected Bad(string message) => new(Canopy.Compiler.Problems.Declaration, attribute.Location(), message);
        if (!type.IsStatic || type.ContainingType is not null || type.IsGenericType)
            throw Bad($"{type.Name} must be a static partial class that is not inside another.");

        var inputs = attribute.Types("Inputs").Select(t => model.Table(t)).ToList();
        if (inputs.OfType<FactTable>().FirstOrDefault() is { } fact)
            throw Bad($"{fact.Name} is a fact, which only rules produce. An input is a [Table].");
        foreach (var input in inputs)
            foreach (var column in input.Columns)
                if (TableOf(column.Type) is { } needed && inputs.All(i => i.Name != needed))
                    throw Bad($"{input.Name}.{column.Name} refers to {needed}, which is not among the inputs.");

        var stages = new List<Stage>();
        foreach (var symbol in attribute.Types("Stages"))
        {
            var name = Names.Of(symbol);
            if (SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, model.Compilation.Assembly))
            {
                if (symbol.Attribute("StageAttribute") is null) throw Bad($"{symbol.Name} is not a stage. Mark it with [Stage].");
                stages.Add(known.TryGetValue(name, out var own) ? own : throw new NotCSharp());
                continue;
            }

            var imported = model.Library(symbol.ContainingAssembly)?.Stages.FirstOrDefault(s => s.Name == name)
                ?? throw Bad($"{symbol.Name} is not a stage of a Canopy library.");
            model.Import(imported, symbol.ContainingAssembly);
            stages.Add(imported);
        }

        if (stages.GroupBy(s => s.Name).FirstOrDefault(g => g.Count() > 1) is { } twice) throw Bad($"The stage {twice.Key} is listed twice.");
        var available = new HashSet<string>(inputs.Select(i => i.Name));
        for (var i = 0; i < stages.Count; i++)
        {
            foreach (var read in stages[i].Reads)
                if (!available.Contains(read) && !stages[i].Produces.Contains(read))
                    throw Bad($"The stage {stages[i].Name} reads {read}, which is neither an input nor produced by an earlier stage.");
            foreach (var read in Model.RulesOf(stages[i]).SelectMany(r => r.Reads))
                if (stages.Skip(i + 1).FirstOrDefault(s => s.Produces.Contains(read)) is { } later)
                    throw Bad($"The stage {stages[i].Name} reads {read}, and the later stage {later.Name} still produces it.");
            available.UnionWith(stages[i].Produces);
        }

        foreach (var produced in stages.SelectMany(s => s.Produces).GroupBy(f => f).Where(g => g.Count() > 1))
            if (model.Table(produced.Key) is FactTable { Nesting: > 0 })
                throw Bad($"Several stages produce {LastName(produced.Key)}. Rows refer to its rows, so one repeat makes all of them.");

        var outputs = attribute.Types("Outputs").Select(t => model.Table(t).Name).ToList();
        if (outputs.FirstOrDefault(o => !stages.Any(s => s.Produces.Contains(o))) is { } absent)
            throw Bad($"No stage produces the output {absent}.");
        var names = outputs.Concat(stages.SelectMany(Model.RulesOf).Where(r => r.Output is WriteBytes).Select(r => r.Name));
        if (Repeated(names) is { } output) throw Bad($"Two outputs are named {output}.");
        if (Repeated(inputs.Select(i => i.Name)) is { } inputName) throw Bad($"Two inputs are named {inputName}.");

        var plan = new Pipeline(
            Names.Of(type), inputs.Select(i => i.Name).ToSeq(), outputs.ToSeq(),
            model.Contents(stages, inputs.Select(i => i.Name).Concat(outputs)), Seq<Tiling>.Empty);
        return new(type, plan);

        static string? Repeated(IEnumerable<string> names) =>
            names.GroupBy(LastName).FirstOrDefault(g => g.Count() > 1)?.Key;
    }

    /// <summary>A name without its namespace and containing types.</summary>
    public static string LastName(string name) => name.Substring(name.LastIndexOf('.') + 1);

    static string? TableOf(PlanType type) => type switch
    {
        RefType row => row.Table,
        RangeType range => range.Table,
        OptionalType optional => TableOf(optional.Of),
        _ => null,
    };
}
