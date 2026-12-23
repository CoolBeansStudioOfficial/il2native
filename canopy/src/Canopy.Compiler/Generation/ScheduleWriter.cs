using System.IO.Compression;
using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace Canopy.Compiler.Generation;

/// <summary>Writes what parallel back ends need to run a pipeline: its schedule and their kernels.</summary>
static class ScheduleWriter
{
    const string Parallel = "global::Canopy.Parallel";

    /// <summary>Writes a class whose property <c>Program</c> holds a program.</summary>
    /// <param name="isMerged">Whether steps are merged into larger kernels, as they are unless a project turns it off to compare.</param>
    /// <param name="hasCards">Whether there are kernels for graphics cards, as there are unless a project that never uses one leaves them out.</param>
    /// <param name="depth">How deep the class is in others.</param>
    public static string Write(Pipeline plan, bool isMerged, bool hasCards, string name, int depth)
    {
        var code = new CodeWriter(depth);
        var cpu = Divider.Divide(plan, Target.Cpu, isMerged);
        var webGpu = Divider.Divide(plan, Target.WebGpu, isMerged, hasCards);
        var cuda = Divider.Divide(plan, Target.Cuda, isMerged, hasCards);
        code.Line();
        code.Open($"static class {name}");
        code.Line($"public static {Parallel}.ParallelProgram Program {{ get; }} = new(");
        Schedule(cpu);
        code.Line("Tables,");
        code.Line($"[{string.Join(", ", Enumerable.Range(0, cpu.Kernels).Select(i => $"K{i}"))}],");
        Kernels(webGpu);
        Schedule(webGpu);
        Kernels(cuda);
        Schedule(cuda);
        code.Line(")");
        code.Line("{");
        code.Line($"Assumes = [{string.Join(", ", plan.Assumes.Select(Assumed))}],");
        code.Line("};");
        code.Line();
        code.Open($"static void Tables({Parallel}.FinishedTables tables)");
        var position = 0;
        foreach (var input in plan.Inputs)
            code.Line(input == Model.Bytes.Name ? "tables.Bytes();" : $"tables.Input<{TypeName(input)}>({position++});");
        for (var i = 0; i < cpu.Facts.Count; i++) code.Line($"tables.Fact<{TypeName(cpu.Facts[i].Table.Name)}>({i});");
        code.Close();
        code.Line();

        // A rule may compare a value with itself, which only NaN makes false. And it may not need all of what a condition decides.
        code.Line("#pragma warning disable CS1718, CS0219");
        code.Lines(CpuWriter.Write(cpu.Cpu, depth + 1));
        code.Line();
        code.Line("#pragma warning restore CS1718, CS0219");
        code.Close();
        return code.ToString();

        static string TypeName(string table) => table == Model.Bytes.Name ? "byte" : $"global::{table}";

        // Where the starts and the counts of the ranges are, and the table they cover.
        string Assumed(Tiling tiling)
        {
            var tables = plan.Inputs.Where(i => i != Model.Bytes.Name).ToList();
            var layout = cpu.Inputs.First(t => t.Table.Name == tiling.Owner);
            var column = layout.Table.Columns.ToList().FindIndex(c => c.Name == tiling.Column);
            return $"new({tables.IndexOf(tiling.Owner)}, {layout.Columns.Take(column).Sum(c => c.Count)}, {(tiling.Table == Model.Bytes.Name ? -1 : tables.IndexOf(tiling.Table))})";
        }

        // How wide a rule's rows are, how many states it has, and what it became part of.
        string About(string rule)
        {
            var found = plan.Contents.Stages.SelectMany(s => s.Steps).SelectMany(step => Model.RulesOf(step).Where(r => r.Name == rule).Select(r => (Step: step, Rule: r))).First();
            var states = (found.Step is Solved one ? one.Parts.OfType<CarriedState>().Select(p => p.States).Concat(one.Parts.OfType<Climbed>().SelectMany(Nodes.All).OfType<Transition>().Select(t => t.States)) : Nodes.All(found.Rule).OfType<Transition>().Select(t => t.States))
                .Aggregate(1, (all, s) => all * s);
            var width = found.Rule.Output is Emit emit ? cpu.Facts.First(f => f.Table.Name == emit.Fact).Columns.SelectMany(c => c).Sum(c => cpu.Columns[c] == 'w' ? 8 : 4) : 1;
            return $"{width}, {states}, \"{(found.Step is Solved { Results.Count: > 1 } solved ? solved.Name : found.Step is Repeat repeat ? repeat.Name : "")}\"";
        }

        void Schedule(DividedPipeline divided)
        {
            code.Line($"new {Parallel}.Schedule");
            code.Line("{");
            code.Line($"Columns = \"{divided.Columns}\",");
            code.Line($"Counts = {divided.Counts},");
            List("Inputs", divided.Inputs.Select(t => Place(t, false)));
            List("Facts", divided.Facts.Select(t => Place(t, plan.Outputs.Contains(t.Table.Name))));
            List("Rules", divided.Rules.Select(r => $"new(\"{r.Name}\", {r.Rows}, {r.Bytes}, {r.Rounds}, {About(r.Name)})"));
            List("Commands", divided.Commands);
            if (divided.Texts.Length > 0) code.Line($"Texts = {Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(divided.Texts, true)}u8.ToArray(),");
            code.Close(divided == cuda ? "}" : "},");
        }

        // Packed, because all strings of an assembly together may only have so many characters.
        void Kernels(DividedPipeline divided)
        {
            var packed = new MemoryStream();
            using (var deflated = new DeflateStream(packed, CompressionLevel.Optimal, leaveOpen: true))
                foreach (var kernel in divided.Card)
                {
                    var bytes = Encoding.UTF8.GetBytes(kernel + "\0");
                    deflated.Write(bytes, 0, bytes.Length);
                }

            code.Line($"new {Parallel}.PackedKernels(static () => \"{System.Convert.ToBase64String(packed.ToArray())}\"u8),");
        }

        void List(string name, IEnumerable<string> items)
        {
            code.Line($"{name} =");
            code.Line("[");
            foreach (var item in items) code.Line(item + ",");
            code.Line("],");
        }
    }

    static string Place(TableLayout table, bool isOutput) =>
        $"new(\"{table.Table.Name}\", {(isOutput ? "true" : "false")}, {table.Rows}, [{string.Join(", ", table.Columns.SelectMany(c => c))}], "
        + $"{table.UnknownRows}, [{string.Join(", ", table.Unknown)}])";
}
