namespace Canopy.Compiler.Rules;

/// <summary>The frames of the CPU's kernels, in C#. <see cref="FrameReader"/> says what places in them mean.</summary>
static class CpuFrames
{
    /// <summary>The kernels that there are frames for.</summary>
    public static readonly IReadOnlyList<Role> Kernels = [Role.Apply, Role.Parts, Role.Push, Role.Stream, Role.Along, Role.Climb, Role.Ascend, Role.Rise, Role.Function, Role.Ending];

    public static string Of(Role kernel) => kernel switch
    {
        Role.Apply => Apply,
        Role.Parts => Parts,
        Role.Push => Push,
        Role.Stream => Stream,
        Role.Along => Along,
        Role.Climb => Climb,
        Role.Ascend => Ascend,
        Role.Rise => Rise,
        Role.Function => Function,
        _ => Ending,
    };

    /// <summary>What tells apart what several divisions have.</summary>
    const string Ending = "\0";

    // The class of the solution uses those of the other form that are the same.
    const string Kernel = """
        internal static void K§number§(global::Canopy.Cpu.CpuColumns c, int from, int to, global::Canopy.Cpu.CpuRows o)
        {
                unchecked
                {
                    §names§

        """;

    const string End = """

                }
        }

        """;

    /// <summary>Does something for each row, for several at once if all that it does has a form for that.</summary>
    const string Apply = Kernel + """
                    §if prepares§
                    §before body§
                    §end§
                    var i = from;
                    §for vectors§
                    for (; i <= to - global::System.Numerics.Vector<int>.Count; i += global::System.Numerics.Vector<int>.Count)
                    {
                        §lines§
                    }

                    §end§
                    §if asks§
                    while (i < to)
                    {
                        var block = i;
                        var stop = global::System.Math.Min(block + 64, to);
                        §for ahead§
                        if (c.IsFar(§starts§.Numbers, §members§))
                        {
                            for (i = block; i < stop; i++)
                            {
                                §lines§
                            }
                        }

                        §end§
                        for (i = block; i < stop; i++)
                        {
                            §lines body§
                            §if stops§
                            Next:;
                            §end§
                        }
                    }
                    §else§
                    for (; i < to; i++)
                    {
                        §lines body§
                        §if stops§
                        Next:;
                        §end§
                    }
                    §end§
                    §if prepares§
                    §after body§
                    §end§
        """ + End;

    /// <summary>
    /// Goes over the rows of several tables, one after another. It counts for each those that its body finds something true of, or marks what
    /// is so before anything spreads.
    /// </summary>
    const string Parts = Kernel + """
                    §for fact§
                    var n§#known§ = §rows§;
                    §end§
                    var before = 0;
                    int end;
                    §if counts§
                    var number = 0;
                    §end§
                    §for part§
                    end = global::System.Math.Min(to - before, §rows§);
                    for (var i = global::System.Math.Max(from - before, 0); i < end; i++)
                    {
                        §lines§
                    }

                    §if counts§
                    if (number != 0) global::System.Threading.Interlocked.Add(ref §numbers§[§part§], number);
                    number = 0;
                    §end§
                    before += §rows§;
                    §end§
        """ + End;

    /// <summary>Goes on with one fact after another until none is left, or until it has looked at enough rows.</summary>
    const string Push = Kernel + """
                    §for fact§
                    var n§#known§ = §rows§;
                    §end§
                    §for listed§
                    o.Spread.GoesAlong(§given§, §start§, §column§);
                    §end§
                    while (o.Spread.Left > 0 && o.Spread.Take(out var fact, out var next))
                    {
                        // One of its own, whose address nobody has, can stay in a register.
                        var row = next;
                        switch (fact)
                        {
                            §for fact§
                            §if awaited§
                            case §fact§:
                            {
                            §if valued§
                            // If it gets a better one meanwhile, it waits again with that.
                            var held = §words§[row];
                            §end§
                            §end§
                            §for use§
                            §if own§
                            {
                                var at = row;
                                o.Spread.Left--;
                            §else§
                            o.Spread.Left -= §start§[row + 1] - §start§[row];
                            for (int at = §start§[row], end = §start§[row + 1]; at < end; at++)
                            {
                            §end§
                                §if marks§
                                o.Spread.Reach(c§#target§, n§#target§, §to§, §if itself§row§else§§members§[at]§end§);
                                §else§
                                §if numbered§
                                var i = §if itself§row§else§§members§[at]§end§;
                                §end§
                                §lines§
                                §end§
                            }

                            §end§
                            §if awaited§
                            break;
                            }
                            §end§
                            §end§
                        }
                    }
        """ + End;

