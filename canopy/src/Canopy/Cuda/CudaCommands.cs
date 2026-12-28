namespace Canopy.Cuda;

/// <summary>
/// The commands of the CUDA back end. Each kernel finds the numbers it works with in its part of the script: most are places
/// in the state, which hold a row count or a column's address.
/// </summary>
/// <remarks>
/// Whatever needs a running total is one pass over the rows. That relies on what only this device promises: a block that has
/// begun goes on whatever others do, so a tile may wait for the sum of the tiles before it (Merrill and Garland, "Single-pass
/// Parallel Prefix Scan with Decoupled Look-back", 2016).
/// </remarks>
static class CudaCommands
{
   /// <summary>Its part of an epoch, rows, input, order or 0, result, where the total goes or 0, whether it goes after the last row too.</summary>
    public static readonly string Total = CudaLibrary.Chain(
        "at(1u)",
        "return arg(3u) == 0u ? words(2u)[row] : words(2u)[words(3u)[row]];",
        "words(4u)[row] = place;",
        "if (arg(6u) != 0u) { words(4u)[rows] = (uint)min(total, 0xfffffffful); } if (arg(5u) != 0u) { state[arg(5u)] = total; }", isMany: true);

    /// <summary>
    /// Its part of an epoch, rows, input, result, sums. The same with 64 bits, which the status has no room for: tiles' own sums, then sums
    /// so far, are in a column of their own.
    /// </summary>
    public static readonly string TotalWide = $$"""
        shared ulong sums[8];
        kernel(256) {
            if (is_idle()) { return; }
            var rows = (uint)at(1u);
            var epoch = epoch_of(arg(0u));
            var before_ = wides(4u);
            while (true) {
                var tile = next_tile(rows, 2048u);
                if (tile == none) { break; }
                var first = tile * 2048u;
                var row = first + warp * 256u + lane;
                ulong total = 0ul;
                {{CudaLibrary.Each(8, j => $"ulong v{j} = 0ul; if (row + {32 * j}u < rows) {{ v{j} = wides(2u)[row + {32 * j}u]; }} var s{j} = total + warp_sum_wide(v{j}); total = shuffle(s{j}, 31u); s{j} -= v{j};\n")}}
                if (lane == 0u) { sums[warp] = total; }
                sync();
                ulong all = 0ul;
                ulong start = 0ul;
                for (uint i = 0u; i < 8u; i++) {
                    if (i == warp) { start = all; }
                    all += sums[i];
                }
                sync();
                if (tid == 0u) {
                    ulong before = 0ul;
                    if (tile != 0u) {
                        before_[2u * tile] = all;
                        release(&status[tile], 0x4000000000000000ul | epoch);
                        var other = tile - 1u;
                        while (true) {
                            var status_ = acquire(&status[other]);
                            if ((status_ & EPOCH) != epoch || (status_ >> 62) == 0ul) { continue; }
                            if ((status_ >> 62) == 2ul) {
                                before += before_[2u * other + 1u];
                                break;
                            }
                            before += before_[2u * other];
                            other -= 1u;
                        }
                    }
                    before_[2u * tile + 1u] = before + all;
                    release(&status[tile], 0x8000000000000000ul | epoch);
                    tile_start = before;
                }
                sync();
                start += tile_start;
                {{CudaLibrary.Each(8, j => $"if (row + {32 * j}u < rows) {{ wides(3u)[row + {32 * j}u] = start + s{j}; }}\n")}}
            }
        }
        """;

    /// <summary>Its part of an epoch, rows, flags, result, how many. Finds the rows with a flag.</summary>
    public static readonly string Keep = CudaLibrary.Chain("at(1u)", "return words(2u)[row];", "if (value != 0u) { words(3u)[place] = row; }", "state[arg(4u)] = total;", isFlag: true, each: 0);

