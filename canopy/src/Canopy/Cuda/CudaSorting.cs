namespace Canopy.Cuda;

/// <summary>
/// The kernel that sorts rows by their words. All of a row's words are one long number, in which each word has only as many bits as
/// its values need above the least of them. Its last 32 bits are sorted by first, then those before them, and so on, 8 bits at a time
/// (Adinets and Merrill, "Onesweep", 2022).
/// </summary>
/// <remarks>
/// One launch does everything, because a launch takes longer than a pass over a few thousand rows. If the rows fit in one block, that
/// sorts them alone. Otherwise all blocks go through the same phases, and each waits for the end of one before it goes on. What a phase
/// has to do is taken in parts by blocks that have begun, so nobody waits for one that perhaps cannot begin yet, and one that
/// comes late finds that the phases before are over. More blocks are launched than there is room for, and since none ends before the
/// others, those begin when all is done and only have to notice it. That relies on a block that has begun going on whatever others do.
/// </remarks>
static class CudaSorting
{
    /// <summary>How many rows a block takes at a time, and the most that one sorts alone.</summary>
    public const int RowsInBlock = 256 * Each;

    const int Each = 12;

    /// <summary>The most words that a block has room for.</summary>
    public const int MostWords = 64;

    /// <summary>How many phases a sort by so many words has at most: to begin, to find ranges, for each 32 bits to count digits, to plan and to move rows four times, and to say that all is done.</summary>
    public static int PhasesFor(int words) => 3 + 6 * words;

    /// <summary>How many numbers in the state it needs for that: where the rows are in the end, what is known of their order, the range of each word, which digits differ, and whether the keys are there.</summary>
    public static int NumbersFor(int words) => 4 + 6 * words;

    /// <summary>
    /// The number that says whether the keys of the rows are there in their order: the last 32 bits of the numbers that are sorted by first,
    /// which for a single word is all of it. They are not if the rows were in order already, or one block sorted them.
    /// </summary>
    public static int KeysAreThere(int words) => 3 + 6 * words;

    /// <summary>The number that says what the least of a word is.</summary>
    public static int LeastOf(int word) => 3 + 2 * word;

    /// <summary>In place of whether anybody reads the keys: they are read, and are only in the order of their highest bits.</summary>
    public const int OnlyRegions = 2;

    /// <summary>How many rows each thread reads at once where a phase does little else. Fewer blocks fit on the card than of a small kernel, and this keeps memory as busy.</summary>
    const int Together = 8;

    /// <summary>
    /// Makes <c>k0</c>, <c>k1</c> and so on, which are zero: the 32 bits before the last <c>part</c> ones of the numbers of <c>from0</c>, <c>from1</c> and
    /// so on. All of a lane's rows are read before any is waited for.
    /// </summary>
    /// <param name="key">What they are called.</param>
    /// <param name="part">How many bits come after them.</param>
    static string KeysOf(int each, string key = "k", string part = "part") => $$"""
        uint {{key}}_after = 0u;
        for (uint i = arg(8u); i > 0u && {{key}}_after < {{part}} + 32u; i = i - 1u) {
            var size_ = size_of(i - 1u);
            if (size_ != 0u && {{key}}_after + size_ > {{part}}) {
                var column = column_of(i - 1u);
                var wide = min(half_of(i - 1u), 1u);
                var turn = turn_of(i - 1u);
                var low = low_of(i - 1u);
                var left = {{key}}_after >= {{part}} ? {{key}}_after - {{part}} : 0u;
                var right = {{key}}_after >= {{part}} ? 0u : {{part}} - {{key}}_after;
                {{CudaLibrary.Each(each, j => $"var word{j} = column[from{j} << wide] ^ turn;\n")}}
                {{CudaLibrary.Each(each, j => $"{key}{j} = {key}{j} | (((word{j} - low) << left) >> right);\n")}}
            }
            {{key}}_after += size_;
        }
        """;

    static string NoKeys(int each, string key = "k") => CudaLibrary.Each(each, j => $"uint {key}{j} = 0u;\n");

    /// <summary>Where a warp counts the digit of a lane's row.</summary>
    static string DigitOf(int j) => $"warp * 256u + ((k{j} >> shift) & 255u)";

