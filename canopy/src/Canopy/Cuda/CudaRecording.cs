using Canopy.Parallel;

namespace Canopy.Cuda;

/// <summary>A part of what the card does: a kernel, or a loop over others.</summary>
abstract record CudaNode;

/// <summary>One kernel.</summary>
/// <param name="Kernel">A kernel of the pipeline by number, or -1 for one of <see cref="CudaCommands"/>.</param>
/// <param name="Command">The text of the command's kernel.</param>
/// <param name="Script">Where its part of the script begins.</param>
/// <param name="Rule">The rule it belongs to, or -1.</param>
/// <param name="Counter">Its own counter, by number.</param>
/// <param name="IsAlone">Whether one block does everything.</param>
/// <param name="Chain">
/// Which of the chains between two preparations it is in. The kernels of one run in order, and chains need nothing from each other. -1 is for
/// a kernel that waits for everything before it, as preparations do.
/// </param>
/// <param name="Node">Its number among the kernels that preparations may leave out, or -1.</param>
sealed record CudaStep(int Kernel, string? Command, int Script, int Rule, int Counter, bool IsAlone, int Chain = -1, int Node = -1) : CudaNode;

/// <summary>Steps that the card goes over until the last of them finds that nothing is left to do.</summary>
/// <param name="IsDecidedBefore">Whether the step before the loop decides about the first round too.</param>
/// <param name="IsOnce">Whether there is one round at most.</param>
sealed record CudaLoop(IReadOnlyList<CudaNode> Body, bool IsDecidedBefore = false, bool IsOnce = false) : CudaNode;

/// <summary>An output: where in the state its address and its row count are.</summary>
sealed record CudaOutput(int Column, int Slot, int Rows, bool IsNumbers = false);

/// <summary>
/// A schedule as one graph that the card runs by itself. It depends only on the schedule: how much there is to do, how often
/// loops go round and where everything is are found on the card.
/// </summary>
sealed class CudaRecording
{
    readonly Schedule schedule;
    readonly List<uint> script = [];
    readonly List<string> promises = [];
    readonly List<CudaOutput> outputs = [];
    List<CudaNode> nodes = [];

    // The preparation being written, the kernels that wait for it, and the places that are free after them.
    readonly List<uint> preparation = [];
    readonly List<(int Kernel, string? Command, int Script, bool IsAlone, int Phases, int Chain, Launch What)> waiting = [];

    /// <summary>Where the scripts of preparations begin.</summary>
    readonly List<int> preparations = [];

    /// <summary>The chain that kernels are added to.</summary>
    int chain;

    /// <summary>How many kernels preparations may leave out.</summary>
    int nodesLeftOut;

    /// <summary>The last of several preparations that have the launches of one round between them.</summary>
    CudaStep? stands;

    /// <summary>How many counters each phase of a kernel has: one for the shares or tiles that are taken, and one more for what it likes.</summary>
    const int CountersEach = 2;
    readonly List<int> finished = [];
    int counters;
    int counts = 1;
    int slots;
    int rule = -1;

    /// <summary>From how many rows on it goes which way.</summary>
    readonly CudaBounds bounds;

    readonly bool isAmple;

    /// <summary>Whether there may be so many rows that what is written to places in any order is written by regions of them.</summary>
    readonly bool isFar;

    /// <summary>Whether rows may be so many that kernels which can have fewer threads in a block do.</summary>
    public bool IsMany { get; }

    /// <summary>Whether there may be so many that the next bits of long keys move along with them.</summary>
    readonly bool carries;

    /// <param name="isLarge">Whether tables may be so large that rows are grouped by a hash table.</param>
    /// <param name="isAmple">Whether there is room for as many rows of each counted result as it could have, so that no pass needs another one for that.</param>
    public CudaRecording(Schedule schedule, bool capture, bool isLarge, bool isAmple, bool isFar, bool isMany, bool carries, CudaBounds bounds)
    {
        IsMany = isMany;
        (this.schedule, this.bounds, this.isAmple, this.isFar, this.carries) = (schedule, bounds, isAmple, isFar, carries);
        (Blocks, Longest, Allowed) = (NewCount(), NewCount(), NewCount());
        var levels = Levels.Of(Skip.FoundIn(isLarge ? Grouping.FoundIn(schedule.Commands) : schedule.Commands, schedule.Inputs.Select(t => t.Rows)));
        var liveness = new Liveness(schedule, capture, [.. levels.SelectMany(l => l)]);
        Record(levels, liveness);
        rule = -1;
        foreach (var table in schedule.Facts.Where(f => f.IsOutput || capture))
        {
            outputs.AddRange(table.Columns.Select(c => new CudaOutput(c, Slot(c), Rows(table.Rows), schedule.Numbers.ContainsKey(c))));
            outputs.AddRange(table.Unknown.Select(c => new CudaOutput(c, Slot(c), Rows(table.UnknownRows))));
        }

        outputs.AddRange(schedule.Rules.Where(r => r.Bytes >= 0).Select(r => new CudaOutput(r.Bytes, Slot(r.Bytes), Rows(r.Rows))));

        // The last preparation also notes when the last kernel ended. After it the outputs go to the host, one after another, which
        // needs no other wait than the one for the end.
        ReleaseFinished();
        (PublishTo, PublishRoom) = (NewCount(), NewCount());
        var before = NewCount();
        foreach (var (i, output) in outputs.Where(o => !o.IsNumbers).Index())
        {
            // One preparation has room for so many kernels, and a run that keeps every table has hundreds of outputs.
            if (i > 0 && i % OutputsAtOnce == 0) Flush();

            // A division on the card rounds up.
            var (words, after) = (NewCount(), NewCount());
            Add(Step.Divide, words, Scaled(output.Rows, SizeOf(output.Column)), 8);
            Run(CudaCommands.Publish, [words, Slot(output.Column), before, PublishTo, PublishRoom]);
            Add(Step.Add, after, before, words);
            before = after;
        }

        Add(Step.Scale, NewCount(), Rows(Schedule.One), 1);
        Flush();
        TimesStart = TemporaryCounts + counts + CudaPreparing.Followed;
        PlacesStart = TimesStart + schedule.Rules.Count + 1;
        MostPlaces = schedule.Columns.Length + slots;
        foreach (var at in preparations) CudaPreparing.Complete(script, at, PlacesStart, TimesStart);
        script.AddRange(new uint[PtxWriter.NumbersGiven]);
    }

    /// <summary>How many outputs one preparation gives to the host.</summary>
    const int OutputsAtOnce = 32;

    /// <summary>How many places a list of rows with better values has, besides two for each row that there is room for.</summary>
    const int MoreInList = 1024;

    const int MostTemporarySlots = 2048;

    int FirstSlot => CudaState.FirstCount + schedule.Counts;

    // An even number of places after the first column's, so that they are numbered as columns are.
    int TemporarySlots => FirstSlot + 2 * Math.Max(schedule.Columns.Length, (bounds.SlotsFrom - FirstSlot + 1) / 2);

    int TemporaryCounts => TemporarySlots + 2 * MostTemporarySlots;

    public uint[] Script => field ??= [.. script];

    public IReadOnlyList<CudaNode> Nodes => nodes;

    public IReadOnlyList<CudaOutput> Outputs => outputs;

    /// <summary>What to say about each promise that may be broken.</summary>
    public IReadOnlyList<string> Promises => promises;

    /// <summary>Where the state has the time that each rule took, and after that the list of what has a place.</summary>
    public int TimesStart { get; }

    public int PlacesStart { get; }

    /// <summary>How many columns could have a place at the same time.</summary>
    public int MostPlaces { get; }

    /// <summary>Where the state has the address of the list of kernels that preparations may leave out, and how many there are.</summary>
    public int NodesAt => TemporaryCounts;

    public int NodesLeftOut => nodesLeftOut;

    /// <summary>Where the state says how many blocks of 256 threads the card runs at a time.</summary>
    public int Blocks { get; }

    /// <summary>The same for how many nanoseconds a kernel goes on that works until nothing is left.</summary>
    public int Longest { get; }

    public int Counters => counters;

    /// <summary>Where the state has the address of the host's memory for the outputs, and how many words of 64 bits it has.</summary>
    public int PublishTo { get; private set; }

    public int PublishRoom { get; private set; }

    /// <summary>Where the state says how many bytes the host allows.</summary>
    public int Allowed { get; }

    /// <summary>Where in the state the address and the bytes of a column are.</summary>
    public int Slot(int column) => FirstSlot + 2 * column;

    public static int Rows(int count) => CudaState.FirstCount + count;

    /// <summary>The bytes that each row of a column has.</summary>
    public static int SizeOf(char storage) => storage switch { 'w' => 8, 'b' or 's' => 1, _ => 4 };

    /// <summary>What a command has a temporary place for has 32 bits.</summary>
    int SizeOf(int column) => column < schedule.Columns.Length ? SizeOf(schedule.Columns[column]) : 4;

    /// <summary>The column that has a place, for commands that are recorded as parts of others.</summary>
    int ColumnOf(int slot) => (slot - FirstSlot) / 2;

    int NewCount() => TemporaryCounts + counts++;

    /// <summary>For each column of rows in order whose groups are found next: where their sorted keys are, and the number that says whether they are there.</summary>
    readonly Dictionary<int, (int Keys, int Flag)> sortedKeys = [];

    static IEnumerable<Divide> DivisionsOf(IEnumerable<Command> commands, int order) =>
        commands.SelectMany(c => c is Loop loop ? DivisionsOf(loop.Body, order) : c is Divide divide && divide.Order == order ? [divide] : []);

    readonly Stack<int> freeSlots = [];

    /// <summary>A place for something that only this command needs.</summary>
    int NewSlot()
    {
        if (freeSlots.TryPop(out var free)) return free;
        if (slots == MostTemporarySlots) throw new InvalidOperationException("A command needs too many places.");
        return TemporarySlots + 2 * slots++;
    }

    void Add(Step step, int a, int b = 0, int c = 0, int d = 0, int e = 0) =>
        preparation.AddRange([(uint)step, (uint)a, (uint)b, (uint)c, (uint)d, (uint)e]);

    /// <summary>What is added to the preparation once everything else is in it, and to the one after it before anything else.</summary>
    readonly List<Action> lastSteps = [], nextSteps = [];

    /// <summary>Whether what these steps leave in use counts as needed without a step that says so.</summary>
    bool isCounted;

    /// <summary>
    /// Gives columns that have at most one entry for each row, or a few, as much of what is free as they could need, and says for how many rows that
    /// is. As soon as a kernel has found how many each has, the next preparation takes back the rest before anyone else gets a place. Only then what
    /// they have counts as needed.
    /// </summary>
    /// <param name="isAmple">Whether there is room for a result from each row.</param>
    /// <param name="isDoneAgain">Whether even a single result is made again if it had too little room. Then columns are only pushed together where that is needed.</param>
    void PlaceForNow(IReadOnlyList<FoldResult> results, int rows, int room, bool isAmple, bool isDoneAgain = false)
    {
        // One result gets all that is free, so that there is nothing to do again if that is too little: the run lacks room. So does one that has less
        // than was expected where there is room for all.
        var (bytes, isOnly) = (Math.Max(1, results.Sum(r => r.Scale * r.Columns.Sum(SizeOf))), (results.Count == 1 && !isDoneAgain) || isAmple);
        if (isAmple) room = rows;
        else Add(Step.RoomFor, room, rows, bytes, isOnly ? 1 : 0, results.Sum(r => r.Columns.Length));
        if (isOnly) nextSteps.Add(TrimAll);
        foreach (var result in results)
        {
            var entries = result.Scale == 1 ? room : Scaled(room, result.Scale);
            foreach (var column in result.Columns) Add(Step.PlaceForNow, Slot(column), entries, SizeOf(column));

            // If they had room, a little more than they need stays, so that no column is without any. Otherwise nothing does, so that they all find room again.
            if (isOnly) continue;
            nextSteps.Add(() =>
            {
                isCounted = false;
                var kept = NewCount();
                Add(Step.Kept, kept, Rows(result.Rows), room, 16);
                var made = result.Scale == 1 ? kept : Scaled(kept, result.Scale);
                foreach (var column in result.Columns) TrimColumn(column, made);
            });
        }

        void TrimAll()
        {
            var last = results.LastOrDefault(r => r.Columns.Length > 0);
            foreach (var result in results)
            {
                var found = result.Scale == 1 ? Rows(result.Rows) : Scaled(Rows(result.Rows), result.Scale);
                foreach (var (i, column) in result.Columns.Index())
                    Add(Step.TrimToFit, Slot(column), found, SizeOf(column), bytes / result.Scale, isCounted && result == last && i == result.Columns.Length - 1 ? results.Sum(r => r.Columns.Length) : 0);
            }

            if (last is null) isCounted = false;
        }
    }

    /// <summary>Gives a place to rows of so many bytes, and to some bytes more.</summary>
    void Place(int slot, int rows, int size = 4, int more = 0) => Add(Step.Place, slot, rows, size, more);

    /// <param name="more">How many rows there are besides.</param>
    void PlaceColumn(int column, int rows, int more = 0) => Place(Slot(column), rows, SizeOf(column), more * SizeOf(column));

    /// <summary>Gives back what a column has beyond its rows, once a kernel found how many there are.</summary>
    void TrimColumn(int column, int rows, int more = 0) => Add(Step.Trim, Slot(column), rows, SizeOf(column), more * SizeOf(column));

    int Scaled(int count, int by, int more = 0)
    {
        var result = NewCount();
        Add(Step.Scale, result, count, by, more);
        return result;
    }

    /// <summary>Adds a kernel that starts once all that is being prepared is ready. The first number says how much there is to do.</summary>
    /// <param name="rows">Where the state has how many rows it goes over, if it does nothing for none. For a command's kernel that is often plain to see.</param>
    /// <param name="total">A number of the state that is 0 after no rows, or 0.</param>
    void Run(string? command, int[] numbers, int kernel = -1, bool isAlone = false, int rows = -1, int total = 0)
    {
        // A command's kernel whose text ends like this only goes over rows.
        if (command is not null && command.EndsWith(CudaLibrary.EachRow, StringComparison.Ordinal)) rows = numbers[0];
        Wait(command, numbers, kernel, isAlone, rows < 0 ? new(Rows(Schedule.One), RuleOrNobody) : new(rows, RuleOrNobody, nodesLeftOut++, 256, total));
    }

    void Wait(string? command, int[] numbers, int kernel, bool isAlone, Launch what, int phases = 1)
    {
        if (command is not null) arguments.Check(command, numbers.Length);
        waiting.Add((kernel, command, Write(numbers.Select(n => (uint)n)), isAlone, phases, chain, what with { Command = command, Numbers = NumbersFor(command, numbers) }));
    }