    /// <summary>
    /// Makes any number of rows from each, one after another. Where the first lookup has keys of one word, a method of its own goes over the rows, which the runtime compiles for each way
    /// in which such keys are found. So nothing asks for each row which way it is, and what finds the rows is in registers, and so is what is added up: the more loops there are in one
    /// method, the more of that .NET moves to memory and back for each row. So asking ahead is in no method that looks. Where few of some rows find a key, a filter says first which keys are not there. What a call prepares costs more than 64 rows are worth.
    /// </summary>
    const string Stream = Kernel + """
                    §if finds§
                    §for direct§
                    var isFar = c.IsFar(§starts§.Numbers, §members§);
                    §if once§
                    var isOften = !x§#starts§.HasValues;
                    §end§
                    §end§
                    var isSeldom = false;
                    §for sample§
                    if (x§#starts§.IsHashed && c.MayFilter(§#starts§, to - from))
                    {
                        var found = 0;
                        var step = global::System.Math.Max((to - from) / 256, 1);
                        var last = from + 256L * step < to ? from + 256 * step : to;
                        for (var i = from; i < last; i += step)
                        {
                            §lines§
                        }

                        isSeldom = c.IsSeldom(§#starts§, found);
                    }

                    §end§
                    §if once§
                    global::System.Span<int> places = stackalloc int[global::Canopy.Cpu.KeysFound.Most];
                    §end§
                    for (int block = from, stop; block < to; block = stop)
                    {
                        stop = isFar ? global::System.Math.Min(block + §if prepares§1024§else§64§end§, to) : to;
                        §for ahead§
                        for (var i = block; isFar && i < stop; i++)
                        {
                            §lines§
                        }

                        §end§
                        §for direct§
                        if (x§#starts§.IsTable)
                        {
                            var table = x§#starts§.AsTable<global::Canopy.Cpu.§if pairs§TwoWords§else§OneWord§end§>();
                            §if once§
                            for (int at = block, end; at < stop; at = end)
                            {
                                end = global::System.Math.Min(at + global::Canopy.Cpu.KeysFound.Most, stop);
                                if (isOften)
                                {
                                    isOften = Look(table, c, at, end, places);
                                    Each(new global::Canopy.Cpu.KeysFound<global::Canopy.Cpu.§if pairs§TwoWords§else§OneWord§end§>(places, table), c, at, end, o);
                                }
                                else Each(table, c, at, end, o);
                            }
                            §else§
                            Each(table, c, block, stop, o);
                            §end§
                        }
                        else if (isSeldom) Each(x§#starts§.AsFiltered<global::Canopy.Cpu.§if pairs§TwoWords§else§OneWord§end§>(§starts§.Numbers, §members§), c, block, stop, o);
                        else if (x§#starts§.IsHashed) Each(x§#starts§.AsLists<global::Canopy.Cpu.§if pairs§TwoWords§else§OneWord§end§>(§starts§.Numbers, §members§), c, block, stop, o);
                        else Each(x§#starts§.AsNumbers<global::Canopy.Cpu.§if pairs§TwoWords§else§OneWord§end§>(§starts§.Numbers, §members§), c, block, stop, o);
                        §end§
                    }

                    §if once§
                    static bool Look(global::Canopy.Cpu.KeyTable<global::Canopy.Cpu.§if pairs§TwoWords§else§OneWord§end§> keys, global::Canopy.Cpu.CpuColumns c, int from, int to, global::System.Span<int> places)
                    {
                        §names§
                        §for look§
                        for (var i = from; i < to; i++)
                        {
                            §lines§
                        }

                        §end§
                        return global::Canopy.Cpu.KeysFound.IsOften(places[..(to - from)]);
                    }

                    §end§
                    static void Each<TKeys>(TKeys keys, global::Canopy.Cpu.CpuColumns c, int from, int to, global::Canopy.Cpu.CpuRows o) where TKeys : struct, global::Canopy.Cpu.IKeys, allows ref struct
                    {
                        §names§
                        §if prepares§
                        §before body§
                        §end§
                        §for write§
                        var o§write§ = o.§stored column§(§write§);
                        §end§
                        var made = o.Count;
                        §if once§
                        if (TKeys.IsOne && o.Size - made < to - from)
                        {
                            o.Grow(made, to - from);
                            made = o.Count;
                            §for write§
                            o§write§ = o.§stored column§(§write§);
                            §end§
                        }

                        §end§
                        §if totals§
                        var (matches, more) = (0L, 0L);
                        §for write§
                        var k§write§ = 0L;
                        §end§
                        §end§
                        §for direct§
                        for (var i = from; i < to; i++)
                        {
                            §lines§
                            §if totals§
                            if (matches != 0)
                            {
                                if (§if once§!TKeys.IsOne && §end§made == o.Size)
                                {
                                    o.Grow();
                                    made = o.Count;
                                    §for write§
                                    o§write§ = o.§stored column§(§write§);
                                    §end§
                                }

                                §for write§
                                global::Canopy.Cpu.CpuRows.Put(o§write§, made, k§write§);
                                k§write§ = 0L;
                                §end§
                                made++;
                                more += matches - 1;
                                matches = 0L;
                            }
                            §end§
                        }

                        §end§
                        o.Count = made;
                        §if totals§
                        o.AddMore(more);
                        §end§
                        §if prepares§
                        §after body§
                        §end§
                    }
                    §else§
                    §if keeps§
                    if (c.Grouping is { } groups)
                    {
                        if (groups.Places is { } known) Find(c, from, to, known);
                        groups.IsAsked = true;
                        return;
                    }

                    var order = c.Order;
                    §end§
                    §if prepares§
                    §before body§
                    §end§
                    §for write§
                    var o§write§ = o.§stored column§(§write§);
                    §end§
                    var made = o.Count;
                    §if totals§
                    var (matches, more) = (0L, 0L);
                    §for write§
                    var k§write§ = 0L;
                    §end§
                    §end§
                    var i = from;
                    §for vectors§
                    for (; i <= to - global::System.Numerics.Vector<int>.Count; i += global::System.Numerics.Vector<int>.Count)
                    {
                        var kept = global::System.Numerics.Vector<int>.AllBitsSet;
                        §lines§
                    }

                    §end§
                    §if asks§
                    while (i < to)
                    {
                        var block = i;
                        var stop = global::System.Math.Min(block + 64, to);
                        §for ahead§
                        if (c.IsFar(§starts§.Numbers, §members§))
                        {
                            for (i = block; i < stop; i++)
                            {
                                §lines§
                            }
                        }

                        §end§
                        for (i = block; i < stop; i++)
                        {
                            §lines body§
                            §if totals§
                            if (matches != 0)
                            {
                                if (made == o.Size)
                                {
                                    o.Grow();
                                    made = o.Count;
                                    §for write§
                                    o§write§ = o.§stored column§(§write§);
                                    §end§
                                }

                                §for write§
                                global::Canopy.Cpu.CpuRows.Put(o§write§, made, k§write§);
                                k§write§ = 0L;
                                §end§
                                made++;
                                more += matches - 1;
                                matches = 0L;
                            }
                            §end§
                        }
                    }
                    §else§
                    §if keeps§
                    for (var at = from; at < to; at++)
                    {
                        i = order is null ? at : order[at];
                        §lines body§
                        §if totals§
                        if (matches != 0)
                        {
                            if (made == o.Size)
                            {
                                o.Grow();
                                made = o.Count;
                                §for write§
                                o§write§ = o.§stored column§(§write§);
                                §end§
                            }

                            §for write§
                            global::Canopy.Cpu.CpuRows.Put(o§write§, made, k§write§);
                            k§write§ = 0L;
                            §end§
                            made++;
                            more += matches - 1;
                            matches = 0L;
                        }
                        §end§
                    }
                    §else§
                    for (; i < to; i++)
                    {
                        §lines body§
                        §if totals§
                        if (matches != 0)
                        {
                            if (made == o.Size)
                            {
                                o.Grow();
                                made = o.Count;
                                §for write§
                                o§write§ = o.§stored column§(§write§);
                                §end§
                            }

                            §for write§
                            global::Canopy.Cpu.CpuRows.Put(o§write§, made, k§write§);
                            k§write§ = 0L;
                            §end§
                            made++;
                            more += matches - 1;
                            matches = 0L;
                        }
                        §end§
                    }
                    §end§
                    §end§

                    o.Count = made;
                    §if totals§
                    o.AddMore(more);
                    §end§
                    §if prepares§
                    §after body§
                    §end§
                    §if keeps§

                    static void Find(global::Canopy.Cpu.CpuColumns c, int from, int to, int[] places)
                    {
                        §names§
                        §for group§
                        for (var i = from; i < to; i++)
                        {
                            places[i] = 0;
                            §lines§
                        }
                        §end§
                    }
                    §end§
                    §end§
        """ + End;

