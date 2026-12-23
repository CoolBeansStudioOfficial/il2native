using System.IO.Compression;
using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Generation;

/// <summary>Puts what parallel back ends need to run a pipeline into the tables that Canopy's own rules read.</summary>
sealed class ScheduleWriter(ProgramWriting.Input input, FlatTables tables)
{
    readonly Range<PartOf> parts = input.PartOf.AddRange([.. Enum.GetValues<SchedulePart>().Select(p => new PartOf(p))]);

    /// <param name="isMerged">Whether steps are merged into larger kernels, as they are unless a project turns it off to compare.</param>
    /// <param name="hasCards">Whether there are kernels for graphics cards, as there are unless a project that never uses one leaves them out.</param>
    /// <param name="depth">How deep the class is in others.</param>
    public Ref<ProgramParts> Add(Pipeline plan, bool isMerged, bool hasCards, string name, int depth)
    {
        var cpu = Divider.Divide(plan, Target.Cpu, isMerged);
        var webGpu = Divider.Divide(plan, Target.WebGpu, isMerged, hasCards);
        var cuda = Divider.Divide(plan, Target.Cuda, isMerged, hasCards);
        return input.ProgramParts.Add(new(
            tables.Bytes(name), depth, Divided(cpu), Divided(webGpu), Divided(cuda), Numbers(Enumerable.Range(0, cpu.Kernels)), input.AssumedTiling.AddRange([.. plan.Assumes.Select(Assumed)]),
            Uses(plan.Inputs), Uses(cpu.Facts.Select(f => f.Table.Name)), tables.Bytes(CpuWriter.Write(cpu.Cpu, depth + 1)), parts));

        Range<TableUse> Uses(IEnumerable<string> names) => input.TableUse.AddRange([.. names.Select(n => new TableUse(tables.TableOf(n)))]);

        AssumedTiling Assumed(Tiling tiling)
        {
            var known = plan.Inputs.Where(i => i != Model.Bytes.Name).ToList();
            var layout = cpu.Inputs.First(t => t.Table.Name == tiling.Owner);
            var column = layout.Table.Columns.ToList().FindIndex(c => c.Name == tiling.Column);
            return new(known.IndexOf(tiling.Owner), layout.Columns.Take(column).Sum(c => c.Count), tiling.Table == Model.Bytes.Name ? -1 : known.IndexOf(tiling.Table));
        }

        Ref<Rules.Division> Divided(DividedPipeline divided) => input.Division.Add(new(
            tables.Bytes(divided == cpu ? "" : Packed(divided.Card)), tables.Bytes(divided.Columns), divided.Counts,
            Places(divided.Inputs, _ => false), Places(divided.Facts, plan.Outputs.Contains), input.PlacedRule.AddRange([.. divided.Rules.Select(Placed)]),
            input.Commanding.AddRange([.. divided.Commands.Select(c => new Commanding(tables.Bytes(c)))]),
            tables.Bytes(divided.Texts.Length == 0 ? "" : Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(divided.Texts, true))));

        // How wide a rule's rows are, how many states it has, and what it became part of.
        PlacedRule Placed((string Name, int Rows, int Bytes, int Rounds) rule)
        {
            var found = plan.Contents.Stages.SelectMany(s => s.Steps).SelectMany(step => Model.RulesOf(step).Where(r => r.Name == rule.Name).Select(r => (Step: step, Rule: r))).First();
            var states = (found.Step is Solved one ? one.Parts.OfType<CarriedState>().Select(p => p.States).Concat(one.Parts.OfType<Climbed>().SelectMany(Nodes.All).OfType<Transition>().Select(t => t.States)) : Nodes.All(found.Rule).OfType<Transition>().Select(t => t.States))
                .Aggregate(1, (all, s) => all * s);
            var width = found.Rule.Output is Emit emit ? cpu.Facts.First(f => f.Table.Name == emit.Fact).Columns.SelectMany(c => c).Sum(c => cpu.Columns[c] == 'w' ? 8 : 4) : 1;
            return new(tables.NameOf(rule.Name), rule.Rows, rule.Bytes, rule.Rounds, width, states, tables.Bytes(found.Step is Solved { Results.Count: > 1 } solved ? solved.Name : found.Step is Repeat repeat ? repeat.Name : ""));
        }
    }

    Range<PlacedTable> Places(IReadOnlyList<TableLayout> layouts, Func<string, bool> isOutput) => input.PlacedTable.AddRange(
        [.. layouts.Select(t => new PlacedTable(tables.TableOf(t.Table.Name), isOutput(t.Table.Name), t.Rows, Numbers(t.Columns.SelectMany(c => c)), t.UnknownRows, Numbers(t.Unknown)))]);

    Range<NumberOf> Numbers(IEnumerable<int> numbers) => input.NumberOf.AddRange([.. numbers.Select(n => new NumberOf(n))]);

    static string Packed(IReadOnlyList<string> kernels)
    {
        var packed = new MemoryStream();
        using (var deflated = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            foreach (var kernel in kernels) deflated.Write(Encoding.UTF8.GetBytes(kernel + "\0"));
        return System.Convert.ToBase64String(packed.ToArray());
    }
}
