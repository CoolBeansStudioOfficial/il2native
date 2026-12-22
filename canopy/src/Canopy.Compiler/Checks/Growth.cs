using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;

namespace Canopy.Compiler.Checks;

/// <summary>
/// Checks that the facts of a repeat only grow. Each value is followed from the unfinished facts it depends on: as
/// they grow it is fixed, only rises, only falls, or could go either way. False is below true.
/// </summary>
sealed class Growth(Func<string, Function> functions, Func<string, TableDeclaration> tables, HashSet<string> unfinished, Location? place)
{
    enum Way { Fixed, Rises, Falls, Either }

    readonly Dictionary<Local, Way> variables = [];

    public static void Check(Rule rule, HashSet<string> unfinished, Model model, Location? place) => Check(rule, unfinished, model.Function, model.Table, place);

    /// <summary>Whether rules only add to facts, if some facts are still unfinished.</summary>
    public static bool Holds(IEnumerable<Rule> rules, HashSet<string> unfinished, Func<string, Function> functions, Func<string, TableDeclaration> tables)
    {
        try
        {
            foreach (var rule in rules) Check(rule, unfinished, functions, tables, null);
            return true;
        }
        catch (Rejected)
        {
            return false;
        }
    }

    static void Check(Rule rule, HashSet<string> unfinished, Func<string, Function> functions, Func<string, TableDeclaration> tables, Location? place)
    {
        var growth = new Growth(functions, tables, unfinished, place);
        growth.CheckPositions(rule);
        growth.Follow(rule.Rows);
        if (rule.Output is not Emit emit)
            throw new Rejected(Problems.Withdrawal, place, "A rule in a repeat cannot write bytes, which would be written again each round.");
        var fact = (FactTable)tables(emit.Fact);
        if (fact.Combine == Combining.Sum)
            throw new Rejected(Problems.Withdrawal, place, "A total changes with every round, so a fact combined by Sum cannot be produced inside a repeat.");

        if (fact.Combine is Combining.Min or Combining.Max && growth.IsUnfinishedRow(fact.Columns[fact.Keys].Type))
            throw growth.Withdraws($"{fact.Combine} compares places in a table, and rows of an unfinished fact have no final place yet.");

        for (var i = 0; i < emit.Columns.Count; i++)
        {
            var allowed = i < fact.Keys ? Way.Fixed : fact.Combine switch
            {
                Combining.Any or Combining.Max => Way.Rises,
                Combining.All or Combining.Min => Way.Falls,
                _ => Way.Fixed,
            };
            if (growth.WayOf(emit.Columns[i]) is var way && way != Way.Fixed && way != allowed)
                throw growth.Withdraws(
                    $"The column {fact.Columns[i].Name} depends on an unfinished fact in a way that could change a {Names(fact)} already produced. "
                    + "Pass values on unchanged, or with Math.Min, Math.Max or Arithmetic.AddSaturating.");
        }

        static string Names(FactTable fact) => fact.Name.Substring(fact.Name.LastIndexOf('.') + 1);
    }

    /// <summary>The rows of an unfinished table have no lasting positions, so only their columns can be used.</summary>
    void CheckPositions(Rule rule)
    {
        foreach (var node in Nodes.All(rule))
            if (node is not (ColumnOf or Scan)
                && Nodes.Children(node).OfType<Local>().Any(l => l.Type is RefType row && unfinished.Contains(row.Table) && !IsNested(row)))
                throw Withdraws(
                    "A row of an unfinished fact has no fixed place yet. Use its columns instead of the row, or let the fact state how deep its rows may refer to each other, as in [Fact(Combine.Any, Nesting = 8)].");
    }

    bool IsNested(RefType row) => tables(row.Table) is FactTable { Nesting: > 0 };

    /// <summary>Whether a value is a row that has no final place among the others yet.</summary>
    bool IsUnfinishedRow(PlanType type) => (type is OptionalType optional ? optional.Of : type) is RefType row && unfinished.Contains(row.Table);

    Rejected Withdraws(string message) => new(Problems.Withdrawal, place, message);

