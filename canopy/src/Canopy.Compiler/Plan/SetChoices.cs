namespace Canopy.Compiler.Plan;

/// <summary>
/// Which fact a set is of, kernels know when they are written. So where a set is chosen between those of two facts, each of them is asked,
/// and the choice is between the answers. Rows are facts without effects, so asking one changes nothing. A variable of a set takes its set
/// once, which <c>Refusing</c> sees to, so what is asked of it is asked of what it was given.
/// </summary>
static class SetChoices
{
    public static Library Resolved(Library contents) => Nodes.Rewrite(contents, node => node is RowFunction or Rule ? Within(node) : node);

    static object Within(object owner)
    {
        // The variables that stand for a choice between sets.
        var chosen = new Dictionary<int, Choose>();
        foreach (var node in Nodes.All(owner))
            switch (node)
            {
                case Assign { Value: Choose { Type: SetType } choice } assign: chosen[assign.Variable.Id] = choice; break;
                case Let { Value: Choose { Type: SetType } choice } let: chosen[let.Variable.Id] = choice; break;
            }

        return Nodes.Rewrite(owner, Asked);

        object Asked(object node)
        {
            switch (node)
            {
                case SetContains asked when Choice(asked.Set) is { } set:
                    return Both(asked.Type, set, one => asked with { Set = one });
                case SetIsUnknown asked when Choice(asked.Set) is { } set:
                    return Both(asked.Type, set, one => asked with { Set = one });
                case Call call:
                    var arguments = call.Arguments.ToList();
                    var at = arguments.FindIndex(a => Choice(a) is not null);
                    if (at < 0) return call;
                    return Both(call.Type, Choice(arguments[at])!, one => call with { Arguments = arguments.Select((a, i) => i == at ? one : a).ToSeq() });
                default:
                    return node;
            }
        }

        // A choice of which one side is a choice again is taken apart until each side is the set of one fact.
        Choose Both(PlanType type, Choose set, Func<Expr, Expr> ask) =>
            new(type, set.Condition, (Expr)Asked(ask(set.IfTrue)), (Expr)Asked(ask(set.IfFalse)));

        Choose? Choice(Expr set) => set switch
        {
            Choose { Type: SetType } choice => choice,
            Local local when chosen.TryGetValue(local.Id, out var choice) => choice,
            _ => null,
        };
    }
}
