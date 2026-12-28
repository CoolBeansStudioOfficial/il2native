using System.Text.RegularExpressions;

namespace Canopy.Cuda;

/// <summary>What every CUDA kernel can use, whether it is a command's or was made for a pipeline.</summary>
/// <remarks>The generator has this file too, because it makes kernels of the same shapes.</remarks>
static partial class CudaLibrary
{
    /// <summary>How many rows of each lane a tile of a chain has at most. Registers hold what is known of them.</summary>
    public const int RowsInLane = 16;

    /// <summary>How many rows a lane of the kernel that compacts takes at once: fewer, the more words each of them keeps.</summary>
    public static int RowsKept(int words) => words <= 2 ? 8 : words <= 6 ? 4 : words <= 12 ? 2 : 1;

    /// <summary>How many rows can be shared among all warps at a time, and from how many that wait for a row on it is worth it.</summary>
    public const int MostJobs = 4096, LargeJob = 512;

    /// <summary>The most facts that can spread without rounds. An entry of the queue has four bits to tell them apart, and one value says that nothing is there.</summary>
    public const int MostSpread = 15;

    /// <summary>A kernel that handles each row by itself. The first number of its script is where the row count is.</summary>
    /// <remarks>
    /// Where its columns are is read once by each thread, and not for each row: 100 million numbers written to places that are near each other took 20 ms
    /// with four such looks for each, and 4 ms without.
    /// </remarks>
    public static string ForEach(string body, string helpers = "", string rows = "at(0u)", string after = "", string row = "row") =>
        helpers + Finding(body) + $"void each(uint {row}) {{\n" + Columns().Replace(body, "near_$1_$2") + "\n}\n" + RowsOf(rows, after, FindColumns);

    const string FindColumns = "find_columns();";

    [GeneratedRegex(@"\b(words|wides|bytes)\((\d+)u\)")]
    private static partial Regex Columns();

    [GeneratedRegex(@"\bnear_(words|wides|bytes)_(\d+)\b")]
    private static partial Regex Near();

    [GeneratedRegex("^.*void find_columns\\(\\).*\n", RegexOptions.Multiline)]
    private static partial Regex Found();

    /// <summary>The line that has registers for where the columns are that a body names, and the function that reads them.</summary>
    static string Finding(string body)
    {
        var named = Columns().Matches(body).Select(m => (Kind: m.Groups[1].Value, Number: m.Groups[2].Value)).Distinct().ToList();
        static string TypeOf(string kind) => kind switch { "words" => "uint*", "wides" => "ulong*", _ => "byte*" };
        return string.Concat(named.Select(n => $"own {TypeOf(n.Kind)} near_{n.Kind}_{n.Number}; "))
            + $"void find_columns() {{ {string.Concat(named.Select(n => $"near_{n.Kind}_{n.Number} = {n.Kind}({n.Number}u); "))}}}\n";
    }

    /// <summary>The same text as each row's body said it, for whoever has only a row for each thread.</summary>
    public static string EachTime(string text) => Near().Replace(Found().Replace(text, ""), "$1($2u)");

    /// <summary>How the text of a kernel ends that does nothing but handle as many rows as the first number of its script says.</summary>
    public static readonly string EachRow = RowsOf("at(0u)", before: FindColumns);

    /// <summary>The kernel that calls <c>each</c> for every row.</summary>
    /// <param name="before">What each thread does first, and what it does after its last row.</param>
    /// <param name="shares">How many shares a warp takes on average, at least.</param>
    public static string RowsOf(string rows, string after = "", string before = "", string shares = "4u") => $$"""
        kernel(256) {
            var rows = (uint)({{rows}});
            if (is_idle()) { rows = 0u; }
            var size = share_size(rows, {{shares}});
            {{before}}
            while (true) {
                var first = next_share((ulong)rows / size + 1ul) * size;
                if (first >= (ulong)rows) { break; }
                var end = (uint)min(first + size, (ulong)rows);
                for (uint row = (uint)first + lane; row < end; row += 32u) { each(row); }
            }
            {{after}}
        }
        """;

    /// <summary>The same text for each of a few numbers, because registers have no index.</summary>
    public static string Each(int count, Func<int, string> text) => string.Concat(Enumerable.Range(0, count).Select(text));

