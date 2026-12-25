using Canopy;
using System.Reflection;
using Canopy.Compiler.Plan;

namespace CanopyTests;

/// <summary>Compares a scalar run with its plan, table by table.</summary>
static class Agreement
{
    /// <summary>Runs the plan of a pipeline on the inputs of a finished scalar run, and requires the same tables and bytes.</summary>
    public static void Check(Type pipeline, object result, int seed)
    {
        var plan = PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!);
        var inputs = Inputs(pipeline, plan, result);
        var runner = new PlanRunner(plan, inputs, seed);
        runner.Run();
        CheckKnown(plan, inputs, seed);
        foreach (var fact in plan.Contents.Tables.OfType<FactTable>())
        {
            var actual = Captured(result, pipeline.Assembly, fact.Name);
            Assert.True(
                runner.Facts(fact.Name).SequenceEqual(actual),
                $"{fact.Name} differs.\nplan:   {string.Join(" ", runner.Facts(fact.Name))}\nscalar: {string.Join(" ", actual)}");
        }

        var output = result.GetType().GetProperty("Output")!.GetValue(result)!;
        foreach (var fact in plan.Outputs)
        {
            var table = output.GetType().GetProperty(fact[(fact.LastIndexOf('.') + 1)..])!.GetValue(output)!;
            var unknown = ((System.Collections.IEnumerable)table.GetType().GetProperty("Unknown")!.GetValue(table)!)
                .Cast<object>().Select(Cell).Cast<Cells>().Select(c => new Cells(c.Items[..^1]));
            Assert.Equal(runner.Unknown(fact), unknown);
        }

