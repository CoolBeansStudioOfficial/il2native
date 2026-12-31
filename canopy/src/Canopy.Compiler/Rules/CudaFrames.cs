using Canopy.Cuda;

namespace Canopy.Compiler.Rules;

/// <summary>
/// The frames of CUDA's kernels, in the C that <see cref="CudaText"/> reads. What every kernel of a shape has comes from <see cref="CudaLibrary"/>,
/// as for the device's own commands. <see cref="FrameReader"/> says what places mean.
/// </summary>
static class CudaFrames
{
    /// <summary>What a kernel's variants can be.</summary>
    public static IEnumerable<int> VariantsOf(Role kernel) => kernel switch
    {
        Role.None => [],
        Role.Compact => [2, 6, 12, 13],
        Role.Spread => Enumerable.Range(0, 2 * (int)SpreadForm.Passing),
        Role.Finishing => Enum.GetValues<StateForm>().Select(form => (int)form),
        _ => [0],
    };

    /// <param name="variant">Which of several a kernel needs. What it says depends on the kernel.</param>
    public static string Of(Role kernel, int variant) => (kernel switch
    {
        Role.Apply => Apply,
        Role.Sizes => Sizes,
        Role.Emplace => Emplace,
        Role.Compact => Compact(CudaLibrary.RowsKept(variant)),
        Role.Chain => Chain,
        Role.Links => Links,
        Role.Count => Count,
        Role.Begin => Begin,
        Role.Push => Push,
        Role.Spread => Spread((SpreadForm)variant),
        Role.Finishing => Finishing((StateForm)variant),
        Role.Flow => CudaFlowFrame.Text,

        // The others are not made for this back end.
        _ => "",
    }).TrimEnd('\n') + "\n\0";

    /// <summary>What a kernel begins with: where its columns are, and how many values some of them have.</summary>
    public const string Columns = """
        const uint slots = §slots§u;
        §names§
        §sizes§

        """;

    /// <summary>What a kernel calls. A place in a set holds the whole hash of what it is for, and the row.</summary>
    public const string Called = """
        §for set§
        bool has§#grown§(§for held§§unless first§, §end§uint w§held§§end§) {
            var size = §size slots_of§ / 2u;
            if (size == 0u) { return false; }
            var slots_ = (live ulong*)§slots_of§;
            var hash = §for held§hash_word(§end§0u§for held§, w§held§)§end§;
            var place = hash % size;
            while (true) {
                var other = slots_[place];
                if (other == 0xfffffffffffffffful) { return false; }
                var row = (uint)other;
                if ((uint)(other >> 32) == hash§for held§ && §column§[row] == w§held§§end§) { return true; }
                place += 1u;
                if (place == size) { place = 0u; }
            }
            return false;
        }
        §end§
        §for function§
        §if several§
        struct R§function§ { §for result§§kind§ v§result§; §end§};
        §end§
        §if several§R§function§§else§§for result§§kind§§end§§end§ F§function§(§for parameter§§unless first§, §end§§kind§ §text§§end§) {
            §lines body§
        }
        §end§
        void find_columns() {
            §find names§
            §find sizes§
        }

        """;

    const string Find = "find_columns();";

    /// <summary>Does something for each row. Columns with one value for each may be zero until the body stores something.</summary>
    static readonly string Apply = Columns + Called + """
        void each(uint row) {
            var i = (int)row;
            §for cleared§
            §column§[row] = §if wide§0ul§else§0u§end§;
            §end§
            §lines body§
        }

        """ + CudaLibrary.RowsOf("§rows§", before: Find, shares: "§if atomic§32u§else§4u§end§");

    /// <summary>Counts how many rows each makes, and says at once where those begin. Its script says where the total goes, and where the places are.</summary>
    static readonly string Sizes = Columns + "own uint made;\n" + Called + """
        void each(int i) {
            §lines body§
        }

        """ + CudaLibrary.Chain("§rows§", "made = 0u; each((int)row); return made;", "words(2u)[row] = place;", "state[arg(1u)] = total;", before: Find);

    static readonly string Emplace = Columns + "own uint made;\n" + Called + """
        void make(int i) {
            §lines body§
        }
        void each(uint row) { made = words(0u)[row]; make((int)row); }

        """ + CudaLibrary.RowsOf("§rows§", before: Find);

    /// <summary>
    /// Makes at most one row from each. What it makes is kept in registers until it is known where it goes, so everything is read and
    /// computed once. Where nobody knows how many there will be, there may be room for fewer.
    /// </summary>
    /// <param name="each">How many rows each lane has of a tile.</param>