    /// <summary>The general form: goes over rows with what is carried from one to the next, and makes several results.</summary>
    const string Along = Kernel + """
                    §if prepares§
                    §before body§
                    §end§
                    §for result§
                    §if writes§
                    var w§result§ = o.Written[§result§];
                    §end§
                    §if stacked§
                    var r§result§ = o.Results[§result§];
                    var made§result§ = r§result§.Count;
                    §end§
                    §for write§
                    var r§result§_§write§ = r§result§.§stored column§(§write§);
                    §end§
                    §end§
                    §for state§
                    var s§state§ = §if truth§o.Carried[§state§] != 0§else§(§kind§)o.Carried[§state§]§end§;
                    §end§
                    §for start§
                    if (from == 0)
                    {
                        §lines§
                        §for given§
                        s§given§ = §text§;
                        §end§
                    }

                    §end§
                    var i = from;
                    §for vectors§
                    for (; i <= to - global::System.Numerics.Vector<int>.Count; i += global::System.Numerics.Vector<int>.Count)
                    {
                        §lines§
                    }

                    §end§
                    for (; i < to; i++)
                    {
                        §lines body§
                    }

                    §for state§
                    o.Carried[§state§] = §if truth§s§state§ ? 1L : 0L§else§(long)s§state§§end§;
                    §end§
                    §for result§
                    §if stacked§
                    r§result§.Count = made§result§;
                    §end§
                    §end§
                    §if prepares§
                    §after body§
                    §end§
        """ + End;