    /// <summary>Follows rows, and says whether more could still appear.</summary>
    bool Follow(Relation relation)
    {
        switch (relation)
        {
            case Unit: return false;
            case Scan scan: return unfinished.Contains(scan.Table);
            case Let let:
                var grows = Follow(let.Input);
                variables[let.Variable] = WayOf(let.Value);
                return grows;
            case Filter filter:
                grows = Follow(filter.Input);
                return WayOf(filter.Condition) switch
                {
                    Way.Fixed => grows,
                    Way.Rises => true,
                    _ => throw Withdraws(
                        "A condition may stop holding as the repeat goes on. Only a fact that was finished before the repeat can be tested for absence."),
                };
            case Present present:
                grows = Follow(present.Input);
                variables[present.Value] = Inside(present.Optional) ?? throw Unclear();
                return grows || CanAppear(present.Optional);
            case Members members:
                grows = Follow(members.Input);
                if (IsUnfinishedRow(members.Member.Type) && members.Set is FactOf { Fact: var of } && ((FactTable)tables(of)).Limit > 0)
                    throw Withdraws("A set that may become unknown contains every row, and the repeat has not finished making these.");
                return WayOf(members.Set) switch
                {
                    Way.Fixed => grows,
                    Way.Rises => true,
                    _ => throw Unclear(),
                };
            case Expand expand:
                return RequireFixed(expand.Range) | Follow(expand.Input);
            case Join join:
                var left = Follow(join.Left);
                var right = Follow(join.Right);
                foreach (var key in join.LeftKeys.Concat(join.RightKeys)) RequireFixed(key);
                return left || right;
            default:
                // Groups, numbers and trees need all of their input.
                if (Dependencies.TablesReadBy(relation, functions, tables).FirstOrDefault(unfinished.Contains) is { } table)
                    throw Withdraws(
                        $"A total, an order or a tree needs every {table.Substring(table.LastIndexOf('.') + 1)}, and the repeat has not finished producing them.");
                return false;
        }
    }

    bool RequireFixed(Expr expr) => WayOf(expr) == Way.Fixed ? false : throw Unclear();

    Rejected Unclear() => Withdraws("A key depends on an unfinished value, which may still change.");

    /// <summary>Whether an optional that has no value yet may get one.</summary>
    bool CanAppear(Expr optional) => optional is FactOf fact && unfinished.Contains(fact.Fact);

    /// <summary>
    /// How the content of an optional moves once there is one, or null if it is unclear or if it could go missing.
    /// </summary>
    Way? Inside(Expr optional) => optional switch
    {
        FactOf fact when WayOf(fact.Row) == Way.Fixed => unfinished.Contains(fact.Fact) ? DirectionOf(fact.Fact) : Way.Fixed,
        Some some => WayOf(some.Value),
        _ => WayOf(optional) == Way.Fixed ? Way.Fixed : null,
    };

    /// <summary>The way a fact's value moves once it exists.</summary>
    Way DirectionOf(string fact) => ((FactTable)tables(fact)).Combine switch
    {
        Combining.Any or Combining.Max or Combining.Union => Way.Rises,
        Combining.All or Combining.Min => Way.Falls,
        _ => Way.Fixed,
    };

    Way WayOf(Expr expr)
    {
        switch (expr)
        {
            case Local local: return variables.TryGetValue(local, out var known) ? known : Way.Fixed;
            case Const or None: return Way.Fixed;

            case ColumnOf column when unfinished.Contains(column.Table):
                var table = (FactTable)tables(column.Table);
                return WayOf(column.Row) != Way.Fixed ? Way.Either
                    : table.HasValue && column.Name == table.Columns[table.Keys].Name && table.Combine != Combining.Union
                        ? DirectionOf(table.Name)
                        : Way.Fixed;

            case FactOf fact when unfinished.Contains(fact.Fact):
                return WayOf(fact.Row) == Way.Fixed && fact.Type is not OptionalType ? DirectionOf(fact.Fact) : Way.Either;

            case HasValue has: return Inside(has.Optional) is null ? Way.Either : CanAppear(has.Optional) ? Way.Rises : Way.Fixed;
            case ValueOf value: return Inside(value.Optional) ?? Way.Either;
            case SetIsUnknown set: return WayOf(set.Set);
            case SetContains set: return WayOf(set.Member) == Way.Fixed ? WayOf(set.Set) : Way.Either;
            case Unary { Kind: UnaryKind.Not } not: return Reverse(WayOf(not.Value));

            case Binary { Type: PrimitiveType { Kind: Primitive.Bool }, Kind: BinaryKind.And or BinaryKind.Or } both:
                return Together(WayOf(both.Left), WayOf(both.Right));
            case Binary { Kind: BinaryKind.Min or BinaryKind.Max or BinaryKind.AddSaturating } both:
                return Together(WayOf(both.Left), WayOf(both.Right));
            case Binary { Kind: BinaryKind.SubtractSaturating or BinaryKind.Greater or BinaryKind.GreaterOrEqual } both:
                return Together(WayOf(both.Left), Reverse(WayOf(both.Right)));
            case Binary { Kind: BinaryKind.Less or BinaryKind.LessOrEqual } both:
                return Together(Reverse(WayOf(both.Left)), WayOf(both.Right));

            case Choose choose when WayOf(choose.Condition) == Way.Fixed:
                return Together(WayOf(choose.IfTrue), WayOf(choose.IfFalse));

            case Call call when Dependencies.TablesReadBy(functions(call.Function), functions, tables).Any(unfinished.Contains): return Way.Either;
            default: return Nodes.Children(expr).OfType<Expr>().All(part => WayOf(part) == Way.Fixed) ? Way.Fixed : Way.Either;
        }
    }

    static Way Reverse(Way way) => way switch { Way.Rises => Way.Falls, Way.Falls => Way.Rises, _ => way };

    static Way Together(Way left, Way right) =>
        left == Way.Fixed ? right : right == Way.Fixed || left == right ? left : Way.Either;
}
