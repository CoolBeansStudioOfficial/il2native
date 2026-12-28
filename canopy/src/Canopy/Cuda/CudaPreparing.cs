using System.Numerics;
using System.Text.RegularExpressions;

namespace Canopy.Cuda;

/// <summary>A small step between commands. What <c>a</c> to <c>e</c> are is said at <see cref="CudaPreparing.Operands"/>.</summary>
enum Step
{
    End, Begin, Release, Scale, Add, Divide, Hear, Place, Trim, MustEqual, Move, Break, EndRound, Exchange, Grow, Adopt, Renew, Subtract, If, IfNot, IfMore, Shift, GrowExactly, RenewExactly, Gap, IfAtMost, PlaceIfAllowed, Part, Above, PlaceForNow, Count, Lengthen, Kept, RoomFor, TrimToFit, Tiles,
}

/// <summary>A kernel that follows a preparation.</summary>
/// <param name="Rows">Where the state has how many rows it goes over.</param>
/// <param name="Rule">The rule it belongs to.</param>
/// <param name="Node">Its number among those that need not be launched if there are no rows, or -1.</param>
/// <param name="Each">How many rows one block of it is for.</param>
/// <param name="Total">Where the kernel would have said how much it found in no rows, or 0.</param>
/// <param name="Last">The slot of a column that gets an entry even after no rows, or 0.</param>
/// <param name="IsWide">Whether that entry has 64 bits.</param>
readonly record struct Launch(int Rows, int Rule, int Node = -1, int Each = 1, int Total = 0, int Last = 0, bool IsWide = false)
{
    /// <summary>The command, if it is one, and the numbers it works with.</summary>
    public string? Command { get; init; }

    public int[] Numbers { get; init; } = [];
}

/// <summary>
/// Carries out the small steps between commands: frees and places columns, and works with row counts. After a failure, and in
/// what is left of a loop's last round, nothing is done, by this kernel or any other.
/// </summary>
/// <remarks>
/// A thread that goes through the card's memory waits for it at each step, and that would be most of the time. So the threads of one block fetch everything
/// that the steps need at once: the script, the numbers of the state it names, and the list of what has a place. They work on
/// that near by, and bring back what changed. Steps that need nothing from each other are done by a thread each at the same time. Most that could
/// give a column another place find that it need not have one. Those that must are done one after another, each by all threads together, so the length of the
/// list hardly matters.
///
/// The kernels that follow need nothing from each other, or are in order in one of several chains that do not, so the card runs those chains at the same time. Each gets as
/// many blocks as its rows need, and none if there are no rows. The next preparation says how long all of them took. If they are of several rules, each is said to have
/// taken a part of that by its rows.
///
/// If nothing has to be launched after a preparation, it goes on with the next one itself, and that is not launched either. So what is left of a loop's last
/// round is one kernel. The same is so if only commands follow and all of them have few rows, which one block then carries out.
/// </remarks>
static class CudaPreparing
{
    /// <summary>How many words of the script and how many numbers of the state there is room for near by.</summary>
    const int MostWords = 3584, MostNumbers = 1024;

    /// <summary>How many places there is room for near by. A program that could have more has its list where the state is.</summary>
    const int MostPlaces = 1024;

    /// <summary>How many numbers the state has for each place: where it has the address of the column, the address and the bytes.</summary>
    public const int NumbersOfPlace = 3;

    /// <summary>How many places are read whether or not there are so many.</summary>
    public const int PlacesAtOnce = 256;

    /// <summary>How many steps a preparation has at most. What is longer, or has no room near by, is divided.</summary>
    const int MostSteps = 96;

    /// <summary>The numbers of the state that every preparation has near by.</summary>
    const int Fixed = CudaState.FirstCount;

    /// <summary>
    /// The numbers that a script begins with: its words, the numbers of the state it names, how many of these change, how many groups of steps
    /// and how many launches there are, where the state has the list of places and the times, and where the numbers of the slots begin and
    /// end. The first of these two has its highest bit set if the heap is to be pushed together after every preparation, which tests do.
    /// </summary>
    const int Beginning = 9, PlacesAt = 5, TimesAt = 6;

    /// <summary>How many numbers of the state a kernel can name at once, because it has where they are with its launch.</summary>
    const int NamedAtOnce = PtxWriter.NumbersGiven - Beginning;

    /// <summary>How many numbers each launch has in the script, and the most launches whose time is told apart.</summary>
    const int InLaunch = 9, MostTimed = 64;

    /// <summary>
    /// The numbers that a script ends with: how many numbers of the state change that commands work with, how many there are, how far away the script of
    /// the next preparation is, or 0, which node that is, and which of the numbers near by has the address of the nodes.
    /// </summary>
    const int Ending = 5, NextFromEnd = 3, NextNodeFromEnd = 2;

    /// <summary>Up to how many rows a command is carried out here, and with how many numbers of the state all commands together may work.</summary>
    const int FewRows = 256, MostInFew = 512;

    /// <summary>The kernels of commands whose work one block can do for few rows. Whatever follows only needs to know that all of them have ended.</summary>
    static readonly string[] Few =
    [
        CudaCommands.Fill, CudaCommands.CopyFew, CudaCommands.Scatter, CudaCommands.Expand, CudaCommands.Pick, CudaCommands.Total, CudaCommands.Keep,
        CudaGrowing.Widen, CudaGrowing.Rehash, CudaGrowing.Find, CudaGrowing.FindRow, CudaGrowing.Add, CudaGrowing.Link, CudaGrowing.Limit, CudaGrowing.Best, CudaGrowing.Improve,
        CudaGrowing.ListNew, CudaGrowing.ListSets, CudaGrowing.Unstamp, CudaFlowing.Split, CudaFlowing.MoveKeys,
    ];

    /// <summary>Which of them a launch is, or -1.</summary>
    static int NumberInFew(Launch launch) =>
        launch.Node < 0 ? -1 : Array.IndexOf(Few, launch.Command == CudaCommands.Take || launch.Command == CudaCommands.Append ? CudaCommands.CopyFew : launch.Command);

    /// <summary>What the state has before the times of the rules: how many kernels followed the last preparation, and for each its rule and its rows.</summary>
    public const int Followed = 1 + MostTimed;

