using System.Text;
using Canopy.Cpu;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy;

/// <summary>What a pipeline runs on.</summary>
public abstract class Device
{
    private protected Device()
    {
    }

    /// <summary>
    /// One processor core, running the rules as the C# they are written in. In a browser that C# is run by Mono, which converts
    /// some numbers otherwise than .NET does. A rule with such a conversion is built a second time with the conversions made as .NET
    /// makes them, and that copy runs there, so scalar gives the same bytes everywhere.
    /// </summary>
    public static Device Scalar { get; } = new ScalarDevice();

    /// <summary>Every processor core, running generated C# over whole columns.</summary>
    public static Device Cores { get; } = OnCores(Environment.ProcessorCount);

    /// <summary>One processor core, running the same generated C#.</summary>
    public static Device SingleCore { get; } = OnCores(1);

    public abstract string Name { get; }

    internal virtual bool IsScalar => false;

    /// <summary>Which back end runs it.</summary>
    internal virtual Backend Backend => Backend.Cpu;

    internal Schedule ScheduleOf(ParallelProgram program) => Backend switch
    {
        Backend.WebGpu => program.WebGpuSchedule,
        Backend.Cuda => program.CudaSchedule,
        _ => program.CpuSchedule,
    };

    /// <summary>Whether it runs solved programs. Otherwise it runs rules one by one.</summary>
    internal virtual bool RunsSolutions => false;

    /// <summary>Whether it has everything that a program needs.</summary>
    internal virtual bool Has(ParallelProgram program) => true;

    /// <summary>Some of the processor's cores.</summary>
    public static Device OnCores(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        return new CpuDevice(new(count, Grain: 4096));
    }

    internal abstract DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options);

    /// <summary>The same without blocking. Only a graphics card in a browser has to wait for another that way.</summary>
    internal virtual ValueTask<DeviceResult> RunAsync(ParallelProgram program, InputColumns input, RunOptions options) => new(Run(program, input, options));

    /// <summary>Translates a program's kernels for the device, and says how long it took. Processors run what is built.</summary>
    internal virtual TimeSpan Prepare(ParallelProgram program) => default;

    internal virtual ValueTask<TimeSpan> PrepareAsync(ParallelProgram program) => new(Prepare(program));

    /// <summary>What preparing is expected to take before the next run of a program. Zero if it is prepared.</summary>
    internal virtual TimeSpan ExpectedPreparation(ParallelProgram program) => default;

    sealed class ScalarDevice : Device
    {
        public override string Name => "scalar";

        internal override bool IsScalar => true;

        internal override DeviceResult Run(ParallelProgram program, InputColumns input, RunOptions options) =>
            throw new InvalidOperationException("Scalar runs rules, not schedules.");
    }
}

enum Backend { Cpu, WebGpu, Cuda }

/// <summary>How a pipeline is run. Nothing here changes a result.</summary>
public sealed record RunOptions
{
    /// <summary>
    /// The most memory, in bytes, that the run's tables and outputs may take together. If it is not given, processors have
    /// no limit, and a graphics card takes at most 128 MiB, which is what every browser provides.
    /// </summary>
    public long? Memory { get; init; }

    /// <summary>
    /// What a run on a graphics card is known to need, in bytes: the <c>MemoryNeeded</c> of a run that was done with the same input. The run
    /// begins with a quarter more than that, or up to 128 MiB if that much makes it faster, though with no more than <see cref="Memory"/> allows, instead of with a guess from the size of its
    /// input, so that it need not begin again. It changes only how often a run begins again, never what comes out. A processor takes no
    /// notice of it.
    /// </summary>
    public long? StartingMemory { get; init; }

    /// <summary>
    /// The most rows that a table of the input has in this run and in others like it, if the caller fixes that. What depends on how large an
    /// input is, such as how many rounds a graphics card is given for a loop, is then worked out from it before the run, and is the same for
    /// every input up to that size, so that what was prepared for one serves them all. If it is not given, the longest table says it. An input
    /// that is longer is refused.
    /// </summary>
    public long? InputSize { get; init; }

    /// <summary>What a chain of runs has found out so far. Only a result's <see cref="RunResult{O}.Next"/> has any.</summary>
    internal Tried Tried { get; init; } = Tried.Nothing;

    /// <summary>Runs the rules one step at a time, as they were before they were solved. For debugging and comparison.</summary>
    public bool Unsolved { get; init; }