    /// <summary>Its part of an epoch, rows, order or 0, starts, how many, words. Finds where groups of equal rows begin.</summary>
    public static readonly string Groups = CudaLibrary.Chain(
        "at(1u)",
        """
        // Nobody asks the lane before for its key: behind the last row lanes are left out, and whoever asks waits for all of them.
        if (alone != (uint*)0ul) { return row == 0u || alone[row - 1u] != alone[row] ? 1u : 0u; }
        if (row == 0u) { return 1u; }
        var a = row - 1u;
        var b = row;
        if (sorted != (uint*)0ul) {
            a = sorted[a];
            b = sorted[b];
        }
        // Keys that the sort has left in order are read one after another, and most groups differ in them.
        if (keys_ != (uint*)0ul && keys_[row - 1u] != keys_[row]) { return 1u; }
        for (uint i = 0u; i < count_; i++) { if (words(6u + i)[a] != words(6u + i)[b]) { return 1u; } }
        return 0u;
        """,
        "if (value != 0u) { starts_[place] = row; }",
        "words(3u)[total] = rows; state[arg(4u)] = total;", isFlag: true, each: 0,
        helpers: """
        own uint count_;
        own uint* sorted;
        own uint* keys_;
        own uint* alone;
        own uint* starts_;

        """,
        before: """
        // Where everything is, is read once. If keys are one word and in order, equal keys are equal rows.
        count_ = arg(5u);
        sorted = arg(2u) != 0u ? words(2u) : (uint*)0ul;
        keys_ = (uint)at(7u + count_) != 0u ? words(6u + count_) : (uint*)0ul;
        alone = count_ != 1u ? (uint*)0ul : sorted == (uint*)0ul ? words(6u) : keys_;
        starts_ = words(3u);
        """);

    /// <summary>Its part of an epoch, words, bits, result, how many. Finds the bits that are set.</summary>
    public static readonly string Unpack = CudaLibrary.Chain(
        "at(1u)", "return popc(words(2u)[row]);",
        """
        var bits = words(2u)[row];
        var out_ = words(3u);
        var start = 0u;
        var end = 0u;
        if (row - lane + 32u <= (uint)at(1u)) {
            start = shuffle(place, 0u);
            end = shuffle(place + value, 31u);
        }
        if (end - start < 128u) {
            while (bits != 0u) {
                out_[place] = row * 32u + ctz(bits);
                place += 1u;
                bits = bits & (bits - 1u);
            }
        } else {
            // Where many bits are set, a warp stores 32 numbers next to each other at a time, whichever of its words they are from.
            for (uint first = start; first < end; first += 32u) {
                var target = first + lane;
                uint from = 0u;
                for (uint far = 16u; far != 0u; far >>= 1u) {
                    if (shuffle(place, from + far) <= target) { from += far; }
                }
                var word = shuffle(bits, from);
                var rank = target - shuffle(place, from);
                var source = shuffle(row, from);
                uint bit = 0u;
                for (uint wide = 16u; wide != 0u; wide >>= 1u) {
                    var below = popc((word >> bit) & ((1u << wide) - 1u));
                    if (rank >= below) { rank -= below; bit += wide; }
                }
                if (target < end) { out_[target] = source * 32u + bit; }
            }
        }
        """,
        "state[arg(4u)] = total;", each: 4);

    /// <summary>How many steps one thread takes along the merged rows. More than any logarithm of a row count, so that finding where to begin costs less than going on.</summary>
    public const int StepsInShare = 32;

    /// <summary>
    /// Shares, old rows, places, starts, owner, row, total. Each step gives the current row one more of its own, or goes on to
    /// the next row (Green, McColl and Bader, "GPU Merge Path", 2012).
    /// </summary>
    public static readonly string Expand = CudaLibrary.ForEach("""
        var places = words(2u);
        var rows = (uint)at(1u);
        var first = row * 32u;
        uint low = 0u;
        var high = min(rows, first);
        while (low < high) {
            var middle = (low + high) / 2u;
            if (places[middle + 1u] + middle < first) { low = middle + 1u; } else { high = middle; }
        }
        var owner = low;
        var next = first - low;
        var end = min(first + 32u, (uint)at(6u));
        var owners = words(4u);
        var members = words(5u);
        var starts = words(3u);
        for (uint step = first; step < end; step++) {
            if (owner < rows && next < places[owner + 1u]) {
                owners[next] = owner;
                members[next] = starts[owner] + next - places[owner];
                next += 1u;
            } else {
                owner += 1u;
            }
        }
        """);