    /// <summary>
    /// What each step does with <c>a</c> to <c>e</c>: r reads a number of the state, w writes one, u does both, p has the address of a column and
    /// its bytes after it, or two other numbers, and - is a number itself.
    /// </summary>
    static string Operands(Step step) => step switch
    {
        // A column that no longer needs a place, one that gets a place for b * c + d bytes, and one that gives back what it has beyond that.
        Step.Release => "p----",
        Step.Place or Step.Trim => "pr---",

        // a = b * c + d, a = b + c, a = b / c rounded up, the same for 2^c, a = b - c.
        Step.Scale or Step.Divide or Step.Shift => "wr---",
        Step.Add or Step.Subtract => "wrr--",

        // a = c is not zero ? b : d or 0, a = c is zero ? b : 0, a = b > c ? b : 0, a = b > c or d is zero ? 1 : 0.
        Step.If => "wrrr-",

        // a = b <= c ? b + d : 0.
        Step.Kept => "wrr--",
        Step.IfNot or Step.Above => "wrr--",
        Step.IfMore => "wr-r-",

        // a = b <= c ? d : 0, and the address a = b + c * d of a part of another column.
        Step.IfAtMost => "wrrr-",
        Step.Part => "wrr--",

        // A column for b * c bytes that others can do without. It gets none if the host allows less than that, which e says, and keeps its place if that is large enough.
        Step.PlaceIfAllowed => "pr--r",

        // A column for b * c + d bytes that gets shorter as soon as it is known how much of it is needed. Only then the room counts as needed, and says Count.
        // It gets none if there is not so much.
        Step.PlaceForNow => "pr---",

        // The number c of column b, which becomes zero.
        Step.Hear => "wr---",
        Step.MustEqual => "rr---",

        // Gives a what b has, always or if that is something. Exchanges both if c is not zero.
        Step.Move or Step.Adopt => "pp---",
        Step.Exchange => "ppr--",

        // The rest of a round does nothing if a is zero. The end of a round, of which there are at most a, and which b counts.
        Step.Break => "r----",
        Step.EndRound => "-u---",
        // A column of rows that gets room for exactly b of them, of d bytes each, and keeps what it has: where it is, if what is behind it is free,
        // or else in another place, which a gets until what is in it is copied. e says for how many rows it has room, and e + 1 how many it had.
        Step.Grow or Step.GrowExactly or Step.Lengthen => "ppr-p",
        Step.Renew or Step.RenewExactly => "pr-wu",

        // How many bytes are free next to each other. All that is free may be in many small places.
        Step.Gap => "w----",

        // a = for how many rows of c bytes in e columns there is room next to each other, at most b if that is something, and none if there are few, because then it is as well to
        // find out first how many are needed. If d is not zero nobody finds that out: a gets what there is, and if more is free elsewhere, the columns are pushed together first.
        Step.RoomFor => "wr---",

        // A column that had as much room as there was gives back what it has beyond b rows of c bytes. If it has less the run lacks room, for rows of d bytes
        // in all their columns. The last of these, which e says, makes what they have count as needed.
        Step.TrimToFit => "pr---",

        // The run lacks room if the first chain has too few statuses for a rows, with b of them in a tile that has c statuses. A row has a number of 31 bits, so more rows than
        // that would have to be stored somewhere, which the run says too.
        Step.Tiles => "r----",
        _ => "-----",
    };

    static bool IsAlone(Step step) => step is Step.Break or Step.EndRound or Step.Begin or Step.Gap or Step.RoomFor or Step.Count;

    static bool OnlyComputes(Step step) => step is Step.Tiles or Step.Kept or Step.Scale or Step.Add or Step.Divide or Step.Shift or Step.Hear or Step.MustEqual or Step.Subtract or Step.If or Step.IfNot or Step.IfMore or Step.IfAtMost or Step.Part or Step.Above or Step.Break or Step.EndRound;

    /// <summary>Writes the scripts of a preparation, each for one launch of the kernel.</summary>
    /// <param name="steps">Its steps, each six words.</param>
    /// <param name="nodes">Where the state has the address of the list of kernels that can be left out.</param>
    /// <param name="slots">Which numbers of the state belong to a column, two to each.</param>
    /// <param name="end">Where the numbers of the state end that commands work with.</param>
    public static IEnumerable<uint[]> Compile(IReadOnlyList<uint> steps, IReadOnlyList<Launch> launches, int nodes, Range slots, int end, bool carriesOutFew, bool pushesAlways)
    {
        var all = steps.Chunk(6).Where(s => (Step)s[0] != Step.End).ToList();

        // Each preparation has as many steps as there is room for near by, and the launches follow the last steps.
        var (first, count) = (0, 0);
        for (; ; first += count)
        {
            count = Math.Min(MostSteps, all.Count - first);
            while (count > 1 && !Fits(all.GetRange(first, count), [], nodes)) count /= 2;
            if (first + count == all.Count) break;
            yield return Compile(all.GetRange(first, count), [], nodes, slots, end, carriesOutFew, pushesAlways);
        }

        // Launches that have no room behind those get preparations of their own, as few as possible and each with about as many.
        var (last, parts) = (all.GetRange(first, count), 1);
        if (!Fits(last, launches, nodes))
        {
            if (last.Count > 0) yield return Compile(last, [], nodes, slots, end, carriesOutFew, pushesAlways);
            last = [];
            while (!Enumerable.Range(0, parts).All(i => Fits([], Part(i), nodes))) parts++;
        }

        // Commands are carried out here only if one preparation knows of all of them.
        for (var i = 0; i < parts; i++) yield return Compile(last, Part(i), nodes, slots, end, carriesOutFew && parts == 1, pushesAlways);

        IReadOnlyList<Launch> Part(int i) => parts == 1 ? launches : [.. launches.Take((i + 1) * launches.Count / parts).Skip(i * launches.Count / parts)];
    }

    /// <summary>Says in a script where the lists are, which is known when all are written.</summary>
    public static void Complete(List<uint> script, int at, int places, int times) => (script[at + PlacesAt], script[at + TimesAt]) = ((uint)places, (uint)times);

    /// <summary>For tests: where a script says that commands fetch a number of the state, as the first of them that name it find it, or -1.</summary>
    internal static int FetchedFor(uint[] script, int number)
    {
        var (end, launches) = (script.Length - Ending, (int)script[4]);
        var (many, first) = ((int)script[end + 1], end - (int)script[end + 1]);
        for (var i = 0; i < launches && many > 0; i++)
        {
            var record = first - InLaunch * (launches - i);
            var (arguments, count) = ((int)script[record + 7], (int)script[record + 8]);
            for (var n = 0; n < count; n++)
                if (script[arguments + n] == number)
                    return first + (int)script[arguments + count + n];
        }

        return -1;
    }

    /// <summary>Says in a script which preparation follows it, and which node that is.</summary>
    public static void Follow(List<uint> script, int at, int next, int node)
    {
        var end = at + (int)script[at];
        (script[end - NextFromEnd], script[end - NextNodeFromEnd]) = ((uint)(next - at), (uint)node);
    }

    /// <summary>Which numbers of the state a preparation needs: two that belong together, those that change, and those that are only read.</summary>
    static (SortedSet<uint> Pairs, SortedSet<uint> Changed, SortedSet<uint> Read) Needed(List<uint[]> steps, IReadOnlyList<Launch> launches, int nodes)
    {
        var (pairs, changed, read) = (new SortedSet<uint>(), new SortedSet<uint>(), new SortedSet<uint>());
        foreach (var step in steps)
            for (var i = 0; i < 5; i++)
            {
                var (use, number) = (Operands((Step)step[0])[i], step[i + 1]);
                if (use == 'p') pairs.Add(number);
                else if (use is 'w' or 'u' && number != 0) changed.Add(number);
                else if (use == 'r') read.Add(number);
            }

        foreach (var launch in launches)
        {
            read.Add((uint)launch.Rows);
            read.Add((uint)launch.Last);
            if (launch.Total != 0) changed.Add((uint)launch.Total);
        }

        read.Add((uint)nodes);
        return (pairs, changed, read);
    }

    /// <summary>
    /// Whether there is room near by for a preparation of these: for its words, of which each step has six and at most one for the group it
    /// begins, and for the numbers of the state it names.
    /// </summary>
    static bool Fits(List<uint[]> steps, IReadOnlyList<Launch> launches, int nodes)
    {
        var (pairs, changed, read) = Needed(steps, launches, nodes);
        var named = pairs.SelectMany(p => new[] { p, p + 1 }).Concat(changed).Concat(read).Distinct().Count(n => n >= Fixed);
        return Fixed + named <= MostNumbers && Beginning + named + 7 * steps.Count + InLaunch * launches.Count + Ending <= MostWords;
    }

