using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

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

    /// <summary>For each pipeline that is not among them, why. Only the generator says this.</summary>
    public IReadOnlyList<Diagnostic> Missing { get; private set; } = [];

    /// <summary>The plan the project's assembly carries, or null if it declares no stages.</summary>
    public Library? Library { get; private set; }

    public Model Model => model;

    /// <summary>Reads only tables, which is all that generating their properties needs.</summary>
    public static ProgramReader ReadTables(Compilation compilation, CancellationToken cancel)
    {
        var reader = new ProgramReader(new Model(compilation, cancel));
        var declared = reader.model.TablesOf(compilation.Assembly);
        if (declared.Count > 0) reader.model.Learn(declared);
        reader.Tables = [.. declared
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
            foreach (var ((method, holder), (rule, order)) in methods.Zip(RuleReading.Read(model, [.. methods.Select(m => m.Method)])))
            {
                if (rule is not null) orders.AddRange(order.Select(o => (held.Count, o.Order, o.Place)));
                held.Add((method, holder, rule));
            }

            foreach (var type in types.Where(t => t.Attribute("StageAttribute") is not null)) StageAt(type);
            foreach (var type in types)
                if (type.Attribute("PipelineAttribute") is { } attribute)
                    pipelines.Add(new(type, attribute, TablesIn(attribute, "Inputs"), [.. attribute.Types("Stages").Select(StageAt)], TablesIn(attribute, "Outputs")));
        }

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
            var used = stages.Index().Where(s => s.Item.Plan is not null).SelectMany(s => Model.RulesOf(s.Item.Plan!).Select(r => (Stage: s.Index, Rule: r))).ToList();
            List<Description> described = [.. model.OwnDescriptions];
            var flat = new Flat(
                names, (input.Node, input.Inside, input.Together, input.Owner),
                [.. groups.Select(g => ((IReadOnlyList<Rule>)[.. g.Select(h => h.Rule!)], g.Key >= 0)), ([.. used.Select(u => u.Rule)], false)], [.. orders.Select(o => o.Order), .. described], model.RowFunction,
                out var owners);
            var ownerOf = flat.Owners.Index().Where(o => o.Item is Rule).ToDictionary(o => o.Item, o => owners[o.Index], ReferenceEqualityComparer.Instance);

            Fill(used, ownerOf, [.. flat.Owners.Index().Where(o => o.Item is Number).Select(o => owners[o.Index])]);
            input.OwnDescription.AddRange([.. Enumerable.Range(flat.Owners.Count - described.Count, described.Count).Select(i => new OwnDescription(owners[i]))]);
            var result = OwnRules.Finish(options => ProgramCheck.Run(input, Device.SingleCore, options));
            var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
            Report(output);

            var reads = output.Reading.GroupBy(r => r.Owner.Index).ToDictionary(g => g.Key, g => g.Select(r => flat.Tables[r.Declared.Index].Name).ToSeq());
            var rules = held.Select(h => h.Rule is { } rule ? rule with { Reads = reads.TryGetValue(ownerOf[rule].Index, out var tables) ? tables : Seq<string>.Empty } : null).ToList();
            var unread = output.HasUnread.Select(h => h.Holder.Index).ToHashSet();
            reader.Rules = [.. held.Index().Where(h => rules[h.Index] is not null && !unread.Contains(h.Item.Holder)).Select(h => (h.Item.Method, rules[h.Index]!))];
            Assemble(reader, output, rules, flat);
        }

        static IEnumerable<string> TablesOf(Stage stage) => stage.Reads.Concat(stage.Produces).Concat(Model.RulesOf(stage).SelectMany(r => r.Reads)).Distinct();

        static IEnumerable<Rule> BytesOf(StageSource stage) => stage.Plan is { } plan ? Model.RulesOf(plan).Where(r => r.Output is WriteBytes) : [];

        void Fill(IReadOnlyList<(int Stage, Rule Rule)> used, Dictionary<object, Ref<Owner>> ownerOf, IReadOnlyList<Ref<Owner>> orderOf)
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

            input.LibraryRule.AddRange([.. used.Select(u => new LibraryRule(stageAt[u.Stage], ownerOf[u.Rule]))]);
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
            foreach (var (fault, problem, message) in Model.Messages(output.FirstFault, output.FaultNumber, output.FaultSize, output.Messages))
                model.Report(Diagnostic.Create(problem, PlaceOf(fault.Site, fault.At) ?? Location.None, message));
        }

        Location? PlaceOf(FaultSite site, int at) => site switch
        {
            FaultSite.Rule => held[at].Method.Place(),
            FaultSite.Repeat => holders[at].Attribute("RepeatAttribute")!.Location(),
            FaultSite.Order => orders[at].Place,
            _ => pipelines[at].Attribute.Location(),
        };

        /// <summary>
        /// The first thing that Canopy or C# finds wrong in the functions that a rule calls, or that these call. C# itself says nothing of it as long as a
        /// declaration is missing, and it is missing because of this.
        /// </summary>
        Diagnostic? WrongInWhatItCalls(SyntaxNode rule)
        {
            var (seen, next) = (new HashSet<SyntaxNode> { rule }, new Queue<SyntaxNode>([rule]));
            while (next.TryDequeue(out var one))
            {
                var semantics = model.Semantics(one.SyntaxTree);
                if (one != rule && model.Problems.FirstOrDefault(p => p.Severity == DiagnosticSeverity.Error && p.Location.SourceTree == one.SyntaxTree && one.Span.IntersectsWith(p.Location.SourceSpan)) is { } own)
                    return own;
                if (one != rule && semantics.GetDiagnostics(one.Span, model.Cancel).FirstOrDefault(p => p.Severity == DiagnosticSeverity.Error) is { } wrong) return wrong;
                foreach (var call in one.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    if (semantics.GetSymbolInfo(call, model.Cancel).Symbol is IMethodSymbol { DeclaringSyntaxReferences: [{ } at, ..] } && at.GetSyntax(model.Cancel) is { } function && seen.Add(function))
                        next.Enqueue(function);
            }

            return null;
        }

        /// <summary>That a pipeline is not generated, with the cause that the rules put first, and where it is.</summary>
        Diagnostic Why(int pipeline, long? cause)
        {
            var (place, said) = ((Location?)null, (string?)null);
            var unsaid = "something that it uses could not be read";
            if (cause is { } known)
            {
                var (rank, site, at) = ((int)(known >> 40), (FaultSite)((known >> 32) & 0xFF), (int)(uint)known);
                place = PlaceOf(site, at);

                // A rule that could not be read has its cause inside of it. What Canopy says of it comes before what C# says.
                var within = rank == 0 ? held[at].Method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(model.Cancel) : null;
                bool IsThere(Location found) => within is null ? found == place : found.SourceTree == within.SyntaxTree && within.Span.IntersectsWith(found.SourceSpan);
                if (model.Problems.FirstOrDefault(p => p.Severity == DiagnosticSeverity.Error && IsThere(p.Location)) is { } own)
                    (place, said) = (own.Location, $"{own.Id}: {own.GetMessage()}");
                else
                {
                    var spot = within?.GetLocation() ?? place;
                    if (spot?.SourceTree is { } tree
                        && model.Semantics(tree).GetDiagnostics(within?.Span ?? spot.SourceSpan, model.Cancel).FirstOrDefault(p => p.Severity == DiagnosticSeverity.Error) is { } csharp)
                        (place, said) = (csharp.Location, $"C# reports {csharp.Id} there: {csharp.GetMessage()}");
                    else if (within is not null && WrongInWhatItCalls(within) is { } called)
                        (place, said) = (called.Location, model.Problems.Contains(called) ? $"{called.Id}: {called.GetMessage()}" : $"C# reports {called.Id} there: {called.GetMessage()}");
                    else if (rank == 0)
                    {
                        // What is wrong may be a declaration that the rule uses. Then that is the cause.
                        if (model.Problems.FirstOrDefault(p => p.Severity == DiagnosticSeverity.Error && (p.Id == Canopy.Compiler.Problems.Declaration.Id || p.Id == Canopy.Compiler.Problems.Type.Id)) is { } declared)
                            (place, said) = (declared.Location, $"{declared.Id}: {declared.GetMessage()}");
                        else unsaid = $"the rule {held[at].Method.Name} could not be read";
                    }
                }
            }

            // What could not be read may be declared somewhere else. Then C# says where.
            if (said is null && model.Compilation.GetDeclarationDiagnostics(model.Cancel).FirstOrDefault(p => p.Severity == DiagnosticSeverity.Error && p.Id != "CS0426" && p.Id != "CS0117") is { } first)
                (place, said) = (first.Location, $"C# reports {first.Id} there: {first.GetMessage()}");
            var line = place is { SourceTree: not null } ? place.GetLineSpan() : default;
            var spelled = place is { SourceTree: not null } ? $" at {(line.Path.Length == 0 ? "line " : line.Path + "(")}{line.StartLinePosition.Line + 1}{(line.Path.Length == 0 ? "" : ")")}" : "";
            return Diagnostic.Create(
                Canopy.Compiler.Problems.NotGenerated, pipelines[pipeline].Attribute.Location() ?? Location.None,
                $"{Names.Of(pipelines[pipeline].Symbol)} is not generated. The first cause{spelled}: {said ?? $"{unsaid}, and nothing says why. This is a fault of Canopy."}");
        }

        /// <summary>Makes the plans of the stages and pipelines that nothing is wrong with.</summary>
        void Assemble(ProgramReader reader, ProgramCheck.Output output, IReadOnlyList<Rule?> rules, Flat flat)
        {
            var tables = flat.Tables;
            var typeNames = names.Types.Where(t => t.Key is NamedType).ToDictionary(t => t.Value.Index, t => ((NamedType)t.Key).Name);
            var broken = output.IsBrokenStage.Select(s => s.Stage.Index).ToHashSet();
            var places = output.StagePlace.ToDictionary(p => (p.Stage.Index, p.Step.Index), p => p.Place);
            var steps = output.RuleInStage.ToLookup(r => r.Stage.Index);
            var made = output.MadeIn.ToLookup(m => m.Stage.Index, m => tables[m.Fact.Index].Name);
            var plans = stages.Index().Select(s => !s.Item.IsStage || broken.Contains(s.Index) ? null : s.Item.Plan ?? new Stage(
                Names.Of(s.Item.Symbol), s.Item.Reads!.ToSeq(), made[s.Index].OrderBy(f => f, StringComparer.Ordinal).ToSeq(),
                steps[s.Index].GroupBy(r => r.Step).OrderBy(g => places[(s.Index, g.Key.Index)]).Select(StepOf).ToSeq())).ToList();

            var usedTypes = output.BundledType.Select(b => (In: b.In?.Index ?? -1, Is: typeNames.GetValueOrDefault(b.Type.Index))).Where(b => b.Is is not null).ToLookup(b => b.In, b => b.Is!);
            var usedTables = output.BundledTable.ToLookup(b => b.In?.Index ?? -1, b => tables[b.Table.Index].Name);
            var usedFunctions = output.BundledOwner.Select(b => (In: b.In?.Index ?? -1, Is: (flat.Owners[b.Owner.Index] as RowFunction)?.Name)).Where(b => b.Is is not null).ToLookup(b => b.In, b => b.Is!);
            var own = plans.Where((plan, i) => plan is not null && stages[i].IsOwn).Select(p => p!).ToList();
            if (own.Count > 0) reader.Library = Contents(null, own);

            var silent = output.IsBrokenPipeline.Select(p => p.Pipeline.Index).Concat(output.FirstFault.Where(f => f.Site == FaultSite.Pipeline).Select(f => f.At)).ToHashSet();
            var causes = output.FirstCause.ToDictionary(c => c.Pipeline.Index, c => c.Cause);
            reader.Missing = [.. silent.OrderBy(p => p).Select(p => Why(p, causes.TryGetValue(p, out var cause) ? cause : null))];
            reader.Pipelines = [.. pipelines.Index().Where(p => !silent.Contains(p.Index)).Select(p => new PipelineSource(p.Item.Symbol, new(
                Names.Of(p.Item.Symbol), p.Item.Inputs!.ToSeq(), p.Item.Outputs!.ToSeq(), Contents(p.Index, [.. p.Item.Stages.Select(s => plans[s]!)]), Seq<Tiling>.Empty)))];

            Library Contents(int? pipeline, IReadOnlyList<Stage> all) => Knowledge.Of(LongChoices.Shallow(SetChoices.Resolved(model.Contents(all, usedTypes[pipeline ?? -1], usedTables[pipeline ?? -1], usedFunctions[pipeline ?? -1]))), []);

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