        foreach (var (rule, bytes) in runner.Written)
            Assert.Equal(bytes, ((ReadOnlyMemory<byte>)output.GetType().GetProperty(rule[(rule.LastIndexOf('.') + 1)..])!.GetValue(output)!).ToArray());
    }

    /// <summary>
    /// Runs the plan, and its solution where the rows are as it takes for granted, to require what they say is known. Claims about the order of
    /// rows are only looked at where rows are gone over in order.
    /// </summary>
    public static void CheckKnown(Pipeline plan, Dictionary<string, List<Cells>> inputs, int seed)
    {
        foreach (var one in new[] { plan, Canopy.Compiler.Solving.Solver.Solve(plan) })
            if (one.Contents.Knows.Count > 0 && one.Assumes.All(tiling => Tiles(one, tiling, inputs)))
                new PlanRunner(one, inputs, seed, inOrder: true).Run();
    }

    /// <summary>Whether the ranges of a column cover a table exactly, one after another.</summary>
    static bool Tiles(Pipeline plan, Tiling tiling, Dictionary<string, List<Cells>> inputs)
    {
        if (!inputs.TryGetValue(tiling.Owner, out var owners) || !inputs.TryGetValue(tiling.Table, out var rows)) return false;
        var columns = plan.Contents.Tables.First(t => t.Name == tiling.Owner).Columns;
        var column = Enumerable.Range(0, columns.Count).First(c => columns[c].Name == tiling.Column);
        var end = 0L;
        foreach (var range in owners.Select(owner => (Span)owner.Items[column]!))
        {
            if (range.Start != end) return false;
            end += range.Count;
        }

        return end == rows.Count;
    }

    /// <summary>What a finished run that kept every table was given.</summary>
    public static Dictionary<string, List<Cells>> Inputs(Type pipeline, Pipeline plan, object result) =>
        plan.Contents.Tables.OfType<InputTable>().ToDictionary(t => t.Name, t => Captured(result, pipeline.Assembly, t.Name));

    /// <summary>Runs a pipeline that must finish, keeping every table. A run that needs more room is run again with what it says.</summary>
    public static object Run(Type pipeline, object input, Device device)
    {
        var (result, status, problem) = TryRun(pipeline, input, device);
        for (var i = 0; i < 8 && status == RunStatus.NeedsMoreRoom; i++)
            (result, status, problem) = TryRun(pipeline, input, device, More(result));
        Assert.True(status == RunStatus.Done, $"{device.Name}: {status} {problem}");
        return result;
    }

    /// <summary>
    /// The allowance for the next run after one that needed more room. A card that only guessed too little takes what it lacked from
    /// what it may have without being told, so nothing is said until that is not enough.
    /// </summary>
    static long? More(object result)
    {
        var needed = (long)result.GetType().GetProperty("MemoryNeeded")!.GetValue(result)!;
        return needed < 64 << 20 ? null : 2 * needed;
    }

    /// <summary>Runs a pipeline with as many rounds as it needs, keeping every table.</summary>
    public static (object Result, RunStatus Status, string? Problem) TryRun(Type pipeline, object input, Device device, long? memory = null)
    {
        object result;
        object? status;
        do
        {
            result = pipeline.GetMethod("Run")!.Invoke(null, [input, device, new RunOptions { Capture = true, Memory = memory }])!;
            status = result.GetType().GetProperty("Status")!.GetValue(result);
        }
        while (RunStatus.NeedsMoreRounds.Equals(status));

        return (result, (RunStatus)status!, (string?)result.GetType().GetProperty("Problem")!.GetValue(result));
    }

    /// <summary>Requires that two devices gave the same tables, sets and bytes.</summary>
    public static void Same(Type pipeline, object expected, object actual, string where)
    {
        var plan = PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!);
        foreach (var table in plan.Contents.Tables)
        {
            var (first, second) = (Captured(expected, pipeline.Assembly, table.Name), Captured(actual, pipeline.Assembly, table.Name));
            Assert.True(first.SequenceEqual(second), $"{where}: {table.Name} differs.\nexpected: {string.Join(" ", first)}\nactual:   {string.Join(" ", second)}");
        }

        var (left, right) = (Output(expected), Output(actual));
        foreach (var property in left.GetType().GetProperties())
        {
            var (a, b) = (property.GetValue(left)!, property.GetValue(right)!);
            if (a is ReadOnlyMemory<byte> bytes) Assert.True(bytes.Span.SequenceEqual(((ReadOnlyMemory<byte>)b).Span), $"{where}: the bytes of {property.Name} differ.{Difference(bytes.Span, ((ReadOnlyMemory<byte>)b).Span)}");
            else Assert.True(Unknown(a).SequenceEqual(Unknown(b)), $"{where}: the unknown sets of {property.Name} differ.");
        }

        static object Output(object result) => result.GetType().GetProperty("Output")!.GetValue(result)!;
        static IEnumerable<Cells> Unknown(object table) =>
            ((System.Collections.IEnumerable)table.GetType().GetProperty("Unknown")!.GetValue(table)!)
            .Cast<object>().Select(Cell).Cast<Cells>().Select(c => new Cells(c.Items[..^1]));
    }

    /// <summary>Where two runs of bytes begin to differ, and what follows in each.</summary>
    static string Difference(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> actual)
    {
        var at = expected.CommonPrefixLength(actual);
        return $"\nfrom byte {at} of {expected.Length} and {actual.Length}\nexpected: {System.Convert.ToHexString(expected[at..][..Math.Min(40, expected.Length - at)])}\nactual:   {System.Convert.ToHexString(actual[at..][..Math.Min(40, actual.Length - at)])}";
    }

    /// <summary>
    /// Runs a pipeline as a host would, which lets a device run the solved form, and requires the same outputs.
    /// </summary>
    public static void SameSolved(Type pipeline, object input, object expected, Device device, string where)
    {
        object result;
        object? status;
        var (options, more) = ((RunOptions?)null, 0);
        do
        {
            result = pipeline.GetMethod("Run")!.Invoke(null, [input, device, options])!;
            status = result.GetType().GetProperty("Status")!.GetValue(result);
            if (RunStatus.NeedsMoreRoom.Equals(status)) options = new() { Memory = More(result) };
        }
        while (RunStatus.NeedsMoreRounds.Equals(status) || (RunStatus.NeedsMoreRoom.Equals(status) && more++ < 8));

        Assert.True(RunStatus.Done.Equals(status), $"{where}, solved: {status} {result.GetType().GetProperty("Problem")!.GetValue(result)}");
        var (left, right) = (expected.GetType().GetProperty("Output")!.GetValue(expected)!, result.GetType().GetProperty("Output")!.GetValue(result)!);
        foreach (var property in left.GetType().GetProperties())
        {
            var (a, b) = (property.GetValue(left)!, property.GetValue(right)!);
            if (a is ReadOnlyMemory<byte> bytes)
            {
                Assert.True(bytes.Span.SequenceEqual(((ReadOnlyMemory<byte>)b).Span), $"{where}, solved: the bytes of {property.Name} differ.{Difference(bytes.Span, ((ReadOnlyMemory<byte>)b).Span)}");
                continue;
            }

            foreach (var part in (string[])["", "Unknown"])
            {
                var (first, second) = (Rows(a, part), Rows(b, part));
                Assert.True(first.SequenceEqual(second), $"{where}, solved: {property.Name} {part} differs.\nexpected: {string.Join(" ", first)}\nactual:   {string.Join(" ", second)}");
            }
        }

        static List<Cells> Rows(object table, string part) =>
            [.. ((System.Collections.IEnumerable)(part == "" ? table : table.GetType().GetProperty(part)!.GetValue(table)!)).Cast<object>().Select(Cell).Cast<Cells>()
                .Select(c => part == "" ? c : new Cells(c.Items[..^1]))];
    }

    static List<Cells> Captured(object result, Assembly assembly, string table)
    {
        var type = table == "byte" ? typeof(byte) : assembly.GetType(table) ?? throw new InvalidOperationException(table);
        var rows = (System.Collections.IEnumerable)result.GetType().GetMethod("Table")!.MakeGenericMethod(type).Invoke(result, null)!;
        return [.. rows.Cast<object>().Select(row => Cell(row) as Cells ?? new Cells([Cell(row)]))];
    }

    /// <summary>A scalar value as the plan runner holds it.</summary>
    static object? Cell(object? value)
    {
        switch (value)
        {
            case null or bool or float or double: return value;
            case ulong u: return (long)u;
            case Enum e: return Cell(System.Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType())));
            case IConvertible n: return n.ToInt64(null);
        }

        var type = value.GetType();
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        if (type.Name == "Ref`1") return System.Convert.ToInt64(type.GetProperty("Index", Any)!.GetValue(value));
        if (type.Name == "Range`1")
            return new Span(System.Convert.ToInt64(type.GetProperty("Start", Any)!.GetValue(value)), System.Convert.ToInt64(type.GetProperty("Count", Any)!.GetValue(value)));
        var constructor = type.GetConstructors().MaxBy(c => c.GetParameters().Length)!;
        return new Cells([.. constructor.GetParameters().Select(p => Cell(type.GetProperty(p.Name!)!.GetValue(value)))]);
    }
}
