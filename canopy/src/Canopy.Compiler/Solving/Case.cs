using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Solving;

/// <summary>
/// Everything that is so of the rows a rule makes something of: which rows there are, and what is true of them. A rule whose
/// facts come from other rules has a case for each way in which they can.
/// </summary>
sealed class Case
{
    static readonly PrimitiveType Bool = new(Primitive.Bool);

    public List<(Local Row, string Table)> Rows { get; } = [];

    /// <summary>What is true, each by itself.</summary>
    public List<Expr> True { get; } = [];

    /// <summary>What the rule makes.</summary>
    public IReadOnlyList<Expr> Head { get; set; } = [];

    readonly List<(Expr From, Expr To)> equal = [];

    /// <summary>
    /// What must be the same for the rows. What is only the same as something that nothing else is known of asks nothing of them.
    /// </summary>
    public IEnumerable<(Expr One, Expr Other)> Equal => equal.Where(e => Nodes.All(e.From).Concat(Nodes.All(e.To)).OfType<Local>().All(l => Rows.Any(r => r.Row.Equals(l))));

    /// <summary>Variables that stand for something nothing else is known of.</summary>
    readonly List<Local> names = [];

    public Case Copy()
    {
        var copy = new Case { Head = Head };
        copy.Rows.AddRange(Rows);
        copy.True.AddRange(True);
        copy.equal.AddRange(equal);
        copy.names.AddRange(names);
        return copy;
    }

    /// <summary>A rule as a case, or null if it does more than bring rows together and look at them.</summary>
    public static Case? Of(Rule rule, Numbers numbers)
    {
        if (rule.Output is not Emit emit) return null;

        // Every variable gets a number that nothing else has.
        var fresh = Nodes.All(rule).OfType<Local>().Distinct().ToDictionary(l => l.Id, l => (Expr)numbers.New(l.Type));
        var result = new Case();
        if (!result.Take(Nodes.Replace(rule.Rows, fresh))) return null;
        result.Head = [.. emit.Columns.Select(c => Nodes.Replace(c, fresh))];
        return result;
    }

    bool Take(Relation rows)
    {
        switch (rows)
        {
            case Unit: return true;

            case Scan scan:
                Rows.Add((scan.Row, scan.Table));
                return true;

            case Filter filter when Take(filter.Input):
                Require(filter.Condition);
                return true;

            case Let let when Take(let.Input):
                Equate(let.Variable, let.Value);
                return true;

            case Present present when Take(present.Input):
                Require(new HasValue(Bool, present.Optional));
                Equate(present.Value, new ValueOf(present.Value.Type, present.Optional));
                return true;

            case Join join when Take(join.Left) && Take(join.Right):
                for (var i = 0; i < join.LeftKeys.Count; i++) Equate(join.LeftKeys[i], join.RightKeys[i]);
                return true;

            case Exists exists when Take(exists.Input) && Take(exists.Other):
                for (var i = 0; i < exists.Keys.Count; i++) Equate(exists.Keys[i], exists.OtherKeys[i]);
                return true;

            case Expand expand when Take(expand.Input):
                Rows.Add((expand.Row, ((RefType)expand.Row.Type).Table));
                Require(new RangeContains(Bool, expand.Range, expand.Row));
                return true;

            default: return false;
        }
    }

    public void Require(Expr condition)
    {
        if (condition is Binary { Kind: BinaryKind.And, Type: PrimitiveType { Kind: Primitive.Bool } } both)
        {
            Require(both.Left);
            Require(both.Right);
        }
        else if (condition is Binary { Kind: BinaryKind.Equal } same)
        {
            Equate(same.Left, same.Right);
        }
        else
        {
            True.Add(condition);
        }
    }

    /// <summary>Gives a name to something that cannot be written in another way any more.</summary>
    public void Name(Local name, Expr value)
    {
        names.Add(name);
        Equate(name, value);
    }

    /// <summary>Notes that two values are the same. From then on both are written in the same way.</summary>
    public void Equate(Expr a, Expr b)
    {
        var (first, second) = (Plain(a), Plain(b));
        if (first.Equals(second)) return;

        // What is written with rows that are here stands for both, and otherwise the shorter one. Rows are called by their variables.
        var (long_, short_) = IsBefore(first, second) ? (second, first) : (first, second);
        var before = equal.ToList();
        equal.Clear();
        equal.Add((long_, short_));
        foreach (var (from, to) in before)
        {
            var (left, right) = (Plain(from), Plain(to));
            if (!left.Equals(right)) equal.Add(IsBefore(left, right) ? (right, left) : (left, right));
        }

        bool IsBefore(Expr x, Expr y)
        {
            var (rank, of) = (RankOf(x), RankOf(y));
            if (rank != of) return rank < of;
            var (size, other) = (Nodes.All(x).Count(), Nodes.All(y).Count());
            return size != other ? size < other : string.CompareOrdinal(x.ToString(), y.ToString()) < 0;
        }

        int RankOf(Expr x) => IsRow(x) ? 0 : Nodes.All(x).OfType<Local>().Select(l => IsRow(l) ? 1 : names.Contains(l) ? 2 : 3).Append(1).Max();

        bool IsRow(Expr x) => Rows.Any(r => r.Row.Equals(x));
    }

    /// <summary>An expression with every part written in the one way that stands for all that are the same.</summary>
    public Expr Plain(Expr expr)
    {
        const int Most = 8;
        for (var i = 0; i < Most; i++)
        {
            var next = Simplify.All(Nodes.Rewrite(expr, inner => inner is Expr part && equal.FirstOrDefault(e => e.From.Equals(part)) is { To: { } to } ? to : inner));
            if (next.Equals(expr)) return next;
            expr = next;
        }

        return expr;
    }

    /// <summary>Whether a condition is certain here.</summary>
    public bool Has(Expr condition)
    {
        var plain = Plain(condition);
        return plain switch
        {
            Const { Value: "true" } => true,
            Binary { Kind: BinaryKind.And, Type: PrimitiveType { Kind: Primitive.Bool } } both => Has(both.Left) && Has(both.Right),
            Binary { Kind: BinaryKind.Or, Type: PrimitiveType { Kind: Primitive.Bool } } either => Has(either.Left) || Has(either.Right),
            Binary { Kind: BinaryKind.Equal } same when same.Left.Equals(same.Right) => true,
            _ => True.Any(t => Plain(t).Equals(plain)),
        };
    }

    /// <summary>Adds what is so in another case.</summary>
    public void Add(Case other)
    {
        Rows.AddRange(other.Rows);
        True.AddRange(other.True);
        names.AddRange(other.names);
        foreach (var (from, to) in other.equal) Equate(from, to);
    }
}