    /// <summary>
    /// Which owner a row belongs to, among rows of which <c>places</c> says where each owner's begin, with their number after the last: the last
    /// owner that does not begin after the row. A thread's rows rise, so it goes on from where it was, in steps that double, and then halves them
    /// (Bentley and Yao, "An almost optimal algorithm for unbounded searching", 1976; the rows of a tile and of the owners are those of Green, McColl
    /// and Bader, "GPU Merge Path", 2012).
    /// </summary>
    const string Owners = """
        own uint owner_at;
        uint owner_of(uint* places, uint entries, uint row) {
            uint owners = entries - 1u;
            uint low = owner_at;
            if (low >= owners || places[low] > row) { low = 0u; }
            uint step = 1u;
            while (low + step < owners && places[low + step] <= row) {
                low += step;
                step = step * 2u;
            }
            while (step > 1u) {
                step = step / 2u;
                if (low + step < owners && places[low + step] <= row) { low += step; }
            }
            owner_at = low;
            return low;
        }

        """;

    static string Compact(int each) => Columns + Owners + """
        own uint made;
        §for delayed§
        own §kind§ x§delayed§;
        §end§

        """ + Called + """
        void each(int i) {
            §lines body§
        }

        """ + CudaLibrary.Chain(
            "§rows§", "made = 0u; each((int)row); return made;", "if (value != 0u) { §for delayed§if (place < §size column§) { §column§[place] = x§delayed§; } §end§}", "state[arg(1u)] = total;", isFlag: true, each, before: Find,
            keep: j => $"§for delayed§var k{j}_§delayed§ = x§delayed§; §end§", give: j => $"§for delayed§x§delayed§ = k{j}_§delayed§; §end§");

    /// <summary>Makes rows findable by the hash of a key.</summary>
    static readonly string Chain = Columns + Called + """
        void each(uint place) {
            var row = place + (uint)at(1u);
            var i = (int)row;
            §lines body§
            §next§[row] = atomicExchange(&§heads§[§hash§ % §size heads§], row);
        }

        """ + CudaLibrary.RowsOf("at(0u)", before: Find);

    /// <summary>Writes the links of some rows, for shortcuts.</summary>
    static readonly string Links = Columns + CudaShortcuts.StoreLink + Called + """
        void each(uint row) {
            var i = (int)row;
            §lines body§
            store_link(row, (uint)(§from§), (uint)(§to§), §first§, §least§, §most§);
        }

        """ + CudaLibrary.RowsOf("at(0u)", before: Find);

    /// <summary>Goes on with a row of whichever table it is in.</summary>
    const string OverParts = """
        void each(uint number) {
            var row = number;
            §for part§
            if (row < (uint)§rows§) {
                var i = (int)row;
                §lines§
                return;
            }
            row -= (uint)§rows§;
            §end§
        }

        """;

    /// <summary>Counts for each table those rows that its body finds something true of. Every thread counts for itself, and at the end one of each warp adds what all of them found.</summary>
    static readonly string Count = Columns + """
        §for part§
        own uint number§part§;
        §end§

        """ + Called + OverParts + CudaLibrary.RowsOf("§all§", """
        §for part§
        number§part§ = shuffle(warp_sum(number§part§), 31u); if (lane == 0u && number§part§ != 0u) { atomicAdd(&§numbers§[§part§], number§part§); }
        §end§
        """, Find);

    /// <summary>
    /// Marks a row of a fact. A row may have its bit a little before its value is seen. Until then the value is the worst there is, and whoever
    /// reads it goes over the row again once the better one is there.
    /// </summary>
    const string Marks = """
        §for fact§
        void mark§#known§(uint row§if valued§, uint value§end§) {
            if (row >= (uint)§rows§) { return; }
            var bit = 1u << (row & 31u);
            var word = row >> 5;
            §if valued§
            var before = atomic§if least§Min§else§Max§end§(&§words§[row], value);
            var had = (atomicOr(&§known§[word], bit) & bit) != 0u;
            if (had && before §if least§<=§else§>=§end§ value) { return; }
            §else§
            if ((read(&§known§[word]) & bit) != 0u) { return; }
            if ((atomicOr(&§known§[word], bit) & bit) != 0u) { return; }
            §end§
            §if awaited§
            atomicOr(&(phase == 0u ? §other§ : §next§)[word], bit);
            write(§changed§, 1u);
            §end§
        }
        §end§

        """;

    /// <summary>Marks what is so before anything spreads.</summary>
    static readonly string Begin = Columns + "const uint phase = 1u;\n" + Called + Marks + OverParts + CudaLibrary.RowsOf("§all§", before: Find);

    /// <summary>Does one of all that waits for a row.</summary>
    /// <param name="mark">What marks a row at once.</param>
    /// <param name="rest">What comes after all of it.</param>
    static string SpreadTo(string mark, string rest = "") => $$"""
        void spread(uint part, uint row, uint first) {
            var left = first;
            §for fact§
            §if awaited§
            if (part == §fact§u) {
                §for use§
                {
                    §if own§
                    var begin = row;
                    uint count = 1u;
                    §else§
                    var begin = §start§[row];
                    var count = §start§[row + 1u] - begin;
                    §end§
                    if (left < count) {
                        var place = begin + left;
                        §if marks§
                        {{mark}}
                        §else§
                        var i = (int)§if itself§row§else§§members§[place]§end§;
                        §lines§
                        §end§
                        return;
                    }
                    left -= count;
                }
                §end§
                {{rest}}
                return;
            }
            §end§
            §end§
        }

        """;