    /// <summary>Groups, order or 0, starts, whether to take the last, result.</summary>
    public static readonly string Pick = CudaLibrary.ForEach("""
        var place = arg(3u) != 0u ? words(2u)[row + 1u] - 1u : words(2u)[row];
        if (arg(1u) != 0u) { place = words(1u)[place]; }
        words(4u)[row] = place;
        """);

    /// <summary>
    /// A kernel that combines what the rows of each group have, in one pass. A warp goes over a share of the sorted rows, 32 at a
    /// time, and each lane looks at one of the groups that these are of. Nobody else has to do with a group that begins and ends in
    /// a share. Only at the ends of shares several warps give something to the same one. The first numbers of its script are rows,
    /// starts, groups, order or 0, and the result.
    /// </summary>
    /// <param name="helpers">
    /// The type <c>T</c>, <c>nothing()</c>, <c>load(row)</c>, <c>plus(a, b)</c>, and <c>give(group, value, isWhole)</c>, which is
    /// told whether that is all there is.
    /// </param>
    static string OverGroups(string helpers) => helpers + """
        kernel(256) {
            var rows = (uint)at(0u);
            if (is_idle()) { rows = 0u; }
            var size = share_size(rows, 4u);
            var starts = words(1u);
            var groups = (uint)at(2u);
            while (true) {
                var first_ = next_share((ulong)rows / size + 1ul) * size;
                if (first_ >= (ulong)rows) { break; }
                var first = (uint)first_;
                var end = (uint)min(first_ + size, (ulong)rows);
                uint group = 0u;
                var above = groups;
                while (above - group > 1u) {
                    var middle = (group + above) / 2u;
                    if (starts[middle] <= first) { group = middle; } else { above = middle; }
                }
                T held = nothing();
                var goes_on_ = false;
                for (uint base = first; base < end; base += 32u) {
                    var stop = min(base + 32u, end);
                    var mine = group + lane;
                    uint from = none;
                    uint to = none;
                    if (mine < groups) {
                        from = starts[mine];
                        to = starts[mine + 1u];
                    }
                    var is_here = from < stop;

                    // In which lanes groups begin, and so how far back each lane's own goes.
                    uint begins = 0u;
                    if (is_here && from >= base) { begins = 1u << (from - base); }
                    for (uint far = 1u; far < 32u; far = far * 2u) { begins = begins | shuffle(begins, lane ^ far); }
                    var before = begins & ((2u << lane) - 1u);
                    uint head = 0u;
                    if (before != 0u) { head = 31u - clz(before); }
                    T sum = nothing();
                    if (base + lane < stop) {
                        var row = base + lane;
                        if (arg(3u) != 0u) { row = words(3u)[row]; }
                        sum = load(row);
                    }
                    if (lane == 0u) { sum = plus(held, sum); }
                    for (uint far = 1u; far < 32u; far = far * 2u) {
                        T left = shuffle(sum, lane - far);
                        if (lane >= head + far) { sum = plus(left, sum); }
                    }

                    // The last group may go on in the next rows.
                    T total = shuffle(sum, min(to, stop) - base - 1u);
                    var is_done = is_here && to <= stop;
                    if (is_done) { give(mine, total, from >= first); }
                    var done = popc(ballot(is_done));
                    goes_on_ = any(is_here && to > stop);
                    held = shuffle(total, done);
                    if (!goes_on_) { held = nothing(); }
                    group += done;
                }
                if (goes_on_ && lane == 0u) { give(group, held, false); }
            }
        }
        """;

