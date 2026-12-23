namespace Canopy.Cuda;

/// <summary>
/// Which functions of a kernel are called, and not written wherever they are used. Calls take time, so usually none is. But a kernel that has all
/// rules of a repeat may use a long function so often that the driver takes seconds to translate it.
/// </summary>
sealed class CudaCalls
{
    /// <summary>From how much on a kernel is long, and how much a function must save. What is counted are operations, names and numbers.</summary>
    const long Long = 40_000, Saved = 2_000;

    /// <summary>How much a call is itself, with what is given and taken back.</summary>
    const long Calling = 25;

    static readonly string[] Computing = ["min", "max", "high", "popc", "clz", "ctz", "read", "acquire", "as_double", "as_float", "as_ulong", "as_uint"];

    readonly CudaText kernel;
    readonly Dictionary<string, bool> alone = [];
    readonly HashSet<string> apart = [];

    /// <summary>The functions that the kernel uses, each after those that it uses itself, and of each its own size and how often it uses others. The kernel's own code comes last.</summary>
    readonly List<(string Name, long Size, Dictionary<string, int> Uses)> all = [];

    /// <summary>The functions that are called, each after those that it calls itself.</summary>
    public IReadOnlyList<CudaFunction> Apart { get; }

    public CudaCalls(CudaText kernel)
    {
        this.kernel = kernel;
        Add("", kernel.Main);
        var size = Sizes()[""];

        // The one that saves most goes first. What it uses itself is there less often after that.
        while (size >= Long)
        {
            var (sizes, sites) = (Sizes(), Sites());
            var (name, saved) = sites.Where(u => !apart.Contains(u.Key) && u.Key != "" && IsAlone(kernel.Functions[u.Key])).Select(u => (u.Key, Saved: (u.Value - 1) * sizes[u.Key] - u.Value * Calling)).OrderByDescending(u => u.Saved).FirstOrDefault();
            if (name is null || saved < Saved) break;
            apart.Add(name);
        }

        Apart = [.. all.Where(f => apart.Contains(f.Name)).Select(f => kernel.Functions[f.Name])];
    }

    public bool IsApart(string name) => apart.Contains(name);

    void Add(string name, CudaStatement body)
    {
        if (all.Any(f => f.Name == name)) return;
        var (size, used) = (0L, new Dictionary<string, int>());
        foreach (var part in Parts(body))
        {
            size++;
            if (part is CudaExpr.Call call && kernel.Functions.ContainsKey(call.Function)) used[call.Function] = used.TryGetValue(call.Function, out var before) ? before + 1 : 1;
        }

        foreach (var other in used.Keys) Add(other, kernel.Functions[other].Body);
        all.Add((name, size, used));
    }

    /// <summary>How much each function is with all that is written into it.</summary>
    Dictionary<string, long> Sizes()
    {
        var sizes = new Dictionary<string, long>();
        foreach (var (name, size, used) in all) sizes.Add(name, size + used.Sum(u => apart.Contains(u.Key) ? 0 : u.Value * sizes[u.Key]));
        return sizes;
    }

    /// <summary>At how many places each function is written, or called.</summary>
    Dictionary<string, long> Sites()
    {
        var sites = all.ToDictionary(f => f.Name, _ => 0L);
        sites[""] = 1;
        for (var i = all.Count - 1; i >= 0; i--)
            foreach (var used in all[i].Uses) sites[used.Key] += used.Value * (apart.Contains(all[i].Name) ? 1 : sites[all[i].Name]);
        return sites;
    }

    /// <summary>Whether a function only computes with what it is given and what memory has. It needs nothing of the thread that calls it then.</summary>
    bool IsAlone(CudaFunction function)
    {
        if (alone.TryGetValue(function.Name, out var known)) return known;
        var parts = Parts(function.Body).ToList();
        HashSet<string> names = [.. function.Parameters.Select(p => p.Name), .. Declared(function.Body), "state"];
        return alone[function.Name] = function.Result is not null
            && parts.OfType<CudaExpr.Name>().All(n => names.Contains(n.Text) || kernel.Constants.ContainsKey(n.Text))
            && parts.OfType<CudaExpr.Call>().All(c => kernel.Functions.TryGetValue(c.Function, out var next) ? IsAlone(next) : Computing.Contains(c.Function));
    }

    static IEnumerable<string> Declared(CudaStatement? statement) => statement switch
    {
        CudaStatement.Block block => block.Statements.SelectMany(Declared),
        CudaStatement.Declare declare => [declare.Name],
        CudaStatement.If choice => Declared(choice.Then).Concat(Declared(choice.Else)),
        CudaStatement.Loop loop => Declared(loop.First).Concat(Declared(loop.Next)).Concat(Declared(loop.Body)),
        _ => [],
    };

    static IEnumerable<CudaExpr> Parts(CudaStatement? statement) => statement switch
    {
        CudaStatement.Block block => block.Statements.SelectMany(Parts),
        CudaStatement.Declare declare => Parts(declare.Value),
        CudaStatement.Assign assign => Parts(assign.Target).Concat(Parts(assign.Value)),
        CudaStatement.Do run => Parts(run.Value),
        CudaStatement.If choice => Parts(choice.Condition).Concat(Parts(choice.Then)).Concat(Parts(choice.Else)),
        CudaStatement.Loop loop => Parts(loop.First).Concat(Parts(loop.Condition)).Concat(Parts(loop.Next)).Concat(Parts(loop.Body)),
        CudaStatement.Return end => Parts(end.Value),
        _ => [],
    };

    static IEnumerable<CudaExpr> Parts(CudaExpr? expr) => expr is null ? [] : (expr switch
    {
        CudaExpr.Field field => Parts(field.Of),
        CudaExpr.Index index => Parts(index.Of).Concat(Parts(index.At)),
        CudaExpr.Unary unary => Parts(unary.Value),
        CudaExpr.Binary binary => Parts(binary.Left).Concat(Parts(binary.Right)),
        CudaExpr.Choice choice => Parts(choice.Condition).Concat(Parts(choice.IfTrue)).Concat(Parts(choice.IfFalse)),
        CudaExpr.Cast cast => Parts(cast.Value),
        CudaExpr.Call call => call.Arguments.SelectMany(Parts),
        _ => [],
    }).Prepend(expr);
}
