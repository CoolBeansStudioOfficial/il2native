using System.Runtime.CompilerServices;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.Division;

/// <summary>The statements of a row function as tables, and what rules find for them: see <see cref="StatementLowering"/>.</summary>
sealed class Statements
{
    /// <summary>A function is written once for each back end and plan that calls it, and the rules say the same of it each time.</summary>
    static readonly ConditionalWeakTable<Function, Statements> known = new();

    readonly Dictionary<int, Treatment> treated = [];
    readonly HashSet<Statement> ending = [];

    /// <summary>The variables that are assigned, in the order in which they first are.</summary>
    public IReadOnlyList<Local> Assigned { get; private set; } = [];

    public Treatment? How(int variable) => treated.TryGetValue(variable, out var how) ? how : null;

    public bool EndsBody(Statement statement) => ending.Contains(statement);

    public static Statements Of(Function function) => known.GetValue(function, Find);

    static Statements Find(Function function)
    {
        var input = new StatementLowering.Input();
        var parameters = function.Parameters.Select(p => p.Id).ToHashSet();
        List<Local> assigned = [.. Nodes.All(function).OfType<Assign>().Select(a => a.Variable).DistinctBy(v => v.Id)];
        List<int> ids = [.. parameters, .. assigned.Select(v => v.Id).Where(id => !parameters.Contains(id))];
        var variables = ids.ToDictionary(id => id, id => input.SaidVariable.Add(new(parameters.Contains(id))));
        List<Statement> statements = [];
        Add(function.Body, null, 0);
        var result = OwnRules.Finish(options => StatementLowering.Run(input, Device.SingleCore, options));
        var output = result.Output ?? throw new InvalidOperationException($"Canopy's own rules did not finish: {result.Status} {result.Problem}");
        var said = new Statements { Assigned = assigned };
        foreach (var one in output.Treated) said.treated[ids[one.Variable.Index]] = one.As;
        foreach (var one in output.EndsBody) said.ending.Add(statements[one.Statement.Index]);
        return said;

        void Add(IEnumerable<Statement> body, Ref<SaidStatement>? outer, int role)
        {
            foreach (var statement in body)
            {
                var value = statement switch
                {
                    Assign a => a.Value,
                    If choice => choice.Condition,
                    _ => null,
                };
                var at = input.SaidStatement.Add(new(
                    Flat.Shape.Of(statement.GetType()).Kind, outer, role, statement is Assign set ? variables[set.Variable.Id] : null,
                    value is Local local && variables.TryGetValue(local.Id, out var read) ? read : null, value is Const constant ? constant.Value switch { "true" => 1, "false" => 2, _ => 0 } : 0));
                statements.Add(statement);
                switch (statement)
                {
                    case If choice:
                        Add(choice.Then, at, 1);
                        Add(choice.Else, at, 2);
                        break;
                    case Loop loop: Add(loop.Body, at, 0); break;
                }
            }
        }
    }
}