    /// <summary>
    /// A kernel that adds up a number of each row and does something with the row and the sum of the rows before it, in one pass.
    /// </summary>
    /// <param name="value">The body of a function that gives the number of <c>row</c>.</param>
    /// <param name="store">What to do with <c>row</c>, its <c>value</c> and its <c>place</c>.</param>
    /// <param name="done">What one thread does with the <c>total</c> of all <c>rows</c>.</param>
    /// <param name="isFlag">Whether the number is only ever zero or one. Then one operation counts for a whole warp.</param>
    /// <param name="each">How many rows each lane has of a tile, or 0 if their number says that when it runs. That is only for flags that a loop goes over.</param>
    /// <param name="before">What each thread does first.</param>
    /// <param name="isMany">
    /// Whether the numbers of a tile may have a sum with more than 32 bits. If it has more than 31, only about how much it is is said, which is what is left of the numbers without
    /// their last 12 bits.
    /// </param>
    /// <param name="keep">What to do after finding the number of a lane's row, and what before it is stored. If there is such, each row has statements of its own, so that registers can hold what is kept.</param>
    public static string Chain(
        string rows, string value, string store, string done, bool isFlag = false, int each = RowsInLane, string helpers = "",
        string before = "", Func<int, string>? keep = null, Func<int, string>? give = null, bool isMany = false)
    {
        // Behind the last row some lanes have none and find no number. Whoever asks the others for something there waits for them for ever.
        if (value.Contains("shuffle(") || value.Contains("ballot(") || value.Contains("warp_sum")) throw new ArgumentException("Not every lane finds a number, so none may ask the others for something.", nameof(value));

        // The numbers of a lane's rows are bits of one register if they are flags, and otherwise are in memory of the thread's own.
        string Kept(string j) => isFlag ? $"(flags >> {j}) & 1u" : $"numbers[{j}]";
        string Finding(string j) => $"uint number = 0u; if (row + 32u * {j} < rows) {{ number = value_of(row + 32u * {j}); }}\n"
            + (isFlag ? $"if (number != 0u) {{ flags = flags | (1u << {j}); }} total += popc(ballot(number != 0u));" : $"numbers[{j}] = number; total += shuffle(warp_sum(number), 31u);{(isMany ? " many += number >> 12;" : "")}");
        string Storing(string j) => $"var number = {Kept(j)};\n"
            + (isFlag ? "var mask = ballot(number != 0u); var place = before + popc(mask & ((1u << lane) - 1u)); before += popc(mask);" : "var sum = warp_sum(number); var place = before + sum - number; before += shuffle(sum, 31u);");
        var isLoop = keep is null;
        var (size, rowsOfWarp, most) = each > 0 ? ($"{256 * each}u", $"{32 * each}u", $"{each}u") : ("256u * each_", "32u * each_", "each_");
        var own = isMany ? "tile_sum" : "warp_sums[8]";
        return helpers + (isMany ? "shared uint coarse[8];\n" : "") + $$"""
            uint value_of(uint row) { {{value}} }
            void store_row(uint row, uint place, uint value) { {{store}} }
            void finish_all(uint rows, ulong total) { {{done}} }
            kernel(256) {
                if (is_idle()) { return; }
                var rows = (uint)({{rows}});
                var epoch = epoch_of(arg(0u));
                {{before}}
                {{(isFlag ? "" : $"stack uint numbers[{each}];")}}
                {{(each > 0 ? "" : "var each_ = lines_of(rows);")}}
                while (true) {
                    var tile = next_tile(rows, {{size}});
                    if (tile == none) { break; }
                    var first = tile * {{(each > 0 ? size : $"({size})")}};
                    var row = first + warp * {{rowsOfWarp}} + lane;
                    {{(isLoop ? $"var lines = row - lane < rows ? min((rows - (row - lane) + 31u) / 32u, {most}) : 0u;" : "")}}
                    uint total = 0u;
                    {{(isMany ? "uint many = 0u;" : "")}}
                    uint flags = 0u;
                    {{(isLoop
                        ? $"for (uint j = 0u; j < lines; j++) {{ {Finding("j")} }}\n"
                        : Each(each, j => $"{Finding($"{j}u").Replace("number", $"number{j}")}\n{keep!(j)}\n"))}}
                    {{(isMany ? "var many_ = shuffle(warp_sum(many), 31u);\n                    if (lane == 0u) { coarse[warp] = many_; }" : "")}}
                    var before = warps_before(total);
                    if (tid == 0u) {
                        {{(isMany ? "ulong rough = 0ul;\n                        for (uint i = 0u; i < 8u; i++) { rough += (ulong)coarse[i]; }\n                        ulong tile_sum = (ulong)warp_sums[8];\n                        if (rough >= 0x80000ul) { tile_sum = (rough + 4096ul) << 12; }" : "")}}
                        tile_start = chained(status, epoch, tile, (ulong){{own}}, 1u);
                        if (first + {{size}} >= rows) { finish_all(rows, tile_start + {{own}}); }
                    }
                    sync();
                    before += (uint)tile_start;
                    {{(isLoop
                        ? $"for (uint j = 0u; j < lines; j++) {{ {Storing("j")} if (row + 32u * j < rows) {{ store_row(row + 32u * j, place, number); }} }}\n"
                        : Each(each, j => $"{{ {Storing($"{j}u")} if (row + {32 * j}u < rows) {{ {give!(j)}store_row(row + {32 * j}u, place, number); }} }}\n"))}}
                }
            }
            """;
    }