    static uint[] Compile(List<uint[]> steps, IReadOnlyList<Launch> launches, int nodes, Range slots, int end, bool carriesOutFew, bool pushesAlways)
    {
        foreach (var step in steps)
            if ((Step)step[0] == Step.Divide && BitOperations.IsPow2(step[3]))
                (step[0], step[3]) = ((uint)Step.Shift, (uint)BitOperations.Log2(step[3]));

        // Two that belong together stay together, and those that change come first.
        var (pairs, changed, read) = Needed(steps, launches, nodes);
        var (index, near) = (new List<uint>(), new Dictionary<uint, uint>());
        for (var i = 0u; i < Fixed; i++) near.Add(i, i);
        foreach (var number in pairs.SelectMany(p => new[] { p, p + 1 }).Concat(changed)) Have(number);
        var written = index.Count;
        foreach (var number in read) Have(number);

        var groups = Grouped(steps, near);
        List<uint> body = [], places = [];
        var start = Beginning + index.Count + groups.Count;
        foreach (var group in groups)
        {
            places.Add((uint)(start + body.Count) | (uint)group.Count << 16 | (OnlyComputes((Step)group[0][0]) ? 0 : 1u << 31));
            foreach (var step in group)
            {
                body.Add(step[0]);
                for (var i = 0; i < 5; i++) body.Add(Operands((Step)step[0])[i] == '-' ? step[i + 1] : near[step[i + 1]]);
            }
        }

        // What commands work with, if all of them can be carried out here: their own numbers, and which numbers of the state those name. Row counts may change.
        var few = new List<uint>();
        var numbers = launches.Select(NumberInFew).ToList();
        var isFew = launches.Count > 0 && !numbers.Contains(-1);
        var changedInFew = 0;
        var arguments = new List<int>();
        if (isFew)
        {
            // Some numbers are no places in the state at all, and only look like one. A slot has two places, so its number is even from the first on.
            bool IsSlot(int number) => number >= slots.Start.Value && number < slots.End.Value;
            var named = launches.SelectMany(l => l.Numbers).Where(n => n >= Fixed && n < end && !(IsSlot(n) && (n - slots.Start.Value) % 2 != 0)).Distinct().ToList();
            few.AddRange(named.Where(n => !IsSlot(n)).Select(n => (uint)n));
            changedInFew = few.Count;
            foreach (var slot in named.Where(IsSlot)) few.AddRange([(uint)slot, (uint)slot + 1]);
            var places_ = new Dictionary<uint, uint>();
            for (var i = 0; i < few.Count; i++) places_.TryAdd(few[i], (uint)i);
            foreach (var launch in launches)
            {
                arguments.Add(start + body.Count);
                body.AddRange(launch.Numbers.Select(n => (uint)n));
                body.AddRange(launch.Numbers.Select(n => places_.GetValueOrDefault((uint)n)));
            }

            isFew = carriesOutFew && few.Count is > 0 and <= MostInFew && start + body.Count + InLaunch * launches.Count + few.Count + Ending <= MostWords;
            if (!isFew)
            {
                body.RemoveRange(arguments[0] - start, body.Count - (arguments[0] - start));
                few.Clear();
            }
        }

        for (var i = 0; i < launches.Count; i++)
        {
            var launch = launches[i];
            body.AddRange(
            [
                near[(uint)launch.Rows], (uint)launch.Rule, (uint)launch.Node, (uint)launch.Each, near[(uint)launch.Total], near[(uint)launch.Last] | (launch.IsWide ? 1u << 31 : 0),
                isFew ? (uint)numbers[i] : 0, isFew ? (uint)arguments[i] : 0, (uint)launch.Numbers.Length,
            ]);
        }

        body.AddRange(few);
        body.AddRange([(uint)changedInFew, (uint)few.Count, 0, 0, near[(uint)nodes]]);
        uint[] result = [(uint)(start + body.Count), (uint)index.Count, (uint)written, (uint)groups.Count, (uint)launches.Count, 0, 0, (uint)slots.Start.Value | (pushesAlways ? 0x80000000u : 0u), (uint)slots.End.Value, .. index, .. places, .. body];
        if (result.Length > MostWords || index.Count + Fixed > MostNumbers) throw new InvalidOperationException("A preparation is too long.");
        return result;

        void Have(uint number)
        {
            if (!near.TryAdd(number, (uint)(Fixed + index.Count))) return;
            index.Add(number);
        }
    }

    /// <summary>
    /// Puts steps into groups that need nothing from each other: some of those that only compute, or some of the others. These stay in their order, so
    /// that what is freed first can be used again.
    /// </summary>
    static List<List<uint[]>> Grouped(List<uint[]> steps, Dictionary<uint, uint> near)
    {
        var groups = new List<List<uint[]>>();

        // For each number the first group that may read it, and the first that may write it.
        var (readable, writable) = (new Dictionary<uint, int>(), new Dictionary<uint, int>());
        var (first, last) = (0, 0);
        foreach (var step in steps)
        {
            var (kind, uses) = ((Step)step[0], new List<(uint Number, bool Writes)>());
            for (var i = 0; i < 5; i++)
            {
                var (use, number) = (Operands(kind)[i], step[i + 1]);
                if (use is '-') continue;
                uses.Add((number, use is not 'r'));
                if (use is 'p') uses.Add((number + 1, true));
            }

            // Whoever ends a round comes after everything before, and before everything after.
            var at = IsAlone(kind) ? groups.Count : OnlyComputes(kind) ? first : Math.Max(first, last);
            foreach (var (number, writes) in uses)
            {
                at = Math.Max(at, readable.GetValueOrDefault(number));
                if (writes) at = Math.Max(at, writable.GetValueOrDefault(number));
            }

            while (at < groups.Count && (OnlyComputes((Step)groups[at][0][0]) != OnlyComputes(kind) || IsAlone((Step)groups[at][0][0]))) at++;
            if (at == groups.Count) groups.Add([]);
            groups[at].Add(step);
            if (IsAlone(kind)) first = groups.Count;
            if (!OnlyComputes(kind)) last = at;
            foreach (var (number, writes) in uses)
            {
                if (writes) (readable[number], writable[number]) = (at + 1, at + 1);
                else writable[number] = Math.Max(writable.GetValueOrDefault(number), at + 1);
            }
        }

        return groups;
    }

