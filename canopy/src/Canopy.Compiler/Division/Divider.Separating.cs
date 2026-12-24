using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;

namespace Canopy.Compiler.Division;

/// <summary>
/// Repeats whose rules go from one growing fact to another. Rows are found by a value through an index, which grows as rows are added. A
/// value that comes from a growing fact is not there when its row is, so an index by it would miss rows. And where rows are found by joining
/// others, new ones come between those that were there, so an index of them would find the wrong ones. In both cases the rows that have been
/// found so far become a fact of their own, a helper. It grows like every other one, so each step goes over what is new and nothing twice.
/// </summary>
sealed partial class Divider
{
    /// <summary>The facts that only pass rows from one part of a rule to the next.</summary>
    readonly Dictionary<string, FactTable> helpers = [];

    FactTable Fact(string name) => helpers.TryGetValue(name, out var helper) ? helper : (FactTable)plan.Contents.Tables.First(t => t.Name == name);

    /// <summary>The same repeat with rules that each use the values of growing facts only in what they make.</summary>
    /// <param name="helpers">All facts that only pass rows on. Those that this repeat needs are added.</param>
    public static Repeat Separated(Repeat repeat, Dictionary<string, FactTable> helpers)
    {
        var grows = repeat.Grows.ToHashSet();
        var (rules, made, names) = (new List<Rule>(), new List<Rule>(), new List<string>());
        var waiting = new Queue<(Rule Rule, bool IsHelper)>(repeat.Rules.Select(r => (r, false)));
        while (waiting.Count > 0)
        {
            var (rule, isHelper) = waiting.Dequeue();
            while (CutOf(rule, grows) is { } cut)
            {
                // A set is no value that a row can keep. What it is taken from says as much.
                if (Nodes.All(cut).OfType<Let>().FirstOrDefault(l => l.Variable.Type is SetType) is { } let)
                {
                    rule = Nodes.Replace(Nodes.Rewrite(rule, node => node.Equals(let) ? let.Input : node), new Dictionary<int, Expr> { [let.Variable.Id] = let.Value });
                    continue;
                }

                var name = $"(rows {helpers.Count})";
                var row = new Numbers(rule).New(new RefType(name));
                var rest = Nodes.Rewrite(rule, node => ReferenceEquals(node, cut) ? new Scan(name, row) : node);
                var given = Joins.GivenBy(cut);
                List<Expr> kept = [.. Nodes.All(rest).OfType<Local>().Where(l => given.Contains(l.Id)).Distinct().OrderBy(l => l.Id)];
                if (kept.Count == 0) kept.Add(new Const(new PrimitiveType(Primitive.I32), "0"));
                var columns = kept.Select((k, i) => new Column($"C{i}", k.Type)).ToSeq();
                helpers.Add(name, new(name, columns, columns.Count, Combining.Any, 0, 0));
                names.Add(name);
                grows.Add(name);
                waiting.Enqueue((new(rule.Name, cut, new Emit(name, kept.ToSeq()), rule.Reads), true));
                rule = Nodes.Replace(rest, kept.Select((k, i) => (k, i)).Where(k => k.k is Local).ToDictionary(k => ((Local)k.k).Id, k => (Expr)new ColumnOf(k.k.Type, row, name, $"C{k.i}")));
            }

            (isHelper ? made : rules).Add(rule);
        }

        return names.Count == 0 ? repeat : repeat with { Grows = repeat.Grows.Concat(names).ToSeq(), Rules = rules.Concat(made).ToSeq() };
    }

    /// <summary>
    /// The innermost rows of a rule that something is found by, or asked about, through a value of a growing fact, or that are themselves found
    /// by going over others while they are looked up.
    /// </summary>
    static Relation? CutOf(Rule rule, HashSet<string> grows)
    {
        return Of(rule.Rows) ?? (AsksLate(rule.Output, rule.Rows) ? rule.Rows : null);

        Relation? Of(Relation rows)
        {
            foreach (var input in Nodes.Children(rows).OfType<Relation>())
                if (Of(input) is { } inner)
                    return inner;
            return rows switch
            {
                Join join => IsUnsteady(join.Right, join.RightKeys) ? join.Right : (ReadsAny(join.Right) || IsAskedThrough(join.Right)) && IsUnsteady(join.Left, join.LeftKeys) ? join.Left : null,
                Filter filter when AsksLate(filter.Condition, filter.Input) => filter.Input,
                Let let when AsksLate(let.Value, let.Input) => let.Input,
                Present present when AsksLate(present.Optional, present.Input) => present.Input,
                Plan.Expand expand when AsksLate(expand.Range, expand.Input) => expand.Input,
                Members members when AsksLate(members.Set, members.Input) => members.Input,
                _ => null,
            };
        }

        // Whether a growing fact is asked for of a row that one side of a join gives. What is new then begins there, and looks for rows of the other side.
        bool IsAskedThrough(Relation side)
        {
            var given = Joins.GivenBy(side);
            return Nodes.All(rule).OfType<FactOf>().Any(f => grows.Contains(f.Fact) && VariablesOf([f.Row]).Any(IsGiven));

            bool IsGiven(int variable) => given.Contains(variable) || DefinitionOf(variable, rule.Rows) is { } value && VariablesOf([value]).Any(v => v != variable && IsGiven(v));
        }

        // Whether rows of a repeat do not simply come one after another, each with its keys.
        bool IsUnsteady(Relation side, Seq<Expr> keys) =>
            VariablesOf(keys).Any(v => IsLate(v, side)) || (ReadsAny(side) && Nodes.All(side).Any(n => n is Join or Plan.Expand or Members));

        // Whether a growing fact is read of a row that itself comes from one.
        bool AsksLate(object part, Relation from) => Nodes.All(part).Any(n => n is FactOf fact && grows.Contains(fact.Fact) && VariablesOf([fact.Row]).Any(v => IsLate(v, from)));

        bool IsLate(int variable, Relation from) => DefinitionOf(variable, from) is { } value && (ReadsAny(value) || VariablesOf([value]).Any(v => v != variable && IsLate(v, from)));

        bool ReadsAny(object part) => Nodes.All(part).Any(n => n switch { FactOf fact => grows.Contains(fact.Fact), Scan scan => grows.Contains(scan.Table), _ => false });
    }
}