    readonly KernelArguments arguments = new();

    /// <summary>The numbers with which a preparation carries a command out. One of its kernels stands for two that copy.</summary>
    static int[] NumbersFor(string? command, int[] numbers) =>
        command == CudaCommands.Take ? [numbers[0], numbers[1], 0, .. numbers.Skip(2)] : command == CudaCommands.Append ? [numbers[0], 0, .. numbers.Skip(1)] : numbers;

    int RuleOrNobody => rule < 0 ? schedule.Rules.Count : rule;

    /// <summary>Adds a kernel whose tiles wait for each other, and which so needs an epoch of its own for each phase.</summary>
    /// <param name="total">Where it says how much it found, if it need not run when there are no rows. Without it, it always runs.</param>
    /// <param name="last">The slot of a column that gets an entry after the last row, or 0.</param>
    /// <param name="rows">Where the state has how many rows it goes over, if the first number does not say so.</param>
    /// <param name="each">How many rows a tile has.</param>
    /// <param name="phases">How many times its blocks begin with a first share or tile. Most kernels do so once.</param>
    void RunChain(string? command, int[] numbers, int kernel = -1, int total = -1, int last = 0, bool isWide = false, int rows = -1, int each = 256, int phases = 1) =>
        Wait(command, [waiting.Sum(w => w.Phases), .. numbers], kernel, false, total < 0 ? new(Rows(Schedule.One), RuleOrNobody) : new(rows < 0 ? numbers[0] : rows, RuleOrNobody, nodesLeftOut++, each, total, last, isWide), phases);

    /// <summary>
    /// Adds a kernel that sorts. It has more tiles that say what they found than any other, and only the first chain has room for them, so it is in that one whoever
    /// asks for it. What it reads has to be there before this preparation.
    /// </summary>
    void RunSort(string command, int[] numbers, int total, int words)
    {
        var own = chain;
        chain = 0;
        RunChain(command, numbers, total: total, each: 2048, phases: CudaSorting.PhasesFor(words));
        chain = own;
    }

    int Write(IEnumerable<uint> numbers)
    {
        var start = script.Count;
        script.AddRange(numbers);
        return start;
    }

    /// <summary>Ends a preparation. What follows can use what its kernels write, and the room of what only they needed.</summary>
    void Flush()
    {
        foreach (var add in lastSteps) add();
        lastSteps.Clear();
        if (preparation.Count == 0 && waiting.Count == 0) return;
        if (waiting.Count > 0) Add(Step.Begin, counters, waiting.Sum(w => w.Phases), CountersEach);
        Prepare([.. waiting.Select(w => w.What)]);
        foreach (var (kernel, command, start, isAlone, phases, of, what) in waiting)
        {
            nodes.Add(new CudaStep(kernel, command, start, what.Rule, counters, isAlone, of, what.Node));
            counters += CountersEach * phases;
        }

        waiting.Clear();
        if (nextSteps.Count > 0)
        {
            // If there is only one, its last step makes what is in use then count as needed.
            isCounted = nextSteps.Count == 1;
            foreach (var add in nextSteps) add();
            nextSteps.Clear();
            if (!isCounted) Add(Step.Count, 0);
        }

        ReleaseFinished();
    }

    /// <summary>Adds what is being prepared, and says which kernels follow.</summary>
    /// <param name="isApart">Whether the preparation before must not do this one too.</param>
    void Prepare(IReadOnlyList<Launch> launches, bool isApart = false)
    {
        var launching = 0;
        foreach (var part in CudaPreparing.Compile(preparation, launches, NodesAt, FirstSlot..TemporaryCounts, TemporaryCounts + counts, bounds.CarriesOutFew, bounds.PushesAlways))
        {
            // One that follows another in the same round, or both in none, can be done by that. If it decides about a loop after it, that is for itself to say.
            // None can do what follows launches that several had between them: the last does not know whether those before it left kernels to run first.
            var node = -1;
            if (!isApart && nodes.FindLastIndex(n => n is not CudaStep { Chain: >= 0 }) is >= 0 and var before && nodes[before] is CudaStep { Kernel: -1, Command: null } other && other != stands)
                CudaPreparing.Follow(script, other.Script, script.Count, node = nodesLeftOut++);
            preparations.Add(Write(part));
            nodes.Add(new CudaStep(-1, null, preparations[^1], rule, 0, IsAlone: true, Node: node));
            if (part[4] != 0) launching++;
        }

        if (launching > 1) stands = (CudaStep)nodes[^1];
        preparation.Clear();
    }

    void ReleaseFinished()
    {
        foreach (var slot in finished)
        {
            Add(Step.Release, slot);
            if (slot >= TemporarySlots) freeSlots.Push(slot);
        }

        finished.Clear();
    }

    // Commands.

    /// <summary>Columns that the command which reads them now may do with as it likes.</summary>
    HashSet<int> given = [];

    /// <summary>Where a command waits for the kernels it has added, before it adds more.</summary>
    readonly record struct Pause;

    /// <summary>Records commands level by level.</summary>
    void Record(IReadOnlyList<IReadOnlyList<Command>> levels, Liveness liveness)
    {
        var position = 0;
        foreach (var level in levels)
        {
            IEnumerable<int> ended = [.. Enumerable.Range(position, level.Count).SelectMany(liveness.LastUsedBy)];
            position += level.Count;
            if (level is [Loop or Skip or Collapse or Flow])
            {
                if (level[0] is Loop loop) Record(loop);
                else if (level[0] is Skip skip) ended = Record(skip, ended);
                else if (level[0] is Flow flow) Record(flow);
                else Record((Collapse)level[0]);
                finished.AddRange(ended.Select(Slot));
                ReleaseFinished();
            }
            else
            {
                Record(level, ended);
            }

            begun.UnionWith(level.SelectMany(Liveness.WrittenBy));
        }
    }

    /// <summary>The columns that commands have written so far.</summary>
    readonly HashSet<int> begun = [];

    /// <summary>The row counts of pairs that nobody stores, because the one kernel that reads them finds them.</summary>
    readonly HashSet<int> unstored = [];

    /// <summary>How many loops the commands being recorded are in.</summary>
    int loops;

    /// <summary>Whether a command keeps some of such pairs. In a loop all rounds have the same places, and those are for each pair of a round.</summary>
    bool IsOfPairs(Command command) => command is Compact compact && unstored.Contains(compact.Rows) && loops == 0;

    /// <summary>
    /// Records commands as one branch of the graph. If they have nothing to do, nothing of it is launched, not even kernels without rows. Then the row
    /// counts that they would have made are zero, and their columns have no place.
    /// </summary>
    /// <param name="ended">The columns that no later command needs.</param>
    /// <returns>Those of them that may have a place even if nothing was launched.</returns>
    IEnumerable<int> Record(Skip skip, IEnumerable<int> ended)
    {
        var own = ended.Intersect(Liveness.WrittenBy(skip)).Except(begun).ToHashSet();
        if (waiting.Count > 0) Flush();
        ReleaseFinished();
        (rule, chain) = (skip.Rule, 0);
        foreach (var count in skip.Made) Add(Step.Subtract, Rows(count), Rows(Schedule.One), Rows(Schedule.One));
        Add(Step.Break, Rows(skip.Count));
        Add(Step.EndRound, 0, NewCount());
        Prepare([], isApart: true);
        var around = nodes;
        nodes = [];
        var levels = Levels.Of(skip.Body);
        Record(levels, new Liveness(own, [.. levels.SelectMany(l => l)]));
        if (waiting.Count > 0) Flush();
        ReleaseFinished();

        // What is only given back can be so after the branch, whether it was taken or not: a column without a place has nothing to give.
        if (preparation.Chunk(6).Any(s => (Step)s[0] != Step.Release)) Prepare([], isApart: true);
        around.Add(new CudaLoop(nodes, IsDecidedBefore: true, IsOnce: true));
        nodes = around;
        return ended.Where(c => !own.Contains(c));
    }

    /// <summary>
    /// Records commands that need nothing from each other. Each goes on to its next step together with the others, so
    /// they share their preparations.
    /// </summary>
    /// <param name="ended">The columns that no later command needs.</param>
    void Record(IEnumerable<Command> commands, IEnumerable<int> ended)
    {
        // What follows a group by its table waits until it is clear whether there is one. Who has most of the room for a while does not wait for that.
        if (commands.Any(c => c is Grouping) && commands.Where(c => c is Fold).ToList() is { Count: > 0 } folds)
        {
            Record(folds, []);
            commands = commands.Except(folds);
        }

        // Each that gets all the room there is has to be done before the next one asks what is free.
        while (commands.Skip(1).Any() && commands.FirstOrDefault(IsOfPairs) is { } first)
        {
            Record([first], []);
            commands = commands.Where(c => c != first).ToList();
        }

        // What only one of the commands reads, and nobody after them.
        given = [.. ended.Intersect(commands.SelectMany(c => Liveness.ColumnsOf(c).Distinct()).GroupBy(c => c).Where(c => c.Count() == 1).Select(c => c.Key))];
        var (withTiles, others) = (0, CudaSession.ChainsAside);
        var running = commands.Select(c => (c.Rule, Chain: ChainOf(c), Steps: Record(c).GetEnumerator())).ToList();
        while (true)
        {
            var next = running.Where(r =>
            {
                (rule, chain) = (r.Rule, r.Chain);
                return r.Steps.MoveNext();
            }).ToList();
            chain = 0;

            // Commands that only prepare share the preparation of whatever comes next.
            if (waiting.Count > 0) Flush();
            if (next.Count == 0) break;
            running = next;
        }

        finished.AddRange(ended.Select(Slot));
        ReleaseFinished();

        // Tiles say in the status what they found. The first chain has most of it, which sorts need, and a few others have some of their own.
        int ChainOf(Command command) => command switch
        {
            Parallel.Sort or Fold => 0,
            Compact when IsOfPairs(command) => 0,
            Apply or Take or Concat or Scatter or Pick or PickBest or Count or Update or Mark or Parallel.Chain or Cover => ++others,
            _ => withTiles++ % CudaSession.ChainsAside + 1,
        };
    }

    /// <summary>Records a loop. Every round uses the same places in the state, so one recording of it is enough.</summary>
    void Record(Loop loop)
    {
        if (loop is { Limit: 0, Body: [Push push, Break { Counts: [var news] }] } && news == push.News)
        {
            Record(push);
            return;
        }

        // Going round costs the card about as much as a few small kernels. So each time it does several rounds, and those after the last one have
        // nothing to do, which one preparation finds out for all of them. Beside many commands that is little, and all of them would be there several times.
        const int Few = 8;
        var times = Math.Max(1, bounds.RoundsAtOnce * Few / Math.Max(Few, loop.Body.Length));

        // It does as many rounds as its limit says and no more, so that has to be a number of whole ones.
        while (loop.Limit % times != 0) times--;
        loops++;
        Repeat((loop.Limit + times - 1) / times, () =>
        {
            for (var i = 0; i < times; i++)
            {
                if (i > 0) Flush();
                var levels = Levels.Of(loop.Body);
                var ends = new Liveness(loop, [.. levels.SelectMany(l => l)]);
                var position = 0;
                foreach (var level in levels)
                {
                    Record(level, Enumerable.Range(position, level.Count).SelectMany(ends.LastUsedBy));
                    position += level.Count;
                }

                rule = -1;
            }
        });
        loops--;
        foreach (var column in loop.Own) Add(Step.Release, Slot(column));
    }