    /// <summary>
    /// Rows, starts, groups, order or 0, result, how many words, whether to take the last, words. The first two words stay with a row,
    /// turned around if the last is wanted, and others are looked up where those are equal.
    /// </summary>
    public static readonly string PickBest = OverGroups("""
        struct T { ulong key; uint row; };
        T nothing() {
            T value;
            value.key = 0xfffffffffffffffful;
            value.row = none;
            return value;
        }
        uint turn_row() { return arg(6u) != 0u ? 0x7fffffffu : 0u; }
        T load(uint row) {
            T value;
            uint first = 0u;
            uint second = 0u;
            if (arg(5u) > 0u) { first = words(7u)[row]; }
            if (arg(5u) > 1u) { second = words(8u)[row]; }
            value.key = ((ulong)first << 32) | second;
            if (arg(6u) != 0u) { value.key = ~value.key; }
            value.row = row ^ turn_row();
            return value;
        }
        bool is_better(T a, T b) {
            if (a.key != b.key) { return a.key < b.key; }
            if (a.row != none && b.row != none) {
                for (uint i = 2u; i < arg(5u); i++) {
                    var x = words(7u + i)[a.row ^ turn_row()];
                    var y = words(7u + i)[b.row ^ turn_row()];
                    if (x != y) { return (x < y) == (arg(6u) == 0u); }
                }
            }
            return a.row < b.row;
        }
        T plus(T a, T b) { return is_better(a, b) ? a : b; }
        void give(uint group, T value, bool is_whole) {
            var place = words(4u) + group;
            var row = value.row ^ turn_row();
            if (is_whole) {
                *place = row;
                return;
            }
            var held = none;
            while (true) {
                if (held != none) { if (!is_better(value, load(held))) { return; } }
                var other = atomicCas(place, held, row);
                if (other == held) { return; }
                held = other;
            }
        }

        """);

    /// <summary>Rows, starts, groups, order or 0, result, values. Before it, all of the result is zero.</summary>
    public static readonly string GroupTotal = OverGroups("""
        struct T { ulong sum; };
        T nothing() {
            T value;
            value.sum = 0ul;
            return value;
        }
        T load(uint row) {
            T value;
            value.sum = wides(5u)[row];
            return value;
        }
        T plus(T a, T b) {
            T value;
            value.sum = a.sum + b.sum;
            return value;
        }
        void give(uint group, T value, bool is_whole) {
            if (is_whole) { wides(4u)[group] = value.sum; } else { atomicAdd(&wides(4u)[group], value.sum); }
        }

        """);

    /// <summary>How many columns one kernel copies. What it needs to know of so many comes with its launch.</summary>
    public const int ColumnsInCopy = 14;

    /// <summary>
    /// Copies rows of several columns. The numbers after the second say how many columns there are, and for each where it is, where it goes and
    /// the bytes of a row. A block finds all columns at the same time and has them near by. Registers for so many would leave room for fewer threads.
    /// </summary>
    static string Copy(string source, string target) => $$"""
        shared ulong found_columns[{{2 * ColumnsInCopy}}];
        void copy_row(ulong from, ulong to, uint size, uint source, uint target) {
            if (size == 4u) { ((uint*)to)[target] = ((uint*)from)[source]; }
            else if (size == 8u) { ((ulong*)to)[target] = ((ulong*)from)[source]; }
            else { ((byte*)to)[target] = ((byte*)from)[source]; }
        }
        void each(uint row) {
            var source = {{source}};
            var target = {{target}};
            {{CudaLibrary.Each(ColumnsInCopy, i => $"if (arg(2u) > {i}u) {{ copy_row(found_columns[{2 * i}], found_columns[{2 * i + 1}], arg({3 * i + 5}u), source, target);\n")}}{{new string('}', ColumnsInCopy)}}
        }
        {{CudaLibrary.RowsOf("at(0u)", before: "if (tid < 2u * arg(2u)) { found_columns[tid] = state[given_at(3u + tid / 2u * 3u + (tid & 1u))]; }\nsecond_ = at(1u);\nsync();")}}
        """;

    /// <summary>Rows, index, columns, then for each: from, to, bytes of a row.</summary>
    public static readonly string Take = "own ulong second_;\n" + Copy("((uint*)second_)[row]", "row");

    /// <summary>Rows, rows before, columns, then for each: from, to, bytes of a row.</summary>
    public static readonly string Append = "own ulong second_;\n" + Copy("row", "(uint)second_ + row");

