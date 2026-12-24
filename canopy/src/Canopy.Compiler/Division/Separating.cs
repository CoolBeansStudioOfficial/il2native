using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.Compiler.Solving;
using Emit = Canopy.Compiler.Plan.Emit;

namespace Canopy.Compiler.Division;

/// <summary>Writes the rules of repeats anew where Canopy's own rules cut them, so that rows that were found become facts. See <see cref="RuleCutting"/>.</summary>
static class Separating
{
    /// <summary>A repeat, and its rules as far as they have been cut: those that were given, and those that make helpers.</summary>
    sealed class Cut(Repeat repeat)
    {
        public readonly List<Rule> Given = [.. repeat.Rules], Made = [];
        public readonly List<string> Grows = [.. repeat.Grows];
        public bool IsDone;

        public Repeat Result => Grows.Count == repeat.Grows.Count && IsSame ? repeat : repeat with { Grows = Grows.ToSeq(), Rules = Given.Concat(Made).ToSeq() };

        bool IsSame => Made.Count == 0 && Given.Zip(repeat.Rules).All(r => ReferenceEquals(r.First, r.Second));
    }

    /// <summary>The same repeats with rules that each use the values of growing facts only in what they make.</summary>
    /// <param name="helpers">All facts that only pass rows on. Those that the repeats need are added.</param>
    public static List<Repeat> Of(
        IReadOnlyList<Repeat> repeats, Dictionary<string, FactTable> helpers, IReadOnlyDictionary<string, TableDeclaration> tableOf, IReadOnlyDictionary<string, TypeDeclaration> typeOf)
    {
        var all = repeats.Select(r => new Cut(r)).ToList();
        while (all.Where(c => !c.IsDone).ToList() is { Count: > 0 } open) Step(open, helpers, tableOf, typeOf);
        return [.. all.Select(c => c.Result)];
    }

    /// <summary>Asks the rules about some repeats and does what they say, once for each of their rules.</summary>
    static void Step(List<Cut> open, Dictionary<string, FactTable> helpers, IReadOnlyDictionary<string, TableDeclaration> tableOf, IReadOnlyDictionary<string, TypeDeclaration> typeOf)
    {
        var input = new FactPlacing.Input();
        var tables = new FlatTables(
            input.Bytes, input.Name, input.Typed, input.Field, input.Declared, name => helpers.GetValueOrDefault(name) ?? tableOf[name], name => typeOf.GetValueOrDefault(name));
        foreach (var name in open.SelectMany(c => c.Grows)) tables.LearnTable(name);
        var flat = new Flat(
            tables, (input.Node, input.Inside, input.Together, input.Owner), [.. open.Select(c => ((IReadOnlyList<Rule>)[.. c.Given, .. c.Made], true))], [], null, out var owners);
        input.GrowsHere.AddRange([.. open.SelectMany((c, i) => c.Grows.Select(name => new GrowsHere(flat.Groups[i], tables.TableOf(name))))]);
        var result = OwnRules.Finish(options => FactPlacing.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var given = output.NameGivenUp.ToDictionary(n => n.Rule.Index, n => (Let)flat.Parts[n.Let.Index]);
        var cuts = output.RuleCut.ToDictionary(c => c.Rule.Index, c => (Relation)flat.Parts[c.Rows.Index]);
        var kept = output.KeptAcross.ToLookup(k => k.Rule.Index, k => (Local)flat.Parts[k.Variable.Index]);

        var next = 0;
        foreach (var cut in open)
        {
            cut.IsDone = true;
            var (first, made) = (cut.Given.Count, cut.Made.Count);
            for (var i = 0; i < first + made; i++)
            {
                var owner = owners[next++].Index;
                if (!cuts.TryGetValue(owner, out var rows)) continue;
                var rules = i < first ? cut.Given : cut.Made;
                var at = i < first ? i : i - first;
                cut.IsDone = false;
                if (given.TryGetValue(owner, out var let))
                {
                    rules[at] = Nodes.Replace(Nodes.Rewrite(rules[at], node => node.Equals(let) ? let.Input : node), new Dictionary<int, Expr> { [let.Variable.Id] = let.Value });
                    continue;
                }

                rules[at] = Apart(rules[at], rows, [.. kept[owner].OrderBy(l => l.Id)], cut, helpers);
            }
        }
    }

    /// <summary>Makes some rows of a rule a helper: a rule that gives them to it is added, and the given one is written to go over it.</summary>
    static Rule Apart(Rule rule, Relation rows, List<Expr> kept, Cut cut, Dictionary<string, FactTable> helpers)
    {
        var name = $"(rows {helpers.Count})";
        var row = new Numbers(rule).New(new RefType(name));
        var rest = Nodes.Rewrite(rule, node => ReferenceEquals(node, rows) ? new Scan(name, row) : node);
        if (kept.Count == 0) kept.Add(new Const(new PrimitiveType(Primitive.I32), "0"));
        var columns = kept.Select((k, i) => new Column($"C{i}", k.Type)).ToSeq();
        helpers.Add(name, new(name, columns, columns.Count, Combining.Any, 0, 0));
        cut.Grows.Add(name);
        cut.Made.Add(new(rule.Name, rows, new Emit(name, kept.ToSeq()), rule.Reads));
        return Nodes.Replace(rest, kept.Select((k, i) => (k, i)).Where(k => k.k is Local).ToDictionary(k => ((Local)k.k).Id, k => (Expr)new ColumnOf(k.k.Type, row, name, $"C{k.i}")));
    }
}