    /// <param name="isNear">Whether the list of places is near by.</param>
    /// <param name="leavesOut">Whether the driver lets a kernel say which others are launched.</param>
    static string Preparing(bool isNear, bool leavesOut) => $$"""
        shared uint orders[{{MostWords}}];
        shared ulong near[{{MostNumbers}}];
        shared uint found[2];
        shared uint roomy;
        shared uint dues[8];
        shared ulong few[{{MostInFew}}];
        shared ulong timed;
        shared ulong widest;

        // What has a place, in the order of the places: where the state has its address, the address and the bytes.
        {{(isNear ? $$"""
        shared uint near_slots[{{MostPlaces}}];
        shared ulong near_starts[{{MostPlaces}}];
        shared ulong near_sizes[{{MostPlaces}}];
        uint place_slot(uint i) { return near_slots[i]; }
        ulong place_start(uint i) { return near_starts[i]; }
        ulong place_size(uint i) { return near_sizes[i]; }
        void set_place_slot(uint i, uint slot) { near_slots[i] = slot; }
        void set_place_size(uint i, ulong size) { near_sizes[i] = size; }
        void set_place_start(uint i, ulong start) { near_starts[i] = start; }
        void set_place(uint i, uint slot, ulong start, ulong size) {
            near_slots[i] = slot;
            near_starts[i] = start;
            near_sizes[i] = size;
        }
        """ : """
        own ulong* list;
        uint place_slot(uint i) { return (uint)list[3u * i]; }
        ulong place_start(uint i) { return list[3u * i + 1u]; }
        ulong place_size(uint i) { return list[3u * i + 2u]; }
        void set_place_slot(uint i, uint slot) { list[3u * i] = slot; }
        void set_place_size(uint i, ulong size) { list[3u * i + 2u] = size; }
        void set_place_start(uint i, ulong start) { list[3u * i + 1u] = start; }
        void set_place(uint i, uint slot, ulong start, ulong size) {
            list[3u * i] = slot;
            list[3u * i + 1u] = start;
            list[3u * i + 2u] = size;
        }
        """)}}
        const uint NUMBERS = {{Beginning}}u;

        // Marks the slot of a column that has grown row by row, and so has as much free behind it left to it as it is long, while anything else fits.
        const uint GROWS = 0x80000000u;
        ulong taken(ulong size) { return (size + 15ul) & ~15ul; }
        uint slot_of(uint number) { return orders[NUMBERS + number - {{Fixed}}u]; }
        bool is_over() { return (near[0] | near[1]) != 0ul; }

        // All threads: where two slots are in the list of places.
        void locate(uint a, uint b) {
            var count = (uint)near[5];
            if (tid < 2u) { found[tid] = none; }
            sync();
            for (uint i = tid; i < count; i += 256u) {
                var slot = place_slot(i) & ~GROWS;
                if (slot == a) { found[0] = i; }
                if (slot == b) { found[1] = i; }
            }
            sync();
        }

        // All threads: takes an entry out of the list, or makes room for one.
        void take_out(uint at_) {
            var count = (uint)near[5];
            for (uint i = at_ + tid; ; i += 256u) {
                var isMoved = i + 1u < count;
                uint slot = 0u;
                ulong start = 0ul;
                ulong size = 0ul;
                if (isMoved) {
                    slot = place_slot(i + 1u);
                    start = place_start(i + 1u);
                    size = place_size(i + 1u);
                }
                sync();
                if (isMoved) { set_place(i, slot, start, size); }
                sync();
                if (i - tid + 257u >= count) { break; }
            }
            if (tid == 0u) { near[5] = count - 1u; }
        }
        void make_room(uint at_) {
            var count = (uint)near[5];
            for (uint left = count - at_; left > 0u; left = left > 256u ? left - 256u : 0u) {
                uint slot = 0u;
                ulong start = 0ul;
                ulong size = 0ul;
                var from = at_ + left - 1u - tid;
                if (tid < left) {
                    slot = place_slot(from);
                    start = place_start(from);
                    size = place_size(from);
                }
                sync();
                if (tid < left) { set_place(from + 1u, slot, start, size); }
                sync();
            }
            if (tid == 0u) { near[5] = count + 1u; }
        }

        void release_column(uint column) {
            var size = near[column + 1u];
            if (size == 0ul) { return; }
            var slot = slot_of(column);
            locate(slot, slot);
            take_out(found[0]);
            if (tid == 0u) {
                near[2] -= taken(size);
                near[column + 1u] = 0ul;
            }
            sync();
        }

        // All threads: an address that lies in what has moved goes along.
        ulong moved(ulong address, ulong from, ulong size, ulong to) { return address >= from && address < from + size ? address - (from - to) : address; }

        // All threads: copies so many numbers of 64 bits to where they do not overlap with what they are.
        void carry(ulong* source, ulong* target, ulong piece) {
            // One block does all of it, and a thread waits for what it reads. So each asks for eight numbers before it waits for the first.
            var w = (ulong)tid;
            for (; w + 1792ul < piece; w += 2048ul) {
                var w0 = source[w];
                var w1 = source[w + 256ul];
                var w2 = source[w + 512ul];
                var w3 = source[w + 768ul];
                var w4 = source[w + 1024ul];
                var w5 = source[w + 1280ul];
                var w6 = source[w + 1536ul];
                var w7 = source[w + 1792ul];
                target[w] = w0;
                target[w + 256ul] = w1;
                target[w + 512ul] = w2;
                target[w + 768ul] = w3;
                target[w + 1024ul] = w4;
                target[w + 1280ul] = w5;
                target[w + 1536ul] = w6;
                target[w + 1792ul] = w7;
            }
            for (; w < piece; w += 256ul) { target[w] = source[w]; }
            sync();
        }

        // All threads: whatever has an address in a column that has moved gets the new one.
        void follow(uint i, ulong from, ulong size, ulong at_) {
            var first_slot = orders[7] & 0x7fffffffu;
            var last_slot = orders[8];
            var held_near = orders[1];
            for (uint s = first_slot + 2u * tid; s < last_slot; s += 512u) {
                var held = state[s];
                var now_ = moved(held, from, size, at_);
                if (now_ != held) { state[s] = now_; }
            }
            for (uint k = tid; k < held_near; k += 256u) {
                var number = orders[NUMBERS + k];
                if (number >= first_slot && number < last_slot && (number - first_slot) % 2u == 0u) { near[{{Fixed}}u + k] = moved(near[{{Fixed}}u + k], from, size, at_); }
            }
            if (tid == 0u) { set_place_start(i, at_); }
            sync();
        }

        // All threads: pushes the columns from one on up to the end of the heap, so that what is free behind the one before it is in one piece.
        void push_apart(uint first) {
            var top = near[7] + (near[4] & ~15ul);
            for (uint i = (uint)near[5]; i > first; i--) {
                var from = place_start(i - 1u);
                var size = place_size(i - 1u);
                var bytes_ = taken(size);
                var gap = top - bytes_ - from;
                sync();
                if (gap == 0ul || gap < size / 64ul) {
                    top = from;
                    continue;
                }
                var to_ = from + gap;
                var left = bytes_;
                while (left > 0ul) {
                    var piece = min(gap, left);
                    left -= piece;
                    carry((ulong*)(from + left), (ulong*)(to_ + left), piece / 8ul);
                }
                follow(i - 1u, from, size, to_);
                top = to_;
            }
        }

        // All threads: pushes the columns down, in the order of their places, so that what is free is in one piece behind them. A column
        // whose gap is less than a 64th of it stays, so that none is copied in more than 64 pieces. Whatever has an address has it in a
        // slot: the column it is of, the slot that a column which got longer where it is lent its address to, and the slots of parts of a
        // column. So every slot whose address lies in what moved moves with it, in the state and near by. A column of no bytes is at the
        // start of one that it moves with, or nobody reads it.
        void push_together() {
            var count = (uint)near[5];
            var at_ = near[7];
            for (uint i = 0u; i < count; i++) {
                var from = place_start(i);
                var size = place_size(i);
                var gap = from - at_;
                sync();
                if (gap == 0ul || gap < size / 64ul) {
                    at_ = from + taken(size);
                    continue;
                }

                // A piece is no longer than the gap, so what it reads and what it writes lie apart.
                var bytes_ = taken(size);
                for (ulong done = 0ul; done < bytes_; done += gap) {
                    var piece = min(gap, bytes_ - done) / 8ul;
                    var source = (ulong*)(from + done);
                    var target = (ulong*)(at_ + done);

                    carry(source, target, piece);
                }

                follow(i, from, size, at_);
                at_ = at_ + bytes_;
            }
        }

        // Every gap between two columns is looked at by one thread, and the first that is large enough is taken.
        // Without room the run ends, but not if others can do without the column and the host allows no more.
        void place_column(uint column, ulong size, ulong allowed, bool counts, bool grows) {
            var count = (uint)near[5];
            var needs = taken(size);
            // Where no gap is long enough but all that is free together would be, the columns are pushed together and the gaps looked at again.
            // What others can do without is not worth that.
            for (uint attempt = 0u; attempt < 2u; attempt++) {
            if (tid == 0u) {
                found[0] = none;
                found[1] = none;
                roomy = none;
            }
            sync();
            for (uint i = tid; i <= count; i += 256u) {
                var start = near[7];
                var left_ = 0ul;
                if (i > 0u) {
                    start = place_start(i - 1u) + taken(place_size(i - 1u));
                    if ((place_slot(i - 1u) & GROWS) != 0u) { left_ = taken(place_size(i - 1u)); }
                }
                var end = near[7] + near[4];
                if (i < count) { end = place_start(i); }
                if (end - start >= needs) { atomicMin(&found[0], i); }

                // A column that grows goes where it has as much free again behind it, or else where it at least leaves that to the one before.
                if (grows && end - start >= left_ + needs) { atomicMin(&found[1], i); }
                if (grows && end - start >= left_ + 2ul * needs) { atomicMin(&roomy, i); }
            }
            sync();
            if (attempt != 0u || found[0] != none || !counts || allowed != 0ul || near[4] - near[2] < needs) { break; }
            push_together();
            }
            var at_ = found[0];
            var keeps = false;
            var atEnd = false;
            if (grows && at_ != none) {
                keeps = roomy != none || found[1] != none;
                atEnd = !keeps;
                at_ = roomy != none ? roomy : found[1] != none ? found[1] : at_;
            }
            var used = near[2];
            var start = near[7];
            if (allowed != 0ul && (used + needs > allowed || (at_ == none && near[4] >= allowed))) { return; }
            if (!counts && at_ == none) {
                if (tid == 0u) {
                    near[column] = near[7];
                    near[column + 1u] = 0ul;
                }
                sync();
                return;
            }
            if (at_ != none && at_ > 0u) {
                start = place_start(at_ - 1u) + taken(place_size(at_ - 1u));
                if (keeps && (place_slot(at_ - 1u) & GROWS) != 0u) { start += taken(place_size(at_ - 1u)); }
            }

            // Where nothing can be left to the one before, it gets as much as there is: this one goes to the other end.
            if (atEnd) {
                var end = near[7] + near[4];
                if (at_ < count) { end = place_start(at_); }
                start = near[7] + ((end - near[7] - needs) & ~15ul);
            }
            sync();
            if (at_ != none) { make_room(at_); }
            if (tid == 0u) {
                near[column] = start;
                near[column + 1u] = at_ == none ? 0ul : size;
                if (counts) { near[3] = max(near[3], used + needs); }
                if (at_ == none) {
                    near[0] = 1ul;
                    near[6] = used + needs <= near[4] ? near[4] + needs : used + needs;
                } else {
                    set_place(at_, slot_of(column) | (grows ? GROWS : 0u), start, size);
                    near[2] = used + needs;
                }
            }
            sync();
        }

        // How many rows a column with room for so many gets if it needs so many. A new one has room for some rows, and one that gets longer for twice
        // as many, unless whoever asks says exactly how many.
        ulong rows_for(ulong needed, ulong old, bool isExact) { return max(isExact ? needed : max(needed, old * 2ul), 64ul); }

        // How many rows there are in so many bytes, if each has 1, 2, 4 or 8.
        ulong rows_in(ulong size, uint each) { return size >> ((each >> 1) - (each >> 3)); }

        // One thread: whether something gets another place or loses it. If not, all of the step is done here.
        bool is_due(uint step, uint a, uint b, uint c, uint d, uint e) {
            if (step == {{(int)Step.Release}}u) { return near[a + 1u] != 0ul; }
            if (step == {{(int)Step.Place}}u || step == {{(int)Step.PlaceForNow}}u) {
                if (near[b] * c + d != 0ul) { return true; }
                near[a] = near[7];
                near[a + 1u] = 0ul;
                return false;
            }
            if (step == {{(int)Step.Trim}}u) { return near[b] * c + d < near[a + 1u]; }
            if (step == {{(int)Step.TrimToFit}}u) {
                if (near[b] * c > near[a + 1u]) {
                    var needs = near[b] * d;
                    var used = near[2] - min(near[2], near[a + 1u] / c * d);
                    near[0] = 1ul;
                    near[6] = used + needs <= near[4] ? near[4] + needs : used + needs;
                    return false;
                }
                return near[b] * c < near[a + 1u] || e != 0u;
            }
            if (step == {{(int)Step.PlaceIfAllowed}}u) { return near[b] * c > near[a + 1u]; }
            if (step == {{(int)Step.Adopt}}u) { return near[b + 1u] != 0ul; }
            if (step == {{(int)Step.Exchange}}u) { return near[c] != 0ul; }
            if (step == {{(int)Step.Grow}}u || step == {{(int)Step.GrowExactly}}u || step == {{(int)Step.Lengthen}}u) {
                var old = rows_in(near[b + 1u], d);
                if (old == 0ul || near[c] > old) { return true; }
                near[e] = 0ul;
                near[e + 1u] = old;
                return false;
            }
            if (step == {{(int)Step.Renew}}u || step == {{(int)Step.RenewExactly}}u) {
                var old = rows_in(near[a + 1u], c);
                if (old == 0ul || near[b] > old) { return true; }
                near[d] = 0ul;
                return false;
            }
            return true;
        }

        // All threads: what is due.
        void carry_out(uint step, uint a, uint b, uint c, uint d, uint e) {
            if (step == {{(int)Step.Begin}}u) {
                // The kernels that follow begin with their first tile, in an epoch of their own.
                for (uint i = tid; i < b * c; i += 256u) { counter[a + i] = 0u; }
                var epoch = (near[11] & 0x3ffffful) + near[14];
                if (epoch + b > 0x3ffffful) {
                    for (ulong i = tid; i < near[12]; i += 256ul) { status[i] = 0ul; }
                    epoch = 1ul;
                }
                sync();
                if (tid == 0u) {
                    near[11] = epoch;
                    near[14] = b;
                }
                sync();
                return;
            }
            if (step == {{(int)Step.Exchange}}u) {
                locate(slot_of(a), slot_of(b));
                if (tid == 0u) {
                    if (found[0] != none) { set_place_slot(found[0], slot_of(b) | (place_slot(found[0]) & GROWS)); }
                    if (found[1] != none) { set_place_slot(found[1], slot_of(a) | (place_slot(found[1]) & GROWS)); }
                    var start = near[a];
                    var size = near[a + 1u];
                    near[a] = near[b];
                    near[a + 1u] = near[b + 1u];
                    near[b] = start;
                    near[b + 1u] = size;
                }
                sync();
                return;
            }

            if (step == {{(int)Step.Count}}u) {
                if (tid == 0u) { near[3] = max(near[3], near[2]); }
                sync();
                return;
            }

            if (step == {{(int)Step.Gap}}u || step == {{(int)Step.RoomFor}}u) {
                for (uint attempt = 0u; attempt < 2u; attempt++) {
                    if (tid == 0u) { widest = 0ul; }
                    sync();
                    for (uint i = tid; i <= (uint)near[5]; i += 256u) {
                        var from = near[7];
                        if (i > 0u) { from = place_start(i - 1u) + taken(place_size(i - 1u)); }
                        var end = near[7] + near[4];
                        if (i < (uint)near[5]) { end = place_start(i); }
                        atomicMax(&widest, end - from);
                    }
                    sync();
                    if (attempt != 0u || step == {{(int)Step.Gap}}u || d == 0u || widest >= near[b] * c || near[4] - near[2] <= widest + widest / 64ul) { break; }
                    push_together();
                }
                if (tid == 0u) {
                    if (step == {{(int)Step.Gap}}u) { near[a] = widest; }
                    else {
                        // Columns begin at multiples of 16 bytes, so less than that is lost after each.
                        var room = (widest - min(widest, 16ul * e)) / c;
                        near[a] = near[b] != 0ul && near[b] <= room ? near[b] : room <= 1024ul && d == 0u ? 0ul : room;
                    }
                }
                sync();
                return;
            }

            // Columns that are too short for some rows get a larger place. What was in one that grows is still in the old one, and what is made again
            // starts a count over.
            var first = near[b];
            var had = near[a + 1u];
            ulong rows = 0ul;
            ulong size = 0ul;
            var lengthens = step == {{(int)Step.Lengthen}}u;
            var grows = lengthens || step == {{(int)Step.Grow}}u || step == {{(int)Step.GrowExactly}}u;
            var renews = step == {{(int)Step.Renew}}u || step == {{(int)Step.RenewExactly}}u;
            if (grows) {
                had = rows_in(near[b + 1u], d);
                rows = rows_for(near[c], had, step != {{(int)Step.Grow}}u);
                size = rows * d;
            } else if (renews) {
                rows = rows_for(first, rows_in(had, c), step == {{(int)Step.RenewExactly}}u);
                size = rows * c;
            } else if (step == {{(int)Step.Place}}u || step == {{(int)Step.PlaceForNow}}u || step == {{(int)Step.Trim}}u) { size = first * c + d; }
            else if (step == {{(int)Step.TrimToFit}}u) { size = first * c; }
            else if (step == {{(int)Step.PlaceIfAllowed}}u) { size = first * c; }
            sync();
            if ((step == {{(int)Step.Trim}}u || step == {{(int)Step.TrimToFit}}u) && size != 0ul) {
                locate(slot_of(a), none);
                if (tid == 0u) {
                    near[2] -= taken(had) - taken(size);
                    near[a + 1u] = size;
                    set_place_size(found[0], size);
                    if (step == {{(int)Step.TrimToFit}}u && e != 0u) { near[3] = max(near[3], near[2] + 16ul * e); }
                }
                sync();
                return;
            }
            if (!grows && step != {{(int)Step.Place}}u && step != {{(int)Step.PlaceForNow}}u && near[a + 1u] != 0ul) { release_column(a); }
            if (step == {{(int)Step.Release}}u || step == {{(int)Step.Trim}}u) { return; }
            if (step == {{(int)Step.TrimToFit}}u) {
                if (tid == 0u && e != 0u) { near[3] = max(near[3], near[2] + 16ul * e); }
                sync();
                return;
            }

            // A column that has free behind it what it lacks gets longer where it is. What is in it stays, so the other slot gets the address
            // with no bytes: the kernel that copies finds nothing to do, and nothing is adopted. Where there is not enough free for another place beside this one, but for
            // what it lacks, the columns behind it make way. So a run needs no more than what is in use at most, however its columns lie.
            for (uint attempt = 0u; lengthens && near[b + 1u] != 0ul && attempt < 2u; attempt++) {
                locate(slot_of(b), none);
                var at_ = found[0];
                var end = near[7] + near[4];
                if (at_ + 1u < (uint)near[5]) { end = place_start(at_ + 1u); }
                var fits = place_start(at_) + taken(size) <= end;
                sync();
                if (fits) {
                    if (tid == 0u) {
                        near[2] += taken(size) - taken(near[b + 1u]);
                        near[3] = max(near[3], near[2]);
                        set_place_slot(at_, slot_of(b) | GROWS);
                        set_place_size(at_, size);
                        near[b + 1u] = size;
                        near[a] = near[b];
                        near[a + 1u] = 0ul;
                        near[e] = rows;
                        near[e + 1u] = had;
                    }
                    sync();
                    return;
                }
                var free = near[4] - near[2];
                if (attempt != 0u || free >= taken(size) || free + taken(near[b + 1u]) < taken(size)) { break; }
                push_together();
                push_apart(at_ + 1u);
            }
            if (size != 0ul) {
                var isWish = step == {{(int)Step.PlaceIfAllowed}}u;
                place_column(a, size, isWish ? near[e] : 0ul, step != {{(int)Step.PlaceForNow}}u, lengthens);
                if (tid == 0u) {
                    if (grows) {
                        near[e] = rows;
                        near[e + 1u] = had;
                    }
                    if (renews) {
                        near[d] = rows;
                        if (e != 0u) { near[e] = 0ul; }
                    }
                }
                sync();
                return;
            }

            // Gives a slot what another one has.
            locate(slot_of(b), none);
            if (tid == 0u) {
                near[a] = near[b];
                near[a + 1u] = near[b + 1u];
                if (found[0] != none) { set_place_slot(found[0], slot_of(a) | (place_slot(found[0]) & GROWS)); }
                near[b + 1u] = 0ul;
            }
            sync();
        }

        // What one thread computes.
        void compute(uint step, uint a, uint b, uint c, uint d) {
            if (step < {{(int)Step.Break}}u) {
                if (step == {{(int)Step.Scale}}u) { near[a] = near[b] * c + d; }
                else if (step == {{(int)Step.Add}}u) { near[a] = near[b] + near[c]; }
                else if (step == {{(int)Step.Hear}}u) {
                    var from = (uint*)near[b];
                    near[a] = from[c];
                    from[c] = 0u;
                }
                else if (step == {{(int)Step.Divide}}u) { near[a] = (near[b] + c - 1ul) / c; }
                else if (near[a] != near[b]) {
                    near[0] = 2ul;
                    near[6] = c;
                }
            }
            else if (step == {{(int)Step.Shift}}u) { near[a] = (near[b] + (1ul << c) - 1ul) >> c; }
            else if (step == {{(int)Step.If}}u) { near[a] = near[c] != 0ul ? near[b] : d != 0u ? near[d] : 0ul; }
            else if (step == {{(int)Step.IfNot}}u) { near[a] = near[c] == 0ul ? near[b] : 0ul; }
            else if (step == {{(int)Step.IfMore}}u) { near[a] = near[b] > (ulong)c || near[d] == 0ul ? 1ul : 0ul; }
            else if (step == {{(int)Step.Subtract}}u) { near[a] = near[b] - near[c]; }
            else if (step == {{(int)Step.IfAtMost}}u) { near[a] = near[b] <= near[c] ? near[d] : 0ul; }
            else if (step == {{(int)Step.Part}}u) { near[a] = near[b] + near[c] * d; }
            else if (step == {{(int)Step.Above}}u) { near[a] = near[b] > near[c] ? near[b] : 0ul; }
            else if (step == {{(int)Step.Kept}}u) { near[a] = near[b] <= near[c] ? near[b] + d : 0ul; }
            else if (step == {{(int)Step.Tiles}}u) {
                var tiles = (near[a] + b - 1ul) / b * c;
                if (tiles > near[{{CudaState.Tiles}}] / {{CudaSession.MoreInFirst + CudaSession.ChainsAside}}ul * {{CudaSession.MoreInFirst}}ul) {
                    near[0] = 1ul;
                    near[6] = max(near[4] + 1ul, (tiles / {{CudaSession.MoreInFirst}}ul + 1ul) * {{CudaSession.RoomOfStatus}}ul);
                }
                if (near[a] > 0x7ffffffful) {
                    near[0] = 1ul;
                    near[6] = max(near[4] + 1ul, near[a] * 8ul);
                }
            }
            else { near[1] = near[a] == 0ul ? 1ul : 0ul; }
        }

        // Whether there is another round.
        void end_round(uint most, uint rounds) {
            var goes = !is_over();
            near[rounds] += 1ul;
            if (most != 0u && near[rounds] >= (ulong)most) { goes = false; }
            if (!goes) { near[rounds] = 0ul; }
            near[1] = 0ul;
            goes_on(goes);
        }

        {{(leavesOut ? CarryingOut() : "")}}
        kernel(256) {
            var now = clock();
            var words_ = arg(0u);
            var numbers = arg(1u);
            var written = arg(2u);
            var groups = arg(3u);
            var launches = arg(4u);
            {{(isNear ? "var " : "")}}list = state + arg({{PlacesAt}}u);
            var times = state + arg({{TimesAt}}u);

            // Everything is asked for before anything is waited for. What does not fit is fetched after that.
            uint word = 0u;
            ulong fixed_ = 0ul;
            ulong number_ = 0ul;
            if (tid < words_) { word = script[tid]; }
            if (tid < {{Fixed}}u) { fixed_ = state[tid]; }
            if (tid < numbers && tid < {{NamedAtOnce}}u) { number_ = state[given_at({{Beginning}}u + tid)]; }
            {{(isNear ? """
            var slot_ = list[3u * tid];
            var start_ = list[3u * tid + 1u];
            var size_ = list[3u * tid + 2u];
            """ : "")}}

            // The last threads, which have the least to do, find what the time since the last preparation was for.
            var timing = tid - {{256 - MostTimed}}u;
            ulong what = 0ul;
            if (tid >= {{256 - MostTimed}}u) {
                var followed = *(times - {{Followed}}ul);
                what = *(times + timing - {{MostTimed}}ul);
                if ((ulong)timing >= followed) { what = 0ul; }
            }
            orders[tid] = word;
            if (tid < {{Fixed}}u) { near[tid] = fixed_; }
            if (tid < numbers && tid < {{NamedAtOnce}}u) { near[{{Fixed}}u + tid] = number_; }
            {{(isNear ? """
            set_place(tid, (uint)slot_, start_, size_);
            """ : "")}}
            if (tid == 0u) { timed = 0ul; }
            sync();
            if ((uint)what != 0u && near[{{CudaState.Timed}}u] != 0ul) { atomicAdd(&timed, what & 0xfffffffful); }
            var hasPlaces = !is_over();
            if (words_ > 256u) {
                for (uint i = tid + 256u; i < words_; i += 256u) { orders[i] = script[i]; }
                sync();
            }
            if (numbers > {{NamedAtOnce}}u) {
                for (uint i = tid + {{NamedAtOnce}}u; i < numbers; i += 256u) { near[{{Fixed}}u + i] = state[orders[NUMBERS + i]]; }
                sync();
            }
            {{(isNear ? """
            if (hasPlaces && near[5] > 256ul) {
                for (uint i = tid + 256u; i < (uint)near[5]; i += 256u) { set_place(i, (uint)list[3u * i], list[3u * i + 1u], list[3u * i + 2u]); }
                sync();
            }
            """ : "")}}

            var script_ = script;
            var goes_on_ = true;
            while (goes_on_) {
                for (uint group = 0u; group < groups; group++) {
                    var where = orders[NUMBERS + numbers + group];
                    var many = (where >> 16) & 0x7fffu;
                    var from = where & 0xffffu;
                    var mine = from + 6u * (tid < many ? tid : 0u);
                    var step = orders[mine];
                    if (is_over() && step != {{(int)Step.EndRound}}u) { continue; }
                    var a = orders[mine + 1u];
                    var b = orders[mine + 2u];
                    var c = orders[mine + 3u];
                    var d = orders[mine + 4u];
                    if (where >> 31 == 0u) {
                        if (tid < many) { if (step == {{(int)Step.EndRound}}u) { end_round(a, b); } else { compute(step, a, b, c, d); } }
                        sync();
                        continue;
                    }
                    var isDue = false;
                    if (tid < many) { isDue = is_due(step, a, b, c, d, orders[mine + 5u]); }
                    var mask = ballot(isDue);
                    if (lane == 0u) { dues[warp] = mask; }
                    sync();
                    for (uint part = 0u; 32u * part < many; part++) {
                        var left = dues[part];
                        while (left != 0u) {
                            var at_ = from + 6u * (32u * part + (uint)ctz(left));
                            left = left & (left - 1u);
                            if (is_over()) { break; }
                            carry_out(orders[at_], orders[at_ + 1u], orders[at_ + 2u], orders[at_ + 3u], orders[at_ + 4u], orders[at_ + 5u]);
                        }
                    }
                }
                sync();

                if ((script_[7] >> 31) != 0u && !is_over()) { push_together(); }

                // Kernels without rows are not launched. Whatever they would have written then is.
                var isIdle = is_over();
                var ending = words_ - {{Ending}}u;
                var many_few = orders[ending + 1u];
                var records = ending - many_few - {{InLaunch}}u * launches;
                {{(leavesOut ? """
                var next = orders[ending + 2u];
                var nodes = (ulong*)near[orders[ending + 4u]];