    /// <summary>Rows, index or 0, rows before, columns, then for each: from, to, bytes of a row. The same as either for few rows, which a preparation copies itself.</summary>
    public static readonly string CopyFew = CudaLibrary.ForEach("""
        var source = row;
        var target = row;
        if (arg(1u) != 0u) { source = words(1u)[row]; } else { target = (uint)at(2u) + row; }
        for (uint i = 0u; i < arg(3u); i++) {
            var size = arg(6u + 3u * i);
            if (size == 4u) { words(5u + 3u * i)[target] = words(4u + 3u * i)[source]; }
            else if (size == 8u) { wides(5u + 3u * i)[target] = wides(4u + 3u * i)[source]; }
            else { bytes(5u + 3u * i)[target] = bytes(4u + 3u * i)[source]; }
        }
        """);

    /// <summary>Places, result, value, bytes of a row.</summary>
    public static readonly string Fill = CudaLibrary.ForEach("""
        if (arg(3u) == 8u) { wides(1u)[row] = (ulong)(int)arg(2u); } else { words(1u)[row] = arg(2u); }
        """);

    /// <summary>Rows, places or 0, values or 0, result, bytes of a value.</summary>
    public static readonly string Scatter = CudaLibrary.ForEach("""
        var place = arg(1u) != 0u ? words(1u)[row] : row;
        if (arg(4u) == 8u) { wides(3u)[place] = wides(2u)[row]; }
        else { words(3u)[place] = arg(2u) != 0u ? words(2u)[row] : row; }
        """);

    /// <summary>
    /// The same for rows that are together by the region of their places: what is written there, or for numbers of 64 bits which rows have it, their places above
    /// the least of them, and where the state says whether they are there and what the least is.
    /// </summary>
    public static readonly string ScatterFar = CudaLibrary.ForEach("""
        var isThere = state[arg(7u)] != 0ul;
        var place = isThere ? words(6u)[row] + (uint)state[arg(8u)] : words(1u)[row];
        if (arg(4u) == 8u) { wides(3u)[place] = wides(2u)[isThere ? words(5u)[row] : row]; }
        else { words(3u)[place] = isThere ? words(5u)[row] : arg(2u) != 0u ? words(2u)[row] : row; }
        """);

    /// <summary>
    /// A kernel that lets a warp's rows with the same key change its count together. If very many rows have one key, those would otherwise
    /// change the same number one after another. Its first numbers are rows, keys, places and counts.
    /// </summary>
    /// <param name="body">What to do in the lane that is <c>first</c> of those with its <c>key</c>, how many of them are <c>before</c> it, and which are the <c>same</c>.</param>
    static string OverKeys(string body) => $$"""
        kernel(256) {
            var rows = (uint)at(0u);
            if (is_idle()) { rows = 0u; }
            var size = share_size(rows, 4u);
            while (true) {
                var begin = next_share((ulong)rows / size + 1ul) * size;
                if (begin >= (ulong)rows) { break; }
                var end = (uint)min(begin + size, (ulong)rows);
                for (uint row = (uint)begin + lane; row - lane < end; row += 32u) {
                    var key = none;
                    if (row < end) { key = words(1u)[row]; }
                    if (key >= (uint)at(2u)) { key = none; }
                    var same = match(key);
                    var first = ctz(same);
                    var before = popc(same & ((1u << lane) - 1u));
                    {{body}}
                }
            }
        }
        """;

    /// <summary>Rows, keys, places, counts, ranks. Counts how many rows each key has, and says for each row how many of its key are before it.</summary>
    /// <remarks>Lanes of a warp with the same key add once, and share what was there before. The counts have one more entry than there are keys.</remarks>
    public static readonly string CountKeys = OverKeys("""
        uint found = 0u;
        if (key != none && lane == first) { found = atomicAdd(&words(3u)[key], popc(same)); }
        found = shuffle(found, first);
        if (key != none) { words(4u)[row] = found + before; }
        """);

    /// <summary>
    /// Rows, keys, places, ranks, starts, values or 0, members. Before it, the starts are the totals of <see cref="CountKeys"/>'s counts, so each row
    /// has a place of its own, at the start of its key and as far on as its rank, and no two change the same number.
    /// </summary>
    /// <remarks>
    /// Nothing is written outside the members. A key of <c>places</c> or more is left out here and in <see cref="CountKeys"/>. The ranks of one
    /// key's rows are all the numbers below how many rows it has.
    /// </remarks>
    public static readonly string PlaceKeys = OverKeys("""
        uint begin = 0u;
        if (key != none && lane == first) { begin = words(4u)[key]; }
        begin = shuffle(begin, first);
        if (key != none) { words(6u)[begin + words(3u)[row]] = arg(5u) != 0u ? words(5u)[row] : row; }
        """);

