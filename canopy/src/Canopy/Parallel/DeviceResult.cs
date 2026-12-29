using System.ComponentModel;
using System.Diagnostics;
using Canopy.Scalar;

namespace Canopy.Parallel;

/// <summary>The columns of a finished table.</summary>
/// <param name="Rows">How many rows it has. A column may be longer.</param>
/// <param name="Columns">Null for one that only says of each row which it is.</param>
sealed record FinishedColumns(int Rows, Array?[] Columns)
{
    /// <summary>A column as an array that is as long as there are rows, whatever it is kept as.</summary>
    public Array this[int column] => Columns[column] switch
    {
        null => Enumerable.Range(0, Rows).ToArray(),
        int[] narrow when narrow.Length > Rows => narrow[..Rows],
        long[] wide when wide.Length > Rows => wide[..Rows],
        { } whole => whole,
    };

    readonly List<ColumnSet> seenAs = [];

    /// <summary>These columns as the rows of a type have them.</summary>
    public ColumnSet As(string kinds, Store store)
    {
        ObjectDisposedException.ThrowIf(isReleased, typeof(RunResult<>));
        var set = new ColumnSet(kinds, Rows, store, Columns);
        lock (seenAs) seenAs.Add(set);
        return set;
    }

    bool isReleased;

    /// <summary>Whoever looks at these from now on finds no rows. The columns are for others.</summary>
    public IEnumerable<Array> Release()
    {
        isReleased = true;
        lock (seenAs)
            foreach (var set in seenAs) set.Release();
        return Columns.OfType<Array>();
    }
}

/// <summary>What a parallel back end gives back.</summary>
sealed record DeviceResult(RunStatus Status, string? Problem, long Memory, IReadOnlyList<RuleCost> Costs)
{
    /// <summary>For <see cref="RunStatus.NeedsMoreRoom"/>: the device can never hold the run.</summary>
    public bool IsBeyondDevice { get; init; }

    /// <summary>The options for the next run, if there are any with which it would not end the same way.</summary>
    public RunOptions? Next { get; init; }

    /// <summary>The columns of each fact in the schedule, or null for those nobody asked for.</summary>
    public IReadOnlyList<FinishedColumns?> Facts { get; init; } = [];

    /// <summary>The keys of each fact's unknown sets.</summary>
    public IReadOnlyList<FinishedColumns?> Unknown { get; init; } = [];

    /// <summary>Takes a column that nobody looks at any more, to use its memory again. Null if the device has no use for that.</summary>
    public Action<Array>? TakesBack { get; init; }

    /// <summary>Gives back all columns, but for those of the input.</summary>
    public void GiveBack(InputColumns input)
    {
        HashSet<Array> others = new(input.Tables.SelectMany(t => Enumerable.Range(0, t.Count).Select(c => t[c])), ReferenceEqualityComparer.Instance);
        foreach (var facts in Facts.Concat(Unknown))
            foreach (var column in facts?.Release() ?? [])
                if (others.Add(column)) TakesBack?.Invoke(column);
    }

    /// <summary>The time from the first step to the last.</summary>
    public TimeSpan Computation { get; init; }

    public TimeSpan Preparation { get; init; }

    public IReadOnlyDictionary<string, byte[]> Written { get; init; } = new Dictionary<string, byte[]>();
}

/// <summary>Gives the columns of a finished run as tables. A row is made only when it is looked at.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class FinishedTables
{
    readonly Dictionary<Type, Lazy<StoredRows>> tables = [];
    readonly Store store;
    readonly InputColumns input;
    readonly DeviceResult result;

    internal FinishedTables(Store store, InputColumns input, DeviceResult result) =>
        (this.store, this.input, this.result) = (store, input, result);

    internal IReadOnlyDictionary<Type, Lazy<StoredRows>> Tables => tables;

    /// <summary>A table of the input, by its position among those that are not bytes.</summary>
    public void Input<T>(int position) where T : struct, ITable<T> => tables.Add(typeof(T), new(() =>
    {
        var source = input.Tables[position];
        return new Rows<T>(T.Info, new(T.Info.Columns, source.Rows, store, [.. Enumerable.Range(0, source.Count).Select(c => source[c])]));
    }));

    public void Bytes() => tables.Add(typeof(byte), new(() =>
    {
        var rows = new Rows<byte>(new() { Name = "byte", RowSize = 1, Import = (value, _) => value });
        rows.List.AddRange(input.Bytes!);
        return rows;
    }));

    /// <summary>A fact, by its position in the schedule.</summary>
    public void Fact<T>(int position) where T : struct, ITable<T> => tables.Add(typeof(T), new(() =>
    {
        if (result.Facts[position] is not { } columns)
            throw new InvalidOperationException($"{typeof(T).Name} is not an output, and the run finished without capturing its tables.");
        return new FactRows<T>(T.Info, store, columns.As(T.Info.Columns, store), result.Unknown[position]?.As(T.Info.Columns, store));
    }));
}