    /// <summary>
    /// Finds the place of each row of a block among those of its warp with the same digit, then how many rows of each warp have which
    /// digit, and where those begin in the block. Each thread ends with the number of rows of one digit, <c>mine</c>, and where they begin,
    /// <c>place</c>.
    /// </summary>
    /// <param name="isThere">Whether a lane has so many rows, if it may have fewer.</param>
    /// <param name="load">What reads the key of a lane's row. If each is read just before it is needed, that takes less time than reading all of them first.</param>
    static string Rank(int each, Func<int, string>? isThere = null, Func<int, string>? load = null) => $$"""
        for (uint i = tid; i < 2048u; i += 256u) { counts[i] = 0u; }
        sync();
        var before = (1u << lane) - 1u;
        {{CudaLibrary.Each(each, j => $$"""
            {{load?.Invoke(j)}}
            uint r{{j}} = 0u;
            {{(isThere is null ? "" : $"if ({isThere(j)}) {{")}}
                var digit{{j}} = {{DigitOf(j)}};
                var same{{j}} = same_digit(digit{{j}});
                var last{{j}} = 31u - clz(same{{j}});
                if (lane == last{{j}}) { r{{j}} = atomicAdd(&counts[digit{{j}}], popc(same{{j}})); }
                r{{j}} = shuffle(r{{j}}, last{{j}}) + popc(same{{j}} & before);
            {{(isThere is null ? "" : "}")}}

            """)}}
        sync();
        uint mine = 0u;
        for (uint i = tid; i < 2048u; i += 256u) {
            var number = counts[i];
            counts[i] = mine;
            mine += number;
        }
        sync();
        var sum = warp_sum(mine);
        var place = sum - mine + warps_before(shuffle(sum, 31u));
        for (uint i = tid; i < 2048u; i += 256u) { counts[i] += place; }
        """;

