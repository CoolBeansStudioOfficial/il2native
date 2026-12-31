using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
using Canopy.Compiler.Rules;
using System.Text.RegularExpressions;
using Canopy.Parallel;

namespace Canopy.Compiler.Generation;

/// <summary>Puts what parallel back ends need to run a pipeline into the tables that Canopy's own rules read.</summary>
sealed class ScheduleWriter(ProgramWriting.Input input, FlatTables tables)
{
    readonly Range<PartOf> parts = input.PartOf.AddRange([.. Enum.GetValues<SchedulePart>().Select(p => new PartOf(p))]);

    readonly CommandTables commands = new(input, tables);

    /// <summary>How many kernels each pipeline that was added has for each back end, and how many characters they are.</summary>
    public List<(string Pipeline, Target Target, int Kernels, long Size)> Sizes { get; } = [];

    /// <summary>A pipeline divided for each back end, once the lines of all kernels are there.</summary>
    public sealed record Divisions(Pipeline Plan, Func<DividedPipeline> Cpu, Func<DividedPipeline> WebGpu, Func<DividedPipeline> Cuda)
    {
        /// <summary>For a solution: the plan it solved, whose rules are all reported.</summary>
        public Pipeline? Unsolved { get; init; }

        /// <summary>What graphics cards run, where it is another solution than <see cref="Plan"/>.</summary>
        public Pipeline? ForCards { get; init; }
    }

    /// <param name="isMerged">Whether steps are merged into larger kernels, as they are unless a project turns it off to compare.</param>
    /// <param name="depth">How deep the class for it is in others.</param>
    /// <param name="hasCards">Whether there are kernels for graphics cards, as there are unless a project that never uses one leaves them out.</param>
    /// <param name="forCards">What graphics cards run, where it is another solution.</param>
    public static Divisions Divide(Pipeline plan, Bodies bodies, PlanDivision divided, bool isMerged, bool hasCards, int depth, Pipeline? forCards = null) => new(
        plan, Divider.Divide(plan, Target.Cpu, bodies, divided, isMerged, depth: depth + 1), Divider.Divide(forCards ?? plan, Target.WebGpu, bodies, divided, isMerged, hasCards),
        Divider.Divide(forCards ?? plan, Target.Cuda, bodies, divided, isMerged, hasCards))
    {
        ForCards = forCards,
    };