    /// <summary>Keeps every table, so that <see cref="RunResult{O}.Table{T}"/> can show it.</summary>
    public bool Capture { get; init; }

    /// <summary>
    /// Takes the time of each rule, for <see cref="RunResult{O}.Costs"/>, and of the computation. That is not free: a graphics card
    /// then does the work of each rule by itself.
    /// </summary>
    public bool TimeRules { get; init; }

    /// <summary>Records which rule and rows produced each fact, for <see cref="RunResult{O}.Why{T}"/>.</summary>
    public bool Why { get; init; }
}

/// <summary>The ways a run can finish. Only <see cref="Done"/> gives outputs.</summary>
public enum RunStatus
{
    Done,

    /// <summary>Memory ran out.</summary>
    NeedsMoreRoom,

    /// <summary>A repeat was still producing facts when its recorded rounds ran out.</summary>
    NeedsMoreRounds,

    /// <summary>The device failed or was taken away.</summary>
    DeviceLost,

    /// <summary>The rules broke a promise.</summary>
    Defect,
}

/// <summary>
/// What one rule cost. Work that is for no rule by itself, such as combining a fact's rows, is listed by the name of its repeat or
/// fact, which has a space in it.
/// </summary>
/// <param name="Rule">The rule's name.</param>
/// <param name="Rows">
/// The rows it produced, over every round. A solved program does not count what it has solved away or does at once. Reading the report of such a
/// run has the rules run unsolved once, to count them.
/// </param>
/// <param name="Rounds">How many times it ran.</param>
/// <param name="Time">The time it took, over every round. A rule that is one with others shares theirs, and has none of its own.</param>
public sealed record RuleCost(string Rule, long Rows, int Rounds, TimeSpan Time)
{
    /// <summary>How many states a tree or a sequence of the rule has. They multiply the work of finding what is carried.</summary>
    public int States { get; init; } = 1;

    /// <summary>The bytes that its rows took.</summary>
    public long Memory { get; init; }

    /// <summary>The operation it became part of. Rules with the same one are a single operation.</summary>
    public string Operation { get; init; } = "";
}

/// <summary>
/// A finished run. Whoever is done with its outputs may dispose of it: the next run on the same device then has their memory, which takes longer to get anew than many rules take. Without that the
/// garbage collector finds it like any other.
/// </summary>
public sealed class RunResult<O> : IDisposable where O : class
{
    readonly Store? store;
    readonly RunOptions options;
    readonly IReadOnlyList<RuleCost> costs;

    internal RunResult(
        RunStatus status, O? output, string? problem, long memory, IReadOnlyList<RuleCost> costs, Store? store,
        RunOptions options)
    {
        (Status, Output, Problem, MemoryNeeded, this.costs) = (status, output, problem, memory, costs);
        (this.store, this.options) = (store, options);
    }

    /// <summary>What a finished run took, for estimates of others.</summary>
    internal Measurement? Measurement { get; set; }

    /// <summary>The store that knows why facts hold.</summary>
    internal Store? Reasons { get => field ?? store; init; }

    public RunStatus Status { get; }

    /// <summary>The outputs, when the run is <see cref="RunStatus.Done"/>. Once the result is disposed of, their tables have no rows.</summary>
    public O? Output { get; }

    /// <summary>Gives the memory of the outputs back to the device, if it uses it again.</summary>
    internal Action? GiveBack { private get; set; }

    public void Dispose()
    {
        GiveBack?.Invoke();
        GiveBack = null;
    }

    /// <summary>What went wrong, when something did.</summary>
    public string? Problem { get; }

    /// <summary>The memory the run needs, as far as it is known.</summary>
    public long MemoryNeeded { get; }

    /// <summary>
    /// The options for the next run of the same rules, which carry what this one found out. Canopy itself remembers nothing from run to run.
    /// After a run that is <see cref="RunStatus.Done"/>, another with inputs of about the same size begins with the memory that this one
    /// needed. After one that needs more rounds or more room, these give it more. Null if a run with other options would end the same way:
    /// if the device cannot hold it, or has failed, or if only more <see cref="RunOptions.Memory"/> from the caller helps.
    /// </summary>
    public RunOptions? Next { get; internal init; }

    /// <summary>
    /// Set with <see cref="RunStatus.NeedsMoreRoom"/> when this device cannot hold the run, whatever the host allows. Running it again
    /// there is of no use as long as the device's memory is as it is: a card that others have since given back may hold it.
    /// </summary>
    public bool IsBeyondDevice { get; internal init; }

