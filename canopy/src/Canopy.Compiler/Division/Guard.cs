using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;

namespace Canopy.Compiler.Division;

/// <summary>
/// What most of a general form asks of a row. A processor that asks it first does almost nothing for the other rows. Lanes of a
/// graphics card run together anyway, so they do not need it.
/// </summary>
sealed class Guard
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);
    static readonly Const False = new(Bool, "false");

    readonly Dictionary<int, Expr> named;

    Guard(IReadOnlyList<Part> parts) => named = parts.OfType<Named>().ToDictionary(n => n.Variable.Id, n => n.Value);

    /// <summary>Every one of these must hold for a row to matter. The one that takes the least to compute comes first.</summary>
    public IReadOnlyList<Expr> Conditions { get; private set; } = [];

    /// <summary>The results and the carried parts that nothing happens to where the conditions do not hold.</summary>
    public HashSet<object> Inside { get; } = new(ByReference.Instance);

    /// <summary>Finds the conditions that the most results and totals share, or null if they share none.</summary>
    public static Guard? Of(IReadOnlyList<Part> parts, IReadOnlyList<Result> results)
    {
        var guard = new Guard(parts);
        var asked = results.Select(r => (Item: (object)r, Conditions: guard.ConditionsOf(r.Condition).ToList()))
            .Concat(parts.OfType<CarriedTotal>().Select(t => (Item: (object)t, Conditions: guard.ConditionsOf(t.Amount).ToList()))).ToList();
        if (asked.SelectMany(a => a.Conditions.Distinct()).GroupBy(c => c).OrderByDescending(g => g.Count()).FirstOrDefault() is not { Key: var most }) return null;
        var sharing = asked.Where(a => a.Conditions.Contains(most)).ToList();

        // What takes long to find out is mostly what the results themselves are made of.
        const int Small = 32;
        guard.Conditions = [.. sharing.Skip(1).Aggregate(sharing[0].Conditions.Distinct(), (all, a) => all.Where(a.Conditions.Contains)).Where(c => guard.SizeOf(c) <= Small).OrderBy(c => guard.SizeOf(c))];
        if (guard.Conditions.Count == 0) return null;
        foreach (var (item, _) in sharing)
            if (item is Result) guard.Inside.Add(item);
        foreach (var part in parts)
            if (part switch { CarriedTotal total => (total.Amount, IsNothing: (Func<Expr, bool>)(e => e is Const { Value: "0" })), CarriedState state => (state.Next, e => e.Equals(state.Before)), _ => default }
                is ({ } change, var isNothing) && guard.Conditions.All(c => isNothing(guard.Without(c, change, [])))) guard.Inside.Add(part);
        return guard;
    }

    /// <summary>How much there is to compute for an expression, with all that it uses.</summary>
    int SizeOf(Expr expr)
    {
        var (size, seen, waiting) = (0, new HashSet<int>(), new Stack<Expr>([expr]));
        while (waiting.Count > 0)
            foreach (var node in Nodes.All(waiting.Pop()))
            {
                size++;
                if (node is Local local && seen.Add(local.Id) && named.TryGetValue(local.Id, out var value)) waiting.Push(value);
            }

        return size;
    }

    /// <summary>The conditions without which an expression is false, or zero.</summary>
    IEnumerable<Expr> ConditionsOf(Expr expr) => expr switch
    {
        Const => [],
        Binary { Kind: BinaryKind.And, Type: PrimitiveType { Kind: Primitive.Bool } } both => ConditionsOf(both.Left).Concat(ConditionsOf(both.Right)),
        Local { Type: PrimitiveType { Kind: Primitive.Bool } } local when named.TryGetValue(local.Id, out var value) => ConditionsOf(value),
        HasValue { Optional: Local local } when named.TryGetValue(local.Id, out var value) && Simplify.All<Expr>(new HasValue(Bool, value)) is not HasValue { Optional: not Local } and var there => ConditionsOf(there),
        Choose { IfFalse: Const { Value: "0" } } choose => ConditionsOf(choose.Condition),
        Plan.Convert { Value: var value } => ConditionsOf(value),
        { Type: PrimitiveType { Kind: Primitive.Bool } } => [expr],
        _ => [],
    };

    /// <summary>What is left of an expression where a condition does not hold.</summary>
    Expr Without(Expr condition, Expr expr, Dictionary<int, Expr> known) => Simplify.All(Nodes.Rewrite(expr, inner =>
    {
        if (condition.Equals(inner)) return False;
        if (inner is not Local local || !named.TryGetValue(local.Id, out var value)) return inner;
        if (!known.TryGetValue(local.Id, out var left)) known.Add(local.Id, left = Without(condition, value, known));
        return left is Const or None ? left : inner;
    }));

    sealed class ByReference : IEqualityComparer<object>
    {
        public static readonly ByReference Instance = new();

        bool IEqualityComparer<object>.Equals(object? x, object? y) => ReferenceEquals(x, y);

        int IEqualityComparer<object>.GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }
}