    /// <param name="depth">How deep the class is in others.</param>
    /// <param name="beside">
    /// The unsolved form, for a solution. A kernel for processors that both have is only there, and the solution uses it: a second one is as fast or up to 5 % slower or faster, by nothing but
    /// where it lies in memory.
    /// </param>
    public Ref<ProgramParts> Add(Divisions divided, string name, int depth, Divisions? beside = null)
    {
        var (plan, unsolved, cpu, webGpu, cuda) = (divided.Plan, divided.Unsolved, divided.Cpu(), divided.WebGpu(), divided.Cuda());
        var onCards = divided.ForCards ?? plan;
        var (kernels, methods) = Shared(cpu, beside?.Cpu());
        Sizes.Add((plan.Name, Target.Cpu, kernels.Count(k => k >= 0), methods.Length));
        foreach (var (target, of) in new[] { (Target.WebGpu, webGpu), (Target.Cuda, cuda) }) Sizes.Add((plan.Name, target, of.Card.Count, of.Card.Sum(k => (long)k.Length)));
        return input.ProgramParts.Add(new(
            tables.Bytes(name), depth, Divided(cpu, plan), Divided(webGpu, onCards), Divided(cuda, onCards), Numbers(kernels),
            input.AssumedTiling.AddRange([.. plan.Assumes.Union(onCards.Assumes).Select(Assumed)]),
            Uses(plan.Inputs), Uses(cpu.Facts.Select(f => f.Table.Name)), tables.Bytes(methods), parts));

        Range<TableUse> Uses(IEnumerable<string> names) => input.TableUse.AddRange([.. names.Select(n => new TableUse(tables.TableOf(n)))]);

        AssumedTiling Assumed(Tiling tiling)
        {
            var known = plan.Inputs.Where(i => i != Model.Bytes.Name).ToList();
            var layout = cpu.Inputs.First(t => t.Table.Name == tiling.Owner);
            var column = layout.Table.Columns.ToList().FindIndex(c => c.Name == tiling.Column);
            return new(known.IndexOf(tiling.Owner), layout.Columns.Take(column).Sum(c => c.Count), tiling.Table == Model.Bytes.Name ? -1 : known.IndexOf(tiling.Table));
        }

        Ref<Rules.Division> Divided(DividedPipeline divided, Pipeline run)
        {
            var solvedAway = SolvedAway(divided, run);
            var (made, arguments) = commands.Add(divided.Commands);
            return input.Division.Add(new(
                tables.Bytes(divided == cpu ? "" : PackedText.Pack(string.Concat(divided.Card.Select(k => k + "\0")))), tables.Bytes(divided.Columns), divided.Counts,
                Places(divided.Inputs, _ => false), Places(Listed(divided.Facts), plan.Outputs.Contains), input.PlacedRule.AddRange([.. divided.Rules.Select(r => Placed(r, run)).Concat(solvedAway)]),
                made, arguments,
                tables.Bytes(divided.Texts.Length == 0 ? "" : Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(divided.Texts, true))));
        }

        // A pipeline reads a fact by its place among those of one core. Graphics cards that keep more have the others after them.
        IReadOnlyList<TableLayout> Listed(IReadOnlyList<TableLayout> facts)
        {
            var places = cpu.Facts.Select((f, i) => (f.Table.Name, i)).ToDictionary(f => f.Name, f => f.i);
            return [.. facts.OrderBy(f => places.GetValueOrDefault(f.Table.Name, int.MaxValue))];
        }

        // Every rule is reported. One that was solved away is part of what reads its fact, itself or through other rules that were.
        List<PlacedRule> SolvedAway(DividedPipeline of, Pipeline run)
        {
            var listed = of.Rules.DistinctBy(r => r.Name).ToDictionary(r => r.Name);
            if (unsolved is null || listed.Count == 0) return [];
            var all = unsolved.Contents.Stages.SelectMany(s => s.Steps).SelectMany(Model.RulesOf).ToList();
            var into = TakenIn(all, listed.ContainsKey);
            return [.. all.Index().Where(r => !listed.ContainsKey(r.Item.Name)).Select(gone =>
            {
                var readers = into[gone.Index].Order().Select(i => all[i]).ToList();
                var operations = readers.Select(r => OperationOf(r.Name, run) is { Length: > 0 } operation ? operation : r.Name).Distinct();
                var rounds = readers.Count > 0 ? listed[readers[^1].Name].Rounds : 0;
                var states = Nodes.All(gone.Item).Select(n => n switch { CarriedState state => state.States, Transition state => state.States, _ => 0 }).Where(n => n > 0);
                return new PlacedRule(tables.NameOf(gone.Item.Name), -1, -1, rounds, null, Numbers(states), tables.Bytes(string.Join(", ", operations)));
            })];
        }

        // Which rules that are still there took in each that is gone, as rules find it.
        static ILookup<int, int> TakenIn(IReadOnlyList<Rule> all, Func<string, bool> isKept)
        {
            var facts = new Dictionary<string, int>();
            int FactOf(string name) => facts.TryGetValue(name, out var number) ? number : facts[name] = facts.Count;
            var input = new Absorptions.Input();
            var told = input.Told.AddRange([.. all.Select(r => new Told(r.Output is Emit made ? FactOf(made.Fact) : -1, isKept(r.Name)))]);
            for (var i = 0; i < all.Count; i++) input.ToldReads.AddRange([.. all[i].Reads.Select(read => new ToldReads(told[i], FactOf(read)))]);
            var result = OwnRules.Finish(options => Absorptions.Run(input, Device.SingleCore, options));
            var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
            return output.TakenInBy.ToLookup(t => t.Gone.Index, t => t.Kept.Index);
        }

        PlacedRule Placed((string Name, int Rows, int Bytes, int Rounds) rule, Pipeline run)
        {
            // What is no rule is work of a step or of a fact.
            if (rule.Name.Contains(' ')) return new(tables.Later(rule.Name), rule.Rows, rule.Bytes, rule.Rounds, null, Numbers([]), tables.Bytes(""));
            var found = run.Contents.Stages.SelectMany(s => s.Steps).SelectMany(step => Model.RulesOf(step).Where(r => r.Name == rule.Name).Select(r => (Step: step, Rule: r))).First();
            var states = Nodes.All(found.Step is Solved ? found.Step : found.Rule).Select(n => n switch { CarriedState state => state.States, Transition state => state.States, _ => 0 }).Where(n => n > 0);
            return new(
                tables.NameOf(rule.Name), rule.Rows, rule.Bytes, rule.Rounds, found.Rule.Output is Emit emit ? tables.TableOf(emit.Fact) : null, Numbers(states),
                tables.Bytes(OperationOf(rule.Name, run)));
        }

        // What a rule became part of: a step that is for several rules, or nothing.
        string OperationOf(string rule, Pipeline run) =>
            run.Contents.Stages.SelectMany(s => s.Steps).First(step => Model.RulesOf(step).Any(r => r.Name == rule)) switch
            {
                Solved { Results.Count: > 1 } solved => solved.Name,
                Repeat repeat => repeat.Name,
                _ => "",
            };
    }