    const string Degrees = "§for use§§if own§ + 1u§else§ + §start§[row + 1u] - §start§[row]§end§§end§";

    /// <summary>How many shares of 256 rows there are.</summary>
    const string Shares = "§for fact§§if awaited§§unless first§ + §end§((uint)§rows§ + 255u) / 256u§end§§end§";

    /// <summary>
    /// Lets what is new spread, in rounds. Each lane of a warp takes 8 rows of a fact as one byte of bits. A warp lists the new rows that it
    /// finds, and then its lanes share out evenly what waits for all of them. Where only one row waits for what a thread just found, the thread
    /// goes on with that one at once, so a chain does not need a round for each of its steps.
    /// </summary>
    static readonly string Push = Columns + "own uint phase;\nconst ulong nowhere = 0xfffffffffffffffful;\n" + Called + Marks + $$"""
        uint waiting(uint part, uint row) {
            §for fact§
            §if awaited§
            if (part == §fact§u) {
                if (row >= (uint)§rows§) { return 0u; }
                return 0u{{Degrees}};
            }
            §end§
            §end§
            return 0u;
        }
        ulong only(uint part, uint row) {
            §for fact§
            §if awaited§
            if (part == §fact§u) {
                §for use§
                §if marks§
                §if own§
                { var place = row; return ((ulong)§to§u << 32) | §if itself§row§else§§members§[place]§end§; }
                §else§
                { var place = §start§[row]; if (§start§[row + 1u] != place) { return ((ulong)§to§u << 32) | §if itself§row§else§§members§[place]§end§; } }
                §end§
                §else§
                §if own§
                return nowhere;
                §else§
                if (§start§[row + 1u] != §start§[row]) { return nowhere; }
                §end§
                §end§
                §end§
                return nowhere;
            }
            §end§
            §end§
            return nowhere;
        }
        bool fresh(uint part, uint row) {
            var bit = 1u << (row & 31u);
            var word = row >> 5;
            §for fact§
            if (part == §fact§u) {
                if (row >= (uint)§rows§) { return false; }
                if ((read(&§known§[word]) & bit) != 0u) { return false; }
                return (atomicOr(&§known§[word], bit) & bit) == 0u;
            }
            §end§
            return false;
        }
        void enlist(uint part, uint row) {
            var bit = 1u << (row & 31u);
            var word = row >> 5;
            §for fact§
            §if awaited§
            if (part == §fact§u) { atomicOr(&(phase == 0u ? §other§ : §next§)[word], bit); }
            §end§
            §end§
            write(§changed§, 1u);
        }
        void chase(uint first_part, uint first_row) {
            var part = first_part;
            var row = first_row;
            for (uint step = 0u; ; step++) {
                if (!fresh(part, row)) { return; }
                var count = waiting(part, row);
                if (count == 0u) { return; }
                if (count > 1u || step == 4095u) { break; }
                var next = only(part, row);
                if (next == nowhere) { break; }
                part = (uint)(next >> 32);
                row = (uint)next;
            }
            enlist(part, row);
        }

        """ + SpreadTo("chase(§to§u, §if itself§row§else§§members§[place]§end§);") + $$"""
        // For each warp: rows that something waits for, of which fact, and how much waits for those before.
        shared uint listed[2048];
        shared uint parts[2048];
        shared uint starts[2048];

        // A row that very many wait for is a job that every warp helps with: the row and its part, then how many wait, and in
        // a number of its own which of them are taken. Its epoch says that it is there.
        void offer(uint number, ulong epoch, uint part, uint row, uint degree) {
            var job = wides(2u) + 2u * number;
            job[0] = ((ulong)(degree | (part << 28)) << 32) | row;
            release(job + 1, epoch);
        }
        void help(ulong epoch) {
            var jobs = wides(2u);
            var count = lane == 0u ? min(read(counter + 1), {{CudaLibrary.MostJobs}}u) : 0u;
            count = shuffle(count, 0u);
            for (uint i = 0u; i < count; i++) {
                var job = jobs + 2u * i;
                while (true) {
                    ulong taken = 0ul;
                    ulong what = 0ul;
                    if (lane == 0u) {
                        taken = acquire(job + 1);
                        what = job[0];
                        if ((taken & EPOCH) == epoch && (uint)taken < ((uint)(what >> 32) & 0xfffffffu)) { taken = atomicAdd(job + 1, 256ul); }
                    }
                    taken = shuffle(taken, 0u);
                    what = shuffle(what, 0u);
                    var degree = (uint)(what >> 32) & 0xfffffffu;
                    if ((taken & EPOCH) != epoch || (uint)taken >= degree) { break; }
                    for (uint at_ = (uint)taken + lane; at_ < min((uint)taken + 256u, degree); at_ += 32u) { spread((uint)(what >> 60), (uint)what, at_); }
                    any(true);
                }
            }
        }
        kernel(256) {
            var all_ = {{Shares}};
            if (is_idle()) { all_ = 0u; }
            phase = arg(1u);
            find_columns();
            var epoch = epoch_of(arg(0u));
            var list = warp * 256u;
            var before = (1u << lane) - 1u;
            var is_over = false;
            uint part = none;
            uint word = 0u;
            uint bits = 0u;
            while (true) {
                uint count = 0u;
                uint total = 0u;

                // A warp gathers rows until its list is nearly full or there are no more.
                while (count <= 224u) {
                    if (!any(bits != 0u)) {
                        if (is_over) { break; }
                        var number = next_share((ulong)all_);
                        if (number >= (ulong)all_) {
                            is_over = true;
                            break;
                        }

                        // The rows of every fact are taken 256 at a time, as bytes of bits, so all lanes of a warp are always at the same fact.
                        var share = (uint)number;
                        part = none;
                        §for fact§
                        §if awaited§
                        if (part == none) {
                            var rows = (uint)§rows§;
                            var own_ = (rows + 255u) / 256u;
                            if (share < own_) {
                                part = §fact§u;
                                var next = (byte*)(phase == 1u ? §other§ : §next§);
                                word = share * 32u + lane;
                                if (word < (rows + 7u) / 8u) {
                                    bits = next[word];
                                    if (bits != 0u) { next[word] = 0u; }
                                }
                            } else { share -= own_; }
                        }
                        §end§
                        §end§
                        continue;
                    }
                    uint row = 0u;
                    uint degree = 0u;
                    if (bits != 0u) {
                        row = word * 8u + ctz(bits);
                        bits = bits & (bits - 1u);
                        degree = waiting(part, row);
                        if (degree >= {{CudaLibrary.LargeJob}}u && degree < 0x10000000u && part < 16u) {
                            var number = atomicAdd(counter + 1, 1u);
                            if (number < {{CudaLibrary.MostJobs}}u) {
                                offer(number, epoch, part, row, degree);
                                degree = 0u;
                            }
                        }
                    }
                    var mask = ballot(degree != 0u);
                    var sum = warp_sum(degree);
                    if (degree != 0u) {
                        var at_ = list + count + popc(mask & before);
                        listed[at_] = row;
                        parts[at_] = part;
                        starts[at_] = total + sum - degree;
                    }
                    count += popc(mask);
                    total += shuffle(sum, 31u);
                }
                if (count == 0u) {
                    // Other warps may still find more, but whoever does helps with it to the end.
                    help(epoch);
                    break;
                }
                any(true);

                // Each lane takes every 32nd of what waits, and none waits for another.
                for (uint mine = lane; mine < total; mine += 32u) {
                    uint low = 0u;
                    for (uint step = 128u; step > 0u; step = step / 2u) {
                        if (low + step < count) { if (starts[list + low + step] <= mine) { low += step; } }
                    }
                    spread(parts[list + low], listed[list + low], mine - starts[list + low]);
                }
                any(true);
            }
        }
        """;