/// <summary>Runs a pipeline on whatever device the host chose.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PipelineRun
{
    /// <param name="program">What runs it step by step. It is large, so it is only made if it is needed.</param>
    /// <param name="solution">The same for its solution, if there is one.</param>
    public static RunResult<O> Execute<O>(
        Input input, Device device, RunOptions? options, Action<ScalarRun> scalar, Func<ParallelProgram> program, Func<ParallelProgram>? solution,
        Func<Results, O> output) where O : class
    {
        var started = Start(input, device, ref options, scalar, program, output, out var columns, out var start);
        if (started is not null) return started;
        // Looking at every table needs the form that has all of them.
        var chosen = Chosen(device, options!, program, solution, columns!);
        return Finish(input, device, options!, scalar, program, output, columns!, chosen, device.Run(chosen, columns!, options!), start);
    }

    /// <summary>The same without blocking.</summary>
    public static async ValueTask<RunResult<O>> ExecuteAsync<O>(
        Input input, Device device, RunOptions? options, Action<ScalarRun> scalar, Func<ParallelProgram> program, Func<ParallelProgram>? solution,
        Func<Results, O> output) where O : class
    {
        var started = Start(input, device, ref options, scalar, program, output, out var columns, out var start);
        if (started is not null) return started;
        var chosen = Chosen(device, options!, program, solution, columns!);
        return Finish(input, device, options!, scalar, program, output, columns!, chosen, await device.RunAsync(chosen, columns!, options!), start);
    }

    /// <summary>Scalar's whole run, or the columns that a device is given.</summary>
    static RunResult<O>? Start<O>(
        Input input, Device device, ref RunOptions? options, Action<ScalarRun> scalar, Func<ParallelProgram> program, Func<Results, O> output, out InputColumns? columns, out long start) where O : class
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(device);
        options ??= new();
        start = Stopwatch.GetTimestamp();
        columns = null;
        if (device.IsScalar)
        {
            var plain = ScalarRun.Execute(input, options, scalar, output);
            plain.Measurement = Measured(plain.Status, device, input.ToColumns(1), Stopwatch.GetElapsedTime(start), plain.MemoryNeeded);
            plain.FindCosts = costs => Completed(costs, program().CpuSchedule);
            return plain;
        }

        columns = input.ToColumns(device == Device.SingleCore ? 1 : Environment.ProcessorCount);
        if (options.InputSize is { } size && columns.Tables.Select(t => t.Rows).Append(columns.Bytes?.Length ?? 0).Max() is var longest && longest > size)
            throw new ArgumentException($"A table of the input has {longest} rows, and the options say that none has more than {size}.", nameof(options));
        return null;
    }

    static RunResult<O> Finish<O>(
        Input input, Device device, RunOptions options, Action<ScalarRun> scalar, Func<ParallelProgram> program, Func<Results, O> output, InputColumns columns, ParallelProgram chosen,
        DeviceResult result, long start) where O : class
    {
        if (result.Status != RunStatus.Done)
            return new(result.Status, null, result.Problem, result.Memory, result.Costs, null, options)
            {
                IsBeyondDevice = result.IsBeyondDevice,
                Next = result.Next,

                // A run that did not finish counted nothing that is left to count.
                FindCosts = costs => [.. costs.Select(c => c.Rows < 0 ? c with { Rows = 0 } : c)],
                Measurement = Measured(result.Status, device, columns, default, result.Memory),
                Preparation = result.Preparation,
                Computation = result.Computation,
            };
        var store = new Store(run =>
        {
            var tables = new FinishedTables(run, columns, result);
            chosen.Tables(tables);
            return tables.Tables;
        });

        // Devices agree, so scalar can say why their facts hold.
        var reasons = options.Why ? ScalarRun.Execute(input, new() { Why = true }, scalar, _ => "").Reasons : null;
        var made = output(new(store, result.Written));
        return new(RunStatus.Done, made, null, result.Memory, result.Costs, store, options)
        {
            Measurement = Measured(result.Status, device, columns, Stopwatch.GetElapsedTime(start) - result.Preparation, result.Memory),
            GiveBack = result.TakesBack is null ? null : () => result.GiveBack(columns),
            Preparation = result.Preparation,
            Reasons = reasons,
            Next = result.Next ?? options,
            Computation = result.Computation,
            FindCosts = costs => Counted(costs, program, columns, options),
            FindOperations = () => Limits.Of(device.ScheduleOf(chosen), device.Backend),
        };
    }

    // What a run teaches estimates. One without room says how much memory is needed at least, but not how long a run takes.
    static Measurement? Measured(RunStatus status, Device device, InputColumns input, TimeSpan time, long memory) => status switch
    {
        RunStatus.Done => new(device.Name, Estimates.SizeOf(input), time, memory),
        RunStatus.NeedsMoreRoom => new(device.Name, Estimates.SizeOf(input), null, memory),
        _ => null,
    };

    // Section 6 of CANOPY.md: rows of every rule. A solved program does not count what it has solved away or does at once, so whoever
    // reads such a report has the rules run unsolved, and pays for that only then. Devices agree, so the processors' counts are those
    // of any device, and they hold whatever the rules make one by one, also where a browser's card could not be waited for.
    static IReadOnlyList<RuleCost> Counted(IReadOnlyList<RuleCost> costs, Func<ParallelProgram> program, InputColumns input, RunOptions options)
    {
        if (costs.All(c => c.Rows >= 0)) return costs;
        var rules = Device.Cores.Run(program(), input, options with { Unsolved = true, TimeRules = false, Memory = null }).Costs.ToLookup(c => c.Rule);
        return [.. costs.Select(c => c.Rows >= 0 ? c : c with { Rows = rules[c.Rule].Sum(r => r.Rows), Memory = rules[c.Rule].Sum(r => r.Memory) })];
    }

    // Scalar runs the rules as written. How wide their rows are and how many states they have is said by their division.
    static List<RuleCost> Completed(IReadOnlyList<RuleCost> costs, Schedule schedule)
    {
        var places = schedule.Rules.DistinctBy(r => r.Name).ToDictionary(r => r.Name);
        return [.. costs.Select(c => places.TryGetValue(c.Rule, out var place)
            ? c with { States = place.States, Memory = place.Bytes >= 0 ? c.Memory : c.Rows * place.Width }
            : c)];
    }

    static ParallelProgram Chosen(Device device, RunOptions options, Func<ParallelProgram> program, Func<ParallelProgram>? solution, InputColumns input) =>
        !options.Capture && !options.Unsolved && device.RunsSolutions && solution?.Invoke() is { } solved && device.Has(solved) && solved.Assumes.All(a => a.Holds(input)) ? solved : program();

    public static TimeSpan Prepare(Device device, RunOptions? options, Func<ParallelProgram> program, Func<ParallelProgram>? solution)
    {
        var chosen = Prepared(device, options, program, solution);
        return chosen is null ? default : device.Prepare(chosen);
    }

    /// <summary>The same without blocking.</summary>
    public static ValueTask<TimeSpan> PrepareAsync(Device device, RunOptions? options, Func<ParallelProgram> program, Func<ParallelProgram>? solution)
    {
        var chosen = Prepared(device, options, program, solution);
        return chosen is null ? default : device.PrepareAsync(chosen);
    }

    /// <summary>What a run with these options would be given, whatever its input, or nothing for scalar.</summary>
    static ParallelProgram? Prepared(Device device, RunOptions? options, Func<ParallelProgram> program, Func<ParallelProgram>? solution)
    {
        ArgumentNullException.ThrowIfNull(device);
        options ??= new();
        if (device.IsScalar) return null;
        return !options.Capture && !options.Unsolved && device.RunsSolutions && solution?.Invoke() is { } solved && device.Has(solved) ? solved : program();
    }

    /// <summary>Section 5.2 of CANOPY.md: the estimates of the devices that there are, the best first.</summary>
    public static IReadOnlyList<(Device Device, Estimate Estimate)> Rank<O>(Input input, IEnumerable<Device> devices, RunOptions? options, Func<ParallelProgram> program, Func<ParallelProgram>? solution, IEnumerable<RunResult<O>>? past) where O : class
    {
        ArgumentNullException.ThrowIfNull(devices);
        var earlier = past?.ToList();
        return [.. devices
            .Where(d => d.IsScalar || d.Has(program()) || (d.RunsSolutions && solution?.Invoke() is { } solved && d.Has(solved)))
            .Select(d => (Device: d, Estimate: Estimate(input, d, options, program, solution, earlier)))
            .OrderBy(e => e.Estimate.Time)];
    }

    public static Estimate Estimate<O>(Input input, Device device, RunOptions? options, Func<ParallelProgram> program, Func<ParallelProgram>? solution, IEnumerable<RunResult<O>>? past) where O : class
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(device);
        var columns = input.ToColumns(device == Device.SingleCore ? 1 : Environment.ProcessorCount);
        var chosen = Chosen(device, options ?? new(), program, solution, columns);
        var estimate = Estimates.Of(device, device.ScheduleOf(chosen), columns, (past ?? []).Select(p => p.Measurement).OfType<Measurement>());
        return estimate with { Time = estimate.Time + device.ExpectedPreparation(chosen) };
    }
}
