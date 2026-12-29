using Canopy.Compiler.Rules;
using Canopy.Parallel;

namespace Canopy.Compiler.Division;

/// <summary>Columns or row counts that a kernel reads. They are only known once the lines of its bodies are.</summary>
sealed class Reads(IReadOnlyList<KernelWriter> bodies, Func<KernelWriter, IEnumerable<int>> of, IEnumerable<int> others, IEnumerable<int>? own = null)
{
    readonly IReadOnlyList<KernelWriter> bodies = bodies;
    readonly IReadOnlyList<int> others = [.. others];
    readonly IReadOnlyList<int> own = [.. own ?? []];

    public IReadOnlyCollection<int> All => new SortedSet<int>(bodies.SelectMany(of).Concat(others).Except(own).Except(left));

    /// <summary>These and what another kernel reads.</summary>
    public Reads With(Reads more) => new([.. bodies.Concat(more.bodies).Distinct()], of, others.Concat(more.others), own.Concat(more.own));

    /// <summary>What is said of these besides what bodies read.</summary>
    public IReadOnlyList<int> Said => others;

    /// <summary>Takes something out of these, for whoever has them already.</summary>
    public void Leave(IEnumerable<int> needless) => left.UnionWith(needless);

    readonly HashSet<int> left = [];

    public Reads With(IEnumerable<int> more) => new(bodies, of, others.Concat(more), own);

    /// <summary>These without what the kernel itself has made before it reads it.</summary>
    public Reads Without(IEnumerable<int> made) => new(bodies, of, others, own.Concat(made));
}

/// <summary>A number that is known only once the rules have seen what all kernels do.</summary>
sealed record FoundLater(Func<int> Number);

/// <summary>A command that the divider makes.</summary>
/// <param name="Rule">The number of the rule that it is for, or -1.</param>
/// <param name="Step">When it comes, as <see cref="Time.Step"/>.</param>
/// <param name="Arguments">What its record takes, in that order: numbers, lists of them, texts, and records of their own.</param>
/// <param name="Body">For a loop: what is in it.</param>
sealed record MadeCommand(CommandKind Do, int Rule, int Step, IReadOnlyList<object?> Arguments, IReadOnlyList<MadeCommand>? Body = null);

/// <summary>Puts commands into the tables that Canopy's own rules read.</summary>
sealed class CommandTables
{
    readonly ProgramWriting.Input input;
    readonly FlatTables tables;
    readonly Ref<CommandForm>[] forms;

    /// <summary>What each kind of command takes: how many arguments, and which of them are lists that it always has.</summary>
    public static readonly IReadOnlyList<(CommandKind Kind, int Arguments, IReadOnlyList<Parameter> Lists)> Forms = [.. Enum.GetValues<CommandKind>().Select(FormOf)];

    public static Parameter Of(CommandKind kind, int number) => (Parameter)(32 * (int)kind + number);

    /// <summary>What the record of a command says of it. Lists that may be left out are stated where they are not.</summary>
    static (CommandKind, int, IReadOnlyList<Parameter>) FormOf(CommandKind kind)
    {
        var parameters = typeof(Schedule).Assembly.GetType($"{typeof(Schedule).Namespace}.{kind}", throwOnError: true)!.GetConstructors().Single(c => c.IsPublic).GetParameters();
        var names = parameters.Select(p => Enum.Parse<Parameter>(kind + p.Name)).ToList();
        if (names.Where((name, i) => name != Of(kind, i)).Any()) throw new InvalidOperationException($"The parameters of {kind} have another order than its record.");
        return (kind, names.Count, [.. names.Where((_, i) => parameters[i].ParameterType.IsArray && !parameters[i].IsOptional && kind != CommandKind.Loop)]);
    }

    public CommandTables(ProgramWriting.Input input, FlatTables tables)
    {
        (this.input, this.tables) = (input, tables);
        forms = [.. Forms.Select(f => input.CommandForm.Add(new(f.Kind, tables.Bytes(f.Kind.ToString()), input.ListOf.AddRange([.. f.Lists.Select(l => new ListOf(l))]))))];
    }

    readonly List<GivenCommand> given = [];
    readonly List<GivenArgument> arguments = [];