    /// <summary>
    /// Records a closure as rows of bits, if the flow found too much to go on and there is room for the bits.
    /// </summary>
    /// <param name="over">Not zero if the flow stopped for it.</param>
    /// <returns>Where the state says whether rows of bits were taken.</returns>
    int Close(Flow flow, int over)
    {
        var closure = flow.Closure;
        var (isKeptFirst, before, links) = (closure[0] == 0, Rows(flow.Facts[0].Candidates), Rows(closure[4]));
        var (starts, ends, from, to) = (Slot(closure[2]), Slot(closure[3]), Slot(closure[5]), Slot(closure[6]));

        // Every start and every place gets a number, in the order of their values.
        // Unless the flow stopped for it, everything here has no rows.
        var (one, ways, twice) = (Rows(Schedule.One), NewCount(), NewCount());
        var (allLinks, allBefore) = (links, before);
        (links, before) = (NewCount(), NewCount());
        Add(Step.If, links, allLinks, over);
        Add(Step.If, before, allBefore, over);
        Add(Step.Scale, twice, links, 2);
        Add(Step.Add, ways, twice, before);
        var quarter = NewCount();
        Add(Step.Divide, quarter, links, CudaClosing.LinksForPlace);
        var (startCount, startValues, starting) = Numbered(before, before, closure[7], (before, starts));
        var (placeCount, placeValues, placed) = Numbered(ways, quarter, closure[8], (links, from), (links, to), (before, ends));

        // Now that starts and places are counted, rows of bits are taken or not. Without them there is nothing to do from here on.
        var isChosen = NewCount();
        Run(CudaClosing.Choose, [Allowed, placeCount, startCount, links, before, isChosen, isKeptFirst ? 1 : 0], isAlone: true);
        Flush();
        (links, before, placeCount, startCount) = (Chosen(links), Chosen(before), Chosen(placeCount), Chosen(startCount));
        int Chosen(int count)
        {
            var chosen = NewCount();
            Add(Step.IfAtMost, chosen, one, isChosen, count);
            return chosen;
        }

        // Places that lead to each other are one node.
        var (group, groupNumbers, groupOf, groups) = (NewSlot(), NewSlot(), NewSlot(), NewCount());
        Record(new Collapse(ColumnOf(placed[0]), ColumnOf(placed[1]), CountOf(links), CountOf(placeCount), ColumnOf(group)) { Rule = flow.Rule });
        rule = flow.Rule;
        Place(groupNumbers, placeCount);
        RunChain(CudaClosing.NumberGroups, [placeCount, group, groupNumbers, groups]);
        Flush();
        Place(groupOf, placeCount);
        Run(CudaClosing.Through, [placeCount, group, groupNumbers, groupOf]);
        Flush();
        finished.AddRange([group, groupNumbers]);
        List<int> Grouped(params (int Rows, int Places)[] all) => all.Select(a =>
        {
            var result = NewSlot();
            Place(result, a.Rows);
            Run(CudaClosing.Through, [a.Rows, a.Places, groupOf, result]);
            return result;
        }).ToList();
        var ofGroups = Grouped((links, placed[0]), (links, placed[1]), (before, placed[2]));
        Flush();

        // Whoever begins with a value of the first column needs others. If that is a place, it can be reached from the starts of all before it. If it is a start, that is a node of
        // its own, which leads where its places do.
        var (nodes, all, zero) = (NewCount(), NewCount(), NewCount());
        var (needs, needed, items) = (NewSlot(), NewSlot(), NewSlot());
        Add(Step.Subtract, zero, one, one);
        Add(Step.Add, nodes, groups, isKeptFirst ? startCount : zero);
        Add(Step.Add, all, links, isKeptFirst ? before : zero);
        Place(needs, all);
        Place(needed, all);
        Run(CudaClosing.PutBehind, [links, ofGroups[isKeptFirst ? 0 : 1], needs, zero, zero]);
        Run(CudaClosing.PutBehind, [links, ofGroups[isKeptFirst ? 1 : 0], needed, zero, zero]);
        if (isKeptFirst)
        {
            Run(CudaClosing.PutBehind, [before, starting[0], needs, links, groups]);
            Run(CudaClosing.PutBehind, [before, ofGroups[2], needed, links, zero]);
            Place(items, startCount);
            Run(CudaClosing.Count, [startCount, groups, items]);
        }
        else
        {
            Place(items, placeCount);
            Run(CudaClosing.PutBehind, [placeCount, groupOf, items, zero, zero]);
        }

        // Which bits are there at first: each place itself, or the starts that were found with it.
        var (own, ownNode, ownBit) = (isKeptFirst ? placeCount : before, NewSlot(), NewSlot());
        Place(ownNode, own);
        Place(ownBit, own);
        Run(CudaClosing.PutBehind, [own, isKeptFirst ? groupOf : ofGroups[2], ownNode, zero, zero]);
        if (isKeptFirst) Run(CudaClosing.Count, [own, zero, ownBit]);
        else Run(CudaClosing.PutBehind, [own, starting[0], ownBit, zero, zero]);
        var (itemCount, itemValues, bitCount, bitValues) = isKeptFirst ? (startCount, startValues, placeCount, placeValues) : (placeCount, placeValues, startCount, startValues);
        var (words, whole, used, began, some, warps, isUsed) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Run(CudaClosing.Plan, [Allowed, nodes, bitCount, all, itemCount, own, words, whole, used, began, some, warps, isUsed], isAlone: true);
        Flush();
        finished.AddRange([.. ofGroups, .. placed, .. starting, groupOf]);
        ReleaseFinished();

        // The links between different nodes, in both directions.
        var (between, kept) = (NewSlot(), NewCount());
        Place(between, some);
        Add(Step.Subtract, kept, one, one);
        RunChain(CudaComponents.Exists, [some, needed, needs, used, between, kept]);
        var (outs, ins, outStart, inStart, outTo, inFrom) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        foreach (var slot in new[] { outs, ins })
        {
            Place(slot, used);
            Run(CudaCommands.Fill, [used, slot, 0, 4]);
        }

        Flush();
        Run(CudaComponents.CountEnds, [kept, between, needed, needs, outs, ins]);
        Flush();
        Total(outs, used, outStart, NewCount());
        Total(ins, used, inStart, NewCount());
        foreach (var slot in new[] { outTo, inFrom }) Place(slot, kept);
        Run(CudaComponents.PlaceEnds, [kept, between, needed, needs, outs, ins, outStart, inStart, outTo, inFrom]);
        var (bits, queue, counters, two) = (NewSlot(), NewSlot(), NewSlot(), NewCount());
        Add(Step.Scale, two, one, 2);
        foreach (var (slot, rows, value) in new[] { (bits, whole, 0), (queue, used, -1), (counters, two, 0) })
        {
            Place(slot, rows);
            Run(CudaCommands.Fill, [rows, slot, value, 4]);
        }

        Flush();
        Run(CudaClosing.Begin, [began, ownNode, ownBit, words, bits]);
        Run(CudaClosing.Ready, [used, inStart, queue, counters]);
        Flush();
        Run(CudaClosing.Close, [used, words, outStart, outTo, inStart, inFrom, ins, queue, counters, bits], rows: used);
        Flush();
        finished.AddRange([between, outs, ins, outStart, inStart, outTo, inFrom, queue, counters, needs, needed, ownNode, ownBit]);
        ReleaseFinished();

        // How many facts each warp gives, and where they go.
        var (counted, begins, found) = (NewSlot(), NewSlot(), Rows(closure[9]));
        Place(counted, warps);
        Run(CudaClosing.CountBits, [warps, words, items, bits, counted]);
        Flush();
        Add(Step.Subtract, found, one, one);
        Total(counted, warps, begins, found);
        Flush();
        PlaceColumn(closure[10], found);
        PlaceColumn(closure[11], found);
        Run(CudaClosing.Give, [warps, words, items, bits, begins, itemValues, bitValues, Slot(closure[10]), Slot(closure[11])], rows: warps);
        Flush();
        finished.AddRange([counted, begins, bits, items, startValues, placeValues]);
        ReleaseFinished();
        return isUsed;

        // Every value of some columns gets a number, in the order of the values: its distance to the least one, if there are at most as many such numbers as the limit
        // says, and otherwise its place among the values that there are, which a table and a sort find.
        (int Count, int Values, List<int> Numbers) Numbered(int most, int limit, int turned, params (int Rows, int Values)[] columns)
        {
            var (range, two) = (NewSlot(), Scaled(one, 0, 2));
            var (isDirect, directCount, low) = (NewCount(), NewCount(), NewCount());
            Place(range, two);
            Run(CudaCommands.Fill, [two, range, 0, 4]);
            Flush();
            foreach (var (rows, column) in columns) Run(CudaClosing.Range, [rows, column, turned, range]);
            Flush();
            Run(CudaClosing.Decide, [range, limit, isDirect, directCount, low], isAlone: true);
            Flush();

            // What the table and the sort go over has no rows where the distance is the number.
            var (result, direct, hashed) = (new List<int>(), new List<int>(), new List<(int Rows, int Values)>());
            foreach (var (rows, column) in columns)
            {
                var (mine, other) = (NewCount(), NewCount());
                Add(Step.If, mine, rows, isDirect);
                Add(Step.IfNot, other, rows, isDirect);
                direct.Add(mine);
                hashed.Add((other, column));
                result.Add(NewSlot());
                Place(result[^1], rows);
            }

            var (hashedMost, count, table, numbers, values, total) = (NewCount(), NewCount(), NewSlot(), NewSlot(), NewSlot(), NewCount());
            Add(Step.IfNot, hashedMost, most, isDirect);
            var size = Scaled(hashedMost, 2, 2);
            Place(table, size, 8);
            Run(CudaCommands.Fill, [size, table, 0, 8]);
            Flush();
            foreach (var (rows, column) in hashed) Run(CudaClosing.Enter, [rows, column, table]);
            Flush();
            Place(numbers, size);
            Place(values, hashedMost);
            RunChain(CudaClosing.Number, [size, table, numbers, values, count]);
            Flush();
            var (keys, order, inOrder, places) = (NewSlot(), NewSlot(), NewSlot(), NewSlot());
            Place(keys, count);
            Run(CudaClosing.Turned, [count, values, turned, keys]);
            Flush();
            Place(order, count);
            foreach (var _ in Sort([keys], count, order, areSlots: true)) Flush();
            Flush();
            Add(Step.Add, total, count, directCount);
            Place(inOrder, total);
            Place(places, count);
            Run(CudaClosing.Ordered, [count, order, values, inOrder, places]);
            Run(CudaClosing.DirectValues, [directCount, low, turned, inOrder]);
            Flush();
            var found = new List<int>();
            foreach (var (rows, column) in hashed)
            {
                found.Add(NewSlot());
                Place(found[^1], rows);
                Run(CudaClosing.Find, [rows, column, table, numbers, found[^1]]);
            }

            Flush();
            for (var i = 0; i < columns.Length; i++)
            {
                Run(CudaClosing.Through, [hashed[i].Rows, found[i], places, result[i]]);
                Run(CudaClosing.Direct, [direct[i], columns[i].Values, turned, low, result[i]]);
            }

            Flush();
            finished.AddRange([range, table, numbers, values, keys, order, places, .. found]);
            ReleaseFinished();
            return (total, inOrder, result);
        }
    }

    /// <summary>
    /// The most rounds of a flow that goes on after rows of bits were not taken. A round ends when a table is full, which becomes at least twice as large then, or after the
    /// longest time a kernel may take.
    /// </summary>
    const int MostRoundsAfter = 1 << 20;