    /// <summary>
    /// Solves rows from their parents'. Where parents come before all their children, or after them, one core goes over the rows once.
    /// Otherwise it finds the way from a row to the first above it that is done, and comes back along it. Rows are then met in any order, so a small state
    /// is only in the mark of its row, which is near, and goes to its column once all rows are done, in their order.
    /// </summary>
    const string Climb = Kernel + """
                    if (o.IsLast)
                    {
                        for (var i = from; i < to; i++)
                        {
                            §for state§
                            §if first§
                            if (§done§[i] > 1) global::Canopy.Cpu.CpuColumns.Keep(ref §known§[i], §unless truth§(§kind§)§end§(§done§[i] - 2)§if truth§ != 0§end§);
                            §end§
                            §end§
                        }

                        return;
                    }

                    §lines start§
                    if (o.Direction != 0)
                    {
                        for (var (i, last) = o.Direction > 0 ? (from, to) : (to - 1, from - 1); i != last; i += o.Direction)
                        {
                            var up = §link§[i];
                            §for state§
                            var s§state§ = up < 0 ? §first§ : §unless truth§(§kind§)§end§§known§[up]§if truth§ != 0§end§;
                            §end§
                            §lines body§
                            §for state§
                            §if first§
                            global::Canopy.Cpu.CpuColumns.Keep(ref §known§[i], §next§);
                            §end§
                            §end§
                        }

                        return;
                    }

                    var path = new int[global::System.Math.Min(64, o.Remembered)];
                    global::System.Collections.Generic.Stack<int> parts = new();
                    for (var start = from; start < to; start++)
                    {
                        var above = start;
                    climb:
                        var length = 0;
                        byte mark = 0;
                        while (above >= 0 && (mark = global::System.Threading.Volatile.Read(ref §done§[above])) == 0)
                        {
                            if (length == path.Length)
                            {
                                if (length < o.Remembered) global::System.Array.Resize(ref path, (int)global::System.Math.Min(2L * length, o.Remembered));
                                else
                                {
                                    // Of a longer way only where each part begins is remembered. The rows of a part are met again once those above it are done.
                                    if ((long)parts.Count * length > §done§.Length) { o.Count = 1; return; }
                                    parts.Push(path[0]);
                                    length = 0;
                                }
                            }

                            path[length++] = above;
                            above = §link§[above];
                        }

                        if (length == 0)
                        {
                            if (!parts.TryPop(out above)) continue;
                            goto climb;
                        }

                        // A small state is in the mark, so that the row above is not looked up in another column as well.
                        §for state§
                        var s§state§ = above < 0 ? §first§ : §if first§mark > 1 ? §unless truth§(§kind§)§end§(mark - 2)§if truth§ != 0§end§ : §end§§unless truth§(§kind§)§end§§known§[above]§if truth§ != 0§end§;
                        §end§
                        while (length > 0)
                        {
                            var i = path[--length];
                            §lines body§
                            §for state§
                            s§state§ = §next§;
                            §end§
                            §for state§
                            §if first§
                            mark = global::Canopy.Cpu.CpuColumns.MarkOf(s§state§);
                            if (mark == 1) global::Canopy.Cpu.CpuColumns.Keep(ref §known§[i], s§state§);
                            §end§
                            §end§
                            global::System.Threading.Volatile.Write(ref §done§[i], mark);
                        }

                        if (parts.TryPop(out above)) goto climb;
                    }
        """ + End;