    /// <summary>
    /// Its part of an epoch, rows, order, other order, keys, other keys, how often each digit occurs, for two parts, then its numbers
    /// in the state, how many words, whether anybody reads the keys in the end, two places for the next 32 bits of each row and where the state says that they are
    /// there, or three zeros, then words, for each which bits are turned around in it, and for each which half of a column with
    /// 64 bits it is, or 0. If whether anybody reads the keys is <see cref="OnlyRegions"/>, there is one word, and rows are only
    /// put together by its highest 8 bits. Then neither the order nor the keys have a place at first, and if the rows are in order already, nothing is written. In place of the
    /// first of the two places it is told that of a column then, or 0: what each row has there is moved, and not which row it is.
    /// </summary>
    static string SortBy(bool carries) => $$"""
        const uint WORDS = 13u;

        // Which bits are turned around in a word before it is compared, and where it is: its column, or every second place of one with 64 bits.
        uint turn_of(uint i) { return arg(WORDS + arg(8u) + i); }
        uint half_of(uint i) { return arg(WORDS + 2u * arg(8u) + i); }
        uint* column_of(uint i) { return words(WORDS + i) + (half_of(i) >> 1); }
        uint word_of(uint i, uint row) { return column_of(i)[row << min(half_of(i), 1u)] ^ turn_of(i); }

        // As many as let three blocks be on a processor of the card at a time. The driver took 128, and 136 where keys are carried, and then two were there and one.
        // Ranks of 100 M keys of 64 bits took 70.9 ms on an RTX 4070 SUPER without a limit, 59.1 with one of 128 or 96, 58.5 with 80, 65.0 with 64 and 68.3 with 48.
        const uint {{PtxWriter.MostRegisters}} = 80u;
        shared uint counts[2048];
        shared uint items[{{RowsInBlock}}];
        shared uint starts[256];
        shared uint lows[{{MostWords}}];
        shared uint sizes[{{MostWords}}];

        // Where the rows and keys that a pass reads are and where it writes them, where the rows of digits begin, and its epoch. They are looked up
        // once for each pass, because one lookup waits for another, and near by one copy is enough for a block.
        shared ulong places[8];
        uint* place_of(uint which) { return (uint*)places[which]; }

        // Numbers in the state: whether rows ended in the others, whether any are not in order, whether ranges need not be found, then the
        // least and the largest of each word, and for each digit whether it differs.
        uint range(uint i) { return arg(7u) + 3u + 2u * i; }
        uint differs(uint part, uint digit) { return arg(7u) + 3u + 2u * arg(8u) + part / 8u + digit; }
        uint low_of(uint i) {
            if (arg(8u) <= {{MostWords}}u) { return lows[i]; }
            return (uint)state[range(i)];
        }
        uint size_of(uint i) {
            if (arg(8u) <= {{MostWords}}u) { return sizes[i]; }
            return 32u - clz((uint)state[range(i) + 1u] - (uint)state[range(i)]);
        }

        uint size_of_number() {
            uint size = 0u;
            for (uint i = 0u; i < arg(8u); i++) { size += size_of(i); }
            return size;
        }

        // How often each digit of a part occurs. What the part before it needed is not touched until that is over.
        uint* digits_of(uint part) { return words(6u) + 1024u * (part / 32u & 1u); }

        // Which lanes have the same digit. One vote for each of its bits takes less time than match(), which goes on as long as there are other digits.
        uint same_digit(uint digit) {
            var same = none;
            {{string.Concat(Enumerable.Range(0, 8).Select(bit => $"same = same & (ballot((digit >> {bit} & 1u) != 0u) ^ ((digit >> {bit} & 1u) - 1u));\n"))}}
            return same;
        }

        // What a phase has to do is taken by blocks, and whoever is done waits until all of it is. A block sees what others wrote before that.
        uint take(uint phase, uint all_) {
            sync();
            if (tid == 0u) { taken_tile = atomicAdd(&counter[2u * phase], 1u); }
            sync();
            return taken_tile < all_ ? taken_tile : none;
        }
        void finish(uint phase, uint done, uint all_) {
            sync();
            if (tid == 0u) {
                fence();
                if (done != 0u) { atomicAdd(&counter[2u * phase + 1u], done); }
                while (read(&counter[2u * phase + 1u]) < all_) { pause(400u); }
                fence();
            }
            sync();
        }

        // Says how many rows of this tile have the thread's digit, for the tiles after it.
        void announce(uint tile, uint mine) {
            var known = tile == 0u ? 0x8000000000000000ul : 0x4000000000000000ul | (1ul << 32);
            write(status + tid + (ulong)tile * 256ul, known | places[5] | mine);
        }

        // How many rows of the tiles before this one have the thread's digit, after that is said. It is like chained(), but all tiles of a pass come here at about the
        // same time, when hardly any knows what is before it. If each went back one by one they would read far more than the rows are. So
        // whenever a tile knows more it says so, with how many tiles that is about, and whoever reads it goes on before all of those.
        uint rows_before(uint tile, uint mine) {
            var epoch = places[5];
            var own_status = status + tid;
            uint before = 0u;
            if (tile != 0u) {
                uint covered = 1u;
                while (true) {
                    var status_ = read(own_status + (ulong)(tile - covered) * 256ul);
                    if ((status_ & EPOCH) != epoch || (status_ >> 62) == 0ul) { continue; }
                    before += (uint)status_;
                    if ((status_ >> 62) == 2ul) { break; }
                    covered += (uint)(status_ >> 32) & 255u;
                    if (covered < 256u) { write(own_status + (ulong)tile * 256ul, 0x4000000000000000ul | epoch | ((ulong)covered << 32) | (before + mine)); }
                }
                write(own_status + (ulong)tile * 256ul, 0x8000000000000000ul | epoch | (before + mine));
            }
            return before;
        }

        void sort_few(uint rows, uint count) {
            var order = words(2u);
            if (rows < 2u) {
                if (tid < rows) { order[0] = 0u; }
                return;
            }

            // Each lane has as many rows as it takes, with one register for each.
            var each = (rows + 255u) / 256u;
            var first = warp * 32u * each + lane;
            for (uint i = 0u; i < count; i++) {
                var column = column_of(i);
                var wide = min(half_of(i), 1u);
                var turn = turn_of(i);
                var low = none;
                uint high = 0u;
                for (uint row = first; row < min(first + 32u * each, rows); row += 32u) {
                    var word = column[row << wide] ^ turn;
                    low = min(low, word);
                    high = max(high, word);
                }
                for (uint far = 1u; far < 32u; far = far * 2u) {
                    low = min(low, shuffle(low, lane ^ far));
                    high = max(high, shuffle(high, lane ^ far));
                }
                if (lane == 0u) {
                    items[2u * warp] = low;
                    items[2u * warp + 1u] = high;
                }
                sync();
                if (tid == i) {
                    for (uint other = 0u; other < 8u; other++) {
                        low = min(low, items[2u * other]);
                        high = max(high, items[2u * other + 1u]);
                    }
                    lows[i] = low;
                    sizes[i] = 32u - clz(high - low);
                }
                sync();
            }
            var size = size_of_number();
            {{CudaLibrary.Each(Each, j => $"var i{j} = first + {32 * j}u;\n")}}
            for (uint part = 0u; part < size; part += 32u) {
                {{CudaLibrary.Each(Each, j => $"var from{j} = min(i{j}, rows - 1u);\n")}}
                {{NoKeys(Each)}}
                {{KeysOf(Each)}}
                {{CudaLibrary.Each(Each, j => $"if ({j}u >= each || i{j} >= rows) {{ k{j} = none; }}\n")}}
                for (uint shift = 0u; shift < min(size - part, 32u); shift += 8u) {
                    {{Rank(Each, j => $"{j}u < each")}}
                    sync();
                    {{CudaLibrary.Each(Each, j => $"if ({j}u < each) {{ r{j} += counts[{DigitOf(j)}]; items[r{j}] = k{j}; }}\n")}}
                    sync();
                    {{CudaLibrary.Each(Each, j => $"if ({j}u < each) {{ k{j} = items[first + {32 * j}u]; }}\n")}}
                    sync();
                    {{CudaLibrary.Each(Each, j => $"if ({j}u < each) {{ items[r{j}] = i{j}; }}\n")}}
                    sync();
                    {{CudaLibrary.Each(Each, j => $"if ({j}u < each) {{ i{j} = items[first + {32 * j}u]; }}\n")}}
                    sync();
                }
            }
            {{CudaLibrary.Each(Each, j => $"if ({j}u < each && first + {32 * j}u < rows) {{ order[first + {32 * j}u] = i{j}; }}\n")}}
        }

        // Some rows show whether knowing the ranges of words can save a pass, and whether rows may be in order. If neither is so, all bits are
        // sorted by.
        bool is_enough(uint rows) {
            var row = (uint)((ulong)tid * rows / 256ul);
            var later = (uint)((ulong)(tid + 1u) * rows / 256ul) - 1u;
            uint passes = 0u;
            uint bits = 0u;
            var is_same = true;
            var is_before = false;
            for (uint i = 0u; i < arg(8u); i++) {
                if (tid < 2u) { counts[tid] = 0u; }
                if (tid == 0u) { starts[0] = none; }
                sync();
                var word = word_of(i, row);
                var next = word_of(i, later);
                var first = word_of(i, 0u);
                atomicMin(&starts[0], min(word, next));
                atomicMax(&counts[0], max(word, next));
                atomicOr(&counts[1], (word ^ first) | (next ^ first));
                if (is_same && word != next) {
                    is_same = false;
                    is_before = next < word;
                }
                sync();
                for (uint shift = 0u; shift < 32u; shift += 8u) { if (((counts[1] >> shift) & 255u) != 0u) { passes += 1u; } }
                bits += 32u - clz(counts[0] - starts[0]);
                sync();
            }
            if (tid < 8u) { counts[tid] = 0u; }
            sync();
            if (any(is_before) && lane == 0u) { counts[warp] = 1u; }
            sync();
            uint warps = 0u;
            for (uint i = 0u; i < 8u; i++) { warps += counts[i]; }
            return warps != 0u && passes <= (bits + 7u) / 8u;
        }

        // The least and the largest of each word, and whether any row should come before the one that is before it. That is only looked
        // for until one is found.
        void find_ranges(uint first, uint end) {
            for (uint i = 0u; i < arg(8u); i++) {
                var column = column_of(i);
                var wide = min(half_of(i), 1u);
                var turn = turn_of(i);
                var low = none;
                uint high = 0u;
                for (uint row = first + tid; row < end; row += {{256 * Together}}u) {
                    {{CudaLibrary.Each(Together, j => $"var word{j} = column[min(row + {256 * j}u, end - 1u) << wide] ^ turn;\n")}}
                    {{CudaLibrary.Each(Together, j => $"low = min(low, word{j}); high = max(high, word{j});\n")}}
                }
                for (uint far = 1u; far < 32u; far = far * 2u) {
                    low = min(low, shuffle(low, lane ^ far));
                    high = max(high, shuffle(high, lane ^ far));
                }
                if (lane == 0u) {
                    atomicMin(&state[range(i)], (ulong)low);
                    atomicMax(&state[range(i) + 1u], (ulong)high);
                }
            }
            var unsorted = &state[arg(7u) + 1u];
            for (uint row = first + tid; row - tid < end; row += 256u) {
                if (any(lane == 0u && read(unsorted) != 0ul)) { break; }
                var is_before = false;
                if (row < end && row > 0u) {
                    for (uint i = 0u; i < arg(8u); i++) {
                        var one = word_of(i, row - 1u);
                        var next = word_of(i, row);
                        if (one != next) {
                            is_before = next < one;
                            break;
                        }
                    }
                }
                if (any(is_before)) {
                    if (lane == 0u) { write(unsorted, 1ul); }
                    break;
                }
            }
        }

        kernel(256) {
            if (is_idle()) { return; }
            var rows = (uint)at(1u);
            var count = arg(8u);
            if (rows <= {{RowsInBlock}}u && count <= {{MostWords}}u) {
                if (block == 0u) {
                    if (tid == 0u) { state[arg(7u)] = 0ul; state[arg(7u) + 3u + 6u * count] = 0ul; }
                    sort_few(rows, count);
                }
                return;
            }
            if (block > rows / 2048u) { return; }
            var over = &counter[2u * (2u + 6u * count)];
            if (tid == 0u) { taken_tile = read(over); }
            sync();
            if (taken_tile != 0u) { return; }
            var share = min(max(rows / (blocks * 4u), 2048u), 65536u) & 0xffffff00u;
            var shares_ = (rows + share - 1u) / share;
            var regions = arg(9u) == {{OnlyRegions}}u;
            uint done = 0u;
            if (take(0u, 1u) != none) {
                var knows = false;
                if (!regions && (count == 1u || (rows > 100000u && count <= 8u))) { knows = is_enough(rows); }
                for (uint i = tid; i < count; i += 256u) {
                    state[range(i)] = knows ? 0ul : 0xfffffffful;
                    state[range(i) + 1u] = knows ? 0xfffffffful : 0ul;
                }
                for (uint i = tid; i < 1024u; i += 256u) { digits_of(0u)[i] = 0u; }
                if (tid == 0u) {
                    state[arg(7u)] = 0ul;
                    state[arg(7u) + 3u + 6u * count] = 0ul;
                    state[arg(7u) + 1u] = knows ? 1ul : 0ul;
                    state[arg(7u) + 2u] = knows ? 1ul : 0ul;
                }
                done = 1u;
            }
            finish(0u, done, 1u);
            if (state[arg(7u) + 2u] == 0ul) {
                done = 0u;
                while (true) {
                    var taken = take(1u, shares_);
                    if (taken == none) { break; }
                    find_ranges(taken * share, min(taken * share + share, rows));
                    done += 1u;
                }
                finish(1u, done, shares_);
            }
            if (tid < count && count <= {{MostWords}}u) {
                lows[tid] = (uint)state[range(tid)];
                sizes[tid] = 32u - clz((uint)state[range(tid) + 1u] - (uint)state[range(tid)]);
            }
            sync();
            var size = size_of_number();
            if (state[arg(7u) + 1u] == 0ul) {
                var order = words(2u);
                while (!regions) {
                    var taken = take(2u, shares_);
                    if (taken == none) { break; }
                    for (uint row = taken * share + tid; row < min(taken * share + share, rows); row += 256u) { order[row] = row; }
                }
                if (tid == 0u) { write(over, 1u); }
                return;
            }

            // Of what the digits are taken from, the lowest bits are left out if only the highest matter.
            uint lowest = 0u;
            if (regions) {
                lowest = max(size, 8u) - 8u;
                size = min(size, 8u);
            }

            // Until something has moved, a row is where its number says. The keys of a single word are made just as fast as they are read.
            var isFirst = true;
            uint moved = 0u;

            // The rows are in no order that memory knows once 32 bits have been sorted by, so to read the next ones takes about as long as four passes where
            // rows are many. There these bits move along with the rows, and the places of both change their roles when it is their turn. The last ones end
            // in the places of keys.
            var isGiven = regions && arg(10u) != 0u;
            var carries = {{(carries ? "at(12u) != 0ul" : "false")}};
            for (uint part = 0u; part < size; part += 32u) {
                var phase = 2u + part / 32u * 6u;
                var bits = size - part;
                var isMade = isFirst && count == 1u;
                var isCarried = carries && (part & 32u) != 0u;
                var isFollowed = carries && (part & 32u) == 0u && part + 32u < size;
                var own_place = carries && ((((size - 1u) / 32u) ^ (part / 32u)) & 1u) != 0u ? 10u : 4u;
                var rest_place = 14u - own_place;
                for (uint i = tid; i < 1024u; i += 256u) { counts[i] = 0u; }
                done = 0u;
                while (true) {
                    var taken = take(phase, shares_);
                    if (taken == none) { break; }
                    var stop = min(taken * share + share, rows);
                    var order = words(2u + moved);
                    var keys = words(own_place + moved);
                    var rest = words(rest_place + moved);
                    for (uint row = taken * share + tid; row < stop; row += {{256 * Together}}u) {
                        {{CudaLibrary.Each(Together, j => $"var from{j} = min(row + {256 * j}u, stop - 1u);\n")}}
                        {{NoKeys(Together)}}
                        if (isCarried) { {{CudaLibrary.Each(Together, j => $"k{j} = keys[from{j}];\n")}} }
                        else {
                            if (!isFirst) { {{CudaLibrary.Each(Together, j => $"from{j} = order[from{j}];\n")}} }
                            {{KeysOf(Together)}}
                        }
                        {{CudaLibrary.Each(Together, j => $$"""
                            if (row + {{256 * j}}u < stop) {
                                if (!isMade && !isCarried) { keys[row + {{256 * j}}u] = k{{j}}; }
                                atomicAdd(&counts[(k{{j}} >> lowest) & 255u], 1u);
                                if (bits > 8u) { atomicAdd(&counts[256u + ((k{{j}} >> 8) & 255u)], 1u); }
                                if (bits > 16u) { atomicAdd(&counts[512u + ((k{{j}} >> 16) & 255u)], 1u); }
                                if (bits > 24u) { atomicAdd(&counts[768u + (k{{j}} >> 24)], 1u); }
                            }