    /// <summary>Lists the rows of a share, 256 to each and 8 to a lane, whose bit is set in <c>bits</c>, as rows of <c>part</c>.</summary>
    public const string ListBits = """
        for (uint i = 0u; i < 8u; i++) {
            var mask = ballot((bits >> i & 1u) != 0u);
            if ((bits >> i & 1u) != 0u) { listed[list + count + popc(mask & before)] = (part << 28) | (share * 256u + lane * 8u + i); }
            count += popc(mask);
        }
        """;

    /// <summary>
    /// A kernel in which work makes more work until nothing is left. A warp that finds rows goes on with some at once and puts the
    /// others in a queue, from which warps without work take them. So nobody waits for the longest chain before going on, as in
    /// rounds. It relies on a block that has begun going on whatever others do, which only this device promises (Chen and others,
    /// "Atos", ICPP 2022).
    /// </summary>
    /// <remarks>
    /// Its script: 0, what all warps count together, the jobs, the queue, and how many rows that has room for. Each row may be found
    /// once, or once at a time if the queue is a ring. The kernel's functions are <c>waiting(part, row)</c>, which says how much there is to do for a row, and
    /// <c>spread(part, row, first)</c>, which does one of that and calls <c>found</c> for new rows. The four highest bits of a row
    /// are its part.
    /// </remarks>
    /// <param name="shares">How many shares there are to begin with.</param>
    /// <param name="seeds">Puts the rows of a <c>share</c> in the warp's list and says how many there are.</param>
    /// <param name="hasFences">Whether a row's work looks at what is so of other rows. Then the order in which all is seen matters.</param>
    /// <param name="isRing">
    /// Whether a row may be found again once its work has begun. Its places in the queue are then used again and again. The
    /// function <c>began(row)</c> is told of every row whose work begins, and what happens to a row after that must find it again.
    ///
    /// What is done early may have to be done again, so rows that are far from done wait. <c>is_far(key)</c> says which: those
    /// whose key is not below a limit that all warps share. The kernel marks such a row and then says so with <c>stays_far(key)</c>. When next to nothing else is left, one warp raises the limit, and then all of
    /// them go through the shares again for rows that are due, in the next <c>phase</c>. How far the limit goes depends on how much there
    /// was to do before (delta-stepping without rounds, as in Wang, Fussell and Lin, "A Fast Work-Efficient SSSP Algorithm for
    /// GPUs", PPoPP 2021). Until many rows are found again, which they count in <c>agains</c>, there is no limit. <c>key_of(row)</c> gives the key of a row in the queue.
    /// </param>
    /// <param name="stop">
    /// If all warps may stop where little comes of a whole while: which number of the script says where in the state they say so. Along long chains there is work for few, and another method is faster. A while is about as long as that takes, so both
    /// together never take more than about twice as long as the better one. The numbers after it are how often a while is doubled, such as for each time that was done
    /// already, how many lists of links there are, and where the state says how many links each has, because every one is looked at then.
    /// </param>
    /// <param name="chains">
    /// If that method is only of use for chains: the function <c>has_chains()</c>, which all lanes of a warp call. Then how little comes of it is
    /// looked at much sooner, and once if there are no chains. The method is done if a while is doubled so often that it never ends, and what is done
    /// again after that is mostly done for the last time.
    /// </param>
    public static string Queue(string shares, string seeds, bool hasFences, string before = "", bool isRing = false, int stop = -1, string chains = "")
    {
        var canStop = stop >= 0;
        var fence = hasFences ? "fence();" : "";
        return $$"""
            const uint JOBS = {{MostJobs}}u;
            // For each warp: the rows it goes on with, and how much waits for those before, and then the rows that it finds.
            shared uint listed[2048];
            shared uint starts[2048];
            shared uint founds[2048];
            shared uint numbers[8];
            {{(isRing ? "shared uint agains[8];" : "")}}
            // What all warps count, each number in a line of its own: jobs, rows taken from the queue and put there, and what is not
            // finished. Then the phase with its shares, which phase has someone to end it, the limit, the least key that is not below it,
            // how many rows the phase had, how far the limit goes, whether all is over, the first key, and how often a row was found again.
            // Last, when to look whether to stop, whether that is so, and how many rows there were until the last look and until now.
            uint* counted(uint which) { return words(1u) + 32u * which; }

            // Each lane may have a place in the queue where it waits for a row, and perhaps the row already.
            own uint place_of;
            own uint row_of_lane;
            uint take_from(uint number) {
                {{(isRing ? "" : "if (number >= (uint)at(4u)) { return none; }")}}
                var place = words(3u) + {{(isRing ? "number % (uint)at(4u)" : "number")}};
                var row = read(place);
                {{(isRing ? "if (row != none) { write(place, none); }" : "")}}
                return row;
            }
            {{(canStop ? $$"""
            ulong while_of() {
                ulong looks = at(4u);
                for (uint i = 0u; i < arg({{stop + 2}}u); i++) { looks += state[arg({{stop + 3}}u + i)]; }
                return ({{(chains == "" ? 200000 : 500000)}}ul + looks) << min((uint)at({{stop + 1}}u), 20u);
            }
            ulong window_of() { return {{(chains == "" ? "while_of()" : $"while_of() / 8ul + 40000ul")}}; }
            {{chains}}

            """ : "")}}
            {{(isRing ? """
            bool is_far(uint key) {
                var limit = *counted(6u);
                return limit != 0u && key >= limit && key != none;
            }
            // Said after a row was marked. The limit may rise at any time, and whoever goes through the shares then sees the mark, or this is still there after that.
            void stays_far(uint key) { atomicMax(counted(7u), ~key); }
            void end_phase(uint phase, uint all_) {
                var least = ~read(counted(7u));
                if (least == none) {
                    write(counted(10u), 1u);
                    return;
                }
                var step = max(read(counted(9u)), 1u);
                var rows = read(counted(8u));
                if (rows < blocks * 8u) { step = min(step * 2u, 0x40000000u); } else if (rows > blocks * 64u) { step = max(step / 2u, 1u); }
                var limit = max(read(counted(6u)), least);
                write(counted(9u), step);
                write(counted(6u), limit + step < limit ? 0u : limit + step);
                write(counted(7u), 0u);
                write(counted(8u), 0u);
                atomicAdd(counted(3u), all_);
                fence();
                write((ulong*)counted(4u), (ulong)(phase + 1u) << 32);
            }

            """ : "")}}
            void put(uint number, uint row) {
                var place = words(3u) + {{(isRing ? "number % (uint)at(4u)" : "number")}};
                {{(isRing ? $$"""
                // Whoever has this place may not have looked yet. While it waits, this lane looks at its own, so nobody waits forever.
                while (read(place) != none) {
                    if (place_of != none && row_of_lane == none) { row_of_lane = take_from(place_of); }
                    {{(canStop ? "if (read(counted(14u)) != 0u) { return; }" : "")}}
                    pause(50u);
                }
                """ : "")}}
                write(place, row);
            }
            void found(uint row) {
                var number = atomicAdd(&numbers[warp], 1u);
                if (number < 256u) {
                    founds[warp * 256u + number] = row;
                    return;
                }
                atomicAdd(counted(3u), 1u);
                put(atomicAdd(counted(2u), 1u), row);
            }


            kernel(256) {
                if (is_idle()) { return; }
                {{before}}
                var all_ = {{shares}};
                var jobs = wides(2u);
                place_of = none;
                row_of_lane = none;
                {{(isRing ? "if (lane == 0u) { agains[warp] = 0u; }" : "")}}
                var before = (1u << lane) - 1u;
                var list = warp * 256u;
                var is_over = false;
                uint count = 0u;
                uint credits = 0u;
                uint job = 0u;
                uint phase = 0u;
                {{(canStop ? "uint turns = 0u; uint did_ = 0u;" : "")}}
                while (true) {
                    {{(canStop ? "turns += 1u; did_ += count; if (count == 0u || (turns & 15u) == 0u) { if (did_ != 0u && lane == 0u) { atomicAdd(counted(16u), did_); } did_ = 0u; if (any(lane == 0u && read(counted(14u)) != 0u)) { return; } }" : "")}}
                    uint chunk = none;
                    uint total = 0u;
                    ulong what = 0ul;
                    if (count == 0u) {
                        // All that this warp took is finished, with everything that came of it.
                        if (credits != 0u && lane == 0u) { atomicAdd(counted(3u), 0u - credits); }
                        credits = 0u;
                        if (!is_over) {
                            // At first there are the rows that rules found without knowing anything. No share may belong to a block that
                            // has not begun, because it may not begin until others end, and they wait for all shares.
                            uint share = 0u;
                            if (lane == 0u) {
                                {{(isRing ? "var next = atomicAdd((ulong*)counted(4u), 1ul); share = (uint)next; phase = (uint)(next >> 32);" : "share = atomicAdd(counter, 1u);")}}
                                {{(canStop ? $"if ({(isRing ? "next == 0ul" : "share == 0u")}) {{ write((ulong*)counted(13u), clock() + window_of()); }}" : "")}}
                            }
                            share = shuffle(share, 0u);
                            {{(isRing ? "phase = shuffle(phase, 0u);" : "")}}
                            if (share >= all_) {
                                is_over = true;
                                continue;
                            }
                            {{seeds}}
                            credits = 1u;
                            any(true);
                        } else {
                            // Rows that very many wait for are for all warps together.
                            while (true) {
                                ulong taken = 0ul;
                                uint state_ = 0u;
                                if (lane == 0u && job < JOBS) {
                                    if (job < read(counted(0u))) {
                                        what = acquire(jobs + 2u * job);
                                        if (what != 0ul) {
                                            state_ = 2u;
                                            if (read(jobs + 2u * job + 1) < (what >> 32)) {
                                                taken = atomicAdd(jobs + 2u * job + 1, 256ul);
                                                if (taken < (what >> 32)) { state_ = 1u; }
                                            }
                                        }
                                    }
                                }
                                state_ = shuffle(state_, 0u);
                                if (state_ == 0u) { break; }
                                if (state_ == 1u) {
                                    what = shuffle(what, 0u);
                                    chunk = (uint)shuffle(taken, 0u);
                                    credits = 1u;
                                    break;
                                }
                                job += 1u;
                            }
                            if (chunk == none) {
                                // A few places of the queue belong to this warp, whether or not something is there yet.
                                if (!any(place_of != none)) {
                                    uint more = 0u;
                                    uint ticket = 0u;
                                    if (lane == 0u) {
                                        var waits = (int)(read(counted(2u)) - read(counted(1u)));
                                        more = (uint)min(max(waits / (int)(blocks * 8u), 1), 32);
                                        ticket = atomicAdd(counted(1u), more);
                                    }
                                    more = shuffle(more, 0u);
                                    ticket = shuffle(ticket, 0u);
                                    if (lane < more) { place_of = ticket + lane; }
                                }
                                if (place_of != none && row_of_lane == none) { row_of_lane = take_from(place_of); }
                                var row = row_of_lane;
                                var mask = ballot(row != none);
                                if (mask == 0u) {
                                    var is_done = lane == 0u && read(counted(3u)) == 0u - all_;
                                    {{(isRing ? """
                                    if (lane == 0u && !is_done && *counted(6u) != 0u) {
                                        // So few rows are left that nearly all warps wait for them. The next phase begins beside them, if there is one.
                                        is_done = read(counted(3u)) + all_ <= blocks / 2u && read(counted(7u)) != 0u;
                                    }
                                    """ : "")}}
                                    {{(isRing ? """
                                    if (is_done) {
                                        // Whoever ends the phase finds that all is over, or begins the next one.
                                        if (atomicCas(counted(5u), phase, phase + 1u) == phase) { end_phase(phase, all_); }
                                        is_done = false;
                                    }
                                    if (lane == 0u) { is_done = read(counted(10u)) != 0u; }
                                    var is_new = lane == 0u && (uint)(read((ulong*)counted(4u)) >> 32) != phase;
                                    if (any(is_new)) {
                                        is_over = false;
                                        continue;
                                    }
                                    """ : "")}}
                                    if (any(is_done)) { return; }
                                    {{(canStop ? $$"""
                                    var is_slow = false;
                                    if (lane == 0u) {
                                        var end_ = read((ulong*)counted(13u));
                                        if (end_ != 0ul && end_ < clock()) {
                                            if (atomicCas((ulong*)counted(13u), end_, clock() + window_of()) == end_) {
                                                // An eighth of all rows in a while means that few such whiles are left.
                                                var done_ = read(counted(16u));
                                                var before_ = atomicExchange(counted(15u), done_);
                                                var now_ = done_ - before_;
                                                {{(chains == "" ? "is_slow = now_ < (uint)at(4u) / 8u;" : $$"""
                                                // Where only a few rows wait at a time, and not more and more, that is plain much sooner. And if at this pace less than four such times are left, nothing
                                                // is worth stopping for. Rows may have been done again, so some may be left although as many as there are were done.
                                                before_ = atomicExchange(counted(15u) + 1, now_ + 1u);
                                                var while_ = (ulong*)counted(15u) + 1;
                                                is_slow = now_ < (uint)(window_of() / 1000ul) && now_ <= before_ + before_ / 4u && *while_ != 0ul && *while_ < clock() + while_of() / 4ul;
                                                if (*while_ < clock()) {
                                                    // Whoever looks may come several whiles late, so the rows count by the time that has passed.
                                                    var since_ = (ulong*)counted(15u) + 3;
                                                    var half = (uint)min((ulong)(done_ - counted(15u)[4]) * (while_of() / 2ul) / max(clock() - *since_, 1ul), 0x7ffffffful);
                                                    *since_ = clock();
                                                    var rows_ = {{(isRing ? "all_ * 256u" : "(uint)at(4u)")}};
                                                    is_slow = is_slow || (*while_ != 0ul && counted(15u)[5] != 0u && half < max(rows_ > done_ ? rows_ - done_ : 0u, rows_ / 16u) / 4u && half <= counted(15u)[5] / 2u * 3u);
                                                    counted(15u)[4] = done_;
                                                    counted(15u)[5] = *while_ == 0ul ? 0u : half + 1u;
                                                    *while_ = clock() + while_of() / 2ul;
                                                }
                                                """)}}
                                            }
                                        }
                                    }
                                    if (any(is_slow)) {
                                        var stops = {{(chains == "" ? "true" : "has_chains()")}};
                                        if (lane == 0u) {
                                            if (stops) {
                                                state[arg({{stop}}u)] = 1ul;
                                                write(counted(14u), 1u);
                                            } else { write((ulong*)counted(13u), 0ul); }
                                        }
                                    }
                                    """ : "")}}
                                    pause(200u);
                                    continue;
                                }
                                if (row != none) {
                                    listed[list + popc(mask & before)] = row;
                                    place_of = none;
                                    row_of_lane = none;
                                }
                                count = popc(mask);
                                credits = count;
                                any(true);
                            }
                        }
                    }
                    if (lane == 0u) { numbers[warp] = 0u; }
                    {{(isRing ? "var is_many = lane == 0u && (int)(read(counted(2u)) - read(counted(1u))) > (int)(blocks * 8u);" : "")}}
                    any(true);
                    if (chunk != none) {
                        {{fence}}
                        for (uint mine = chunk + lane; mine < min(chunk + 256u, (uint)(what >> 32)); mine += 32u) { spread((uint)what >> 28, (uint)what & 0xfffffffu, mine); }
                    } else {
                        for (uint i = lane; i < ((count + 31u) & ~31u); i += 32u) {
                            uint degree = 0u;
                            if (i < count) {
                                var row = listed[list + i];
                                {{(isRing ? "began(row);" : "")}}
                                degree = waiting(row >> 28, row & 0xfffffffu);
                                if (degree >= {{LargeJob}}u) {
                                    var number = atomicAdd(counted(0u), 1u);
                                    if (number < JOBS) {
                                        atomicAdd(counted(3u), (degree + 255u) / 256u);
                                        release(jobs + 2u * number, ((ulong)degree << 32) | row);
                                        degree = 0u;
                                    }
                                }
                            }
                            var sum = warp_sum(degree);
                            if (i < count) { starts[list + i] = total + sum - degree; }
                            total += shuffle(sum, 31u);
                        }
                        {{(isRing ? $$"""
                        if (lane == 0u && count > 0u) {
                            if (phase != 0u || *counted(6u) != 0u) { atomicAdd(counted(8u), count); }
                            else {
                                var rows = atomicAdd(counted(8u), count) + count;
                                var key = key_of(listed[list]);
                                if (*counted(11u) == 0u) { atomicMax(counted(11u), ~key); }
                                var again = atomicExchange(&agains[warp], 0u);
                                if (again != 0u) { again += atomicAdd(counted(12u), again); }

                                // Much is done again, so it is time for an order. How far keys have come until now says what far is.
                                var is_late = {{(chains == "" ? "false" : $"at({stop + 1}u) >= 20ul")}};
                                if ((rows > blocks * 32u && again > (is_late ? rows - rows / 4u : rows / 4u)) || (!is_late && (int)(read(counted(2u)) - read(counted(1u))) > (int)(blocks * 32u))) {
                                    var first_ = ~read(counted(11u));
                                    if (key > first_) {
                                        atomicMax(counted(9u), max((key - first_) / 4u, 1u));
                                        atomicCas(counted(6u), 0u, key + 1u);
                                    }
                                }
                            }
                        }
                        """ : "")}}
                        {{fence}}
                        any(true);

                        // Each lane takes every 32nd of what waits, and none waits for another.
                        for (uint mine = lane; mine < total; mine += 32u) {
                            uint low = 0u;
                            for (uint step = 128u; step > 0u; step = step / 2u) {
                                if (low + step < count) { if (starts[list + low + step] <= mine) { low += step; } }
                            }
                            var row = listed[list + low];
                            spread(row >> 28, row & 0xfffffffu, mine - starts[list + low]);
                        }
                    }
                    any(true);

                    // The warp goes on with as many as it has lanes. The others are for whoever has nothing to do. Where rows can be found
                    // again, all of them wait in line for as long as others wait, because what is done early may have to be done again.
                    {{(isRing ? "is_many = any(is_many);" : "")}}
                    var news = min(shuffle(numbers[warp], 0u), 256u);
                    uint keep = 32u;
                    {{(isRing ? "if (is_many) { keep = 0u; }" : "")}}
                    count = min(news, keep);
                    if (lane < count) { listed[list + lane] = founds[list + lane]; }
                    if (news > keep) {
                        uint place = 0u;
                        if (lane == 0u) {
                            atomicAdd(counted(3u), news - keep);
                            place = atomicAdd(counted(2u), news - keep);
                        }
                        place = shuffle(place, 0u);
                        for (uint i = lane; i < news - keep; i += 32u) { put(place + i, founds[list + keep + i]); }
                    }
                    any(true);
                }
            }
            """;
    }

