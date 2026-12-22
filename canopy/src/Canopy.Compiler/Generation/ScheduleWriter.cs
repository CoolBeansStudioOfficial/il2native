using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace Canopy.Compiler.Generation;

/// <summary>Writes what parallel back ends need to run a pipeline: its schedule and their kernels.</summary>
static class ScheduleWriter
{
    const string Parallel = "global::Canopy.Parallel";

    /// <summary>Writes a class that holds a program, and returns the name of the property that has it.</summary>
    /// <param name="isMerged">Whether steps are merged into larger kernels, as they are unless a project turns it off to compare.</param>
    public static string Write(CodeWriter code, Pipeline plan, Func<string, string> typeName, bool isMerged, string name)
    {
        var cpu = Divider.Divide(plan, isGpu: false, isMerged);

        // The WebGPU back end does not run the general form yet.
        var webGpu = plan.Contents.Stages.SelectMany(s => s.Steps).Any(s => s is Solved) ? cpu with { WebGpu = [], Commands = [$"new {Parallel}.Unsupported(\"the general form\")"] } : Divider.Divide(plan, isGpu: true, isMerged);
        code.Line();
        code.Open($"static class {name}");
        code.Line($"public static {Parallel}.ParallelProgram Program {{ get; }} = new(");
        Schedule(cpu);
        code.Line("Tables,");
        code.Line($"[{string.Join(", ", Enumerable.Range(0, cpu.Kernels).Select(i => $"K{i}"))}],");
        code.Line("[");
        foreach (var kernel in webGpu.WebGpu) code.Line($"@\"{kernel.Replace("\"", "\"\"")}\",");
        code.Line("],");
        Schedule(webGpu);
        code.Line(")");
        code.Line("{");
        code.Line($"Assumes = [{string.Join(", ", plan.Assumes.Select(Assumed))}],");
        code.Line("};");
        code.Line();
        code.Open($"static void Tables({Parallel}.FinishedTables tables)");
        var position = 0;
        foreach (var input in plan.Inputs)
            code.Line(input == Model.Bytes.Name ? "tables.Bytes();" : $"tables.Input<{typeName(input)}>({position++});");
        for (var i = 0; i < cpu.Facts.Count; i++) code.Line($"tables.Fact<{typeName(cpu.Facts[i].Table.Name)}>({i});");
        code.Close();
        code.Line();

        // A rule may compare a value with itself, which only NaN makes false.
        code.Line("#pragma warning disable CS1718");
        foreach (var line in cpu.Cpu.Split('\n')) code.Line(line.TrimEnd());
        code.Line("#pragma warning restore CS1718");
        code.Close();
        return $"{name}.Program";

        // Where the starts and the counts of the ranges are, and the table they cover.
        string Assumed(Tiling tiling)
        {
            var tables = plan.Inputs.Where(i => i != Model.Bytes.Name).ToList();
            var layout = cpu.Inputs.First(t => t.Table.Name == tiling.Owner);
            var column = layout.Table.Columns.ToList().FindIndex(c => c.Name == tiling.Column);
            return $"new({tables.IndexOf(tiling.Owner)}, {layout.Columns.Take(column).Sum(c => c.Count)}, {(tiling.Table == Model.Bytes.Name ? -1 : tables.IndexOf(tiling.Table))})";
        }

        void Schedule(DividedPipeline divided)
        {
            code.Line($"new {Parallel}.Schedule");
            code.Line("{");
            code.Line($"Columns = \"{divided.Columns}\",");
            code.Line($"Counts = {divided.Counts},");
            List("Inputs", divided.Inputs.Select(t => Place(t, false)));
            List("Facts", divided.Facts.Select(t => Place(t, plan.Outputs.Contains(t.Table.Name))));
            List("Rules", divided.Rules.Select(r => $"new(\"{r.Name}\", {r.Rows}, {r.Bytes}, {r.Rounds})"));
            List("Commands", divided.Commands);
            code.Close(divided == cpu ? "}," : "}");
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