    public (Range<GivenCommand> Commands, Range<GivenArgument> Arguments) Add(IReadOnlyList<MadeCommand> commands)
    {
        given.Clear();
        arguments.Clear();
        for (var i = 0; i < commands.Count; i++)
        {
            Add(commands[i], new(commands[i].Step, i, 0));
            if (commands[i].Body is not { } body) continue;
            for (var j = 0; j < body.Count; j++) Add(body[j], new(commands[i].Step, i, j + 1));
        }

        return (input.GivenCommand.AddRange([.. given]), input.GivenArgument.AddRange([.. arguments]));
    }

    void Add(MadeCommand command, Time at)
    {
        given.Add(new(at, forms[(int)command.Do], command.Rule));
        for (var i = 0; i < command.Arguments.Count; i++) Add(at, Of(command.Do, i), command.Arguments[i]);
    }

    void Add(Time at, Parameter to, object? value)
    {
        void Say(ArgumentKind kind, long number = 0, string text = "", int item = 0, int field = 0, int place = 0) =>
            arguments.Add(new(at, to, item, field, place, kind, number, text.Length == 0 ? Range<byte>.Empty : tables.Bytes(text)));

        void One(object? one, int item = 0, int field = 0)
        {
            switch (one)
            {
                case null: Say(ArgumentKind.Null, 0, "", item, field); break;
                case bool so: Say(so ? ArgumentKind.True : ArgumentKind.False, 0, "", item, field); break;
                case int number: Say(ArgumentKind.Number, number, "", item, field); break;
                case GrownCombine combine: Say(ArgumentKind.Combine, (int)combine); break;
                case Rounds rounds: Say(ArgumentKind.Rounds, (int)rounds); break;
                case string text: Say(ArgumentKind.Text, 0, $"\"{text}\"", item, field); break;
                default: throw new NotSupportedException(one.GetType().Name);
            }
        }

        void Numbers(IEnumerable<int> numbers, int item = 0, int field = 0)
        {
            var place = 0;
            foreach (var number in numbers) Say(ArgumentKind.Number, number, "", item, field, ++place);
        }

        void Lists<T>(IEnumerable<IReadOnlyList<T>> lists, Action<int, IReadOnlyList<T>> each)
        {
            var item = 0;
            foreach (var list in lists)
            {
                Say(ArgumentKind.List, item: item);
                each(item++, list);
            }
        }

        void Records<T>(IEnumerable<T> records, Func<T, object?[]> fieldsOf)
        {
            var item = 0;
            foreach (var record in records)
            {
                Say(ArgumentKind.Record, item: item);
                var fields = fieldsOf(record);
                for (var field = 1; field <= fields.Length; field++)
                {
                    if (fields[field - 1] is int[] list)
                    {
                        Say(ArgumentKind.List, item: item, field: field);
                        Numbers(list, item, field);
                    }
                    else
                    {
                        One(fields[field - 1], item, field);
                    }
                }

                item++;
            }
        }

        switch (value)
        {
            case Reads reads: Numbers(reads.All); break;
            case FoundLater found: One(found.Number()); break;
            case IEnumerable<int> list:
                if (to is Parameter.ApplyScales or Parameter.SortTurns or Parameter.SortHalves) Say(ArgumentKind.LastList);
                Numbers(list);
                break;
            case IEnumerable<IReadOnlyList<int>> lists: Lists(lists, (item, list) => Numbers(list, item)); break;
            case IEnumerable<IReadOnlyList<string>> lists:
                Lists(lists, (item, list) =>
                {
                    for (var i = 0; i < list.Count; i++) Say(ArgumentKind.Long, 0, list[i], item, 0, i + 1);
                });
                break;
            case IEnumerable<FoldResult> results: Records(results, r => [r.Rows, r.Columns, r.Counted, r.Flags, r.Scale]); break;
            case IEnumerable<AlongResult> results: Records(results, r => [r.Rows, r.Columns, r.Bytes, r.Every]); break;
            case IEnumerable<object[]> records: Records(records, r => [.. r.Select(f => f is IEnumerable<int> list ? (int[])[.. list] : f)]); break;
            case IEnumerable<SpreadFact> facts: Records(facts, f => [f.Words, f.IsSmallest, f.Rows, f.Known, f.New, f.Later]); break;
            case IEnumerable<SpreadLink> links: Records(links, l => [l.From, l.Start, l.Members, l.To, l.Kernel, l.Rows]); break;
            default: One(value); break;
        }
    }
}