                // Whether anything has to be launched.
                var isFew = true;
                for (uint i = tid; i < launches; i += 256u) {
                    var rows = near[orders[records + INu * i]];
                    if (rows != 0ul && (many_few == 0u || rows > FEWul)) { isFew = false; }
                }
                var mask_ = ballot(!isFew && !isIdle);
                if (lane == 0u) { dues[warp] = mask_; }
                sync();
                goes_on_ = next != 0u && (dues[0] | dues[1] | dues[2] | dues[3] | dues[4] | dues[5] | dues[6] | dues[7]) == 0u;
                """.Replace("INu", $"{InLaunch}u").Replace("FEWul", $"{FewRows}ul") : "goes_on_ = false;")}}
                if (launches != 0u) {
                    for (uint i = tid; i < launches; i += 256u) {
                        var record = records + {{InLaunch}}u * i;
                        var rows = near[orders[record]];
                        var isNeeded = !isIdle && rows != 0ul;
                        if (!isIdle && !isNeeded) {
                            var total = orders[record + 4u];
                            var last = orders[record + 5u];
                            if (total != 0u) { near[total] = 0ul; }
                            if (last != 0u) {
                                var to = near[last & 0x7fffffffu];
                                if (last >> 31 != 0u) { *(ulong*)to = 0ul; } else { *(uint*)to = 0u; }
                            }
                        }
                        if (i < {{MostTimed}}u && near[{{CudaState.Timed}}u] != 0ul) { *(times + i - {{MostTimed}}ul) = ((ulong)orders[record + 1u] << 32) | (isNeeded ? min(rows, 0xfffffffful - 1024ul) + 1024ul : 0ul); }
                        {{(leavesOut ? """
                        if (goes_on_) { isNeeded = false; }
                        if (orders[record + 2u] != none) { switch_node(nodes + 3ul * orders[record + 2u], isNeeded, rows, orders[record + 3u]); }
                        """ : "")}}
                    }
                    sync();
                }
                if (tid == 0u) { *(times - {{Followed}}ul) = min(launches, {{MostTimed}}u); }
                {{(leavesOut ? "if (tid == 255u && next != 0u) { switch_node(nodes + 3ul * orders[ending + 3u], !goes_on_, 1ul, 1u); }" : "")}}

                // Others may read these as soon as this kernel has ended.
                for (uint i = tid; i < written; i += 256u) { state[orders[NUMBERS + i]] = near[{{Fixed}}u + i]; }
                {{(leavesOut ? """
                if (goes_on_) {
                    sync();
                    if (many_few != 0u && !isIdle) {
                        var list_ = ending - many_few;
                        for (uint i = tid; i < many_few; i += 256u) { few[i] = state[orders[list_ + i]]; }
                        sync();
                        for (uint i = 0u; i < launches; i++) {
                            var record = records + INu * i;
                            var rows = (uint)near[orders[record]];
                            if (rows != 0u) { carry_out_few(orders[record + 6u], orders[record + 7u], orders[record + 8u], rows); }
                        }
                        for (uint i = tid; i < orders[ending]; i += 256u) { state[orders[list_ + i]] = few[i]; }
                        sync();
                    }

                    // The next script is as far away as this one says.
                    script_ = script_ + next;
                    sync();
                    words_ = script_[0];
                    numbers = script_[1];
                    written = script_[2];
                    groups = script_[3];
                    launches = script_[4];
                    for (uint i = tid; i < words_; i += 256u) { orders[i] = script_[i]; }
                    sync();
                    for (uint i = tid; i < numbers; i += 256u) { near[FIXu + i] = state[orders[NUMBERS + i]]; }
                    sync();
                }
                """.Replace("INu", $"{InLaunch}u").Replace("FIXu", $"{Fixed}u") : "")}}
            }

            if (tid >= {{256 - MostTimed}}u && near[9] != 0ul && near[{{CudaState.Timed}}u] != 0ul) {
                if (timed == 0ul) { if (timing == 0u) { times[near[10]] = times[near[10]] + now - near[9]; } }
                else if ((uint)what != 0u) { atomicAdd(&times[what >> 32], (ulong)((double)(now - near[9]) * ((double)(what & 0xfffffffful) / (double)timed))); }
            }
            if (tid == {{256 - MostTimed}}u) {
                state[9] = now;
                state[10] = rule;
                if (near[9] == 0ul) { state[15] = now; }
            }
            if (tid < 8u || tid == 11u || tid == 14u) { state[tid] = near[tid]; }
            {{(isNear ? """
            if (hasPlaces) {
                for (uint i = tid; i < (uint)near[5]; i += 256u) {
                    list[3u * i] = place_slot(i);
                    list[3u * i + 1u] = place_start(i);
                    list[3u * i + 2u] = place_size(i);
                }
            }
            """ : "")}}
        }
        """;

