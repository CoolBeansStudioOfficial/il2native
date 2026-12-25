using System.ComponentModel;
using System.Diagnostics;

namespace Canopy.Scalar;

/// <summary>Runs a pipeline's rules as written, in an order the generated code gives.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ScalarRun
{
    readonly Store store;
    readonly Dictionary<string, RuleCost> costs = [];
    readonly Dictionary<string, byte[]> written = [];
    string rule = "";
    bool changed;

    readonly bool isTimed;

    ScalarRun(Store store, bool isTimed) => (this.store, this.isTimed) = (store, isTimed);

    /// <summary>Runs a schedule from an input to its outputs.</summary>
    public static RunResult<O> Execute<O>(
        Input input, RunOptions? options, Action<ScalarRun> schedule, Func<Results, O> output) where O : class
    {
        options ??= new();
        var store = new Store { Allowance = options.Memory ?? long.MaxValue, Reads = options.Why ? [] : null };
        var run = new ScalarRun(store, options.TimeRules);
        try
        {
            input.CopyTo(store);
            schedule(run);
            return new(RunStatus.Done, output(new(store, run.written)), null, store.Most, [.. run.costs.Values], store, options);
        }
        catch (RunStopped stopped)
        {
            return new(stopped.Status, null, stopped.Message, store.Most, [.. run.costs.Values], null, options);
        }
    }

    /// <summary>Makes an empty table of facts.</summary>
    public void Declare<T>() where T : struct, ITable<T> => store.Add(new FactRows<T>(T.Info, store));

    /// <summary>Says which column of <typeparamref name="O"/> divides <typeparamref name="T"/> into sequences.</summary>
    public void Divide<T, O>(Func<O, Range<T>> range) where T : struct where O : struct =>
        store.Divide(() => store.Rows<O>().List.Select(range));

    /// <summary>A table to give to a rule.</summary>
    public Table<T> Table<T>() where T : struct => new(store, store.Rows<T>());

    /// <summary>Runs one rule once.</summary>
    public void Rule(string name, Action<ScalarRun> body)
    {
        rule = name;
        var cost = costs.GetValueOrDefault(name) ?? new(name, 0, 0, default) { Operation = name };
        costs[name] = cost with { Rounds = cost.Rounds + 1 };
        var start = isTimed ? Stopwatch.GetTimestamp() : 0;
        body(this);
        store.LetGo();
        if (isTimed) costs[name] = costs[name] with { Time = cost.Time + Stopwatch.GetElapsedTime(start) };
    }

    /// <summary>Runs rules until none of them adds anything.</summary>
    public void Repeat(params ReadOnlySpan<(string Name, Action<ScalarRun> Body)> rules)
    {
        do
        {
            changed = false;
            foreach (var (name, body) in rules) Rule(name, body);
        }
        while (changed);
    }

    /// <summary>Takes the facts a rule produced. The rule has read everything it reads before any is added.</summary>
    public void Emit<T>(Facts<T> facts) where T : struct, ITable<T>
    {
        var produced = new List<Item<T>>();
        foreach (var item in facts.Items())
        {
            store.Hold<T>();
            produced.Add(item);
        }

        costs[rule] = costs[rule] with { Rows = costs[rule].Rows + produced.Count };
        var table = store.Facts<T>();
        foreach (var (fact, evidence) in produced)
            changed |= table.Add(fact, store.Reads is null ? null : new(rule, evidence));
    }

    /// <summary>Takes the bytes a rule wrote.</summary>
    public void Emit(Bytes bytes)
    {
        var made = bytes.ToArray(store.Charge);
        written.Add(rule, made);
        costs[rule] = costs[rule] with { Memory = made.Length };
    }

    /// <summary>For generated code: the rows of a fact, to be given to <see cref="Settle"/>.</summary>
    public object Rows<T>() where T : struct, ITable<T> => store.Facts<T>();

    /// <summary>
    /// Gives the rows that a repeat made their final places: by how deep they are nested, and then by their columns.
    /// </summary>
    /// <param name="growing">Every fact of the repeat.</param>
    public void Settle(params ReadOnlySpan<object> growing)
    {
        var tables = growing.ToArray().Cast<GrowingRows>().ToList();
        var places = tables.Where(t => t.Nesting > 0).ToDictionary(t => t.Type, t => t.NewPlaces());
        var importer = new Importer(store, places);
        for (var depth = 0; depth <= tables.Max(t => t.Nesting); depth++)
            foreach (var table in tables.Where(t => t.Nesting > 0))
                table.PlaceRows(depth, places[table.Type], importer);
        foreach (var table in tables) table.Settle(places.GetValueOrDefault(table.Type), importer);
    }

    /// <summary>Ends the last rule that produces a fact.</summary>
    public void Finish<T>() where T : struct, ITable<T> => store.Facts<T>().Finish();
}