    /// <summary>
    /// The time from the first step to the last, without moving inputs and outputs. Zero if the device cannot tell, and on WebGPU
    /// without <see cref="RunOptions.TimeRules"/>.
    /// </summary>
    public TimeSpan Computation { get; internal init; }

    /// <summary>
    /// How long kernels were translated for the device before this run could use them. Zero once they are, and on processors.
    /// </summary>
    public TimeSpan Preparation { get; internal init; }

    /// <summary>
    /// What each rule cost. In a solved program, a rule whose facts were solved away has no time of its own, and its
    /// <see cref="RuleCost.Operation"/> says what took it in.
    /// </summary>
    public IReadOnlyList<RuleCost> Costs => field ??= FindCosts is null ? costs : FindCosts(costs);

    /// <summary>Completes what the run counted, if anyone asks.</summary>
    internal Func<IReadOnlyList<RuleCost>, IReadOnlyList<RuleCost>>? FindCosts { get; set; }

    /// <summary>
    /// The operations the run was made of, and how close each is to the least work that could do it. Empty for scalar, which
    /// runs the rules as they are written.
    /// </summary>
    public IReadOnlyList<Operation> Operations => field ??= FindOperations?.Invoke() ?? [];

    /// <summary>Finds the operations if anyone asks for them.</summary>
    internal Func<IReadOnlyList<Operation>>? FindOperations { get; init; }

    /// <summary>The rows of any table of the run. Needs <see cref="RunOptions.Capture"/>.</summary>
    public IReadOnlyList<T> Table<T>() where T : struct =>
        options.Capture && store is not null
            ? store.Rows<T>().List
            : throw new InvalidOperationException("The run finished without capturing its tables.");

    /// <summary>Why a fact holds, or null if it does not. Needs <see cref="RunOptions.Why"/>.</summary>
    public Reason? Why<T>(T fact) where T : struct, ITable<T>
    {
        if (!options.Why || Reasons is null)
            throw new InvalidOperationException("The run finished without recording why its facts hold.");
        var facts = Reasons.Facts<T>();
        if (ReferenceEquals(Reasons, store)) return facts.IndexOf(fact) is >= 0 and var known ? new Reason(facts, known) : null;

        // Another run holds the reasons. The same fact has the same place in every run.
        var index = store!.Facts<T>().IndexOf(fact);
        return index >= 0 ? new Reason(facts, index) : null;
    }
}

/// <summary>A row, the rule that produced it, and the rows that rule used.</summary>
public sealed class Reason
{
    readonly StoredRows rows;
    readonly int index;

    internal Reason(StoredRows rows, int index) => (this.rows, this.index) = (rows, index);

    public string Row => rows.Text(index);

    /// <summary>The rule, or null for a row of the input.</summary>
    public string? Rule => rows.Producer(index)?.Rule;

    public IReadOnlyList<Reason> From =>
        rows.Producer(index)?.Evidence is { } evidence ? [.. evidence.Rows().Select(row => new Reason(row.Rows, row.Index))] : [];

    /// <summary>The whole explanation, one row to a line. Each row is explained once.</summary>
    public override string ToString()
    {
        var text = new StringBuilder();
        var explained = new HashSet<(StoredRows, int)>();
        var waiting = new Stack<(Reason, int)>([(this, 0)]);
        while (waiting.TryPop(out var next))
        {
            var (reason, depth) = next;
            text.Append(' ', depth * 2).Append(reason.Row);
            if (reason.Rule is { } rule) text.Append(" by ").Append(rule);
            text.Append('\n');
            if (!explained.Add((reason.rows, reason.index))) continue;
            foreach (var from in reason.From.Reverse()) waiting.Push((from, depth + 1));
        }

        return text.ToString();
    }
}

/// <summary>A table of facts that a pipeline produced, in the order of its columns.</summary>
public sealed class ResultTable<T> : IReadOnlyList<T> where T : struct, ITable<T>
{
    readonly FactRows<T> facts;

    internal ResultTable(FactRows<T> facts) => this.facts = facts;

    public int Count => facts.Count;

    public T this[int index] => facts[index];

    /// <summary>
    /// For sets: one row for each set that is unknown. Its key says which, and its last column has no meaning.
    /// </summary>
    public IReadOnlyList<T> Unknown => facts.Unknown;

    public IEnumerator<T> GetEnumerator()
    {
        for (var i = 0; i < facts.Count; i++) yield return facts[i];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