    /// <summary>The key of a row in the queue: the word of its value, the smaller the sooner.</summary>
    const string Key = "§unless least§~§end§read(&§words§[row])";

    /// <summary>
    /// Lets what is new spread without rounds: new rows, and those with a better value, go through a queue until nothing is left.
    /// </summary>
    /// <remarks>
    /// A value that is the worst there can be says nothing about whether the row is known, but any other says that it is. The bits of what is new
    /// say which rows are in the queue. A row whose value gets better while it is there is taken out with the better one, because the bit is taken
    /// away first and the value read after that.
    /// </remarks>
    static string Spread(SpreadForm form)
    {
        var (isRing, isPassing) = (form.HasFlag(SpreadForm.Ring), form.HasFlag(SpreadForm.Passing));
        var ordered = """
            void began(uint entry) {
                var row = entry & 0xfffffffu;
                var bit = 1u << (row & 31u);
                var word = row >> 5;
                §for fact§
                §if awaited§
                §if valued§
                if (entry >> 28 == §fact§u) {
                    atomicAndOrdered(&§next§[word], ~bit);
                    if ((read(&§other§[word]) & bit) != 0u) { atomicAndOrdered(&§other§[word], ~bit); }
                }
                §end§
                §end§
                §end§
            }
            uint key_of(uint entry) {
                var row = entry & 0xfffffffu;
                §for fact§
                §if awaited§
                §if valued§
                if (entry >> 28 == §fact§u) { return KEY; }
                §end§
                §end§
                §end§
                return 0u;
            }
            bool is_due(uint part, uint row) {
                var bit = 1u << (row & 31u);
                var word = row >> 5;
                §for fact§
                §if awaited§
                §if valued§
                if (part == §fact§u) {
                    var own = KEY;
                    if (is_far(own)) {
                        stays_far(own);
                        return false;
                    }
                    atomicAndOrdered(&§other§[word], ~bit);
                    return (atomicOrOrdered(&§next§[word], bit) & bit) == 0u;
                }
                §end§
                §end§
                §end§
                return false;
            }

            """.Replace("KEY", Key);

        // Where the numbers of the first rows of each fact are in the script.
        const string FirstRow = "(uint)state[arg(11u + §passing§u + §fact§u)]";
        var shortcuts = CudaShortcuts.Along("8u + §passing§u", $$"""
                §for fact§
                §if awaited§
                if (to - {{FirstRow}} < (uint)§rows§) { mark§#known§(to - {{FirstRow}}§if valued§, §unless least§~§end§word§end§); return; }
                §end§
                §end§
            """);
        var seeds = $$"""
            var part = none;
            uint bits = 0u;
            §for fact§
            §if awaited§
            if (part == none) {
                var rows = (uint)§rows§;
                var own_ = (rows + 255u) / 256u;
                if (share < own_) {
                    part = §fact§u;
                    if (share * 32u + lane < (rows + 7u) / 8u) { bits = {{(isRing ? "phase == 0u ? " : "")}}((byte*)§next§)[share * 32u + lane]{{(isRing ? " : §if valued§((byte*)§other§)[share * 32u + lane]§else§0u§end§" : "")}}; }
                } else { share -= own_; }
            }
            §end§
            §end§
            {{(isRing ? "if (phase != 0u) { for (uint i = 0u; i < 8u; i++) { if ((bits >> i & 1u) != 0u) { if (!is_due(part, share * 256u + lane * 8u + i)) { bits = bits & ~(1u << i); } } } }" : "")}}

            """ + CudaLibrary.ListBits;
        return Columns + Called + """
            §for fact§
            void mark§#known§(uint row§if valued§, uint value§end§) {
                if (row >= (uint)§rows§) { return; }
                var bit = 1u << (row & 31u);
                var word = row >> 5;
                §if valued§
                var best = read(&§words§[row]);
                if (best §if least§<=§else§>=§end§ value && best != §if least§none§else§0u§end§) { return; }
                best = atomic§if least§Min§else§Max§end§(&§words§[row], value);
                var had = best != §if least§none§else§0u§end§;
                if (had) { if (best §if least§<=§else§>=§end§ value) { return; } } else { if ((atomicOr(&§known§[word], bit) & bit) != 0u && best §if least§<=§else§>=§end§ value) { return; } }
                §if awaited§
                if (had) { atomicAdd(&agains[warp], 1u); }
                if (is_far(§unless least§~§end§value)) {
                    atomicOrOrdered(&§other§[word], bit);
                    stays_far(§unless least§~§end§value);
                    return;
                }
                if ((atomicOrOrdered(&§next§[word], bit) & bit) == 0u) { found((§fact§u << 28) | row); }
                §end§
                §else§
                if ((read(&§known§[word]) & bit) != 0u) { return; }
                if ((atomicOr(&§known§[word], bit) & bit) != 0u) { return; }
                §if awaited§
                found((§fact§u << 28) | row);
                §end§
                §end§
            }
            §end§

            """ + (isPassing ? shortcuts : "") + $$"""
            uint waiting(uint part, uint row) {
                §for fact§
                §if awaited§
                if (part == §fact§u) { return {{(isPassing ? "shortcuts_of(§fact§u, row)" : "0u")}}{{Degrees}}; }
                §end§
                §end§
                return 0u;
            }

            """ + SpreadTo("mark§#target§(§if itself§row§else§§members§[place]§end§);", isPassing ? $"go_far(§fact§u, row, left, §if valued§{Key}§else§0u§end§);" : "") + (isRing ? ordered : "")
            + CudaLibrary.Queue(Shares, seeds, form.HasFlag(SpreadForm.Fences), isPassing ? $"{Find} find_shortcuts();" : Find, isRing, stop: form.HasFlag(SpreadForm.Stops) ? 5 : -1,
                chains: isPassing ? CudaShortcuts.HasChains("§facts§", "§for fact§§if awaited§if (part == §fact§u) { rows = (uint)§rows§; } §end§§end§") : "");
    }

