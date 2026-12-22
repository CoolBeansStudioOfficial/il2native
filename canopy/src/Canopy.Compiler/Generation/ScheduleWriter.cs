using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;

namespace Canopy.Compiler.Generation;

/// <summary>Writes what parallel back ends need to run a pipeline: its schedule and their kernels.</summary>
static class ScheduleWriter
{
    const string Parallel = "global::Canopy.Parallel";

    /// <summary>The name of the property that holds the program.</summary>
    /// <param name="isMerged">Whether steps are merged into larger kernels, as they are unless a project turns it off to compare.</param>
    public static string Write(CodeWriter code, Pipeline plan, Func<string, string> typeName, bool isMerged)
    {
        var (cpu, webGpu) = (Divider.Divide(plan, isGpu: false, isMerged), Divider.Divide(plan, isGpu: true, isMerged));
        code.Line();
        code.Open("static class ParallelParts");
        code.Line($"public static {Parallel}.ParallelProgram Program {{ get; }} = new(");
        Schedule(cpu);
        code.Line("Tables,");
        code.Line($"[{string.Join(", ", Enumerable.Range(0, cpu.Kernels).Select(i => $"K{i}"))}],");
        code.Line("[");
        foreach (var kernel in webGpu.WebGpu) code.Line($"@\"{kernel.Replace("\"", "\"\"")}\",");
        code.Line("],");
        Schedule(webGpu);
        code.Line(");");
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
        return "ParallelParts.Program";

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