    /// <summary>
    /// Solves rows from their children. It begins at rows without any and climbs, and whoever solves the last child of a row goes on with
    /// that row.
    /// </summary>
    const string Ascend = Kernel + """
                    §lines start§
                    var solved = 0;
                    for (var first = from; first < to; first++)
                    {
                        if (§start§[first] != §start§[first + 1]) continue;
                        for (var i = first; i >= 0;)
                        {
                            §for state§
                            var s§state§ = §first§;
                            §end§
                            for (var j = §start§[i]; j < §start§[i + 1]; j++)
                            {
                                var child = §members§[j];
                                §for state§
                                var a§state§ = §unless truth§(§kind§)§end§§known§[child]§if truth§ != 0§end§;
                                §end§
                                §lines fold§
                                §for state§
                                s§state§ = §next§;
                                §end§
                            }

                            {
                                §lines body§
                            }

                            solved++;
                            i = §link§[i];
                            if (i >= 0 && (o.IsShared ? global::System.Threading.Interlocked.Decrement(ref §waits§[i]) : --§waits§[i]) != 0) break;
                        }
                    }

                    o.Count = solved;
        """ + End;

    /// <summary>
    /// Solves rows from their children, whose states may be combined in any order. If parents come before or after all their children, one
    /// core goes over the rows once. Otherwise it climbs from those without children. Rows are then met in any order, so a climb only finds the state of
    /// the children of each, and what the row has by it is stored once all rows are done, in their order. Where a row only adds something of its own to that
    /// state, it begins with it, and the climb does not look at the row again.
    /// </summary>
    const string Rise = Kernel + """
                    if (o.IsFirst)
                    {
                        for (var i = from; i < to; i++)
                        {
                            var state = §begin§;
                            if (§own§)
                            {
                                §lines start§
                                state = §going§;
                            }

                            §words§[i] = state;
                        }

                        return;
                    }

                    if (o.IsLast)
                    {
                        for (var i = from; i < to; i++)
                        {
                            var state = §words§[i] & 7;
                            §lines body§
                        }

                        return;
                    }

                    global::System.ReadOnlySpan<byte> combined = [§combined§];
                    if (o.Direction != 0)
                    {
                        for (var (i, last) = o.Direction > 0 ? (from, to) : (to - 1, from - 1); i != last; i += o.Direction)
                        {
                            var state = §words§[i];
                            §lines body§
                            var up = §link§[i];
                            if (up >= 0) §words§[up] = combined[§words§[up] << 3 | §next§];
                        }

                        return;
                    }

                    var rising = new global::Canopy.Cpu.Rising(§words§, combined, o.IsShared);
                    var (first, solved) = (from, 0);
                    while (true)
                    {
                        var i = rising.Take();
                        if (i < 0)
                        {
                            while (first < to && (uint)§words§[first] > 7) first++;
                            if (first < to) i = first++;
                            else if (rising.Drain()) continue;
                            else break;
                        }

                        var state = §words§[i] & 7;
                        if (!§own§)
                        {
                            §lines start§
                            state = §going§;
                        }

                        solved++;
                        if (§link§[i] >= 0) rising.Give(§link§[i], state);
                    }

                    o.Count = solved;
        """ + End;

    /// <summary>A row function. One without results writes the bytes that it describes.</summary>
    const string Function = """
        static §if writes§void§end§§if several§(§end§§for result§§unless first§, §end§§kind§§end§§if several§)§end§ F§number§(global::Canopy.Cpu.CpuColumns c§if writes§, global::Canopy.Cpu.CpuBytes w0§end§§for parameter§, §kind§ §text§§end§)
        {
                unchecked
                {
                    §names§
                    §lines body§
        """ + End;
}