    // The general form. A row is a map: from each state to the next one, with what it adds to each total. A few states have statements of their
    // own. For more there is one filler, which is the one that a loop is at.

    /// <summary>Does something for each state.</summary>
    static string ForStates(string text) => "§for case§§if many§for (uint k = 0u; k < §states§u; k++) §end§{ " + text + " }§end§";

    /// <summary>
    /// How maps are kept, combined and made. Where each state goes is four bits of one number if there are few, so that lanes hand it over at once.
    /// What needs 64 bits comes first, so that nothing is lost between.
    /// </summary>
    /// <param name="Word">The type of that number, or nothing.</param>
    sealed record MapText(string Word)
    {
        bool IsPacked => Word.Length > 0;

        bool IsWide => Word == "ulong";

        string Next(string map, string k) => IsPacked ? $"((uint)({map}.s >> (4u * {k})) & 15u)" : $"{map}.s[{k}]";

        string Keep(string k, string value) => IsPacked ? $"next_ = next_ | (({Word})({value}) << (4u * {k}));" : $"result.s[{k}] = {value};";

        string Begin => IsPacked ? $"{Word} next_ = {(IsWide ? "0ul" : "0u")};" : "";

        string End => IsPacked ? "result.s = next_;" : "";

        static string Totals(string length) => $"§for total§§if wide§ulong a§total§{length}; §end§§end§§for total§§unless wide§uint a§total§{length}; §end§§end§";