    /// <summary>What every kernel begins with.</summary>
    public const string Text = """
        const uint none = 0xffffffffu;
        ulong at(uint number) { return state[arg(number)]; }
        uint* words(uint number) { return (uint*)at(number); }
        ulong* wides(uint number) { return (ulong*)at(number); }
        byte* bytes(uint number) { return (byte*)at(number); }
        bool is_idle() { return (state[0] | state[1]) != 0ul; }

        // Each warp takes a share of the rows and then another one. The first is its own, without asking. So nobody may wait for
        // the shares of others, whose blocks perhaps cannot begin before this one ends. Shares are small, so that rows are done nearly in
        // their order: where rows ask others what they know, as those of a tree do, most ask rows before them, and find them done. There, more
        // shares are worth it for fewer rows too. They are powers of two, so that no two share what memory gives at once.
        own uint shares;
        uint share_size(uint rows, uint each_) {
            var even = rows / (blocks * 8u * each_);
            return even <= 32u ? 32u : even >= 128u ? 256u : 1u << (32u - clz(even - 1u));
        }
        ulong next_share(ulong all_) {
            if (shares == 0u) {
                shares = 1u;
                return (ulong)(block * 8u + warp);
            }
            if (all_ <= (ulong)(blocks * 8u)) { return all_; }
            uint taken = 0u;
            if (lane == 0u) { taken = atomicAdd(counter, 1u); }
            return (ulong)(blocks * 8u) + shuffle(taken, 0u);
        }

        // Tiles are taken in order, so whoever waits for the one before waits for a block that is at work.
        shared uint taken_tile;
        own uint tiles;
        uint next_tile(uint rows, uint size) {
            // There is always a first tile, even if it has no rows.
            var all_ = max((rows + size - 1u) / size, 1u);
            if (all_ == 1u) {
                tiles += 1u;
                return block == 0u && tiles == 1u ? 0u : none;
            }
            sync();
            if (tid == 0u) { taken_tile = tiles > all_ ? none : atomicAdd(counter, 1u); }
            sync();
            var tile = taken_tile;
            tiles = tile + 2u;
            return tile < all_ ? tile : none;
        }

        // How many rows a lane has of a tile. A block waits once for each tile, so large ones are better where every block gets several, and small ones
        // where there would be too few for all blocks.
        uint lines_of(uint rows) {
            var even = rows / (blocks * 128u);
            return even < 12u ? 8u : even < 24u ? 16u : 32u;
        }

        // A tile's status: whether it has its own sum or that of all tiles so far, then the epoch, then 40 bits of the sum.
        const ulong SUM = 0xfffffffffful;
        const ulong EPOCH = 0x3fffff0000000000ul;
        ulong epoch_of(uint step) { return ((state[11] + step) << 40) & EPOCH; }
        ulong chained(ulong* statuses, ulong epoch, uint tile, ulong mine, uint apart) {
            ulong before = 0ul;
            if (tile != 0u) {
                write(statuses + (ulong)tile * apart, 0x4000000000000000ul | epoch | min(mine, SUM));
                ulong other = tile - 1u;
                while (true) {
                    var status_ = read(statuses + other * apart);
                    if ((status_ & EPOCH) != epoch || (status_ >> 62) == 0ul) { continue; }
                    before += status_ & SUM;
                    if ((status_ >> 62) == 2ul) { break; }
                    other -= 1ul;
                }
            }
            write(statuses + (ulong)tile * apart, 0x8000000000000000ul | epoch | min(before + mine, SUM));
            return before;
        }

        // Sums over the lanes of a warp up to each lane, itself included.
        uint warp_sum(uint value) {
            var sum = value;
            for (uint far = 1u; far < 32u; far = far * 2u) {
                var left = shuffle(sum, lane - far);
                if (lane >= far) { sum += left; }
            }
            return sum;
        }
        ulong warp_sum_wide(ulong value) {
            var sum = value;
            for (uint far = 1u; far < 32u; far = far * 2u) {
                var left = shuffle(sum, lane - far);
                if (lane >= far) { sum += left; }
            }
            return sum;
        }

        // The sums of a tile's warps.
        shared uint warp_sums[9];
        shared ulong tile_start;
        uint warps_before(uint sum) {
            if (lane == 0u) { warp_sums[warp] = sum; }
            sync();
            uint before = 0u;
            uint all = 0u;
            for (uint i = 0u; i < 8u; i++) {
                if (i == warp) { before = all; }
                all += warp_sums[i];
            }
            if (tid == 0u) { warp_sums[8] = all; }
            return before;
        }

        uint hash_word(uint hash, uint word) {
            var mixed = (hash ^ word) * 0x9E3779B1u;
            return mixed ^ (mixed >> 15);
        }

        // Where a key belongs among some places. Those with more places are in the same order, so a table gets larger by going over it once.
        uint place_of_key(ulong key, uint places) { return high(hash_word(hash_word(0u, (uint)(key >> 32)), (uint)key), places); }

        // Sums and differences that stop at the limits of their type.
        int add_sat_i32(int a, int b) { return (int)min(max((long)a + (long)b, -2147483648l), 2147483647l); }
        int sub_sat_i32(int a, int b) { return (int)min(max((long)a - (long)b, -2147483648l), 2147483647l); }
        uint add_sat_u32(uint a, uint b) { return a + b < a ? 0xffffffffu : a + b; }
        uint sub_sat_u32(uint a, uint b) { return a < b ? 0u : a - b; }
        long limit_i64(long a) { return a < 0l ? (long)0x8000000000000000ul : 0x7fffffffffffffffl; }
        long add_sat_i64(long a, long b) { var sum = a + b; return ((a ^ sum) & (b ^ sum)) < 0l ? limit_i64(a) : sum; }
        long sub_sat_i64(long a, long b) { var rest = a - b; return ((a ^ b) & (a ^ rest)) < 0l ? limit_i64(a) : rest; }
        ulong add_sat_u64(ulong a, ulong b) { return a + b < a ? 0xfffffffffffffffful : a + b; }
        ulong sub_sat_u64(ulong a, ulong b) { return a < b ? 0ul : a - b; }
        uint rotl32(uint a, uint by) { return (a << (by & 31u)) | (a >> ((0u - by) & 31u)); }
        ulong rotl64(ulong a, uint by) { return (a << (by & 63u)) | (a >> ((0u - by) & 63u)); }

        // The card computes these exactly, but gives another value than .NET for what is not a number.
        double nan_f64(double a, double b) {
            if (a != a) { return as_double(as_ulong(a) | 0x8000000000000ul); }
            if (b != b) { return as_double(as_ulong(b) | 0x8000000000000ul); }
            return as_double(0xfff8000000000000ul);
        }
        double add_f64(double a, double b) { var r = a + b; if (r != r) { r = nan_f64(a, b); } return r; }
        double sub_f64(double a, double b) { var r = a - b; if (r != r) { r = nan_f64(a, b); } return r; }
        double mul_f64(double a, double b) { var r = a * b; if (r != r) { r = nan_f64(a, b); } return r; }
        double div_f64(double a, double b) { var r = a / b; if (r != r) { r = nan_f64(a, b); } return r; }
        float nan_f32(float a, float b) {
            if (a != a) { return as_float(as_uint(a) | 0x400000u); }
            if (b != b) { return as_float(as_uint(b) | 0x400000u); }
            return as_float(0xffc00000u);
        }
        float add_f32(float a, float b) { var r = a + b; if (r != r) { r = nan_f32(a, b); } return r; }
        float sub_f32(float a, float b) { var r = a - b; if (r != r) { r = nan_f32(a, b); } return r; }
        float mul_f32(float a, float b) { var r = a * b; if (r != r) { r = nan_f32(a, b); } return r; }
        float div_f32(float a, float b) { var r = a / b; if (r != r) { r = nan_f32(a, b); } return r; }
        double f64_from_f32(float a) {
            var bits = as_uint(a);
            if (a != a) { return as_double(((ulong)(bits & 0x80000000u) << 32) | 0x7ff8000000000000ul | ((ulong)(bits & 0x7fffffu) << 29)); }
            return (double)a;
        }
        float f32_from_f64(double a) {
            var bits = as_ulong(a);
            if (a != a) { return as_float((uint)(bits >> 32) & 0x80000000u | 0x7fc00000u | (uint)(bits >> 29) & 0x3fffffu); }
            return (float)a;
        }
        long i64_from_f64(double a) { return a != a ? 0l : (long)a; }
        ulong u64_from_f64(double a) { return a != a ? 0ul : (ulong)a; }
        int i32_from_f64(double a) { return a != a ? 0 : (int)a; }
        uint u32_from_f64(double a) { return a != a ? 0u : (uint)a; }

        struct Leb { int size; uint first; uint second; uint third; };
        Leb leb_of(ulong value, bool is_signed) {
            Leb leb;
            uint size = 0u;
            ulong low = 0ul;
            uint high = 0u;
            while (is_signed ? (long)value < -64l || (long)value > 63l : value > 127ul) {
                var part = ((uint)value & 127u) | 128u;
                if (size < 8u) { low = low | ((ulong)part << (8u * size)); } else { high = high | (part << (8u * (size - 8u))); }
                value = is_signed ? (ulong)((long)value >> 7) : value >> 7;
                size++;
            }
            var last = (uint)value & 127u;
            if (size < 8u) { low = low | ((ulong)last << (8u * size)); } else { high = high | (last << (8u * (size - 8u))); }
            leb.size = (int)size + 1;
            leb.first = (uint)low;
            leb.second = (uint)(low >> 32);
            leb.third = high;
            return leb;
        }

        bool is_sampled(int row) {
            var mixed = (uint)row;
            mixed = (mixed ^ (mixed >> 16)) * 0x85EBCA6Bu;
            mixed = (mixed ^ (mixed >> 13)) * 0xC2B2AE35u;
            return ((mixed ^ (mixed >> 16)) & 31u) == 0u;
        }

        """;
}
