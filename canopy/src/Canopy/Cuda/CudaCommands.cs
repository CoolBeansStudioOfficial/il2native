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
    /// <summary>
    /// Carries out the small steps between commands: frees and places columns, and works with row counts. One thread computes with
    /// counts. Whatever goes over the list of places is done by all threads of the block together, so its length hardly matters.
    /// After a failure, and in what is left of a loop's last round, nothing is done, by this kernel or any other.
    /// </summary>
    public static readonly string Prepare = """
        shared uint found[2];
        ulong taken(ulong size) { return (size + 15ul) & ~15ul; }

        // All threads: where two slots are in the list of places.
        void locate(uint a, uint b) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            if (tid < 2u) { found[tid] = none; }
            sync();
            for (uint i = tid; i < count; i += 256u) {
                var slot = (uint)state[places_ + i];
                if (slot == a) { found[0] = i; }
                if (slot == b) { found[1] = i; }
            }
            sync();
        }

        // All threads: takes an entry out of the list, or makes room for one.
        void take_out(uint at_) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            for (uint first = at_; first + 1u < count; first += 256u) {
                ulong next = 0ul;
                if (first + tid + 1u < count) { next = state[places_ + first + tid + 1u]; }
                sync();
                if (first + tid + 1u < count) { state[places_ + first + tid] = next; }
                sync();
            }
            sync();
            if (tid == 0u) { state[5] = count - 1u; }
        }
        void make_room(uint at_) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            for (uint left = count - at_; left > 0u; left = left > 256u ? left - 256u : 0u) {
                ulong mine = 0ul;
                if (tid < left) { mine = state[places_ + at_ + left - 1u - tid]; }
                sync();
                if (tid < left) { state[places_ + at_ + left - tid] = mine; }
                sync();
            }
            sync();
            if (tid == 0u) { state[5] = count + 1u; }
        }

        void release_column(uint slot) {
            var size = state[slot + 1u];
            if (size == 0ul) { return; }
            locate(slot, slot);
            take_out(found[0]);
            if (tid == 0u) {
                state[2] -= taken(size);
                state[slot + 1u] = 0ul;
            }
            sync();
        }

        // Gives a slot what another one has.
        void hand(uint to, uint from) {
            release_column(to);
            locate(from, from);
            if (tid == 0u) {
                state[to] = state[from];
                state[to + 1u] = state[from + 1u];
                if (found[0] != none) { state[(uint)state[8] + found[0]] = to; }
                state[from + 1u] = 0ul;
            }
            sync();
        }

        void exchange(uint a, uint b) {
            locate(a, b);
            if (tid == 0u) {
                if (found[0] != none) { state[(uint)state[8] + found[0]] = b; }
                if (found[1] != none) { state[(uint)state[8] + found[1]] = a; }
                var start = state[a];
                var size = state[a + 1u];
                state[a] = state[b];
                state[a + 1u] = state[b + 1u];
                state[b] = start;
                state[b + 1u] = size;
            }
            sync();
        }

        // Every gap between two columns is looked at by one thread, and the first that is large enough is taken. Something that others can do
        // without is only placed if the host allows so much memory.
        void place_column(uint slot, ulong size, ulong allowed) {
            var places_ = (uint)state[8];
            var count = (uint)state[5];
            var needs = taken(size);
            if (tid == 0u) { found[0] = none; }
            sync();
            for (uint i = tid; i <= count && size != 0ul; i += 256u) {
                var start = state[7];
                if (i > 0u) {
                    var before = (uint)state[places_ + i - 1u];
                    start = state[before] + taken(state[before + 1u]);
                }
                var end = i < count ? state[(uint)state[places_ + i]] : state[7] + state[4];
                if (end - start >= needs) { atomicMin(&found[0], i); }
            }
            sync();
            var at_ = found[0];
            var used = state[2];
            if (allowed != 0ul && (size == 0ul || used + needs > allowed || (at_ == none && state[4] >= allowed))) { return; }
            ulong start = state[7];
            if (at_ != none && at_ > 0u) {
                var before = (uint)state[places_ + at_ - 1u];
                start = state[before] + taken(state[before + 1u]);
            }
            sync();
            if (at_ != none) { make_room(at_); }
            if (tid == 0u) {
                state[slot] = start;
                state[slot + 1u] = at_ == none ? 0ul : size;
                if (size != 0ul) {
                    state[3] = max(state[3], used + needs);
                    if (at_ == none) {
                        state[0] = 1ul;
                        state[6] = used + needs <= state[4] ? state[4] + needs : used + needs;
                    } else {
                        state[places_ + at_] = slot;
                        state[2] = used + needs;
                    }
                }
            }
            sync();
        }

        // What one thread computes.
        void count_step(uint step, uint a, uint b, uint c, uint d, uint e) {
            if (step == 1u) {
                // The kernels that follow begin with their first tile, in an epoch of their own.
                for (uint i = 0u; i < b * c; i++) { counter[a + i] = 0u; }
                var epoch = (state[11] & 0x3ffffful) + state[14];
                state[14] = b;
                if (epoch + b > 0x3ffffful) {
                    for (ulong i = 0ul; i < state[12]; i++) { status[i] = 0ul; }
                    epoch = 1ul;
                }
                state[11] = epoch;
            }
            else if (step == 3u) { state[a] = state[b] * c + d; }
            else if (step == 4u) { state[a] = state[b] + state[c]; }
            else if (step == 5u) { state[a] = (state[b] + c - 1ul) / c; }
            else if (step == 6u) {
                var from = (uint*)state[b];
                state[a] = from[c];
                from[c] = 0u;
            }
            else if (step == 9u) {
                if (state[a] != state[b]) {
                    state[0] = 2ul;
                    state[6] = c;
                }
            }
            else if (step == 11u) { state[1] = state[a] == 0ul ? 1ul : 0ul; }
            else if (step == 17u) { state[a] = state[b] - state[c]; }
            else if (step == 18u) { state[a] = state[c] != 0ul ? state[b] : d != 0u ? state[d] : 0ul; }
            else if (step == 19u) { state[a] = state[c] == 0ul ? state[b] : 0ul; }
            else if (step == 23u) { state[a] = state[b] <= state[c] ? state[d] : 0ul; }
            else if (step == 25u) { state[a] = state[b] + state[c] * d; }
            else if (step == 20u) { state[a] = state[b] > (ulong)c || state[d] == 0ul ? 1ul : 0ul; }
            else if (step == 12u) {
                // Whether there is another round.
                var goes = !is_idle();
                state[b] += 1ul;
                if (a != 0u && state[b] >= (ulong)a) { goes = false; }
                if (!goes) { state[b] = 0ul; }
                state[1] = 0ul;
                goes_on(goes);
            }
        }

        kernel(256) {
            if (tid == 0u) { note(); }
            for (uint next = 0u; ; next += 6u) {
                var step = arg(next);
                if (step == 0u) { break; }
                var a = arg(next + 1u);
                var b = arg(next + 2u);
                var c = arg(next + 3u);
                var d = arg(next + 4u);
                var e = arg(next + 5u);
                if (step != 2u && step != 7u && step != 8u && step != 10u && step != 13u && step != 14u && step != 15u && step != 16u && step != 21u && step != 22u && step != 24u) {
                    if (tid == 0u) { if (step == 12u || !is_idle()) { count_step(step, a, b, c, d, e); } }
                    continue;
                }
                sync();
                var is_over = is_idle();
                var first = state[b];
                var third = state[c];
                var had = state[(step == 14u || step == 15u || step == 21u ? b : a) + 1u];
                sync();
                if (is_over) { continue; }
                if (step == 2u) { release_column(a); }
                else if (step == 7u) { place_column(a, first * c + d, 0ul); }
                else if (step == 24u) {
                    // Something that others can do without, which stays where it is if it is large enough.
                    if (first * c > had) {
                        release_column(a);
                        place_column(a, first * c, state[e]);
                    }
                }
                else if (step == 8u) {
                    // Gives back what a column has beyond so many rows.
                    var size = first * c + d;
                    if (size == 0ul) { release_column(a); }
                    else if (size < had && tid == 0u) {
                        state[2] -= taken(had) - taken(size);
                        state[a + 1u] = size;
                    }
                }
                else if (step == 10u) { hand(a, b); }
                else if (step == 13u) { if (third != 0ul) { exchange(a, b); } }
                else if (step == 14u || step == 21u) {
                    // Gives a column that is too short for so many rows a larger place, and says how many rows that has and how
                    // many it had. What was there is still in the old one. A new column has room for some rows, and a larger one for
                    // twice as many, unless it is said to be exact.
                    var old = had / d;
                    var is_short = old == 0ul || third > old;
                    var rows = max(max(third, step == 14u ? old * 2ul : 0ul), 64ul);
                    if (is_short) { place_column(a, rows * d, 0ul); }
                    if (tid == 0u) {
                        state[e] = is_short ? rows : 0ul;
                        state[e + 1u] = old;
                    }
                }
                else if (step == 15u) { if (had != 0ul) { hand(a, b); } }
                else if (step == 16u || step == 22u) {
                    // The same for one whose content is made again, which starts a count over.
                    var old = had / c;
                    var is_short = old == 0ul || first > old;
                    var rows = max(max(first, step == 16u ? old * 2ul : 0ul), 64ul);
                    if (is_short) {
                        release_column(a);
                        place_column(a, rows * c, 0ul);
                    }
                    if (tid == 0u) {
                        state[d] = is_short ? rows : 0ul;
                        if (is_short && e != 0u) { state[e] = 0ul; }
                    }
                }
            }
        }
        """;

    /// <summary>Its part of an epoch, rows, input, order or 0, result, where the total goes or 0, whether it goes after the last row too.</summary>
    public static readonly string Total = CudaLibrary.Chain(
        "at(1u)",
        "return arg(3u) == 0u ? words(2u)[row] : words(2u)[words(3u)[row]];",
        "words(4u)[row] = place;",
        "if (arg(6u) != 0u) { words(4u)[rows] = (uint)min(total, 0xfffffffful); } if (arg(5u) != 0u) { state[arg(5u)] = total; }");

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
    public static readonly string Keep = CudaLibrary.Chain("at(1u)", "return words(2u)[row];", "if (value != 0u) { words(3u)[place] = row; }", "state[arg(4u)] = total;", isFlag: true);

    /// <summary>Its part of an epoch, rows, order or 0, starts, how many, words. Finds where groups of equal rows begin.</summary>
    public static readonly string Groups = CudaLibrary.Chain(
        "at(1u)",
        """
        if (row == 0u) { return 1u; }
        var a = row - 1u;
        var b = row;
        if (arg(2u) != 0u) {
            a = words(2u)[a];
            b = words(2u)[b];
        }
        for (uint i = 0u; i < arg(5u); i++) { if (words(6u + i)[a] != words(6u + i)[b]) { return 1u; } }
        return 0u;
        """,
        "if (value != 0u) { words(3u)[place] = row; }",
        "words(3u)[total] = rows; state[arg(4u)] = total;", isFlag: true, each: 8);

    /// <summary>Its part of an epoch, words, bits, result, how many. Finds the bits that are set.</summary>
    public static readonly string Unpack = CudaLibrary.Chain(
        "at(1u)", "return popc(words(2u)[row]);",
        """
        var bits = words(2u)[row];
        while (bits != 0u) {
            words(3u)[place] = row * 32u + ctz(bits);
            place += 1u;
            bits = bits & (bits - 1u);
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
            var size = share_size(rows);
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

    /// <summary>Copies one row of a column, whose bytes the script says after both places.</summary>
    const string Copy = """
        void copy_row(uint from, uint number, uint source, uint target) {
            var size = arg(number + 2u);
            if (size == 4u) { words(number + 1u)[target] = words(from)[source]; }
            else if (size == 8u) { wides(number + 1u)[target] = wides(from)[source]; }
            else { bytes(number + 1u)[target] = bytes(from)[source]; }
        }

        """;

    /// <summary>Rows, index, columns, then for each: from, to, bytes of a row.</summary>
    public static readonly string Take = CudaLibrary.ForEach("""
        var source = words(1u)[row];
        for (uint i = 0u; i < arg(2u); i++) { copy_row(3u + 3u * i, 3u + 3u * i, source, row); }
        """, Copy);

    /// <summary>Rows, rows before, columns, then for each: from, to, bytes of a row.</summary>
    public static readonly string Append = CudaLibrary.ForEach("""
        for (uint i = 0u; i < arg(2u); i++) { copy_row(3u + 3u * i, 3u + 3u * i, row, (uint)at(1u) + row); }
        """, Copy);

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
    /// A kernel that lets a warp's rows with the same key change its count together. If very many rows have one key, those would otherwise
    /// change the same number one after another. Its first numbers are rows, keys, places and counts.
    /// </summary>
    /// <param name="body">What to do in the lane that is <c>first</c> of those with its <c>key</c>, how many of them are <c>before</c> it, and which are the <c>same</c>.</param>
    static string OverKeys(string body) => $$"""
        kernel(256) {
            var rows = (uint)at(0u);
            if (is_idle()) { rows = 0u; }
            var size = share_size(rows);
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

    /// <summary>Rows, keys, places, counts.</summary>
    public static readonly string CountKeys = OverKeys("if (key != none && lane == first) { atomicAdd(&words(3u)[key], popc(same)); }");

    /// <summary>Rows, keys, places, counts, starts, values or 0, members. Rows take the last places that their key has left.</summary>
    public static readonly string PlaceKeys = OverKeys("""
        uint left = 0u;
        if (key != none && lane == first) { left = atomicAdd(&words(3u)[key], 0u - popc(same)); }
        left = shuffle(left, first);
        if (key != none) { words(6u)[words(4u)[key] + left - 1u - before] = arg(5u) != 0u ? words(5u)[row] : row; }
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

    /// <summary>Every kernel that is not made for a pipeline.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Prepare, Total, TotalWide, Keep, Groups, Unpack, Expand, Pick, PickBest, GroupTotal, Take, Append, Fill, Scatter, CountKeys, PlaceKeys, WriteBytes,
        CudaSorting.Sort, .. CudaHashing.All, .. CudaGrowing.All, .. CudaFlowing.All, .. CudaComponents.All, .. CudaLeaping.All, .. CudaShortcuts.All,
    ];
}