        /// <summary>Doing one map after another is associative.</summary>
        public string Maps => $$"""
            struct Carried { {{Totals("")}}uint s; };
            struct Map { {{(IsWide ? "ulong s; " : "")}}{{Totals("[§states§]")}}{{(IsWide ? "" : IsPacked ? "uint s; " : "uint s[§states§]; ")}}};
            struct Tile { Map map; Carried so_far; };
            shared Map maps[8];
            shared Carried carried_in;
            Carried after(Carried before, Map map) {
                Carried result;
                result.s = {{Next("map", "before.s")}};
                §for total§result.a§total§ = before.a§total§ + map.a§total§[before.s]; §end§
                return result;
            }
            Map both(Map first, Map second) {
                Map result;
                {{Begin}}
                {{ForStates($"var s = {Next("first", "§at§")}; {Keep("§at§", Next("second", "s"))} §for total§result.a§total§[§at§] = first.a§total§[§at§] + second.a§total§[s]; §end§")}}
                {{End}}
                return result;
            }
            Map nothing() {
                Map result;
                {{(IsWide ? "result.s = 0xfedcba9876543210ul;" : IsPacked ? "result.s = 0x76543210u;" : ForStates("result.s[§at§] = §at§;"))}}
                return result;
            }

            """;

        /// <summary>What a row does, and the rows of one lane as one map.</summary>
        public string Advancing => $$"""
            uint first_state() {
                int i = 0;
                §lines start§
                return (uint)§first§;
            }
            Carried advance(uint row, uint state_) {
                var i = (int)row;
                var s = (int)state_;
                §lines fold§
                Carried result_;
                {{Returned.Replace("RESULT", "moved")}}
                return result_;
            }
            Map rows_of(uint first, uint rows) {
                var result = nothing();
                for (uint row = first; row < min(first + {{Fold.CudaRowsInLane}}u, rows); row++) {
                    {{Begin}}
                    {{ForStates($"var step = advance(row, {Next("result", "§at§")}); {Keep("§at§", "step.s")} §for total§result.a§total§[§at§] += step.a§total§; §end§")}}
                    {{End}}
                }
                return result;
            }

            """;
    }

    const string Returned = "result_.s = (uint)§RESULT§; §for total§result_.a§total§ = (§if wide§ulong§else§uint§end§)§RESULT§; §end§";

    /// <summary>Makes a row's results too.</summary>
    static readonly string Making = $$"""
        Carried finish(uint row, Carried before) {
            var i = (int)row;
            var s = (int)before.s;
            §for total§var sum§total§ = (§if wide§long§else§int§end§)before.a§total§; §end§
            §lines body§
            Carried result_;
            {{Returned.Replace("RESULT", "made")}}
            return result_;
        }

        """;

    /// <summary>Gives a tile's map, and waits for what the tiles before it carry to it.</summary>
    const string Arrive = """
        Carried arrive(uint tile, Map map, bool is_last) {
            var tiles = (Tile*)at(1u);
            var epoch = epoch_of(arg(0u));
            Carried before;
            if (tile == 0u) {
                before.s = first_state();
            } else {
                tiles[tile].map = map;
                release(&status[tile], 0x4000000000000000ul | epoch);
                var between = nothing();
                var other = tile - 1u;
                while (true) {
                    var status_ = acquire(&status[other]);
                    if ((status_ & EPOCH) != epoch || (status_ >> 62) == 0ul) { continue; }
                    if ((status_ >> 62) == 2ul) {
                        before = after(tiles[other].so_far, between);
                        break;
                    }
                    between = both(tiles[other].map, between);
                    other -= 1u;
                }
            }
            var so_far = after(before, map);
            tiles[tile].so_far = so_far;
            release(&status[tile], 0x8000000000000000ul | epoch);
            §for counted§
            if (is_last) { state[arg(§script§u)] = so_far.a§by§; }
            §end§
            return before;
        }

        """;

