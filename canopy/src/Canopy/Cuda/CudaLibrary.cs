namespace Canopy.Cuda;

/// <summary>What every CUDA kernel can use, whether it is a command's or was made for a pipeline.</summary>
/// <remarks>The generator has this file too, because it makes kernels of the same shapes.</remarks>
static class CudaLibrary
{
    /// <summary>How many rows of each lane a tile of a chain has at most. Registers hold what is known of them.</summary>
    public const int RowsInLane = 16;

    /// <summary>How many rows can be shared among all warps at a time, and from how many that wait for a row on it is worth it.</summary>
    public const int MostJobs = 4096, LargeJob = 512;

    /// <summary>The most facts that can spread without rounds. An entry of the queue has four bits to tell them apart, and one value says that nothing is there.</summary>
    public const int MostSpread = 15;

    /// <summary>A kernel that handles each row by itself. The first number of its script is where the row count is.</summary>
    public static string ForEach(string body, string helpers = "", string rows = "at(0u)") => helpers + "void each(uint row) {\n" + body + "\n}\n" + RowsOf(rows);

    /// <summary>The kernel that calls <c>each</c> for every row.</summary>
    /// <param name="before">What each thread does first, and what it does after its last row.</param>
    public static string RowsOf(string rows, string after = "", string before = "") => $$"""
        kernel(256) {
            var rows = (uint)({{rows}});
            if (is_idle()) { rows = 0u; }
            var size = share_size(rows);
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
    /// <param name="each">How many rows each lane has of a tile.</param>
    /// <param name="before">What each thread does first.</param>
    /// <param name="keep">What to do after finding the number of a lane's row, and what before it is stored. If there is such, each row has statements of its own, so that registers can hold what is kept.</param>
    public static string Chain(
        string rows, string value, string store, string done, bool isFlag = false, int each = RowsInLane, string helpers = "",
        string before = "", Func<int, string>? keep = null, Func<int, string>? give = null)
    {
        // The numbers of a lane's rows are bits of one register if they are flags, and otherwise are in memory of the thread's own.
        string Kept(string j) => isFlag ? $"(flags >> {j}) & 1u" : $"numbers[{j}]";
        string Finding(string j) => $"uint number = 0u; if (row + 32u * {j} < rows) {{ number = value_of(row + 32u * {j}); }}\n"
            + (isFlag ? $"if (number != 0u) {{ flags = flags | (1u << {j}); }} total += popc(ballot(number != 0u));" : $"numbers[{j}] = number; total += shuffle(warp_sum(number), 31u);");
        string Storing(string j) => $"var number = {Kept(j)};\n"
            + (isFlag ? "var mask = ballot(number != 0u); var place = before + popc(mask & ((1u << lane) - 1u)); before += popc(mask);" : "var sum = warp_sum(number); var place = before + sum - number; before += shuffle(sum, 31u);");
        var isLoop = keep is null;
        return helpers + $$"""
            uint value_of(uint row) { {{value}} }
            void store_row(uint row, uint place, uint value) { {{store}} }
            void finish_all(uint rows, ulong total) { {{done}} }
            kernel(256) {
                if (is_idle()) { return; }
                var rows = (uint)({{rows}});
                var epoch = epoch_of(arg(0u));
                {{before}}
                {{(isFlag ? "" : $"stack uint numbers[{each}];")}}
                while (true) {
                    var tile = next_tile(rows, {{256 * each}}u);
                    if (tile == none) { break; }
                    var first = tile * {{256 * each}}u;
                    var row = first + warp * {{32 * each}}u + lane;
                    uint total = 0u;
                    uint flags = 0u;
                    {{(isLoop
                        ? $"for (uint j = 0u; j < {each}u; j++) {{ {Finding("j")} }}\n"
                        : Each(each, j => $"{Finding($"{j}u").Replace("number", $"number{j}")}\n{keep!(j)}\n"))}}
                    var before = warps_before(total);
                    if (tid == 0u) {
                        tile_start = chained(status, epoch, tile, (ulong)warp_sums[8], 1u);
                        if (first + {{256 * each}}u >= rows) { finish_all(rows, tile_start + warp_sums[8]); }
                    }
                    sync();
                    before += (uint)tile_start;
                    {{(isLoop
                        ? $"for (uint j = 0u; j < {each}u; j++) {{ {Storing("j")} if (row + 32u * j < rows) {{ store_row(row + 32u * j, place, number); }} }}\n"
                        : Each(each, j => $"{{ {Storing($"{j}u")} if (row + {32 * j}u < rows) {{ {give!(j)}store_row(row + {32 * j}u, place, number); }} }}\n"))}}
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

        // The first thread to work on a step of another rule notes when that was, which ends what was before.
        void note() {
            if (rule >> 31 == 0u) { return; }
            var now = clock();
            var before = state[9];
            var other = state[10];
            state[9] = now;
            if (before == 0ul) {
                state[15] = now;
                before = now;
            }
            state[10] = rule & 0x7fffffffu;
            state[state[13] + other] = state[state[13] + other] + now - before;
        }

        // Each warp takes a share of the rows and then another one. The first is its own, without asking. So nobody may wait for
        // the shares of others, whose blocks perhaps cannot begin before this one ends.
        own uint shares;
        uint share_size(uint rows) { return min(max((rows / (blocks * 32u) + 31u) & ~31u, 32u), 8192u); }
        ulong next_share(ulong all_) {
            if (shares == 0u) {
                shares = 1u;
                if (block + tid == 0u) { note(); }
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
                if (block + tid == 0u && tiles == 1u) { note(); }
                return block == 0u && tiles == 1u ? 0u : none;
            }
            sync();
            if (tid == 0u) {
                taken_tile = tiles > all_ ? none : atomicAdd(counter, 1u);
                if (taken_tile == 0u) { note(); }
            }
            sync();
            var tile = taken_tile;
            tiles = tile + 2u;
            return tile < all_ ? tile : none;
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