    /// <summary>
    /// The number of each kernel for processors, or below zero that of the other form's kernel which says the same, and the methods without those.
    /// </summary>
    static (IReadOnlyList<int> Numbers, string Methods) Shared(DividedPipeline divided, DividedPipeline? other)
    {
        var numbers = Enumerable.Range(0, divided.Kernels).ToArray();
        if (other is null || divided.Kernels == 0) return (numbers, divided.Cpu);
        var known = new Dictionary<string, int>();
        foreach (var (kind, number, text) in MethodsOf(other.Cpu))
            if (kind == 'K') known.TryAdd(Unnumbered(text, number), number);
        var own = new System.Text.StringBuilder();
        foreach (var (kind, number, text) in MethodsOf(divided.Cpu))
        {
            // Functions have numbers of their own in each form, so a kernel that calls one may mean another.
            if (kind == 'K' && !CallsFunction.IsMatch(text) && known.TryGetValue(Unnumbered(text, number), out var same)) numbers[number] = -1 - same;
            else own.Append(text);
        }

        return (numbers, own.ToString());

        static string Unnumbered(string text, int number)
        {
            var name = $" K{number}(";
            var at = text.IndexOf(name, StringComparison.Ordinal);
            return text.Remove(at, name.Length).Trim();
        }

        // What is before the first one, if anything, is of no kind.
        static IEnumerable<(char Kind, int Number, string Text)> MethodsOf(string all)
        {
            var begins = MethodBegins.Matches(all).ToList();
            if (begins.Count == 0 || begins[0].Index > 0) yield return (' ', 0, all[..(begins.Count == 0 ? all.Length : begins[0].Index)]);
            for (var i = 0; i < begins.Count; i++)
                yield return (begins[i].Groups[1].Value[0], int.Parse(begins[i].Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), all[begins[i].Index..(i + 1 < begins.Count ? begins[i + 1].Index : all.Length)]);
        }
    }

    // Written by hand and not by a generator: when Canopy builds itself, its own is the only one.
    static readonly Regex MethodBegins = new(@"^[ ]*(?:internal )?static [^\n]*?\b([KF])(\d+)\(", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    static readonly Regex CallsFunction = new(@"\bF\d+\(", RegexOptions.CultureInvariant);

    Range<PlacedTable> Places(IReadOnlyList<TableLayout> layouts, Func<string, bool> isOutput) => input.PlacedTable.AddRange(
        [.. layouts.Select(t => new PlacedTable(tables.TableOf(t.Table.Name), isOutput(t.Table.Name), t.Rows, Numbers(t.Columns.SelectMany(c => c)), t.UnknownRows, Numbers(t.Unknown)))]);

    Range<NumberOf> Numbers(IEnumerable<int> numbers) => input.NumberOf.AddRange([.. numbers.Select(n => new NumberOf(n))]);
}