    /// <summary>The functions that leave kernels out, and those that carry out commands with few rows.</summary>
    static string CarryingOut() => $$"""
        // Has a kernel launched or not, with as many blocks as its rows need. Changing that takes time, so somewhat too many blocks are left as they are.
        void switch_node(ulong* node, bool isNeeded, ulong rows, uint each_) {
            var has = (uint)node[2];
            var isOn = has >> 31 == 0u;
            has = has & 0x7fffffffu;
            if (isNeeded) {
                var wanted = (uint)min((rows + each_ - 1ul) / each_, node[1]);
                if (has < wanted || has / 4u > wanted) {
                    set_blocks(node[0], wanted);
                    has = wanted;
                    node[2] = has;
                }
            }
            if (isNeeded != isOn) {
                set_enabled(node[0], isNeeded);
                node[2] = isNeeded ? has : has | 0x80000000u;
            }
        }

        // The numbers that a command works with, and what the state has where they say.
        own uint few_place;
        own uint few_many;
        uint few_arg(uint number) { return orders[few_place + number]; }
        uint few_of(uint number) { return orders[few_place + few_many + number]; }
        ulong few_at(uint number) { return few[few_of(number)]; }
        uint* few_words(uint number) { return (uint*)few_at(number); }
        ulong* few_wides(uint number) { return (ulong*)few_at(number); }
        byte* few_bytes(uint number) { return (byte*)few_at(number); }
        {{string.Concat(Few.Select(InFew))}}
        void carry_out_few(uint command, uint place, uint many, uint rows) {
            few_place = place;
            few_many = many;
            {{Chosen(0, Few.Length)}}
        }
        """;