    /// <summary>
    /// The general form in one pass over the rows. The lanes of a warp combine their maps in registers, each lane learns what the lanes before it do
    /// together and each warp what the warps before it do, and each tile waits for what is carried to it from the one before. Where a total decides the
    /// places of results, they have whatever is free. If that is too little, the pass says how many there are, and is made once more with exactly
    /// that room. So a result is stored only where its columns have room, and the last tile says the totals in any case.
    /// </summary>
    static string Finishing(StateForm form)
    {
        var maps = new MapText(form switch { StateForm.Word or >= StateForm.One => "uint", StateForm.Wide => "ulong", _ => "" });
        return (form is StateForm.DelayedLittle or StateForm.DelayedOne ? $"const uint {PtxWriter.MostRegisters} = 40u;\nconst uint {PtxWriter.MostRegistersFar} = 48u;\n" : "") + Columns + Called + maps.Maps + maps.Advancing + Making + (form >= StateForm.One ? Counting(form switch { StateForm.DelayedOne => 16, StateForm.DelayedLittle or StateForm.DelayedMany => 8, StateForm.Delayed => 4, StateForm.DelayedFew => 2, _ => 0 }, form == StateForm.DelayedOne ? 128 : 0) : Arrive + $$"""
            kernel(256) {
                if (is_idle()) { return; }
                var rows = (uint)§rows§;
                find_columns();
                while (true) {
                    var tile = next_tile(rows, {{256 * Fold.CudaRowsInLane}}u);
                    if (tile == none) { break; }
                    var first = tile * {{256 * Fold.CudaRowsInLane}}u;
                    var row = first + tid * {{Fold.CudaRowsInLane}}u;
                    var map = rows_of(row, rows);
                    for (uint far = 1u; far < 32u; far = far * 2u) {
                        var left = shuffle(map, lane - far);
                        if (lane >= far) { map = both(left, map); }
                    }
                    if (lane == 31u) { maps[warp] = map; }
                    var before = shuffle(map, lane - 1u);
                    if (lane == 0u) { before = nothing(); }
                    sync();
                    if (tid == 0u) {
                        var all_ = maps[0];
                        for (uint i = 1u; i < 8u; i++) { all_ = both(all_, maps[i]); }
                        carried_in = arrive(tile, all_, first + {{256 * Fold.CudaRowsInLane}}u >= rows);
                    }
                    sync();
                    var carried = carried_in;
                    for (uint i = 0u; i < warp; i++) { carried = after(carried, maps[i]); }
                    carried = after(carried, before);
                    for (uint i = row; i < min(row + {{Fold.CudaRowsInLane}}u, rows); i++) {
                        var step = finish(i, carried);
                        carried.s = step.s;
                        §for total§carried.a§total§ += step.a§total§; §end§
                    }
                }
            }
            """);
    }