    /// <summary>Records a repeat without rounds. It is a loop all the same, because the kernel ends when a table is full, and goes on once that is larger. It also ends after some time, so that no kernel takes too long.</summary>
    void Record(Flow flow)
    {
        rule = flow.Rule;
        var (one, facts, control) = (Rows(Schedule.One), flow.Facts.Length, Slot(flow.Control));
        var (isFull, numbers, rooms, next) = (NewCount(), NewCount(), flow.Facts.Select(_ => NewCount()).ToList(), flow.Facts.Select(_ => NewCount()).ToList());
        foreach (var fact in flow.Facts) Add(Step.Subtract, Rows(fact.Rows), one, one);
        var sources = facts + flow.Given.Length;
        Add(Step.Scale, numbers, one, 0, CudaFlowing.WordsOf(sources, flow.Made.Length));
        Fill(flow.Control, numbers, 0);
        var (jobs, picked, put, team, jobWords, tasks, room, words, nothing) = (NewSlot(), NewSlot(), NewSlot(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Add(Step.Scale, jobWords, one, 0, CudaFlowing.MostJobs * CudaFlowing.JobWords);
        Place(jobs, jobWords);
        Run(CudaCommands.Fill, [jobWords, jobs, 0, 4]);
        foreach (var zero in new[] { tasks, nothing }) Add(Step.Subtract, zero, one, one);
        Place(picked, tasks);
        var left = NewCount();
        Add(Step.Gap, left);
        Run(CudaFlowing.Begin, [left, facts, .. Enumerable.Range(0, facts).SelectMany(i => new[] { Rows(flow.Facts[i].Candidates), next[i], CopiedOf(flow.Facts[i]) + RenewedOf(flow.Facts[i]) }), bounds.FlowRows], isAlone: true);

        // A fact may be about rows of another one that is made here too. Then there are as many places as that has room for.
        var places = flow.Facts.Select(f => Array.FindIndex(flow.Facts, g => g.Rows == f.Places) is >= 0 and var other ? rooms[other] : f.Places < 0 ? 0 : Rows(f.Places)).ToList();
        // The flow of a closure stops once it has found so many facts. Then they are found as rows of bits, which begin anew from what was there before the flow.
        // Where those do not fit, the flow goes on.
        var isClosure = flow.Closure.Length > 0 && bounds.CloseAfter != int.MaxValue;
        var (over, unused, resume, after, never) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Add(Step.Subtract, over, one, one);
        Add(Step.Scale, never, one, 0, int.MaxValue);
        if (isClosure) Add(Step.Scale, after, Rows(flow.Closure[4]), bounds.CloseAfter);
        Repeat(0, () => Round(isClosure ? after : never, isClosure ? over : unused));
        if (isClosure)
        {
            // All of that is one branch of the graph, decided by whether the flow stopped for it. Where the flow ended first, nothing of it is
            // launched, not even kernels without rows.
            if (waiting.Count > 0) Flush();
            ReleaseFinished();
            Add(Step.Break, over);
            Add(Step.EndRound, 0, NewCount());
            Prepare([], isApart: true);
            var around = nodes;
            nodes = [];

            var isUsed = Close(flow, over);
            rule = flow.Rule;
            foreach (var fact in flow.Facts) Add(Step.IfNot, Rows(fact.Rows), Rows(fact.Rows), isUsed);
            Add(Step.IfNot, resume, over, isUsed);
            Flush();

            // The step before decides about the first round too, so that no kernel of the loop is launched unless the flow goes on.
            Add(Step.Break, resume);
            Add(Step.EndRound, 0, NewCount());
            Prepare([], isApart: true);
            var outer = nodes;
            nodes = [];
            Round(never, unused);
            if (waiting.Count > 0) Flush();

            // It ends by count too, whatever the step before decided: a fault there may give too few facts, but the card goes on.
            Add(Step.EndRound, MostRoundsAfter, NewCount());
            Flush();
            outer.Add(new CudaLoop(nodes, IsDecidedBefore: true));
            nodes = outer;

            ReleaseFinished();
            Prepare([], isApart: true);
            around.Add(new CudaLoop(nodes, IsDecidedBefore: true, IsOnce: true));
            nodes = around;
        }

        void Round(int cap, int isOver)
        {
            // Everything gets room for what is there and for more. At first nothing has any.
            var (larger, tables, lists) = (new List<(int To, int From)>(), new List<(int To, int From)>(), new List<Action>());
            for (var i = 0; i < facts; i++) Add(Step.Scale, rooms[i], next[i], 1);
            for (var i = 0; i < facts; i++)
            {
                // What is done for one fact needs nothing from the others.
                var (fact, all, known) = (flow.Facts[i], rooms[i], Rows(flow.Facts[i].Rows));
                var own = chain = CudaSession.ChainsAside + 1 + i;
                Lengthen([.. fact.Columns.Select(c => (c, SizeOf(c)))], all, known, nothing, larger);
                Widen(fact.Ready, all, 0);
                foreach (var first in fact.Firsts) Widen(first, places[i], -1);
                if (fact.Sizes >= 0) Widen(fact.Sizes, places[i], 0);
                if (fact.List >= 0)
                {
                    // The list is made again of the rows that say so. It has room for each of them, and for as many again.
                    Widen(fact.Pending, all, 0);
                    var (capacity, counters) = (Scaled(all, 2, MoreInList), CudaFlowing.LineOf(i, 0) * CudaFlowing.Line);
                    Add(Step.Release, Slot(fact.List));
                    Place(Slot(fact.List), capacity);
                    Run(CudaCommands.Fill, [capacity, Slot(fact.List), -1, 4]);
                    lists.Add(() =>
                    {
                        chain = own;
                        Run(CudaFlowing.List, [known, Slot(fact.List), Slot(fact.Pending), control, counters]);
                    });
                }


                // Lists get more places and stay as they are otherwise.
                var twice = Scaled(all, 2);
                foreach (var heads in fact.Indexes)
                {
                    var (spare, size, before) = (NewSlot(), NewCount(), NewCount());
                    Add(Step.Grow, spare, Slot(heads), twice, 4, size);
                    Run(CudaFlowing.Split, [size, Slot(heads), spare, before]);
                    larger.Add((Slot(heads), spare));
                }

                if (fact.Slots < 0) continue;

                // Every row gets another place in a larger table.
                if (fact.IsKeyed)
                {
                    var (spare, size, before, moved) = (NewSlot(), NewCount(), NewCount(), NewCount());
                    Add(Step.GrowExactly, spare, Slot(fact.Slots), twice, 8, size);
                    Run(CudaCommands.Fill, [size, spare, -1, 8]);
                    lists.Add(() =>
                    {
                        chain = own;
                        Add(Step.If, moved, before, size);
                        Run(CudaFlowing.MoveKeys, [moved, Slot(fact.Slots), spare]);
                    });
                    tables.Add((Slot(fact.Slots), spare));
                    continue;
                }

                var (renewed, again) = (NewCount(), NewCount());
                Add(Step.RenewExactly, Slot(fact.Slots), twice, 8, renewed);
                Run(CudaCommands.Fill, [renewed, Slot(fact.Slots), -1, 8]);
                Add(Step.If, again, known, renewed);
                lists.Add(() =>
                {
                    chain = own;
                    Run(CudaGrowing.Rehash, [again, Slot(fact.Slots), fact.Held.Length, .. fact.Held.Select(Slot)]);
                });
            }

            Flush();
            Adopt(larger);
            foreach (var list in lists) list();
            chain = 0;
            Flush();
            Adopt(tables);

            // Every block may put down as many tasks as it can have, and those that nobody has picked up are there too.
            Add(Step.Gap, left);
            Run(CudaFlowing.Team, [left, team, Blocks, flow.Tasks * flow.TaskWords * 4], isAlone: true);
            Flush();
            Add(Step.Scale, room, team, flow.Tasks);
            Add(Step.Add, room, room, tasks);
            Add(Step.Scale, words, room, flow.TaskWords);
            Place(put, words);
            Flush();
            Run(null, [picked, tasks, put, jobs, team, Longest], flow.Kernel);
            Flush();
            for (var i = 0; i < facts; i++)
            {
                if (flow.Facts[i].List < 0) continue;
                Run(CudaFlowing.Unlist, [Scaled(rooms[i], 2, MoreInList), Slot(flow.Facts[i].List), Slot(flow.Facts[i].Pending), control, CudaFlowing.LineOf(i, 0) * CudaFlowing.Line]);
                Flush();
            }

            Add(Step.Gap, left);
            Run(CudaFlowing.Mend, [left, control, isFull, tasks, facts, .. Enumerable.Range(0, facts).SelectMany(i => new[] { rooms[i], Rows(flow.Facts[i].Rows), next[i], CopiedOf(flow.Facts[i]), RenewedOf(flow.Facts[i]), flow.Facts[i].List < 0 ? 0 : 1 }), cap, isOver], isAlone: true);
            Flush();
            Add(Step.Exchange, picked, put, one);
            Add(Step.Release, put);
            Add(Step.Break, isFull);

            void Adopt(List<(int To, int From)> all)
            {
                foreach (var (to, from) in all)
                {
                    Add(Step.Adopt, to, from);
                    freeSlots.Push(from);
                }
            }

            void Widen(int column, int rows, int value)
            {
                var (spare, size, before) = (NewSlot(), NewCount(), NewCount());
                Add(Step.Lengthen, spare, Slot(column), rows, 4, size);
                Run(CudaGrowing.Widen, [size, Slot(column), spare, before, value, spare + 1]);
                larger.Add((Slot(column), spare));
            }
        }

        finished.AddRange([jobs, picked, put]);
        for (var i = 0; i < flow.Made.Length; i++) Add(Step.Hear, Rows(flow.Made[i]), control, CudaFlowing.NumbersAt(sources) + i);
        for (var i = 0; i < facts; i++)
        {
            var fact = flow.Facts[i];
            foreach (var column in fact.Columns) TrimColumn(column, Rows(fact.Rows));
            if (fact.Problem is null && fact.TooDeep is null) continue;

            // Which of the two it was says what the number is.
            var (wrong, isDeep) = (NewCount(), NewCount());
            Add(Step.Hear, wrong, control, CudaFlowing.LineOf(i, CudaFlowing.Wrong) * CudaFlowing.Line);
            if (fact.TooDeep is { } deep)
            {
                Add(Step.IfMore, isDeep, wrong, 1, one);
                Promise(isDeep, deep);
            }

            if (fact.Problem is { } problem) Promise(wrong, problem);
        }

        rule = -1;

        // A row's bytes in columns that are copied when they get longer, and in the table that is made again.
        int CopiedOf(FlowTable fact) => fact.Columns.Sum(SizeOf) + 4 + 8 * fact.Indexes.Length + (fact.IsKeyed ? 16 : 0) + (fact.List < 0 ? 0 : 4);

        int RenewedOf(FlowTable fact) => (fact.Slots < 0 || fact.IsKeyed ? 0 : 16) + (fact.List < 0 ? 0 : 8);

        void Fill(int column, int rows, int value)
        {
            PlaceColumn(column, rows);
            Run(CudaCommands.Fill, [rows, Slot(column), value, SizeOf(column)]);
        }

        void Promise(int count, string problem)
        {
            Add(Step.MustEqual, NewCount(), count, promises.Count);
            promises.Add(problem);
        }
    }

    /// <summary>Records a loop with only one preparation in each round, which decides about the next round and also begins it.</summary>
    /// <param name="scripts">The parts of the script with which each round runs the kernel, one after another.</param>
    void Repeat(IReadOnlyList<int> scripts, int kernel, Action after)
    {
        Add(Step.Begin, counters, scripts.Count, CountersEach);
        var first = counters;
        Prepare([]);
        var round = new List<CudaNode>();
        foreach (var script in scripts)
        {
            round.Add(new CudaStep(kernel, null, script, rule, counters, false));
            counters += CountersEach;
        }

        after();
        Add(Step.Begin, first, scripts.Count, CountersEach);
        Add(Step.EndRound, 0, NewCount());
        var before = nodes;
        nodes = round;
        Prepare([]);
        nodes = before;
        nodes.Add(new CudaLoop(round));
    }

    void Repeat(int limit, Action body)
    {
        Flush();
        var outer = nodes;
        nodes = [];
        body();
        if (waiting.Count > 0) Flush();
        Add(Step.EndRound, limit, NewCount());
        Flush();
        outer.Add(new CudaLoop(nodes));
        nodes = outer;
    }

    /// <summary>
    /// Goes over the rows of all rules again while that finds much that is new, or ever less, before anyone builds the lists of those that wait. A pass
    /// over all rows reads them one after another, so where they are many for each row of the fact, and lead far in few passes, it costs less than the lists
    /// and the queue that follow them. Where rows are few, or a fact goes a long way, nothing is gained, and the queue does it.
    /// </summary>
    void Sweep(Mark mark)
    {
        const int Passes = 16, Dense = 8, Much = 64, Less = 8;
        var (factRows, one) = (Rows(mark.SweptRows), Rows(Schedule.One));
        var (isDense, words, total, before, found, previous) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Flush();
        Add(Step.Above, isDense, Rows(mark.Rows), Scaled(factRows, Dense));
        Add(Step.Divide, words, factRows, 32);
        foreach (var zero in new[] { before, previous }) Add(Step.Subtract, zero, one, one);

        // Not to have looked is not to have found all.
        Add(Step.Scale, found, one, 1);
        Repeat(Passes, () =>
        {
            Add(Step.Break, isDense);
            Add(Step.Subtract, total, one, one);
            Run(CudaComponents.Marked, [words, Slot(mark.Swept), total]);
            Flush();
            Add(Step.Subtract, found, total, before);
            Add(Step.Scale, before, total, 1);
            var (isMuch, isLess, goes) = (NewCount(), NewCount(), NewCount());
            Add(Step.Above, isMuch, Scaled(found, Much), factRows);
            Add(Step.Above, isLess, previous, Scaled(found, Less));
            Add(Step.If, isLess, isLess, found);
            Add(Step.Add, goes, isMuch, isLess);
            Add(Step.Scale, previous, found, 1);
            Add(Step.Break, goes);
            Run(null, [], mark.Kernel, rows: Rows(mark.Rows));
        });

        Add(Step.Scale, Rows(mark.Left), found, 1);
        var none = NewCount();
        Add(Step.IfNot, none, words, found);
        Run(CudaCommands.Fill, [none, Slot(mark.Unspread), 0, 4]);
        Flush();
    }

    /// <summary>Lets facts spread until nothing is new.</summary>
    void Record(Push push)
    {
        rule = push.Rule;
        Flush();

        if (push.Facts.Length <= CudaLibrary.MostSpread)
        {
            RecordSpread(push);
            return;
        }

        // Rows that so many wait for that one warp would be the last to finish are listed for all.
        var jobs = NewSlot();
        Place(jobs, Rows(Schedule.One), 16 * CudaLibrary.MostJobs);
        Repeat([.. Enumerable.Range(0, push.Times).Select(i => Write([(uint)i, (uint)(i & 1), (uint)jobs]))], push.Kernel, () =>
        {
            Add(Step.Hear, Rows(push.News), Slot(push.Changed));
            Add(Step.Scale, Rows(push.Rounds), Rows(push.Rounds), 1, push.Times);
            Add(Step.Break, Rows(push.News));
        });
        finished.Add(jobs);
        rule = -1;
    }

    /// <summary>The same without rounds: one kernel goes on until nothing is left.</summary>
    void RecordSpread(Push push)
    {
        var room = NewCount();
        Add(Step.Scale, room, Rows(push.Facts[0]), 1);
        foreach (var fact in push.Facts.Skip(1)) Add(Step.Add, room, room, Rows(fact));

        // Rows with values may be in the queue again. A place is used again only long after a row was taken from it.
        if (push.Spreads.Any(s => s.Words >= 0)) Add(Step.Scale, room, room, 1, 1 << 17);
        var one = Rows(Schedule.One);
        if (push.Links.Length == 0)
        {
            RunQueue(null, push.Kernel, room, []);
            Add(Step.Add, Rows(push.Rounds), Rows(push.Rounds), one);
            rule = -1;
            return;
        }

        var (stopped, others, hasShortcuts) = (NewCount(), NewCount(), push.Links[0].Kernel >= 0);
        var links = push.Links.Select(l => hasShortcuts ? Rows(l.Rows) : NewCount()).ToArray();
        if (!hasShortcuts)
            for (var i = 0; i < links.Length; i++) Add(Step.Divide, links[i], Slot(push.Links[i].Members) + 1, 4);

        // Shortcuts are found once. Then nothing stops any more.
        var (doublings, starts, shortcuts, made) = (Rows(push.Rounds), NewSlot(), 0, NewCount());
        Add(Step.Release, starts);
        var firsts = push.Spreads.Select(_ => hasShortcuts ? NewCount() : 0).ToArray();
        if (hasShortcuts)
        {
            Add(Step.Subtract, doublings = NewCount(), one, one);
            Add(Step.Subtract, made, one, one);
            shortcuts = NewSlot();
        }

        Go();
        var needed = new List<int> { starts };
        var outer = nodes;
        nodes = [];
        if (hasShortcuts)
        {
            needed.AddRange(FindShortcuts(push, room, starts, shortcuts, made, firsts));
            Add(Step.Scale, doublings, one, 0, 63);
        }
        else
        {
            Leap(push, room, starts);
        }

        Go();
        outer.Add(new CudaLoop(nodes, IsDecidedBefore: true));
        nodes = outer;
        finished.AddRange(needed);
        rule = -1;

        // Goes on until nothing is left, or until long chains are.
        void Go()
        {
            Add(Step.Subtract, stopped, one, one);
            RunQueue(null, push.Kernel, room, [stopped, doublings, links.Length, .. links, .. hasShortcuts ? [starts, shortcuts, made, .. firsts.Where((_, i) => push.Spreads[i].New >= 0)] : Array.Empty<int>()]);
            Add(Step.Add, Rows(push.Rounds), Rows(push.Rounds), one);
            Add(Step.Break, stopped);
            Add(Step.EndRound, 0, others);
            Prepare([], isApart: true);
        }
    }

    /// <summary>Lets every row learn from one that may be far away.</summary>
    /// <param name="groups">Gets the group of each row, if one leap was not enough.</param>
    void Leap(Push push, int room, int groups)
    {
        var (picks, one, isSecond, those) = (NewSlot(), Rows(Schedule.One), NewCount(), NewCount());

        // The kernel in which facts spread needs its queue again after this. So the places that it just had are kept for it.
        int[] queue = [NewSlot(), NewSlot(), NewSlot()];
        PlaceQueue(queue[0], queue[1], queue[2], room);
        Place(picks, room);
        Run(CudaCommands.Fill, [room, picks, -1, 4]);
        var (first, before) = (new int[push.Spreads.Length], NewCount());
        Add(Step.Subtract, before, room, room);

        // There has been one round before the first leap.
        Add(Step.Subtract, isSecond, Rows(push.Rounds), one);
        Add(Step.IfNot, isSecond, isSecond, groups + 1);
        Add(Step.If, those, room, isSecond);
        Add(Step.PlaceIfAllowed, groups, those, 4, 0, Allowed);
        Add(Step.If, those, those, groups + 1);
        Run(CudaComponents.Alone, [those, groups]);
        for (var i = 0; i < first.Length; i++)
        {
            if (push.Spreads[i].New < 0) continue;
            first[i] = before;
            Add(Step.Add, before = NewCount(), first[i], Rows(push.Spreads[i].Rows));
        }

        Flush();
        foreach (var link in push.Links)
            foreach (var back in push.Links.Where(b => b.From == link.To && b.To == link.From))
                Run(CudaLeaping.Unite, [
                    Rows(push.Spreads[link.From].Rows), link.Start < 0 ? 0 : Slot(link.Start), Slot(link.Members), first[link.From], Rows(push.Spreads[link.To].Rows),
                    back.Start < 0 ? 0 : Slot(back.Start), Slot(back.Members), first[link.To], those, groups]);
        Flush();
        Run(CudaComponents.Shorten, [those, groups]);
        Flush();
        Run(CudaComponents.United, [those, groups]);
        Flush();
        for (var i = 0; i < first.Length; i++)
            if (push.Spreads[i].New >= 0) Run(CudaLeaping.Begin, [Rows(push.Spreads[i].Rows), Slot(push.Spreads[i].Known), first[i], picks, groups]);
        Flush();
        foreach (var link in push.Links)
        {
            var (from, to) = (Rows(push.Spreads[link.From].Rows), Rows(push.Spreads[link.To].Rows));
            Run(CudaLeaping.Offer, [from, link.Start < 0 ? 0 : Slot(link.Start), Slot(link.Members), first[link.From], first[link.To], to, picks, Rows(push.Rounds), groups]);
        }

        Run(CudaLeaping.Follow, [room, picks, Rows(push.Rounds)]);
        for (var i = 0; i < first.Length; i++)
        {
            if (push.Spreads[i].New < 0) continue;
            var words = NewCount();
            Add(Step.Divide, words, Rows(push.Spreads[i].Rows), 32);
            Run(CudaLeaping.End, [words, Rows(push.Spreads[i].Rows), Slot(push.Spreads[i].Known), Slot(push.Spreads[i].New), first[i], picks, groups]);
        }

        finished.Add(picks);
        Flush();
        finished.AddRange(queue);
        ReleaseFinished();
    }

    /// <summary>
    /// Finds shortcuts along chains, and then along the chains of those, as long as each graph has at most half as many links as the one before. If
    /// the host does not allow the memory for that, there are none.
    /// </summary>
    /// <param name="queued">Where the state says how often rows can be put in the queue.</param>
    /// <param name="starts">Gets where the shortcuts of each row begin, if there are any.</param>
    /// <param name="made">Gets how many there are.</param>
    /// <param name="firsts">Get the numbers of the facts' first rows among those of all facts.</param>
    /// <returns>What must stay until nothing spreads any more.</returns>
    IReadOnlyList<int> FindShortcuts(Push push, int queued, int starts, int shortcuts, int made, int[] firsts)
    {
        const int Link = 4 * 5, Way = 4 * 5, Word = 4, EachPost = 12 * Word + 3 * (Word + Link);
        var one = Rows(Schedule.One);
        var (rows, all, before) = (NewCount(), NewCount(), push.Links.Select(_ => NewCount()).ToArray());
        foreach (var zero in new[] { rows, all, made }) Add(Step.Subtract, zero, one, one);
        for (var i = 0; i < firsts.Length; i++)
        {
            if (push.Spreads[i].New < 0) continue;
            Add(Step.Scale, firsts[i], rows, 1);
            Add(Step.Add, rows, rows, Rows(push.Spreads[i].Rows));
        }

        for (var i = 0; i < before.Length; i++)
        {
            Add(Step.Scale, before[i], all, 1);
            Add(Step.Add, all, all, Rows(push.Links[i].Rows));
        }

        // The links, what comes before and after each, what leads to each row and the best words are one place, so that there is all of it or nothing.
        var (first, links, counting, previous, had, into, best) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        var bytes = Scaled(all, Link + 2 * Word);
        Add(Step.Add, bytes, bytes, Scaled(rows, 4 * Word));

        // The kernel in which facts spread needs its queue again after this. So the places that it just had are kept for it.
        int[] queue = [NewSlot(), NewSlot(), NewSlot()];
        PlaceQueue(queue[0], queue[1], queue[2], queued);
        Add(Step.PlaceIfAllowed, first, bytes, 1, 0, Allowed);
        Add(Step.Part, links, first, one, 0);
        Add(Step.Part, previous, links, all, Link);
        Add(Step.Part, had, previous, all, Word);
        Add(Step.Part, into, had, all, Word);
        Add(Step.Part, best, into, rows, 3 * Word);
        Add(Step.Scale, counting, one, 0);
        var count = NewCount();
        Add(Step.If, count, all, first + 1);
        for (var i = 0; i < before.Length; i++)
        {
            var (link, those) = (push.Links[i], NewCount());
            Add(Step.If, those, Rows(link.Rows), first + 1);
            Run(null, [those, links, before[i], firsts[link.From], firsts[link.To], Rows(push.Spreads[link.From].Rows), Rows(push.Spreads[link.To].Rows)], link.Kernel, rows: those);
        }

        for (var i = 0; i < firsts.Length; i++)
        {
            var (fact, those) = (push.Spreads[i], NewCount());
            if (fact.New < 0) continue;
            Add(Step.If, those, Rows(fact.Rows), first + 1);
            Run(CudaShortcuts.Begin, [those, Slot(fact.Known), SlotOrNone(fact.Words), Turning(fact), firsts[i], best]);
        }

        // What each graph needs besides is known once the first has been looked at. No later one has more posts, and all together have at most three times as many.
        var (second, list, ways, next, isEnd, found, more) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        Place(more, one);
        Repeat(0, () =>
        {
            var (counted, ended, posts, room, those) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
            foreach (var zero in new[] { counted, ended, posts }) Add(Step.Subtract, zero, one, one);
            foreach (var command in new[] { CudaShortcuts.Clear, CudaShortcuts.Arrive, CudaShortcuts.Connect, CudaShortcuts.Tally })
            {
                Run(command, [count, links, counting, previous, had, into, counted, ended, posts]);
                Flush();
            }

            Add(Step.Scale, ended, ended, 2);
            Add(Step.IfAtMost, posts, ended, counted, posts);
            Add(Step.PlaceIfAllowed, second, posts, EachPost, 0, Allowed);
            Add(Step.If, posts, posts, second + 1);
            Add(Step.Divide, room, second + 1, EachPost);
            Add(Step.Part, list, second, one, 0);
            Add(Step.Part, ways, list, room, Word);
            Add(Step.Part, next, ways, room, Way);
            Add(Step.Part, isEnd, second, room, 12 * Word);
            Add(Step.Part, found, isEnd, room, 3 * Word);
            Add(Step.If, those, count, posts);
            RunChain(CudaShortcuts.List, [those, previous, had, list]);
            Flush();
            Run(CudaShortcuts.Walk, [posts, list, links, previous, had, best, ways]);
            var span = NewCount();
            Add(Step.Scale, span, one, 1);
            Repeat(0, () =>
            {
                Run(CudaCommands.Fill, [one, more, 0, 4]);
                Flush();
                Run(CudaShortcuts.Double, [posts, ways, next, more]);
                Flush();

                // After so many doublings whoever has not come to where its chain begins goes round in a circle.
                var left = NewCount();
                Add(Step.Hear, left, more);
                Add(Step.Exchange, ways, next, one);
                Add(Step.Scale, span, span, 2);
                Add(Step.IfAtMost, left, span, posts, left);
                Add(Step.Break, left);
            });
            Run(CudaShortcuts.Give, [posts, list, links, ways, best]);
            RunChain(CudaShortcuts.Shorten, [posts, list, links, ways, found, isEnd, made, count], total: count);
            Flush();
            Add(Step.Part, links, found, made, Link);
            Add(Step.Part, counting, isEnd, made, Word);
            Add(Step.Add, made, made, count);
            Add(Step.Break, count);
        });

        // Those of each row are put together where the links and the posts were.
        var (places, rest) = (NewCount(), NewCount());
        Add(Step.If, places, rows, made);
        Add(Step.Part, starts, into, rows, Word);

        // What finds where they begin writes one number even for no rows, so there must be room for that in any case.
        Add(Step.If, starts, starts, first + 1, more);
        Add(Step.Part, shortcuts, second, one, 0);
        Run(CudaCommands.Fill, [places, into, 0, 4]);
        Flush();
        Run(CudaShortcuts.Count, [made, found, into]);
        Flush();
        RunChain(CudaCommands.Total, [places, into, 0, starts, rest, 1]);
        Flush();
        Run(CudaShortcuts.Order, [made, found, into, starts, shortcuts]);
        for (var i = 0; i < firsts.Length; i++)
        {
            var (fact, words) = (push.Spreads[i], NewCount());
            if (fact.New < 0) continue;
            Add(Step.Divide, words, Rows(fact.Rows), 32);
            Run(CudaShortcuts.End, [words, Rows(fact.Rows), Slot(fact.Known), Slot(fact.New), Slot(fact.Later), firsts[i], best, SlotOrNone(fact.Words), Turning(fact), first]);
        }

        Flush();
        finished.AddRange(queue);
        ReleaseFinished();
        return [first, links, counting, previous, had, into, best, second, list, ways, next, isEnd, found, more];
    }

    /// <summary>What turns the words of a fact round if the largest is the best.</summary>
    static int Turning(SpreadFact fact) => fact.Words >= 0 && !fact.IsSmallest ? -1 : 0;

    /// <summary>Gives places to what such a kernel needs, and says how many numbers all warps count and how many the jobs have.</summary>
    (int Counts, int Entries) PlaceQueue(int counted, int jobs, int queue, int room)
    {
        var (counts, entries) = (Scaled(Rows(Schedule.One), 17 * 32), Scaled(Rows(Schedule.One), 4 * CudaLibrary.MostJobs));
        Place(counted, counts);
        Place(jobs, entries);
        Place(queue, room);
        return (counts, entries);
    }

    /// <summary>Runs a kernel in which work makes more work. What is being prepared and what has been added are done before.</summary>
    /// <param name="room">Where the state says how often rows can be put in its queue.</param>
    /// <param name="numbers">What the kernel needs besides.</param>
    void RunQueue(string? command, int kernel, int room, int[] numbers)
    {
        var (counted, jobs, queue) = (NewSlot(), NewSlot(), NewSlot());
        var (counts, entries) = PlaceQueue(counted, jobs, queue, room);
        Run(CudaCommands.Fill, [counts, counted, 0, 4]);
        Run(CudaCommands.Fill, [entries, jobs, 0, 4]);
        Run(CudaCommands.Fill, [room, queue, -1, 4]);
        Flush();
        Run(command, [0, counted, jobs, queue, room, .. numbers], kernel);
        finished.AddRange([counted, jobs, queue]);
        Flush();
    }

    void Record(Collapse collapse)
    {
        rule = collapse.Rule;
        Flush();
        var (links, rows, one) = (Rows(collapse.Links), Rows(collapse.Rows), Rows(Schedule.One));
        var (from, to, group) = (Slot(collapse.From), Slot(collapse.To), Slot(collapse.Group));
        if (collapse.IsEitherWay)
        {
            PlaceColumn(collapse.Group, rows);
            Run(CudaComponents.Alone, [rows, group]);
            Flush();
            Run(CudaComponents.Unite, [links, from, to, rows, group]);
            Flush();
            Run(CudaComponents.Shorten, [rows, group]);
            Flush();
            Run(CudaComponents.United, [rows, group]);
            Flush();
            rule = -1;
            return;
        }

        var (left, next) = (NewSlot(), NewSlot());
        var (all, count) = (NewCount(), NewCount());
        PlaceColumn(collapse.Group, rows);
        Place(left, links);
        Run(CudaCommands.Fill, [rows, group, 0, 4]);
        RunChain(CudaComponents.Exists, [links, from, to, rows, left, all]);
        Flush();
        Add(Step.Trim, left, all, 4);
        var (outs, ins, outStart, inStart, outTo, inFrom, marks, best) = (NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot(), NewSlot());
        foreach (var slot in new[] { outs, ins })
        {
            Place(slot, rows);
            Run(CudaCommands.Fill, [rows, slot, 0, 4]);
        }

        // The links of each row, in both directions.
        Run(CudaComponents.CountEnds, [all, left, from, to, outs, ins]);
        Flush();
        Total(outs, rows, outStart, NewCount());
        Total(ins, rows, inStart, NewCount());
        var outFrom = NewSlot();
        foreach (var slot in new[] { outFrom, outTo, inFrom }) Place(slot, all);
        Run(CudaComponents.PlaceEndsFrom, [all, left, from, to, outs, ins, outStart, inStart, outTo, inFrom, outFrom]);
        Flush();

        // From here on links are in the order of the rows that they lead out of. A block then holds links that follow each other,
        // and what it learns goes through them without waiting for others. The list of those that are left is all of them again.
        (from, to) = (outFrom, outTo);
        Run(CudaComponents.Alone, [all, left]);
        Flush();

        // If long chains are left, all rows of them learn at once whether they are in a circle. That is done again as long as it takes out many.
        var (isLong, isLonger, unknown, others) = (NewCount(), NewCount(), NewCount(), NewCount());
        var (tries, twice) = (NewCount(), Scaled(rows, 2));
        foreach (var zero in new[] { isLonger, tries }) Add(Step.Subtract, zero, one, one);
        PeelOff();
        Add(Step.Break, isLong);
        Add(Step.EndRound, 0, others);
        Prepare([], isApart: true);
        var outer = nodes;
        nodes = [];
        var (counts, picks, remain, gone) = (NewSlot(), NewSlot(), NewCount(), NewCount());
        foreach (var slot in new[] { counts, picks }) Place(slot, twice);
        foreach (var zero in new[] { remain, gone }) Add(Step.Subtract, zero, one, one);
        Run(CudaCommands.Fill, [twice, counts, 0, 4]);
        Flush();
        Run(CudaComponents.PickEnds, [all, left, from, to, group, rows, counts, picks]);
        Flush();
        Run(CudaComponents.Pick, [twice, rows, group, counts, picks, tries]);
        Flush();
        Run(CudaLeaping.Follow, [twice, picks, tries]);
        Flush();
        Run(CudaComponents.PeelPicked, [rows, group, picks, remain, gone]);
        foreach (var slot in new[] { outs, ins }) Run(CudaCommands.Fill, [rows, slot, 0, 4]);
        Flush();
        Run(CudaComponents.CountGone, [all, left, from, to, group, outs, ins]);
        finished.AddRange([counts, picks]);
        Flush();
        Add(Step.Add, tries, tries, one);
        PeelOff();
        Add(Step.IfAtMost, isLong, remain, gone, isLong);
        Add(Step.Break, isLong);
        Add(Step.EndRound, 0, others);
        Prepare([], isApart: true);
        outer.Add(new CudaLoop(nodes, IsDecidedBefore: true));
        nodes = outer;

        void PeelOff()
        {
            Add(Step.Subtract, isLong, one, one);
            RunQueue(CudaComponents.Peel, -1, rows, [rows, outStart, outTo, inStart, inFrom, outs, ins, group, isLong, tries, 2, all, all]);
        }

        // Everything there and back from one row.
        Place(best, one, 8);
        Place(marks, rows);
        Run(CudaCommands.Fill, [one, best, 0, 8]);
        Run(CudaCommands.Fill, [rows, marks, 0, 4]);
        Run(CudaComponents.Pivot, [rows, group, outStart, inStart, best]);
        RunQueue(CudaComponents.Reach, -1, Scaled(rows, 2), [outStart, outTo, inStart, inFrom, marks, best, group, isLonger, isLong, 2, all, all]);

        // What was not followed to its end says nothing about who is in the group.
        Add(Step.If, unknown, rows, isLonger);
        Run(CudaCommands.Fill, [unknown, marks, 0, 4]);
        Flush();
        finished.AddRange([outs, ins, outStart, inStart, inFrom]);
        ReleaseFinished();
        Place(next, all);
        Run(CudaComponents.Settle, [rows, marks, best, group]);
        RunChain(CudaComponents.Remain, [all, left, from, to, marks, group, next, count]);
        Flush();
        Add(Step.Exchange, left, next, one);
        finished.AddRange([marks, best]);
        ReleaseFinished();

        // Rounds until nobody learns more, and then the next phase, are all the same round here. A phase begins if the last
        // one ended, and ends if nothing changed. In between its kernels have no rows. If there are only few links, or once there
        // are, one block does all that is left.
        var (learned, changed, mates) = (NewSlot(), NewSlot(), NewSlot());
        var (isMany, few, busy, ends, vertices, many) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Add(Step.IfMore, isMany, count, bounds.ComponentsFew, one);
        Add(Step.IfNot, few, count, isMany);
        Add(Step.If, busy, count, isMany);
        Add(Step.Scale, ends, isMany, 1);
        Place(learned, rows, 8);
        Place(mates, rows);
        Place(changed, one);
        Run(CudaComponents.Alone, [rows, mates]);
        Repeat(0, () =>
        {
            Add(Step.If, vertices, rows, ends);
            Run(CudaComponents.Begin, [vertices, learned, group]);
            Run(CudaCommands.Fill, [one, changed, 0, 4]);
            for (var i = 0; i < 4; i++) Run(CudaComponents.Spread, [busy, left, from, to, learned, changed, mates]);
            Flush();
            var (news, active, kept) = (NewCount(), NewCount(), NewCount());
            Add(Step.Hear, news, changed);
            Add(Step.IfNot, ends, busy, news);
            Add(Step.IfNot, active, busy, news);
            Add(Step.If, vertices, rows, ends);
            RunChain(CudaComponents.Stays, [active, left, from, to, learned, next, kept, mates]);
            Run(CudaComponents.Assign, [vertices, learned, group, mates]);
            Flush();
            Add(Step.Exchange, left, next, ends);
            Add(Step.If, busy, kept, ends, busy);
            Add(Step.IfMore, many, busy, bounds.ComponentsFew, ends);
            Add(Step.If, many, many, busy);
            Add(Step.Break, many);
        });
        var rest = NewCount();
        Add(Step.Add, rest, few, busy);
        Run(CudaComponents.Finish, [rest, left, from, to, learned, next, group, mates], isAlone: true);
        Flush();
        var lowest = NewSlot();
        Place(lowest, rows);
        Run(CudaCommands.Fill, [rows, lowest, -1, 4]);
        Flush();
        Run(CudaComponents.First, [rows, group, lowest, mates]);
        Flush();
        Run(CudaComponents.Name, [rows, group, lowest]);
        finished.AddRange([learned, mates, left, next, changed, lowest, outFrom, outTo]);
        Flush();
        rule = -1;
    }

    int SlotOrNone(int column) => column < 0 ? 0 : Slot(column);

    /// <summary>Sorts rows. Only if there are so many that several blocks do it they need more room.</summary>
    /// <param name="areSlots">Whether the words are places in the state already, and not columns.</param>
    IEnumerable<Pause> Sort(IReadOnlyList<int> words, int rows, int order, bool areSlots = false, bool isDivided = false, int[]? turns = null, int[]? halves = null)
    {
        var (one, large, many) = (Rows(Schedule.One), NewCount(), NewCount());
        if (words.Count > CudaSorting.MostWords) Add(Step.Scale, large, one, 1);
        else Add(Step.IfMore, large, rows, bounds.SortBlockRows, one);
        Add(Step.If, many, rows, large);
        var (spare, keys, nextKeys, digits) = (NewSlot(), NewSlot(), NewSlot(), NewSlot());
        foreach (var slot in new[] { spare, keys, nextKeys }) Place(slot, many);
        Place(digits, large, 2 * 4 * 1024);
        int[] carried = [0, 0, 0];
        if (carries && words.Count > 1)
        {
            carried = [NewSlot(), NewSlot(), NewCount()];
            var isMany = NewCount();
            Add(Step.IfMore, isMany, rows, bounds.CarryRows, one);
            Add(Step.If, carried[2], rows, isMany);
            foreach (var slot in carried[..2]) Place(slot, carried[2]);
        }

        var numbers = NewCount();
        for (var i = 1; i < CudaSorting.NumbersFor(words.Count); i++) NewCount();
        RunSort(carried[0] != 0 ? CudaSorting.SortCarrying : CudaSorting.Sort, [rows, order, spare, keys, nextKeys, digits, numbers, words.Count, isDivided ? 1 : 0, .. carried, .. areSlots ? words : words.Select(Slot), .. turns ?? new int[words.Count], .. halves ?? new int[words.Count]], numbers, words.Count);
        yield return default;
        Add(Step.Exchange, order, spare, numbers);
        finished.AddRange([spare, nextKeys, digits]);
        if (carried[0] != 0) finished.AddRange(carried[..2]);
        if (!isDivided)
        {
            finished.Add(keys);
            yield break;
        }

        // The keys that the last pass wrote are in the second place if the rows are, and the division of them into groups reads them.
        Add(Step.Exchange, keys, nextKeys, numbers);
        sortedKeys[order] = (keys, numbers + CudaSorting.KeysAreThere(words.Count));
    }

    /// <summary>Finds the total of the 32-bit numbers before each row, and after the last row that of all. The result is given a place.</summary>
    /// <param name="total">Where the state gets the total of all.</param>
    void Total(int source, int rows, int result, int total)
    {
        Place(result, rows, 4, 4);
        RunChain(CudaCommands.Total, [rows, source, 0, result, total, 1], total: total, last: result, each: 256 * CudaLibrary.RowsInLane);
    }

    /// <summary>Adds the kernels of a command, pausing wherever one needs what another wrote.</summary>
    IEnumerable<Pause> Record(Command command)
    {
        switch (command)
        {
            case Apply apply:
            {
                var entries = Enumerable.Range(0, apply.Writes.Length).Select(apply.ScaleOf).Distinct().ToDictionary(s => s, s => s == 1 ? Rows(apply.Rows) : Scaled(Rows(apply.Rows), s));
                for (var i = 0; i < apply.Writes.Length; i++) PlaceColumn(apply.Writes[i], entries[apply.ScaleOf(i)]);
                Run(null, [], apply.Kernel, rows: Rows(apply.Rows));
                break;
            }

            case Keep keep:
                PlaceColumn(keep.Index, Rows(keep.Rows));
                RunChain(CudaCommands.Keep, [Rows(keep.Rows), Slot(keep.Flags), Slot(keep.Index), Rows(keep.Kept)], total: Rows(keep.Kept), each: 256 * CudaLibrary.RowsInLane);
                yield return default;
                TrimColumn(keep.Index, Rows(keep.Kept));
                break;

            // The kernel that reads the pairs finds them in where each row's begin, so only that is kept.
            case Expand { Places: { } kept } expand:
                Total(Slot(expand.Count), Rows(expand.Rows), Slot(kept), Rows(expand.Expanded));
                yield return default;
                unstored.Add(expand.Expanded);
                break;

            case Expand expand:
            {
                var places = NewSlot();
                Total(Slot(expand.Count), Rows(expand.Rows), places, Rows(expand.Expanded));
                yield return default;
                finished.Add(places);
                PlaceColumn(expand.Owner, Rows(expand.Expanded));
                PlaceColumn(expand.Row, Rows(expand.Expanded));

                // The rows and what they expand to are merged, and every thread takes an equal share of both together.
                var (total, shares) = (NewCount(), NewCount());
                Add(Step.Add, total, Rows(expand.Rows), Rows(expand.Expanded));
                Add(Step.Divide, shares, total, CudaCommands.StepsInShare);
                Run(CudaCommands.Expand, [shares, Rows(expand.Rows), places, Slot(expand.Start), Slot(expand.Owner), Slot(expand.Row), total]);
                break;
            }

            case Grouping grouping:
                foreach (var pause in Record(grouping)) yield return pause;
                break;

            case Sort sort:
                PlaceColumn(sort.Order, Rows(sort.Rows));
                var divisions = DivisionsOf(schedule.Commands, sort.Order).ToList();
                var isDivided = divisions is [var only] && only.Words.AsSpan().SequenceEqual(sort.Words);
                foreach (var pause in Sort(sort.Words, Rows(sort.Rows), Slot(sort.Order), isDivided: isDivided, turns: sort.Turns, halves: sort.Halves)) yield return pause;
                break;

            case Divide divide:
                PlaceColumn(divide.Start, Rows(divide.Rows), more: 1);
                var hasKeys = sortedKeys.Remove(SlotOrNone(divide.Order), out var keysInOrder);
                if (!hasKeys)
                {
                    keysInOrder = (Slot(divide.Start), NewCount());
                    Add(Step.Subtract, keysInOrder.Flag, Rows(Schedule.One), Rows(Schedule.One));
                }

                RunChain(CudaCommands.Groups, [Rows(divide.Rows), SlotOrNone(divide.Order), Slot(divide.Start), Rows(divide.Groups), divide.Words.Length, .. divide.Words.Select(Slot), keysInOrder.Keys, keysInOrder.Flag], total: Rows(divide.Groups), last: Slot(divide.Start), each: 2048);
                yield return default;
                if (hasKeys) finished.Add(keysInOrder.Keys);
                TrimColumn(divide.Start, Rows(divide.Groups), more: 1);
                break;

            case Pick pick:
                PlaceColumn(pick.Row, Rows(pick.Groups));
                Run(CudaCommands.Pick, [Rows(pick.Groups), SlotOrNone(pick.Order), Slot(pick.Start), pick.Last ? 1 : 0, Slot(pick.Row)]);
                break;

            case PickBest best:
                PlaceColumn(best.Row, Rows(best.Groups));
                Run(CudaCommands.Fill, [Rows(best.Groups), Slot(best.Row), -1, 4]);
                Run(
                    CudaCommands.PickBest,
                    [Rows(best.Rows), Slot(best.Start), Rows(best.Groups), SlotOrNone(best.Order), Slot(best.Row), best.Words.Length, best.Last ? 1 : 0, .. best.Words.Select(Slot)],
                    rows: Rows(best.Rows));
                break;

            case GroupTotal total:
                PlaceColumn(total.Total, Rows(total.Groups));
                Run(CudaCommands.Fill, [Rows(total.Groups), Slot(total.Total), 0, 8]);
                Run(CudaCommands.GroupTotal, [Rows(total.Rows), Slot(total.Start), Rows(total.Groups), SlotOrNone(total.Order), Slot(total.Total), Slot(total.Value)], rows: Rows(total.Rows));
                break;

            case Parallel.RunningTotal running:
                PlaceColumn(running.Before, Rows(running.Rows));
                TotalWide(Slot(running.Amount), Rows(running.Rows), Slot(running.Before));
                break;

            case Take take:
                foreach (var column in take.To) PlaceColumn(column, Rows(take.Rows));
                RunCopy(CudaCommands.Take, Rows(take.Rows), Slot(take.Index), Copies(take.From, take.To));
                break;

            // If all rows are in one of the tables, and nobody needs that any more, its columns are the result. Others have no rows then.
            case Concat { Rows.Length: < 5 } concat when concat.From.SelectMany(c => c).ToList() is var sources && sources.All(given.Contains) && sources.Distinct().Count() == sources.Count:
            {
                var (put, alone) = (NewCount(), concat.Rows.Select(_ => NewCount()).ToList());
                Add(Step.Subtract, Rows(concat.Total), Rows(Schedule.One), Rows(Schedule.One));
                foreach (var rows in concat.Rows) Add(Step.Add, Rows(concat.Total), Rows(concat.Total), Rows(rows));
                Add(Step.Scale, put, Rows(concat.Total), 1);
                foreach (var (rows, isAlone) in concat.Rows.Zip(alone))
                {
                    var others = NewCount();
                    Add(Step.Subtract, others, Rows(concat.Total), Rows(rows));
                    Add(Step.IfNot, isAlone, Rows(rows), others);
                    Add(Step.Subtract, put, put, isAlone);
                }

                foreach (var column in concat.To) PlaceColumn(column, put);
                var at = NewCount();
                Add(Step.Subtract, at, Rows(Schedule.One), Rows(Schedule.One));
                for (var i = 0; i < concat.Rows.Length; i++)
                {
                    var (copied, next) = (NewCount(), NewCount());
                    Add(Step.Subtract, copied, Rows(concat.Rows[i]), alone[i]);
                    RunCopy(CudaCommands.Append, copied, at, Copies(concat.From[i], concat.To));
                    Add(Step.Add, next, at, Rows(concat.Rows[i]));
                    at = next;
                }

                yield return default;
                for (var i = 0; i < concat.Rows.Length; i++)
                    foreach (var (source, to) in concat.From[i].Zip(concat.To))
                        Add(Step.Exchange, Slot(to), Slot(source), alone[i]);
                break;
            }

            case Concat concat:
            {
                var before = new int[concat.Rows.Length + 1];
                before[0] = NewCount();
                for (var i = 0; i < concat.Rows.Length; i++)
                    Add(Step.Add, before[i + 1] = i + 1 == concat.Rows.Length ? Rows(concat.Total) : NewCount(), before[i], Rows(concat.Rows[i]));
                foreach (var column in concat.To) PlaceColumn(column, Rows(concat.Total));
                for (var i = 0; i < concat.Rows.Length; i++)
                    RunCopy(CudaCommands.Append, Rows(concat.Rows[i]), before[i], Copies(concat.From[i], concat.To));
                break;
            }

            // Only the host wants that, and writes it itself.
            case Scatter numbers when schedule.Numbers.TryGetValue(numbers.Result, out var isRead) && !isRead: break;

            case Scatter scatter:
            {
                var size = SizeOf(scatter.Result);
                if (scatter.Rest is not null || scatter.IsWhole == true) PlaceColumn(scatter.Result, Rows(scatter.Places));
                if (scatter.Rest is { } rest) Run(CudaCommands.Fill, [Rows(scatter.Places), Slot(scatter.Result), rest, size]);

                int[] numbers = [SlotOrNone(scatter.At), SlotOrNone(scatter.Value), Slot(scatter.Result), size];
                if (!isFar || scatter.At < 0)
                {
                    Run(CudaCommands.Scatter, [Rows(scatter.Rows), .. numbers]);
                    break;
                }

                // Rows that go to places next to each other are put together first. Then all that is written at about the same time is in the card's cache. What
                // is written moves along, because to read it from where it was would be as far. Ranks of 100 million rows took 34 ms to write where they belong.
                var (many, far, near) = (NewCount(), NewCount(), NewCount());
                Add(Step.IfMore, many, Rows(scatter.Rows), bounds.FarRows, Rows(Schedule.One));
                Add(Step.If, far, Rows(scatter.Rows), many);
                Add(Step.Subtract, near, Rows(scatter.Rows), far);
                Run(CudaCommands.Scatter, [near, .. numbers]);
                var (rowsThere, placesThere, digits, known) = (NewSlot(), NewSlot(), NewSlot(), NewCount());
                for (var i = 1; i < CudaSorting.NumbersFor(1); i++) NewCount();
                foreach (var slot in new[] { rowsThere, placesThere }) Place(slot, far);
                Place(digits, many, 2 * 4 * 1024);
                RunSort(CudaSorting.Sort, [far, 0, rowsThere, 0, placesThere, digits, known, 1, CudaSorting.OnlyRegions, size == 4 ? SlotOrNone(scatter.Value) : 0, 0, 0, Slot(scatter.At), 0, 0], known, 1);
                yield return default;
                Run(CudaCommands.ScatterFar, [far, .. numbers, rowsThere, placesThere, known + CudaSorting.KeysAreThere(1), known + CudaSorting.LeastOf(0)]);
                yield return default;
                finished.AddRange([rowsThere, placesThere, digits]);
                break;
            }

            case Quotient quotient: Add(Step.Divide, Rows(quotient.Result), Rows(quotient.Rows), quotient.By); break;

            case Gather gather:
            {
                // Whoever looks for a key looks in some place, so there is always one, even if it is empty.
                var (rows, places, counted) = (Rows(gather.Rows), NewCount(), NewSlot());
                Add(Step.If, places, Rows(gather.Places), Rows(gather.Places), Rows(Schedule.One));

                // There is one more count than places, so that the last key's rows end where the total is.
                var (counts, ranks) = (NewCount(), NewSlot());
                Add(Step.Add, counts, places, Rows(Schedule.One));
                Place(counted, counts);
                Run(CudaCommands.Fill, [counts, counted, 0, 4]);
                Place(ranks, rows);
                Run(CudaCommands.CountKeys, [rows, Slot(gather.Key), places, counted, ranks]);
                yield return default;
                var members = NewCount();
                Total(counted, counts, Slot(gather.Start), members);
                yield return default;
                var inOrder = gather.InOrder == true;
                PlaceColumn(gather.Members, inOrder ? rows : members);
                Run(CudaCommands.PlaceKeys, [rows, Slot(gather.Key), places, ranks, Slot(gather.Start), SlotOrNone(gather.Value), Slot(gather.Members)]);
                if (inOrder)
                {
                    // Rows of a key arrive in any order. Short lists are put in order where they are. If some list is long, all rows are sorted by
                    // their keys instead, which keeps rows of equal keys in their order, and puts those that are left out last.
                    var (many, resorted) = (NewCount(), NewCount());
                    Run(CudaCommands.OrderKeys, [places, Slot(gather.Start), Slot(gather.Members), many]);
                    yield return default;
                    Add(Step.If, resorted, rows, many);
                    foreach (var pause in Sort([gather.Key], resorted, Slot(gather.Members))) yield return pause;
                }

                finished.AddRange([counted, ranks]);
                break;
            }

            case Unpack unpack:
            {
                var most = Scaled(Rows(unpack.Words), 32);
                PlaceColumn(unpack.Index, most);
                RunChain(CudaCommands.Unpack, [Rows(unpack.Words), Slot(unpack.Bits), Slot(unpack.Index), Rows(unpack.Kept)], total: Rows(unpack.Kept), each: 1024);
                yield return default;
                TrimColumn(unpack.Index, Rows(unpack.Kept));
                break;
            }

            case Fold fold:
            {
                // Where rows are only counted, what they make waits in registers, and the more of that there is, the fewer rows a tile has. Each tile gets a block. The
                // kernel says itself how many rows it takes, which must not be fewer than this.
                int RowsOfTile()
                {
                    var words = fold.Results.Sum(r => r.Columns.Sum(c => (SizeOf(c) + 3) / 4));
                    return fold.Results.Sum(r => r.Columns.Length) > 8 ? fold.GroupRows : 256 * (words <= 4 ? 8 : words <= 6 ? 4 : 2);
                }

                // What is known at once of every tile: its map, and what is carried to the row after it.
                int Entries(FoldResult result, int rows) => result.Scale == 1 ? rows : Scaled(rows, result.Scale);
                List<FoldResult> counted = [.. fold.Results.Where(r => r.Counted >= 0)];

                // If there is one state, and rows are only counted, the status has that.
                var (blocks, maps) = (NewCount(), counted.Count > 0 && fold.MapWords == fold.StartWords && fold.StartWords == 1 + counted.Count ? 0 : NewSlot());
                if (maps > 0)
                {
                    Add(Step.Divide, blocks, Rows(fold.Rows), fold.GroupRows);
                    Place(maps, blocks, 4 * (fold.MapWords + fold.StartWords), 4 * (fold.MapWords + fold.StartWords));
                }

                foreach (var result in fold.Results)
                {
                    var entries = result.Counted < 0 ? Entries(result, Rows(result.Rows)) : 0;
                    foreach (var column in result.Counted < 0 ? result.Columns : []) PlaceColumn(column, entries);
                    if (result.Flags >= 0) PlaceColumn(result.Flags, Rows(fold.Rows));
                }

                // Where a total decides the places of results, nobody knows yet how many there are. They get what is free once all others have their places.
                var (one, room) = (Rows(Schedule.One), NewCount());
                if (counted.Count > 0) lastSteps.Add(() => PlaceForNow(counted, Rows(fold.Rows), room, isAmple));
                int[] numbers = [maps, .. fold.Results.Select(r => r.Counted < 0 ? 0 : Rows(r.Rows))];

                // Only the last tile says how many there are, and without rows there is none.
                if (counted.Count > 1)
                    foreach (var result in counted) Add(Step.Subtract, Rows(result.Rows), one, one);
                var ofTile = maps == 0 ? RowsOfTile() : fold.GroupRows;

                // Rows that are stored nowhere, as pairs of a join that one kernel finds, may be far more than the room suggests. If they are stored, and there is room
                // for a result of each, there are statuses enough, and asking took more than half a microsecond.
                var statuses = maps == 0 ? Math.Max(1, fold.StartWords - 1) : 1;
                if (!isAmple || unstored.Contains(fold.Rows) || (long)ofTile * counted.Sum(r => r.Scale * r.Columns.Sum(SizeOf)) < (long)CudaSession.RoomOfStatus * statuses)
                    Add(Step.Tiles, Rows(fold.Rows), ofTile, statuses);
                RunChain(null, numbers, fold.Kernel, total: counted.Count == 1 ? Rows(counted[0].Rows) : 0, rows: Rows(fold.Rows), each: ofTile);
                if (counted.Count == 1 || (counted.Count > 1 && isAmple)) yield return default;
                else if (counted.Count > 1)
                {
                    yield return default;

                    // Whoever has more results than room gets as much as they need, and then all of it is done again.
                    var again = NewCount();
                    Add(Step.Subtract, again, one, one);
                    foreach (var result in counted)
                    {
                        var more = NewCount();
                        Add(Step.Above, more, Rows(result.Rows), room);
                        Add(Step.Add, again, again, more);
                        var entries = Entries(result, more);
                        foreach (var column in result.Columns) Add(Step.RenewExactly, Slot(column), entries, SizeOf(column), NewCount());
                    }

                    RunChain(null, numbers, fold.Kernel, total: 0, rows: again);
                    yield return default;
                    foreach (var result in counted)
                    {
                        var entries = Entries(result, Rows(result.Rows));
                        foreach (var column in result.Columns) TrimColumn(column, entries);
                    }
                }

                if (maps > 0) finished.Add(maps);
                break;
            }

            // There may be far more pairs than there is room for, if few of them are kept. So what is kept gets the longest free piece. If that was too little it is done again,
            // when it is known how much is needed: to push all columns together before would take longer than most joins.
            case Compact compact when IsOfPairs(compact):
            {
                var (room, ofTile) = (NewCount(), 256 * CudaLibrary.RowsKept(compact.Writes.Sum(c => (SizeOf(c) + 3) / 4)));
                lastSteps.Add(() => PlaceForNow([new(compact.Made, compact.Writes, 0, -1, 1)], Rows(compact.Rows), room, isAmple: false, isDoneAgain: true));
                Add(Step.Tiles, Rows(compact.Rows), ofTile, 1);
                RunChain(null, [Rows(compact.Made)], compact.Kernel, total: Rows(compact.Made), rows: Rows(compact.Rows), each: ofTile);
                yield return default;
                var (more, again) = (NewCount(), NewCount());
                Add(Step.Above, more, Rows(compact.Made), room);
                Add(Step.If, again, Rows(compact.Rows), more);
                foreach (var column in compact.Writes) Add(Step.RenewExactly, Slot(column), more, SizeOf(column), NewCount());
                RunChain(null, [Rows(compact.Made)], compact.Kernel, total: 0, rows: again, each: ofTile);
                yield return default;
                foreach (var column in compact.Writes) TrimColumn(column, Rows(compact.Made));
                break;
            }

            case Compact compact:
                foreach (var column in compact.Writes) PlaceColumn(column, Rows(compact.Rows));
                RunChain(null, [Rows(compact.Made)], compact.Kernel, total: Rows(compact.Made), rows: Rows(compact.Rows));
                yield return default;
                foreach (var column in compact.Writes) TrimColumn(column, Rows(compact.Made));
                break;

            case Emplace emplace:
            {
                PlaceColumn(emplace.Sizes, Rows(emplace.Rows));
                RunChain(null, [Rows(emplace.Made), Slot(emplace.Sizes)], emplace.Kernel, total: Rows(emplace.Made), rows: Rows(emplace.Rows));
                yield return default;
                foreach (var column in emplace.Writes) PlaceColumn(column, Rows(emplace.Made));
                Run(null, [Slot(emplace.Sizes)], emplace.Kernel + 1, rows: Rows(emplace.Rows));
                break;
            }

            case Chain linked:
            {
                // Rows that are findable already stay so, unless the lists get larger.
                var (rows, done, left, renewed) = (Rows(linked.Rows), NewCount(), NewCount(), NewCount());
                var longer = new List<(int To, int From)>();
                Lengthen([.. linked.Words.Append(linked.Next).Select(c => (c, 4))], rows, done, NewCount(), longer);

                // There are at least two lists for each row. A table of them that is too small gets twice as large or more, and is empty, and all rows are put in again.
                Add(Step.Renew, Slot(linked.Heads), rows, 8, renewed, done);
                Add(Step.Subtract, left, rows, done);
                Run(CudaCommands.Fill, [renewed, Slot(linked.Heads), -1, 8]);
                yield return default;
                foreach (var (to, from) in longer)
                {
                    Add(Step.Adopt, to, from);
                    freeSlots.Push(from);
                }

                Run(null, [left, done], linked.Kernel, rows: left);
                yield return default;
                Add(Step.Scale, done, rows, 1);
                break;
            }

            case Merge merge:
                foreach (var pause in Record(merge)) yield return pause;
                break;

            case Cover cover:
            {
                var adopt = CoverRows(covered[cover.Fact]);
                yield return default;
                adopt();
                break;
            }

            case Count count:
            {
                PlaceColumn(count.Numbers, Rows(Schedule.One), more: count.Results.Length - 1);
                var numbers = Scaled(Rows(Schedule.One), count.Results.Length);
                Run(CudaCommands.Fill, [numbers, Slot(count.Numbers), 0, 4]);
                Run(null, [], count.Kernel, rows: Rows(count.Rows));
                yield return default;
                for (var i = 0; i < count.Results.Length; i++) Add(Step.Hear, Rows(count.Results[i]), Slot(count.Numbers), i);
                break;
            }

            case Update update: Run(null, [], update.Kernel, rows: Rows(update.Rows)); break;

            case Either either: Add(either.IfNone == true ? Step.IfNot : Step.If, Rows(either.Result), Rows(either.Rows), Rows(either.Condition)); break;

            case Mark mark:
                Run(null, [], mark.Kernel, rows: Rows(mark.Rows));
                if (mark.Swept >= 0) Sweep(mark);
                break;

            case MustEqual equal:
                Add(Step.MustEqual, Rows(equal.Expected), Rows(equal.Actual), promises.Count);
                promises.Add(equal.Problem);
                break;

            case Unsupported missing: throw new NotSupportedException($"The CUDA back end does not have {missing.What} yet.");

            case Break ending:
            {
                var work = NewCount();
                Add(Step.Scale, work, Rows(ending.Counts[0]), 1);
                foreach (var count in ending.Counts.Skip(1)) Add(Step.Add, work, work, Rows(count));
                Add(Step.Break, work);
                break;
            }

            case Carry carry:
                foreach (var (from, to) in carry.From.Zip(carry.To)) Add(Step.Move, Slot(to), Slot(from));
                foreach (var (from, to) in carry.CountsFrom.Zip(carry.CountsTo)) Add(Step.Scale, Rows(to), Rows(from), 1);
                break;

            case Tally tally: Add(Step.Add, Rows(tally.Total), Rows(tally.Total), Rows(tally.Rows)); break;

            case WriteBytes write:
            {
                var pieces = write.Pieces == 1 ? Rows(write.Rows) : Scaled(Rows(write.Rows), write.Pieces);
                var places = NewSlot();
                Total(Slot(write.Length), pieces, places, Rows(write.Size));
                yield return default;
                finished.Add(places);
                var words = NewCount();
                Add(Step.Divide, words, Rows(write.Size), 4);
                Place(Slot(write.Output), words);
                Run(CudaCommands.WriteBytes, [pieces, places, Slot(write.First), Slot(write.Second), Slot(write.Third), SlotOrNone(write.Input), Slot(write.Output), Rows(write.Size)]);
                break;
            }

            default: throw new NotSupportedException(command.GetType().Name);
        }
    }

    void TotalWide(int source, int rows, int result)
    {
        var (tiles, sums) = (NewCount(), NewSlot());
        Add(Step.Divide, tiles, rows, 2048);
        Place(sums, tiles, 16, 16);
        RunChain(CudaCommands.TotalWide, [rows, source, result, sums], total: 0, each: 2048);
        finished.Add(sums);
    }

    /// <summary>The growing facts by number.</summary>
    readonly Dictionary<int, Merge> covered = [];

    /// <summary>Lets every row that facts are about have a place in what finds them. Returns what to do once that is written.</summary>
    Action CoverRows(Merge merge)
    {
        var made = new List<(int Column, int Spare)>();
        foreach (var (column, value) in new[] { (merge.Index, -1), (merge.First, -1), (merge.Count, 0), (merge.Stamps, 0) })
        {
            if (column < 0) continue;
            var (spare, size, _) = (NewSlot(), NewCount(), NewCount());
            Add(Step.Lengthen, spare, Slot(column), Rows(merge.KeyRows), 4, size);
            Run(CudaGrowing.Widen, [size, Slot(column), spare, size + 1, value, spare + 1]);
            made.Add((column, spare));
        }

        return () =>
        {
            foreach (var (column, spare) in made)
            {
                Add(Step.Adopt, Slot(column), spare);
                freeSlots.Push(spare);
            }
        };
    }

    IEnumerable<Pause> Record(Merge merge)
    {
        covered[merge.Fact] = merge;
        var (candidates, known) = (Rows(merge.Rows), Rows(merge.KnownRows));
        var (isSet, isDirect) = (merge.Combine == GrownCombine.Union, merge.KeyRows >= 0);
        var held = merge.Held;
        var identity = isSet ? merge.KeyWords + merge.ValueWords : merge.KeyWords;
        Action? adopt = null;
        var (total, twice, isNewTable) = (NewCount(), NewCount(), NewCount());
        if (isDirect) adopt = CoverRows(merge);
        if (merge.Slots >= 0)
        {
            // Every candidate could need a place of its own, and at most half of the places are used.
            Add(Step.Add, total, known, candidates);
            Add(Step.Scale, twice, total, 2);
            Add(Step.Renew, Slot(merge.Slots), twice, 8, isNewTable);
            Run(CudaCommands.Fill, [isNewTable, Slot(merge.Slots), -1, 8]);
        }

        yield return default;
        adopt?.Invoke();
        if (merge.Slots >= 0)
        {
            var again = NewCount();
            Add(Step.If, again, known, isNewTable);
            Run(CudaGrowing.Rehash, [again, Slot(merge.Slots), identity, .. held.Take(identity).Select(Slot)]);
            yield return default;
        }

        var (places, found, added) = (NewSlot(), NewSlot(), NewCount());
        Place(places, candidates);
        Place(found, candidates);
        var isWide = !isDirect || isSet;
        var finder = isWide ? Slot(merge.Slots) : Slot(merge.Index);
        if (!isWide)
            RunChain(CudaGrowing.FindRow, [candidates, finder, places, found, Slot(merge.From[0]), 0, added], total: added);
        else
            RunChain(
                CudaGrowing.Find,
                [
                    candidates, finder, places, found, isDirect && merge.Limit > 0 ? Slot(merge.Count) : 0, isDirect ? Slot(merge.From[0]) : 0, added, identity,
                    .. merge.Words.Take(identity).Select(Slot), .. held.Take(identity).Select(Slot),
                ], total: added);
        yield return default;

        var (before, after) = (NewCount(), NewCount());
        Add(Step.Scale, before, known, 1);
        Add(Step.Add, after, known, added);
        List<(int Column, int Size)> grown = [.. merge.Known.Select(c => (c, SizeOf(c))), .. held.Append(merge.Next).Where(c => c >= 0).Select(c => (c, 4))];
        var longer = new List<(int To, int From)>();
        Lengthen(grown, after, before, NewCount(), longer);
        yield return default;
        foreach (var (to, from) in longer)
        {
            Add(Step.Adopt, to, from);
            freeSlots.Push(from);
        }

        List<int[]> columns = [.. merge.From.Zip(merge.Known, (a, b) => new[] { Slot(a), Slot(b), SizeOf(a) })];
        List<int[]> words = [.. merge.Words.Zip(held, (a, b) => (a, b)).Where(p => p.b >= 0).Select(p => new[] { Slot(p.a), Slot(p.b), 4 })];
        List<int[]> values = [.. columns.Concat(words)];
        Run(CudaGrowing.Add, [candidates, places, found, finder, isWide ? 1 : 0, before, values.Count, .. values.SelectMany(c => c)]);
        yield return default;
        Add(Step.Scale, known, after, 1);
        var keys = Slot(merge.Known[0]);
        var changed = isDirect ? Slot(merge.Changed) : 0;
        if (isSet)
        {
            if (merge.Next >= 0)
            {
                Run(CudaGrowing.Link, [added, before, keys, Slot(merge.First), Slot(merge.Next), Slot(merge.Count)]);
                yield return default;
                if (merge.Limit > 0) Run(CudaGrowing.Limit, [added, before, keys, Slot(merge.Count), merge.Limit]);
            }

            Add(Step.Scale, Rows(merge.NewRows), added, 1);
            PlaceColumn(merge.New, added);
            Run(CudaGrowing.ListNew, [added, before, Slot(merge.New), 0, 0]);
            finished.AddRange([places, found]);
            if (!isDirect) yield break;
            PlaceColumn(merge.Changed, added);
            RunChain(CudaGrowing.ListSets, [added, before, keys, Slot(merge.Stamps), changed, Rows(merge.ChangedRows)], total: Rows(merge.ChangedRows));
            yield return default;
            TrimColumn(merge.Changed, Rows(merge.ChangedRows));
            Run(CudaGrowing.Unstamp, [Rows(merge.ChangedRows), changed, Slot(merge.Stamps)]);
            yield break;
        }

        if (merge.ValueWords == 0)
        {
            ListAll(added);
            finished.AddRange([places, found]);
            yield break;
        }

        var (best, broken) = (NewSlot(), NewSlot());
        Place(best, after);
        Place(broken, Rows(Schedule.One));
        Run(CudaCommands.Fill, [after, best, -1, 4]);
        Run(CudaCommands.Fill, [Rows(Schedule.One), broken, 0, 4]);
        yield return default;
        var isOnly = merge.Combine == GrownCombine.Only;
        Run(
            CudaGrowing.Best,
            [
                candidates, places, found, finder, isWide ? 1 : 0, best, merge.Combine == GrownCombine.Largest ? 1 : 0, isOnly ? broken : 0, merge.ValueWords,
                .. merge.Words.Skip(merge.KeyWords).Select(Slot), .. held.Skip(merge.KeyWords).Select(Slot),
            ]);
        yield return default;
        if (isOnly)
        {
            var isBroken = NewCount();
            Add(Step.Hear, isBroken, broken);
            Add(Step.MustEqual, NewCount(), isBroken, promises.Count);
            promises.Add(merge.Problem);
            ListAll(added);
            finished.AddRange([places, found, best, broken]);
            yield break;
        }

        // Only a candidate that is not new can be better, so both together are no more than the candidates.
        var (count, all) = (NewCount(), NewCount());
        PlaceColumn(merge.New, candidates);
        if (isDirect) PlaceColumn(merge.Changed, candidates);
        RunChain(
            CudaGrowing.Improve,
            [
                candidates, places, found, finder, isWide ? 1 : 0, best, before, added, Slot(merge.New), changed, isDirect ? Slot(merge.From[0]) : 0, count, values.Count,
                .. values.SelectMany(c => c),
            ], total: count);
        Run(CudaGrowing.ListNew, [added, before, Slot(merge.New), changed, keys]);
        yield return default;
        Add(Step.Add, all, added, count);
        Add(Step.Scale, Rows(merge.NewRows), all, 1);
        TrimColumn(merge.New, all);
        if (isDirect)
        {
            Add(Step.Scale, Rows(merge.ChangedRows), all, 1);
            TrimColumn(merge.Changed, all);
        }

        finished.AddRange([places, found, best, broken]);

        void ListAll(int rows)
        {
            Add(Step.Scale, Rows(merge.NewRows), rows, 1);
            PlaceColumn(merge.New, rows);
            if (isDirect)
            {
                Add(Step.Scale, Rows(merge.ChangedRows), rows, 1);
                PlaceColumn(merge.Changed, rows);
            }

            Run(CudaGrowing.ListNew, [added, before, Slot(merge.New), changed, keys]);
        }
    }

    /// <summary>
    /// Groups rows by a hash table if a sample shows that it is worth it, and otherwise by sorting. The table's way comes first, so if it is given up
    /// nothing is lost but the time. The kernels of sorting have no rows if it is not.
    /// </summary>
    IEnumerable<Pause> Record(Grouping grouping)
    {
        var (sort, divide) = (grouping.Sort, grouping.Divide);
        var (rows, words) = (Rows(sort.Rows), sort.Words);
        var (hashed, places, found, groups, sorted) = (NewCount(), NewCount(), NewCount(), NewCount(), NewCount());
        Run(CudaHashing.Sample, [rows, hashed, places, words.Length, .. words.Select(Slot), (int)Math.Min(bounds.HashRows, int.MaxValue)], isAlone: true);
        Flush();
        var (outer, later, results) = (nodes, preparation.ToList(), new List<(int To, int Column)>());
        nodes = [];
        preparation.Clear();
        foreach (var _ in ByTable(grouping, hashed, places, found, groups, results)) Flush();
        ReleaseFinished();
        Prepare([], isApart: true);
        outer.Add(new CudaLoop(nodes, IsDecidedBefore: true, IsOnce: true));
        nodes = outer;
        preparation.AddRange(later);

        // The other way. Its commands are the same, but for the count of rows.
        Add(Step.IfNot, sorted, rows, found);
        foreach (var command in grouping.Body)
        {
            var other = command switch
            {
                Sort c => c with { Rows = CountOf(sorted) },
                Divide c => c with { Rows = CountOf(sorted) },
                GroupTotal c => c with { Rows = CountOf(sorted) },
                PickBest c => c with { Rows = CountOf(sorted) },
                _ => command,
            };
            foreach (var pause in Record(other)) yield return pause;
            yield return default;
        }

        Add(Step.If, Rows(divide.Groups), groups, found, Rows(divide.Groups));
        foreach (var (to, column) in results)
        {
            Add(Step.Adopt, Slot(column), to);
            freeSlots.Push(to);
        }
    }

    /// <param name="hashed">How many rows there are, and then <paramref name="found"/> as many if the table was not given up.</param>
    /// <param name="results">Gets the places that have what is wanted of each group, and the columns that it is for.</param>
    IEnumerable<Pause> ByTable(Grouping grouping, int hashed, int places, int found, int groups, List<(int To, int Column)> results)
    {
        var (one, words) = (Rows(Schedule.One), grouping.Sort.Words);
        var (taken, isOver, used) = (NewCount(), NewCount(), NewCount());
        foreach (var zero in new[] { taken, isOver }) Add(Step.Subtract, zero, one, one);
        var (slots, placeOf, firsts) = (NewSlot(), NewSlot(), NewSlot());
        Place(slots, places, 8);
        Place(placeOf, hashed);
        Place(firsts, places);
        Run(CudaCommands.Fill, [places, slots, -1, 8]);
        Run(CudaCommands.Fill, [places, firsts, 0, 4]);
        Run(CudaHashing.Find, [hashed, slots, places, placeOf, firsts, taken, words.Length, .. words.Select(Slot)]);
        yield return default;

        // What the table has for each group: where it is, which column it is for, and its bytes, or 0 for first rows.
        Add(Step.IfNot, found, hashed, isOver);
        Add(Step.IfNot, used, places, isOver);
        finished.Add(slots);
        var given = new List<(int From, int Column, int Bytes)>();
        foreach (var part in grouping.Body.Skip(2))
        {
            if (part is Pick pick)
            {
                given.Add((firsts, pick.Row, 0));
                continue;
            }

            var (made, size) = (NewSlot(), part is GroupTotal ? 8 : 4);
            Place(made, used, size);
            Run(CudaCommands.Fill, [used, made, part is GroupTotal ? 0 : -1, size]);
            if (part is GroupTotal total)
            {
                Run(CudaHashing.Total, [found, placeOf, Slot(total.Value), made]);
                given.Add((made, total.Total, 8));
            }
            else if (part is PickBest best)
            {
                Run(CudaHashing.Best, [found, placeOf, made, best.Words.Length, best.Last ? 1 : 0, .. best.Words.Select(Slot)]);
                given.Add((made, best.Row, 4));
            }
        }

        // Only the groups are put in order.
        var (listed, order) = (NewSlot(), NewSlot());
        Place(listed, used);
        RunChain(CudaCommands.Keep, [used, firsts, listed, groups], total: groups);
        yield return default;
        finished.Add(placeOf);
        int[] keys = [.. words.Select(_ => NewSlot())];
        foreach (var key in keys) Place(key, groups);
        Run(CudaHashing.Words, [groups, listed, firsts, words.Length, .. words.Zip(keys, (w, k) => new[] { Slot(w), k }).SelectMany(p => p)]);
        yield return default;
        Place(order, groups);
        foreach (var pause in Sort(keys, groups, order, areSlots: true, turns: grouping.Sort.Turns)) yield return pause;
        finished.AddRange(keys);
        var all = given.ConvertAll(g => (g.From, To: NewSlot(), g.Column, g.Bytes));
        foreach (var result in all) Place(result.To, groups, Math.Max(result.Bytes, 4));
        Run(CudaHashing.Give, [groups, order, listed, all.Count, .. all.SelectMany(r => new[] { r.From, r.To, r.Bytes })]);
        yield return default;
        finished.AddRange(all.Select(r => r.From).Concat([listed, order, firsts]).Distinct());
        results.AddRange(all.Select(r => (r.To, r.Column)));
    }

    /// <summary>The count of the schedule that has a place in the state, for a count that it does not know.</summary>
    static int CountOf(int place) => place - CudaState.FirstCount;

    IEnumerable<int[]> Copies(int[] from, int[] to) => from.Zip(to, (a, b) => new[] { Slot(a), Slot(b), SizeOf(a) });

    /// <summary>
    /// Gives columns room for exactly so many rows. One that cannot get longer where it is is copied to another place, and takes that once it is
    /// there, which is what is added to <paramref name="longer"/>. Each has its own count of what is copied, which is nothing where it stayed.
    /// </summary>
    /// <param name="rows">Where the state has how many rows there is to be room for.</param>
    /// <param name="known">Where it has how many rows there is something in.</param>
    void Lengthen(IReadOnlyList<(int Column, int Size)> columns, int rows, int known, int nothing, List<(int To, int From)> longer)
    {
        foreach (var (column, size) in columns)
        {
            var spare = NewSlot();
            var (made, _) = (NewCount(), NewCount());
            var copied = NewCount();
            Add(Step.Lengthen, spare, Slot(column), rows, size, made);
            Add(Step.If, copied, known, spare + 1);
            RunCopy(CudaCommands.Append, copied, nothing, [[Slot(column), spare, size]]);
            longer.Add((Slot(column), spare));
        }
    }

    /// <summary>Copies rows of columns, each given as where it is, where it goes and the bytes of a row.</summary>
    /// <param name="second">The number of the script after the rows.</param>
    void RunCopy(string command, int rows, int second, IEnumerable<int[]> columns)
    {
        foreach (var some in columns.Chunk(CudaCommands.ColumnsInCopy)) Run(command, [rows, second, some.Length, .. some.SelectMany(c => c)], rows: rows);
    }
}