    /// <summary>Calls the command with a number, which it finds by halves.</summary>
    static string Chosen(int first, int end)
    {
        if (end - first == 1) return $"all_{first}(rows);\n";
        var middle = (first + end) / 2;
        return $"if (command < {middle}u) {{ {Chosen(first, middle)} }} else {{ {Chosen(middle, end)} }}\n";
    }

    /// <summary>
    /// What a command's kernel does with its rows, as a function for one block in which each thread has one row at most. Its own functions get a number, so that those of all commands
    /// can be together.
    /// </summary>
    static string InFew(string kernel, int number)
    {
        var isEach = kernel.EndsWith(CudaLibrary.EachRow, StringComparison.Ordinal);
        var text = isEach ? CudaLibrary.EachTime(kernel[..^CudaLibrary.EachRow.Length]) : kernel[..kernel.IndexOf("kernel(256)", StringComparison.Ordinal)];
        var names = Regex.Matches(text, @"^(?:const )?(?:void|bool|uint|ulong|int) (\w+)(?=\(| = )", RegexOptions.Multiline).Select(m => m.Groups[1].Value).Distinct().ToList();
        if (!isEach && !names.Contains("value_of")) throw new NotSupportedException("A command that is not made of what each row does cannot be carried out by a preparation.");
        foreach (var name in names)
            text = Regex.Replace(text, $@"\b{name}\b", $"{name}_{number}");
        text = Regex.Replace(text.Replace("state[arg(", "few[few_of("), @"\b(arg|at|words|wides|bytes)\(", "few_$1(");
        return text + (isEach
            ? $"void all_{number}(uint rows) {{ if (tid < rows) {{ each_{number}(tid); }} sync(); }}\n"
            : $$"""
                void all_{{number}}(uint rows) {
                    uint value = 0u;
                    if (tid < rows) { value = value_of_{{number}}(tid); }
                    var sum = warp_sum(value);
                    var place = sum - value + warps_before(shuffle(sum, 31u));
                    sync();
                    if (tid < rows) { store_row_{{number}}(tid, place, value); }
                    if (tid == 0u) { finish_all_{{number}}(rows, (ulong)warp_sums[8]); }
                    sync();
                }

                """);
    }

    static readonly string Near = Preparing(true, false), Far = Preparing(false, false), NearLeaving = Preparing(true, true), FarLeaving = Preparing(false, true);

    /// <summary>The kernel for a program in which so many columns can have a place at a time.</summary>
    public static string For(int places, bool leavesOut) => places <= MostPlaces ? leavesOut ? NearLeaving : Near : leavesOut ? FarLeaving : Far;

    /// <summary>The kernels that a driver can run.</summary>
    public static IReadOnlyList<string> All(bool leavesOut) => leavesOut ? [NearLeaving, FarLeaving] : [Near, Far];
}