                            """)}}
                        {{(!carries ? "" : $$"""
                            if (isFollowed) {
                                {{NoKeys(Together, "next")}}
                                {{KeysOf(Together, "next", "(part + 32u)")}}
                                {{CudaLibrary.Each(Together, j => $"if (row + {256 * j}u < stop) {{ rest[row + {256 * j}u] = next{j}; }}\n")}}
                            }
                            """)}}
                    }
                    done += 1u;
                }
                if (done != 0u) { for (uint i = tid; i < 1024u; i += 256u) { if (counts[i] != 0u) { atomicAdd(&digits_of(part)[i], counts[i]); } } }
                finish(phase, done, shares_);

                // Where the rows of each digit begin. A digit that all rows have in common needs no pass.
                done = 0u;
                if (take(phase + 1u, 1u) != none) {
                    var own_digits = digits_of(part);
                    var others = digits_of(part + 32u);
                    for (uint digit = 0u; digit < 4u; digit++) {
                        var number = own_digits[digit * 256u + tid];
                        var isSame = any(number == rows);
                        var sum = warp_sum(number);
                        sum = sum - number + warps_before(shuffle(sum, 31u));
                        sync();
                        if (lane == 0u) { warp_sums[warp] = isSame ? 1u : 0u; }
                        sync();
                        var isNeeded = 8u * digit < bits;
                        for (uint i = 0u; i < 8u; i++) { if (warp_sums[i] != 0u) { isNeeded = false; } }
                        sync();
                        own_digits[digit * 256u + tid] = sum;
                        others[digit * 256u + tid] = 0u;
                        if (tid == 0u) { state[differs(part, digit)] = isNeeded ? 1ul : 0ul; }
                    }
                    done = 1u;
                }
                finish(phase + 1u, done, 1u);
                for (uint digit = 0u; digit < 4u; digit++) {
                    if (state[differs(part, digit)] == 0ul) { continue; }

                    // After the last pass over 32 bits their keys are only written if somebody asks for them. The bits before get keys of their own.
                    var writes_keys = arg(9u) != 0u && part + 32u >= size;
                    for (uint later = digit + 1u; later < 4u; later++) { if (state[differs(part, later)] != 0ul) { writes_keys = true; } }
                    var pass = part / 32u * 6u + 4u + digit;
                    var tiles_ = (rows + {{RowsInBlock - 1}}u) / {{RowsInBlock}}u;
                    var shift = 8u * digit + lowest;
                    if (tid == 0u) {
                        places[0] = isMade ? at(WORDS) : at(own_place + moved);
                        places[1] = at(own_place + 1u - moved);
                        places[6] = at(rest_place + moved);
                        places[7] = at(rest_place + 1u - moved);
                        places[2] = isGiven ? at(10u) : at(2u + moved);
                        places[3] = at(3u - moved);
                        places[4] = at(6u) + (ulong)(4u * (1024u * (part / 32u & 1u) + 256u * digit));
                        places[5] = epoch_of(arg(0u) + pass);
                    }
                    done = 0u;
                    while (true) {
                        var tile = take(pass, tiles_);
                        if (tile == none) { break; }
                        var first = tile * {{RowsInBlock}}u;

                        // What is missing in the last tile gets the highest key. It comes last then, and is not written.
                        var row = first + warp * {{32 * Each}}u + lane;
                        var keys = place_of(0u);
                        var least = isMade ? low_of(0u) : 0u;
                        var turned = isMade ? turn_of(0u) : 0u;
                        {{Rank(Each, load: j => $"uint k{j} = none; if (row + {32 * j}u < rows) {{ k{j} = (keys[row + {32 * j}u] ^ turned) - least; }}\n")}}
                        if (tid == 255u && first + {{RowsInBlock}}u > rows) { mine -= first + {{RowsInBlock}}u - rows; }
                        announce(tile, mine);
                        sync();

                        // The keys in their order and the places of their rows are at hand before the block asks what the tiles before this one have,
                        // so that they have the time to say it.
                        {{CudaLibrary.Each(Each, j => $"r{j} += counts[{DigitOf(j)}]; items[r{j}] = k{j};\n")}}
                        var order = place_of(2u);
                        {{CudaLibrary.Each(Each, j => $"var from{j} = row + {32 * j}u;\n")}}
                        if (!isFirst || isGiven) { {{CudaLibrary.Each(Each, j => $"if (from{j} < rows) {{ from{j} = order[from{j}]; }}\n")}} }
                        starts[tid] = place_of(4u)[tid] + rows_before(tile, mine) - place;
                        sync();
                        var here = min(rows - first, {{RowsInBlock}}u);
                        var nextKeys = place_of(1u);

                        // The digit of the key that is written is kept in the same register as the place of the row that was read.
                        {{CudaLibrary.Each(Each, j => $"if (tid + {256 * j}u < here) {{ var key = items[tid + {256 * j}u]; var digit_ = (key >> shift) & 255u; if (writes_keys) {{ nextKeys[starts[digit_] + tid + {256 * j}u] = key; }} r{j} = r{j} | (digit_ << 16); }}\n")}}
                        sync();
                        {{CudaLibrary.Each(Each, j => $"if (row + {32 * j}u < rows) {{ items[r{j} & 0xffffu] = from{j}; }}\n")}}
                        sync();
                        var nextOrder = place_of(3u);
                        {{CudaLibrary.Each(Each, j => $"if (tid + {256 * j}u < here) {{ nextOrder[starts[r{j} >> 16] + tid + {256 * j}u] = items[tid + {256 * j}u]; }}\n")}}
                        {{(!carries ? "" : $$"""
                        if (isFollowed) {
                            var rest = place_of(6u);
                            {{CudaLibrary.Each(Each, j => $"uint rest{j} = 0u; if (row + {32 * j}u < rows) {{ rest{j} = rest[row + {32 * j}u]; }}\n")}}
                            sync();
                            {{CudaLibrary.Each(Each, j => $"if (row + {32 * j}u < rows) {{ items[r{j} & 0xffffu] = rest{j}; }}\n")}}
                            sync();
                            var nextRest = place_of(7u);
                            {{CudaLibrary.Each(Each, j => $"if (tid + {256 * j}u < here) {{ nextRest[starts[r{j} >> 16] + tid + {256 * j}u] = items[tid + {256 * j}u]; }}\n")}}
                        }
                        """)}}
                        done += 1u;
                    }
                    finish(pass, done, tiles_);
                    isFirst = false;
                    isMade = false;
                    moved = moved ^ 1u;
                }
                if (part + 32u >= size && tid == 0u) {
                    for (uint digit = 0u; digit < 4u; digit++) { if (state[differs(part, digit)] != 0ul) { state[arg(7u) + 3u + 6u * count] = 1ul; } }
                }
            }
            if (tid == 0u) {
                state[arg(7u)] = moved;
                write(over, 1u);
            }
        }
        """;

    /// <summary>The kernel, and the one that can move the next 32 bits along with the rows. That takes more registers, and so fewer blocks at a time.</summary>
    public static readonly string Sort = SortBy(false), SortCarrying = SortBy(true);
}