    /// <summary>The longest list of a key that <see cref="OrderKeys"/> puts in order.</summary>
    const int LongestOrdered = 64;

    /// <summary>
    /// Places, starts, members, where the state says that some key has more rows than this puts in order. Puts the members of each key in
    /// order, by insertion, which only looks where they are in order already.
    /// </summary>
    /// <remarks>
    /// It goes over the places of keys, or over none, and the starts are one more. It reads and writes only from <c>from</c> to before <c>to</c>:
    /// <c>j</c> stays above <c>from</c> where <c>j - 1</c> is looked at, and at most <c>i</c>.
    /// </remarks>
    public static readonly string OrderKeys = CudaLibrary.ForEach($$"""
        var starts = words(1u);
        var members = words(2u);
        var from = starts[row];
        var to = starts[row + 1u];
        if (to - from <= {{LongestOrdered}}u) {
            for (uint i = from + 1u; i < to; i++) {
                var value = members[i];
                var j = i;
                while (j > from && members[j - 1u] > value) {
                    members[j] = members[j - 1u];
                    j--;
                }
                if (j != i) { members[j] = value; }
            }
        } else {
            write(&state[arg(3u)], 1ul);
        }
        """);

    /// <summary>The most steps along pieces and bytes that a warp takes at a time, and from how many bytes on all of a warp copy a range together.</summary>
    const int StepsInWrite = 2048, LargeRange = 32;