    /// <summary>
    /// The pass where nothing is carried but how many rows have each result. Then a bit for each row says what it adds, and one operation counts those
    /// of a warp. The lanes of a warp have rows next to each other, so that they read and write together. The status of a tile has a number for each
    /// result, and each is waited for by a thread of a warp of its own, as long as there are so many: threads of one warp would wait one after another.
    /// </summary>
    /// <param name="delayed">How many rows a lane has of a tile if what they make waits in registers, or zero if each row is looked at again.</param>
    /// <param name="fewer">How many threads a block has where rows are many, if it is not always 256. The rows of a lane are more then, so that a tile has as many.</param>
    static string Counting(int delayed, int fewer = 0)
    {
        var most = delayed > 0 ? delayed : Fold.CudaRowsInLane;

        // The rows of a lane in a block of 256 threads.
        var usual = fewer > 0 ? most * fewer / 256 : most;
        return (fewer > 0 ? $"const uint {PtxWriter.FewerThreads} = {fewer}u;\n" : "") + $$"""
        §for total§
        shared uint sums§total§[8];
        shared ulong start§total§;
        §end§
        §for delayed§
        own §kind§ x§delayed§;
        §end§
        kernel(256) {
            if (is_idle()) { return; }
            var rows = (uint)§rows§;
            var epoch = epoch_of(arg(0u));
            find_columns();
            {{(fewer > 0 ? $"if (threads == {fewer}u) {{\n{Tiles(most, fewer)}}} else {{\n{Tiles(usual, 256)}}}" : Tiles(usual, 256))}}
        }
        """;

        // Each size of blocks has a loop of its own. One loop for both took 5 % longer for a million rows.
        string Tiles(int each, int threads) => $$"""
            while (true) {
                var tile = next_tile(rows, {{threads * each}}u);
                if (tile == none) { break; }
                var first = tile * {{threads * each}}u;
                var row = first + warp * {{32 * each}}u + lane;
                var lines = row - lane < rows ? min((rows - (row - lane) + 31u) / 32u, {{each}}u) : 0u;
                §for total§uint has§total§ = 0u; uint sum§total§ = 0u; §end§
                {{(delayed > 0 ? Kept(each) : LookedAt)}}
                if (lane == 0u) { §for total§sums§total§[warp] = sum§total§; §end§ }
                sync();
                Carried carried;
                carried.s = 0u;
                §for total§
                uint all§total§ = 0u;
                carried.a§total§ = 0u;
                for (uint i = 0u; i < {{threads / 32}}u; i++) {
                    if (i == warp) { carried.a§total§ = all§total§; }
                    all§total§ += sums§total§[i];
                }
                if (tid == §total§u % {{threads / 32}}u * 32u + §total§u / {{threads / 32}}u) { start§total§ = chained(status + §total§u, epoch, tile, (ulong)all§total§, §threads§u); }
                §end§
                sync();
                if (tid == 0u && first + {{threads * each}}u >= rows) {
                    §for counted§state[arg(§script§u)] = start§by§ + all§by§; §end§
                }
                §for total§carried.a§total§ += (uint)start§total§; §end§
                {{(delayed > 0 ? Put(each) : LookedAtAgain)}}
            }

        """;

        static string Kept(int each) => "Carried zero_; zero_.s = 0u; §for total§zero_.a§total§ = 0u; §end§\n" + CudaLibrary.Each(each, j => $$"""
            §for delayed§§if itself§§else§§kind§ k{{j}}_§delayed§ = 0u; §end§§end§
            if (row + {{32 * j}}u < rows) {
                var step{{j}} = finish(row + {{32 * j}}u, zero_);
                §for total§if (step{{j}}.a§total§ != 0u) { has§total§ = has§total§ | {{1u << j}}u; } §end§
                §for delayed§§if itself§§else§k{{j}}_§delayed§ = x§delayed§; §end§§end§
            }
            §for total§sum§total§ += popc(ballot((has§total§ & {{1u << j}}u) != 0u)); §end§

            """);

        static string Put(int each) => CudaLibrary.Each(each, j => $$"""
            {
                §for total§var mask§total§ = ballot((has§total§ & {{1u << j}}u) != 0u); var place§total§ = carried.a§total§ + popc(mask§total§ & ((1u << lane) - 1u)); carried.a§total§ += popc(mask§total§); §end§
                §for delayed§if ((has§by§ & {{1u << j}}u) != 0u && place§by§ < §size column§) { §column§[place§by§] = §if itself§row + {{32 * j}}u§else§k{{j}}_§delayed§§end§; } §end§
            }

            """);
    }

    static readonly string LookedAt = $$"""
        for (uint j = 0u; j < lines; j++) {
                    if (row + 32u * j < rows) {
                        var step = advance(row + 32u * j, 0u);
                        §for total§if (step.a§total§ != 0u) { has§total§ = has§total§ | (1u << j); } §end§
                    }
                    §for total§sum§total§ += popc(ballot((has§total§ >> j & 1u) != 0u)); §end§
                }
        """;

    const string LookedAtAgain = """
        for (uint j = 0u; j < lines; j++) {
                    var own_ = carried;
                    §for total§{ var mask = ballot((has§total§ >> j & 1u) != 0u); own_.a§total§ += popc(mask & ((1u << lane) - 1u)); carried.a§total§ += popc(mask); } §end§
                    if (row + 32u * j < rows) { finish(row + 32u * j, own_); }
                }
        """;
}

/// <summary>
/// How a map says where each state goes: a number for each, or four bits for each of one number with 32 bits or 64. If there is one state, and rows
/// are only counted, there is nothing to say. If moreover what they make fits in registers, a lane has many, some or few rows of a tile. If it is little,
/// the kernel has few registers, so that more tiles are gone over at a time: a filter of 100 M rows with a value for each took 2.00 ms and not 2.13 on an
/// RTX 4070 SUPER with 48, and 2.22 with 32 (2026-12-28). If it is one word, blocks of half as many threads have twice as many rows for each where
/// rows are many, which took 1.84. A compiler takes as many registers as it may, so the other blocks may have 40, which are enough for them, and of which one more block has room. For 10,000 rows such blocks take 1 to 2 us longer (2026-12-30), and where each thread waits for what it reads at another row, 8 % for 10 M.
/// </summary>
enum StateForm { Each, Word, Wide, One, DelayedMany, Delayed, DelayedFew, DelayedLittle, DelayedOne }

/// <summary>What a kernel needs in which facts spread without rounds.</summary>
[Flags]
enum SpreadForm
{
    None = 0,

    /// <summary>Two rows that need each other may become known at the same time. Whoever comes later in the order of all fences sees both.</summary>
    Fences = 1,

    /// <summary>Facts have values, so a row may be found again.</summary>
    Ring = 2,

    /// <summary>It may stop where little comes of a whole while.</summary>
    Stops = 4,

    /// <summary>It goes along shortcuts.</summary>
    Passing = 8,
}
