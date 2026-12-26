namespace Canopy.Compiler.Rules;

// The commands of a repeat by which rows are made findable are in its loop. A repeat that flows has no loop: what such a command would do, the
// flow's kernel does as it goes, with the command's columns and body. So the command is not one of its own.

/// <summary>A command that is part of the flow of its repeat, and not one that runs by itself.</summary>
[Fact(Combine.Any)] public readonly partial record struct IsInItsFlow(Ref<Partition> In, Time At);

static class FlowIndexes
{
    [Rule]
    static Facts<IsInItsFlow> Chains(Table<Command> commands, Table<FlowRepeat> flows) =>
        from command in commands.Rows
        where command.Do == CommandKind.Chain && command.At.Inside > 0
        join flow in flows on new { command.In, command.At.Step } equals new { flow.In, flow.Step }
        select new IsInItsFlow(command.In, command.At);
}

[Stage(Reads = [typeof(Command), typeof(FlowRepeat), typeof(Partition)], Rules = [typeof(FlowIndexes)])]
public static class FindingFlowIndexes;