    /// <summary>
    /// Pieces, places, first, second, third, input, output, bytes. Pieces and the bytes they write are merged like the rows of
    /// <see cref="Expand"/>, so each warp has as much to do as any other, whether pieces are empty or as long as everything together.
    /// A warp puts its bytes together near by, and then writes whole words.
    /// </summary>
    public static readonly string WriteBytes = $$"""
        shared byte gathered[{{8 * (StepsInWrite + 8)}}];

        // Eight bytes from any place on, of which some are needed. Nothing is read beyond those but the rest of their words.
        ulong wide_from(ulong from, uint size) {
            var near = (ulong*)(from & ~7ul);
            var by = 8u * ((uint)from & 7u);
            var word = near[0] >> by;
            if (by + 8u * size > 64u) { word = word | (near[1] << (64u - by)); }
            return word;
        }

        // The whole warp copies a long range.
        void copy_together(ulong from, uint to, uint size) {
            var before = (0u - to) & 7u;
            if (lane < before) { gathered[to + lane] = ((byte*)from)[lane]; }
            var wide = (size - before) / 8u;
            var target = (shared ulong*)&gathered[to + before];
            for (uint i = lane; i < wide; i += 32u) { target[i] = wide_from(from + before + 8u * i, 8u); }
            var rest = before + 8u * wide + lane;
            if (rest < size) { gathered[to + rest] = ((byte*)from)[rest]; }
        }

        kernel(256) {
            if (is_idle()) { return; }
            var pieces = (uint)at(0u);
            var places = words(1u);
            var firsts = words(2u);
            var seconds = words(3u);
            var thirds = words(4u);
            var input = at(5u);
            var output = at(6u);
            var steps = at(7u) + pieces;
            var each_ = min(max(steps / (blocks * 4u), 128ul), {{StepsInWrite}}ul);
            var shares_ = (steps + each_ - 1ul) / each_;
            var own_ = warp * {{StepsInWrite + 8}}u;
            while (true) {
                var share = next_share(shares_);
                if (share >= shares_) { break; }
                var first = share * each_;
                var end = min(first + each_, steps);

                // The first piece that does not end before the share. The lanes of a warp look at 32 of them at a time.
                uint low = 0u;
                var high = (uint)min((ulong)pieces, first);
                while (low < high) {
                    var apart = (high - low + 31u) / 32u;
                    var middle = (ulong)low + lane * apart;
                    var isBefore = false;
                    if (middle < high) { isBefore = places[middle + 1ul] + middle < first; }
                    var number = (uint)popc(ballot(isBefore));
                    if (number == 0u) { break; }
                    high = (uint)min((ulong)low + number * apart, (ulong)high);
                    low += (number - 1u) * apart + 1u;
                }

                // Bytes are near by as far from a whole word as where they go.
                var begin = first - low;
                var shift = (uint)(output + begin) & 7u;
                uint written = 0u;
                for (ulong piece = (ulong)low + lane; ; piece += 32ul) {
                    var isHere = false;
                    ulong from = 0ul;
                    uint to = 0u;
                    uint size = 0u;
                    if (piece < pieces) {
                        ulong place = places[piece];
                        if (place + piece < end) {
                            isHere = true;
                            var start = max(place, first > piece ? first - piece : 0ul);
                            var stop = min((ulong)places[piece + 1ul], end - piece);
                            if (start < stop) {
                                size = (uint)(stop - start);
                                written += size;
                                to = own_ + shift + (uint)(start - begin);
                                var skipped = (uint)(start - place);
                                var third = thirds[piece];
                                ulong low_ = firsts[piece];
                                if (third == none) { from = input + low_ + skipped; }
                                if (third != none || size < {{LargeRange}}u) {
                                    if (third != none && skipped + size > 4u) { low_ = low_ | ((ulong)seconds[piece] << 32); }
                                    for (uint i = 0u; i < size; i += 8u) {
                                        var number = min(size - i, 8u);
                                        ulong word = 0ul;
                                        if (third == none) { word = wide_from(from + i, number); }
                                        else {
                                            var by = 8u * (skipped + i);
                                            word = low_ >> by;
                                            if (by >= 64u) { word = third >> (by - 64u); } else { if (by != 0u) { word = word | ((ulong)third << (64u - by)); } }
                                        }
                                        for (uint k = 0u; k < number; k++) { gathered[to + i + k] = (uint)(word >> (8u * k)); }
                                    }
                                    size = 0u;
                                }
                            }
                        }
                    }

                    var large = ballot(size != 0u);
                    while (large != 0u) {
                        var whose = (uint)ctz(large);
                        copy_together(shuffle(from, whose), shuffle(to, whose), shuffle(size, whose));
                        large = large & (large - 1u);
                    }
                    if (!all(isHere)) { break; }
                }

                // Only what is in no other share's word is written as a word.
                written = shift + shuffle(warp_sum(written), 31u);
                any(true);
                var target = output + begin - shift;
                var whole = written / 8u;
                var from_ = (shared ulong*)&gathered[own_];
                for (uint i = lane; i < whole; i += 32u) { if (i != 0u || shift == 0u) { ((ulong*)target)[i] = from_[i]; } }
                if (lane < 8u) {
                    if (shift != 0u && lane >= shift && lane < written) { ((byte*)target)[lane] = gathered[own_ + lane]; }
                    var last = 8u * whole + lane;
                    if (last < written && (whole != 0u || shift == 0u)) { ((byte*)target)[last] = gathered[own_ + last]; }
                }
            }
        }
        """;

    /// <summary>
    /// Words of 64 bits, column, where they go among all, the host's memory, how many words that has. Copies an output to where the
    /// host reads it, which so needs not ask the card for it after the run.
    /// </summary>
    public static readonly string Publish = CudaLibrary.ForEach("if (at(2u) + row < at(4u)) { wides(3u)[at(2u) + row] = wides(1u)[row]; }");

    /// <summary>Every kernel that is not made for a pipeline.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Total, TotalWide, Keep, Groups, Unpack, Expand, Pick, PickBest, GroupTotal, Take, Append, Fill, Scatter, ScatterFar, CountKeys, PlaceKeys, OrderKeys, WriteBytes,
        Publish, CudaSorting.Sort, CudaSorting.SortCarrying, .. CudaHashing.All, .. CudaGrowing.All, .. CudaFlowing.All, .. CudaClosing.All, .. CudaComponents.All, .. CudaLeaping.All, .. CudaShortcuts.All,
    ];
}
