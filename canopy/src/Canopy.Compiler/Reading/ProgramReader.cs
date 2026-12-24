using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Reading;

/// <summary>A pipeline and the class that declares it.</summary>
sealed record PipelineSource(INamedTypeSymbol Symbol, Pipeline Plan);

/// <summary>Reads everything a project declares: tables, rules, repeats, stages and pipelines.</summary>
sealed class ProgramReader
{
    readonly Model model;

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
        if (types.Any(t => t.Attribute("StageAttribute") is not null || t.Attribute("PipelineAttribute") is not null || t.Attribute("RepeatAttribute") is not null || RulesIn(t).Any())) new ProgramTables(reader.model, types).Read(reader);
        return reader;
    }

    static IEnumerable<IMethodSymbol> RulesIn(INamedTypeSymbol type) => type.GetMembers().OfType<IMethodSymbol>().Where(m => m.Attribute("RuleAttribute") is not null);

    /// <summary>
    /// Puts the classes with rules, the stages and the pipelines of a project into the tables that Canopy's own rules read, and makes plans from what
    /// they find. What is wrong with one, and in which order its steps go, is for the rules to say.
    /// </summary>
    sealed class ProgramTables
    {
        readonly Model model;
        readonly ProgramCheck.Input input = new();
        readonly FlatTables names;
        readonly List<INamedTypeSymbol> holders;
        readonly List<(IMethodSymbol Method, int Holder, Rule? Rule)> held = [];
        readonly List<(int Rule, Number Order, Location Place)> orders = [];
        readonly List<StageSource> stages = [];
        readonly List<PipelineParts> pipelines = [];

        /// <param name="Plan">The stage, if it is one of a library.</param>
        /// <param name="Reads">The tables that it is given, or null if one of them could not be read.</param>
        sealed record StageSource(INamedTypeSymbol Symbol, bool IsStage, bool IsOwn, Stage? Plan, IReadOnlyList<string>? Reads);

        sealed record PipelineParts(INamedTypeSymbol Symbol, AttributeData Attribute, IReadOnlyList<string>? Inputs, IReadOnlyList<int> Stages, IReadOnlyList<string>? Outputs);

        public ProgramTables(Model model, IReadOnlyList<INamedTypeSymbol> types)
        {
            this.model = model;
            names = new(input.Bytes, input.Name, input.Typed, input.Field, input.Declared, model.Table, name => model.Declaration(new(name)));

            var needed = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var type in types.Where(t => t.Attribute("StageAttribute") is not null || t.Attribute("RepeatAttribute") is not null || RulesIn(t).Any()))
                for (var outer = type; outer is not null; outer = outer.ContainingType) needed.Add(outer);
            foreach (var type in types.SelectMany(t => t.Attribute("StageAttribute")?.Types("Rules") ?? [])) needed.Add(type);
            holders = [.. types.Where(needed.Contains)];
            var methods = holders.Index().SelectMany(h => RulesIn(h.Item).Select(method => (Method: method, Holder: h.Index))).ToList();
            foreach (var ((method, holder), (rule, order)) in methods.Zip(ReadRules([.. methods.Select(m => m.Method)])))
            {
                if (rule is not null) orders.AddRange(order.Select(o => (held.Count, o.Order, o.Fault.Diagnostic.Location)));
                held.Add((method, holder, rule));
            }

            foreach (var type in types.Where(t => t.Attribute("StageAttribute") is not null)) StageAt(type);
            foreach (var type in types)
                if (type.Attribute("PipelineAttribute") is { } attribute)
                    pipelines.Add(new(type, attribute, TablesIn(attribute, "Inputs"), [.. attribute.Types("Stages").Select(StageAt)], TablesIn(attribute, "Outputs")));
        }

        /// <summary>For each rule what was read of it, or null if it is wrong, and what it puts in an order.</summary>
        List<(Rule? Rule, List<(Number Order, Rejected Fault)> Orders)> ReadRules(IReadOnlyList<IMethodSymbol> methods) => [.. methods.Select(method =>
        {
            var reader = new RuleReader(model, method);
            return (model.Try(reader.ReadRule), reader.Orders);
        })];

        /// <summary>The tables that an attribute names, or null if one of them could not be read.</summary>
        IReadOnlyList<string>? TablesIn(AttributeData attribute, string name)
        {
            var found = attribute.Types(name).Select(t => model.Try(() => model.Table(t))?.Name).ToList();
            return found.Contains(null) ? null : [.. found.OfType<string>()];
        }

        int StageAt(INamedTypeSymbol type)
        {
            var known = stages.FindIndex(s => SymbolEqualityComparer.Default.Equals(s.Symbol, type));
            if (known >= 0) return known;
            if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, model.Compilation.Assembly))
                stages.Add(type.Attribute("StageAttribute") is { } attribute ? new(type, true, true, null, TablesIn(attribute, "Reads")) : new(type, false, true, null, []));
            else
            {
                var plan = model.Library(type.ContainingAssembly)?.Stages.FirstOrDefault(s => s.Name == Names.Of(type));
                if (plan is not null) model.Import(plan, type.ContainingAssembly);
                stages.Add(new(type, plan is not null, false, plan, plan is null ? [] : [.. plan.Reads]));
            }

            return stages.Count - 1;
        }

        public void Read(ProgramReader reader)
        {
            foreach (var name in holders.Concat(stages.Select(s => s.Symbol)).Concat(pipelines.Select(p => p.Symbol)).SelectMany(t => new[] { t.Name, Names.Of(t) })) names.Learn(name);
            foreach (var (method, _, _) in held) names.Learn(method.Name);
            foreach (var table in stages.SelectMany(s => (s.Reads ?? []).Concat(s.Plan is { } plan ? TablesOf(plan) : [])).Concat(pipelines.SelectMany(p => (p.Inputs ?? []).Concat(p.Outputs ?? []))))
            {
                names.LearnTable(table);
                names.Learn(LastName(table));
            }

            foreach (var rule in stages.SelectMany(BytesOf)) names.Learn(LastName(rule.Name));

            // The rules, with those of each repeat together.
            var groups = held.Where(h => h.Rule is not null).GroupBy(h => holders[h.Holder].Attribute("RepeatAttribute") is not null ? h.Holder : -1).ToList();
            var flat = new Flat(
                names, (input.Node, input.Inside, input.Together, input.Owner), [.. groups.Select(g => ((IReadOnlyList<Rule>)[.. g.Select(h => h.Rule!)], g.Key >= 0))], [.. orders.Select(o => o.Order)], model.RowFunction,
                out var owners);
            var ownerOf = flat.Owners.Index().Where(o => o.Item is Rule).ToDictionary(o => o.Item, o => owners[o.Index], ReferenceEqualityComparer.Instance);

            Fill(ownerOf, [.. flat.Owners.Index().Where(o => o.Item is Number).Select(o => owners[o.Index])]);
            var result = ProgramCheck.Run(input, Device.SingleCore);
            var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
            Report(output);

            var reads = output.Reading.GroupBy(r => r.Owner.Index).ToDictionary(g => g.Key, g => g.Select(r => flat.Tables[r.Declared.Index].Name).ToSeq());
            var rules = held.Select(h => h.Rule is { } rule ? rule with { Reads = reads.TryGetValue(ownerOf[rule].Index, out var tables) ? tables : Seq<string>.Empty } : null).ToList();
            var unread = output.HasUnread.Select(h => h.Holder.Index).ToHashSet();
            reader.Rules = [.. held.Index().Where(h => rules[h.Index] is not null && !unread.Contains(h.Item.Holder)).Select(h => (h.Item.Method, rules[h.Index]!))];
            Assemble(reader, output, rules, flat.Tables);
        }

        static IEnumerable<string> TablesOf(Stage stage) => stage.Reads.Concat(stage.Produces).Concat(Model.RulesOf(stage).SelectMany(r => r.Reads)).Distinct();

        static IEnumerable<Rule> BytesOf(StageSource stage) => stage.Plan is { } plan ? Model.RulesOf(plan).Where(r => r.Output is WriteBytes) : [];

        void Fill(Dictionary<object, Ref<Owner>> ownerOf, IReadOnlyList<Ref<Owner>> orderOf)
        {
            var holderAt = new Dictionary<INamedTypeSymbol, Ref<RuleHolder>>(SymbolEqualityComparer.Default);
            foreach (var (i, type) in holders.Index())
                holderAt[type] = input.RuleHolder.Add(new(
                    i, names.NameOf(type.Name), type.ContainingType is { } outer && holderAt.TryGetValue(outer, out var known) ? known : null, type.Attribute("RepeatAttribute") is not null,
                    !string.IsNullOrWhiteSpace(BoundOf(type))));
            var rules = held.Index().Select(h => input.HeldRule.Add(new(h.Index, holderAt[holders[h.Item.Holder]], names.NameOf(h.Item.Method.Name), h.Item.Rule is { } rule ? ownerOf[rule] : null))).ToList();
            foreach (var (i, order) in orders.Index()) input.HeldOrder.Add(new(i, rules[order.Rule], orderOf[i]));

            var stageAt = new List<Ref<StageClass>>();
            foreach (var stage in stages)
            {
                var at = input.StageClass.Add(new(names.NameOf(Names.Of(stage.Symbol)), names.NameOf(stage.Symbol.Name), stage.IsStage, stage.IsOwn, stage.Reads is not null));
                stageAt.Add(at);
                foreach (var table in stage.Reads ?? []) input.StageGiven.Add(new(at, names.TableOf(table)));
                if (stage.Plan is { } plan)
                {
                    foreach (var fact in plan.Produces) input.LibraryUse.Add(new(at, names.TableOf(fact), true));
                    foreach (var table in Model.RulesOf(plan).SelectMany(r => r.Reads).Distinct()) input.LibraryUse.Add(new(at, names.TableOf(table), false));
                    foreach (var rule in BytesOf(stage)) input.LibraryBytes.Add(new(at, names.NameOf(LastName(rule.Name))));
                }
                else if (stage.IsStage)
                    foreach (var (place, type) in stage.Symbol.Attribute("StageAttribute")!.Types("Rules").Append(stage.Symbol).Index())
                        if (holderAt.TryGetValue(type, out var holder)) input.StageHolder.Add(new(at, holder, place));
            }

            foreach (var (i, pipeline) in pipelines.Index())
            {
                var type = pipeline.Symbol;
                var at = input.PipelineClass.Add(new(
                    i, names.NameOf(type.Name), type.IsStatic && type.ContainingType is null && !type.IsGenericType, pipeline.Inputs is not null && pipeline.Outputs is not null));
                foreach (var (place, table) in (pipeline.Inputs ?? []).Index()) input.PipelineInput.Add(new(at, names.TableOf(table), names.NameOf(LastName(table)), place));
                foreach (var (place, stage) in pipeline.Stages.Index()) input.PipelineStage.Add(new(at, stageAt[stage], place));
                foreach (var (place, table) in (pipeline.Outputs ?? []).Index()) input.PipelineOutput.Add(new(at, names.TableOf(table), names.NameOf(LastName(table)), place));
            }
        }

        static string? BoundOf(INamedTypeSymbol type) => type.Attribute("RepeatAttribute")?.Named("BoundedBy")?.Value as string;

        void Report(ProgramCheck.Output output)
        {
            var at = 0;
            foreach (var ((first, number), size) in output.FirstFault.Zip(output.FaultNumber).Zip(output.FaultSize))
            {
                var place = first.Site switch
                {
                    FaultSite.Rule => held[first.At].Method.Place(),
                    FaultSite.Repeat => holders[first.At].Attribute("RepeatAttribute")!.Location(),
                    FaultSite.Order => orders[first.At].Place,
                    _ => pipelines[first.At].Attribute.Location(),
                };
                model.Problems.Add(Diagnostic.Create(Canopy.Compiler.Problems.All[number.Number - 1], place ?? Location.None, System.Text.Encoding.UTF8.GetString(output.Messages.Slice(at, size.Bytes).ToArray())));
                at += size.Bytes;
            }
        }

        /// <summary>Makes the plans of the stages and pipelines that nothing is wrong with.</summary>
        void Assemble(ProgramReader reader, ProgramCheck.Output output, IReadOnlyList<Rule?> rules, IReadOnlyList<TableDeclaration> tables)
        {
            var broken = output.IsBrokenStage.Select(s => s.Stage.Index).ToHashSet();
            var after = output.StepAfter.ToDictionary(s => (s.Stage, s.Step), s => s.Steps);
            var places = output.HoldsAt.ToDictionary(h => (h.Stage.Index, h.Holder.Index), h => h.Place);
            var steps = output.RuleInStage.ToLookup(r => r.Stage.Index);
            var made = output.MadeIn.ToLookup(m => m.Stage.Index, m => tables[m.Fact.Index].Name);
            var plans = stages.Index().Select(s => !s.Item.IsStage || broken.Contains(s.Index) ? null : s.Item.Plan ?? new Stage(
                Names.Of(s.Item.Symbol), s.Item.Reads!.ToSeq(), made[s.Index].OrderBy(f => f, StringComparer.Ordinal).ToSeq(),
                steps[s.Index].GroupBy(r => r.Step).OrderBy(g => after.TryGetValue((g.First().Stage, g.Key), out var count) ? count : 0)
                    .ThenBy(g => places[(s.Index, held[g.Key.Index].Holder)]).ThenBy(g => g.Key.Index).Select(StepOf).ToSeq())).ToList();

            var own = plans.Where((plan, i) => plan is not null && stages[i].IsOwn).Select(p => p!).ToList();
            if (own.Count > 0) reader.Library = model.Contents(own, [], isLibrary: true);

            var silent = output.IsBrokenPipeline.Select(p => p.Pipeline.Index).Concat(output.FirstFault.Where(f => f.Site == FaultSite.Pipeline).Select(f => f.At)).ToHashSet();
            reader.Pipelines = [.. pipelines.Index().Where(p => !silent.Contains(p.Index)).Select(p => p.Item).Select(p => new PipelineSource(p.Symbol, new(
                Names.Of(p.Symbol), p.Inputs!.ToSeq(), p.Outputs!.ToSeq(), model.Contents([.. p.Stages.Select(s => plans[s]!)], p.Inputs!.Concat(p.Outputs!)), Seq<Tiling>.Empty)))];

            PlanStep StepOf(IGrouping<Ref<HeldRule>, RuleInStage> step)
            {
                var type = holders[held[step.Key.Index].Holder];
                if (BoundOf(type) is not { } bound) return new RunRule(rules[step.Key.Index]!);
                var found = step.OrderBy(r => r.Rule.Index).Select(r => rules[r.Rule.Index]!).ToList();
                return new Repeat(Names.Of(type), bound, found.Select(r => r.Output).OfType<Emit>().Select(e => e.Fact).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToSeq(), found.ToSeq());
            }
        }
    }

    /// <summary>A name without its namespace and containing types.</summary>
    public static string LastName(string name) => name.Substring(name.LastIndexOf('.') + 1);
}
