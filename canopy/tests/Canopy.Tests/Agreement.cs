using Canopy;
using System.Linq.Expressions;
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
        var (result, status, problem) = Finished(pipeline, input, device, new() { Capture = true });
        Assert.True(status == RunStatus.Done, $"{device.Name}: {status} {problem}");
        return result;
    }

    /// <summary>The most runs of a pipeline before a test gives up. A card that others fill is asked for less many times.</summary>
    const int MostRuns = 24;

    /// <summary>Runs a pipeline until a run is done or nothing is left that could help it.</summary>
    static (object Result, RunStatus Status, string? Problem) Finished(Type pipeline, object input, Device device, RunOptions options)
    {
        for (var runs = 1; ; runs++)
        {
            var (result, status, problem) = Once(pipeline, input, device, options);
            if (runs == MostRuns || status is not (RunStatus.NeedsMoreRounds or RunStatus.NeedsMoreRoom) || Again(result, device, options) is not { } next) return (result, status, problem);
            options = next;
        }
    }

    static (object Result, RunStatus Status, string? Problem) Once(Type pipeline, object input, Device device, RunOptions options)
    {
        var result = pipeline.GetMethod("Run")!.Invoke(null, [input, device, options])!;
        return (result, (RunStatus)result.GetType().GetProperty("Status")!.GetValue(result)!, (string?)result.GetType().GetProperty("Problem")!.GetValue(result));
    }

    static RunOptions? Next(object result) => (RunOptions?)result.GetType().GetProperty("Next")!.GetValue(result);

    /// <summary>
    /// The options for the next run after one that was not done: what the run says, or more memory where it had all that it was allowed. A card
    /// that tests let see the heap through narrow windows has less than it could, so one that cannot hold a run with those gets windows of
    /// twice the width, as often as it takes.
    /// </summary>
    static RunOptions? Again(object result, Device device, RunOptions options)
    {
        if (Next(result) is { } next) return next;
        var needed = (long)result.GetType().GetProperty("MemoryNeeded")!.GetValue(result)!;
        var allowed = new RunOptions { Capture = options.Capture, Unsolved = options.Unsolved, Memory = Math.Max(2 * needed, options.Memory ?? 0) };
        if (!true.Equals(result.GetType().GetProperty("IsBeyondDevice")!.GetValue(result))) return allowed;
        if (device is not Canopy.WebGpu.GpuDevice card || card.WindowBits >= Canopy.WebGpu.GpuBounds.Usual(card.IsDedicated).WindowBits) return null;
        card.WindowBits++;
        return allowed;
    }

    /// <summary>Runs a pipeline with as many rounds as it needs, keeping every table, and no other run if it lacks room.</summary>
    public static (object Result, RunStatus Status, string? Problem) TryRun(Type pipeline, object input, Device device, long? memory = null, bool mayLack = false)
    {
        var options = new RunOptions { Capture = true, Memory = memory };
        while (true)
        {
            var (result, status, problem) = Once(pipeline, input, device, options);
            if (!(status == RunStatus.NeedsMoreRounds || (mayLack && status == RunStatus.NeedsMoreRoom)) || Next(result) is not { } next) return (result, status, problem);
            options = next;
        }
    }

    /// <summary>Requires that two devices gave the same tables, sets and bytes.</summary>
    public static void Same(Type pipeline, object expected, object actual, string where)
    {
        var plan = PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!);
        foreach (var table in plan.Contents.Tables)
        {
            SameRows(Table(expected, pipeline.Assembly, table.Name), Table(actual, pipeline.Assembly, table.Name), where, table.Name);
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
        var (result, status, problem) = Finished(pipeline, input, device, new());
        Assert.True(status == RunStatus.Done, $"{where}, solved: {status} {problem}");
        var (left, right) = (expected.GetType().GetProperty("Output")!.GetValue(expected)!, result.GetType().GetProperty("Output")!.GetValue(result)!);
        foreach (var property in left.GetType().GetProperties())
        {
            var (a, b) = (property.GetValue(left)!, property.GetValue(right)!);
            if (a is ReadOnlyMemory<byte> bytes)
            {
                Assert.True(bytes.Span.SequenceEqual(((ReadOnlyMemory<byte>)b).Span), $"{where}, solved: the bytes of {property.Name} differ.{Difference(bytes.Span, ((ReadOnlyMemory<byte>)b).Span)}");
                continue;
            }

            SameRows((System.Collections.IEnumerable)a, (System.Collections.IEnumerable)b, $"{where}, solved", property.Name);
            SameRows(Unknown(a), Unknown(b), $"{where}, solved", $"{property.Name} Unknown");
        }

        static IEnumerable<Cells> Unknown(object table) =>
            ((System.Collections.IEnumerable)table.GetType().GetProperty("Unknown")!.GetValue(table)!).Cast<object>().Select(Cell).Cast<Cells>().Select(c => new Cells(c.Items[..^1]));
    }

    /// <summary>
    /// Requires the same rows in the same order. A random program can have millions, so they are looked at one after another, and only written out,
    /// from a little before the first that differs, if one does.
    /// </summary>
    static void SameRows(System.Collections.IEnumerable expected, System.Collections.IEnumerable actual, string where, string name)
    {
        var (first, second) = (expected.Cast<object>(), actual.Cast<object>());
        using var a = first.GetEnumerator();
        using var b = second.GetEnumerator();
        Func<object, object, bool>? alike = null;
        for (var row = 0; ; row++)
        {
            var (hasExpected, hasActual) = (a.MoveNext(), b.MoveNext());
            if (!hasExpected && !hasActual) return;
            if (hasExpected && hasActual && ((alike ??= Alike(a.Current.GetType()))(a.Current, b.Current) || Equals(Cell(a.Current), Cell(b.Current)))) continue;
            var from = Math.Max(0, row - 20);
            Assert.Fail($"{where}: {name} differs in row {row} of {first.Count()} and {second.Count()}.\nfrom row {from}\nexpected: {Some(first)}\nactual:   {Some(second)}");

            string Some(IEnumerable<object> rows) => string.Join(" ", rows.Skip(from).Take(200).Select(Cell));
        }
    }

    /// <summary>
    /// Whether two rows of a type have the same numbers, as <see cref="Cell"/> has them, but translated once and not found out for each row. References are
    /// the same if they are to rows with the same number, although each run has tables of its own.
    /// </summary>
    static Func<object, object, bool> Alike(Type rows)
    {
        if (!rows.IsValueType) return Equals;
        var (first, second) = (Expression.Parameter(typeof(object)), Expression.Parameter(typeof(object)));
        return Expression.Lambda<Func<object, object, bool>>(Same(Expression.Convert(first, rows), Expression.Convert(second, rows)), first, second).Compile();

        static Expression Same(Expression a, Expression b)
        {
            var type = a.Type;
            if (type is { IsGenericType: true, Name: "Ref`1" or "Range`1" })
            {
                var none = Expression.Constant(null, type);
                return Expression.Condition(
                    Expression.OrElse(Expression.ReferenceEqual(a, none), Expression.ReferenceEqual(b, none)),
                    Expression.ReferenceEqual(a, b),
                    type.Name == "Ref`1" ? Of("Index") : Expression.AndAlso(Of("Start"), Of("Count")));
            }

            if (Nullable.GetUnderlyingType(type) is not null)
                return Expression.Condition(
                    Expression.AndAlso(Expression.Property(a, "HasValue"), Expression.Property(b, "HasValue")),
                    Same(Expression.Property(a, "Value"), Expression.Property(b, "Value")),
                    Expression.Equal(Expression.Property(a, "HasValue"), Expression.Property(b, "HasValue")));
            if (type.IsPrimitive || type.IsEnum) return Expression.Call(a, type.GetMethod("Equals", [typeof(object)])!, Expression.Convert(b, typeof(object)));
            return type.GetConstructors().MaxBy(c => c.GetParameters().Length)!.GetParameters()
                .Aggregate((Expression)Expression.Constant(true), (all, p) => Expression.AndAlso(all, Same(Expression.Property(a, p.Name!), Expression.Property(b, p.Name!))));

            Expression Of(string name)
            {
                var number = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
                return Expression.Equal(Expression.Property(a, number), Expression.Property(b, number));
            }
        }
    }

    static List<Cells> Captured(object result, Assembly assembly, string table) =>
        [.. Table(result, assembly, table).Cast<object>().Select(row => Cell(row) as Cells ?? new Cells([Cell(row)]))];

    static System.Collections.IEnumerable Table(object result, Assembly assembly, string table)
    {
        var type = table == "byte" ? typeof(byte) : assembly.GetType(table) ?? throw new InvalidOperationException(table);
        return (System.Collections.IEnumerable)result.GetType().GetMethod("Table")!.MakeGenericMethod(type).Invoke(result, null)!;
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
