using System.Globalization;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Says for a state that rows carry along what its step asks of a row, where that is only whether something is so, of at most eight things that
/// depend on the row alone. A number with a bit for each is the class of the row, and rows of a class do the same to every state. So a processor
/// can put what each class does into a table, and move all states on at once (see Rules/Machines.cs).
/// </summary>
/// <remarks>
/// The step is looked into from the whole on, through names and through functions that only return a value, down to the largest parts that the state
/// has no say in and that are bools.
/// </remarks>
sealed class RowClasses
{
    const int MostAsked = 8;

    /// <summary>A step that is made of more parts than this, with those of its functions, is left as it is.</summary>
    const int MostParts = 4096;

    readonly Dictionary<string, RowFunction> functions;
    readonly Dictionary<int, Expr> names;
    readonly CarriedState state;

    /// <summary>What is asked of a row, each once, and what has been looked into.</summary>
    readonly List<Expr> asked = [];
    readonly HashSet<Expr> seen = [];

    RowClasses(Dictionary<string, RowFunction> functions, Dictionary<int, Expr> names, CarriedState state) => (this.functions, this.names, this.state) = (functions, names, state);

    public static Pipeline Apply(Pipeline plan)
    {
        var functions = plan.Contents.Functions.Concat<RowFunction>(plan.Contents.Descriptions).ToDictionary(f => f.Name);
        return plan with
        {
            Contents = plan.Contents with
            {
                Stages = plan.Contents.Stages.Select(stage => stage with { Steps = stage.Steps.Select(s => s is Solved solved ? Told(solved, functions) : s).ToSeq() }).ToSeq(),
            },
        };
    }

    static PlanStep Told(Solved solved, Dictionary<string, RowFunction> functions)
    {
        if (solved.Rows is not Scan || solved.Parts.OfType<CarriedState>().ToList() is not [{ Restarts: false } state] || solved.Parts.Any(p => p is CarriedTotal)) return solved;
        var names = new Dictionary<int, Expr>();
        foreach (var named in solved.Parts.OfType<Named>()) names[named.Variable.Id] = named.Value;
        var classes = new RowClasses(functions, names, state);
        if (!classes.LooksInto(state.Next) || classes.asked.Count == 0) return solved;
        var number = new PrimitiveType(Primitive.I32);
        Const Is(int value) => new(number, value.ToString(CultureInfo.InvariantCulture));
        var all = classes.asked.Select((one, i) => (Expr)new Choose(number, one, Is(1 << i), Is(0))).Aggregate((a, b) => new Binary(number, BinaryKind.Add, a, b));
        return solved with { Parts = solved.Parts.Select(p => p == state ? state with { Class = all } : p).ToSeq() };
    }

    /// <summary>Finds what an expression over variables of the solution asks of the row. It is false if that is not only a few bools.</summary>
    bool LooksInto(Expr expr)
    {
        if (!seen.Add(expr)) return true;
        if (seen.Count > MostParts) return false;
        switch (expr)
        {
            case Const: return true;
            case Local local when local.Id == state.Before.Id: return true;
            case Local local when names.TryGetValue(local.Id, out var value): return LooksInto(value);
        }

        if (expr.Type is PrimitiveType { Kind: Primitive.Bool } && !HasState(expr))
        {
            var one = WithoutNames(expr);
            if (!asked.Contains(one)) asked.Add(one);
            return asked.Count <= MostAsked;
        }

        return expr switch
        {
            Call call => functions[call.Function] is Function { Body: [Return { Value: var gives }] } function && LooksInto(Given(function, call, gives)),
            Unary or Binary or Plan.Convert or Choose or Make or FieldOf => Nodes.Children(expr).All(part => part is Expr inner && LooksInto(inner)),
            _ => false,
        };
    }

    static Expr Given(Function function, Call call, Expr gives)
    {
        var arguments = new Dictionary<int, Expr>();
        for (var i = 0; i < function.Parameters.Count; i++) arguments[function.Parameters[i].Id] = call.Arguments[i];
        return Nodes.Replace(gives, arguments);
    }

    /// <summary>Whether the state before the row is in it, or in what it names. What a function is given counts, whether it reads that or not.</summary>
    bool HasState(Expr expr) => Nodes.All(expr).OfType<Local>().Any(l => l.Id == state.Before.Id || (names.TryGetValue(l.Id, out var value) && HasState(value)));

    Expr WithoutNames(Expr expr) => Nodes.Replace(expr, Nodes.All(expr).OfType<Local>().Select(l => l.Id).Distinct().Where(names.ContainsKey).ToDictionary(id => id, id => WithoutNames(names[id])));
}
