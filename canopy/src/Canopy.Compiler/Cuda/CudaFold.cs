using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernels for the general form. A row is a map: from each state to the next one, with what it adds to each
/// total. The lanes of a warp combine theirs in registers, and each tile waits for what is carried to it from the one before.
/// So one pass over the rows is all there is. Where a total decides the places of results, they first have room for a part of the rows. If there are more, the pass says how many,
/// and is made once more with exactly that room.
/// </summary>
sealed partial class CudaKernels
{
    /// <summary>How many rows one lane takes.</summary>
    const int RowsInFold = 8;

    /// <summary>The most words of a map. Eight of them must fit in what a block shares.</summary>
    const int MostInMap = 512;

    /// <summary>The most states for which each has statements of its own.</summary>
    const int MostWrittenOut = 16;

    /// <summary>The most states whose numbers have four bits each in one number, of 32 bits or of 64.</summary>
    const int MostInWord = 8, MostInWide = 16;

    static int Rounded(int bytes, bool hasWide) => hasWide ? (bytes + 7) / 8 * 2 : bytes / 4;

    public override FoldShape? ShapeOf(int states, IReadOnlyList<bool> totals)
    {
        var hasWide = totals.Contains(true);
        var bytes = totals.Sum(isWide => isWide ? 8 : 4);
        var next = states <= MostInWord ? 4 : states <= MostInWide ? 8 : 4 * states;
        var (map, start) = (Rounded(bytes * states + next, hasWide || next == 8), Rounded(bytes + 4, hasWide || next == 8));
        return map > MostInMap ? null : new(256 * RowsInFold, map, start);
    }

    public override int KernelsInFold => 1;

    public override KernelReads AddFold(
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        // Where each state goes is four bits of one number if there are few, so that lanes hand it over at once.
        var isPacked = states <= MostInWide;
        var word = states <= MostInWord ? "uint" : "ulong";
        string Next(string map, string k) => isPacked ? $"((uint)({map}.s >> (4u * {k})) & 15u)" : $"{map}.s[{k}]";
        string Keep(string k, string value) => isPacked ? $"next_ = next_ | (({word})({value}) << (4u * {k}));" : $"result.s[{k}] = {value};";
        string TypeOf(int i) => totals[i] ? "ulong" : "uint";
        string Totals(Func<int, string> text) => string.Concat(Enumerable.Range(0, totals.Count).Select(text));

        // What needs 64 bits comes first, so that nothing is lost between.
        string Fields(string length, string next) => (next == "ulong s; " ? next : "") + string.Concat(Enumerable.Range(0, totals.Count).OrderByDescending(i => totals[i]).Select(i => $"{TypeOf(i)} a{i}{length}; ")) + (next == "ulong s; " ? "" : next);
        string ForStates(Func<string, string> text) => states <= MostWrittenOut
            ? string.Concat(Enumerable.Range(0, states).Select(k => $"{{ {text($"{k}u")} }}\n        "))
            : $"for (uint k = 0u; k < {states}u; k++) {{ {text("k")} }}";
        var state = new Leaf("s", Primitive.I32);
        var writers = new List<KernelWriter>();

        // A map and what is carried, and how they combine. Doing one after another is associative.
        var common = $$"""
            struct Carried { {{Fields("", "uint s; ")}}};
            struct Map { {{Fields($"[{states}]", isPacked ? $"{word} s; " : $"uint s[{states}]; ")}}};
            struct Tile { Map map; Carried so_far; };
            shared Map maps[8];
            shared Carried carried_in;
            Carried after(Carried before, Map map) {
                Carried result;
                result.s = {{Next("map", "before.s")}};
                {{Totals(i => $"result.a{i} = before.a{i} + map.a{i}[before.s]; ")}}
                return result;
            }
            Map both(Map first, Map second) {
                Map result;
                {{(isPacked ? $"{word} next_ = 0{(word == "uint" ? "u" : "ul")};" : "")}}
                {{ForStates(k => $"var s = {Next("first", k)}; {Keep(k, Next("second", "s"))} {Totals(i => $"result.a{i}[{k}] = first.a{i}[{k}] + second.a{i}[s]; ")}")}}
                {{(isPacked ? "result.s = next_;" : "")}}
                return result;
            }
            Map nothing() {
                Map result;
                {{(isPacked ? $"result.s = {(word == "uint" ? "0x76543210u" : "0xfedcba9876543210ul")};" : ForStates(k => $"result.s[{k}] = {k};"))}}
                return result;
            }

            """;

        string Main(string sums, string store) => $$"""
            kernel(256) {
                if (is_idle()) { return; }
                var rows = (uint){{CountAt(rows)}};
                find_columns();
                while (true) {
                    var tile = next_tile(rows, {{256 * RowsInFold}}u);
                    if (tile == none) { break; }
                    var first = tile * {{256 * RowsInFold}}u;
                    var row = first + tid * {{RowsInFold}}u;
                    {{sums}}
                    {{store}}
                }
            }
            """;

        // The maps of a tile's rows. Each lane learns what the lanes before it do together, and each warp what the warps before do.
        var combine = $$"""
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
                        carried_in = arrive(tile, all_, first + {{256 * RowsInFold}}u >= rows);
                    }
                    sync();
            """;
        var arrive = $$"""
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
                {{string.Concat(counted.Select((c, r) => c < 0 ? "" : $"if (is_last) {{ state[arg({2 + r}u)] = so_far.a{c}; }} "))}}
                return before;
            }

            """;
        const string Mine = """
            var carried = carried_in;
                    for (uint i = 0u; i < warp; i++) { carried = after(carried, maps[i]); }
                    carried = after(carried, before);
            """;
        var store = $$"""
            for (uint i = row; i < min(row + {{RowsInFold}}u, rows); i++) {
                        var step = finish(i, carried);
                        carried.s = step.s;
                        {{Totals(i => $"carried.a{i} += step.a{i}; ")}}
                    }
            """;

        string Advancing()
        {
            var begin = new CudaWriter(layouts, this);
            var first = start(begin);
            var moving = new CudaWriter(layouts, this);
            var next = advance(moving, state);
            writers.AddRange([begin, moving]);
            return $$"""
                uint first_state() {
                    int i = 0;
                {{Lines(begin)}}    return (uint){{first.Text}};
                }
                Carried advance(uint row, uint state_) {
                    var i = (int)row;
                    var s = (int)state_;
                {{Lines(moving)}}    Carried result_;
                    {{Returned(next)}}
                    return result_;
                }
                Map rows_of(uint first, uint rows) {
                    var result = nothing();
                    for (uint row = first; row < min(first + {{RowsInFold}}u, rows); row++) {
                        {{(isPacked ? $"{word} next_ = 0{(word == "uint" ? "u" : "ul")};" : "")}}
                        {{ForStates(k => $"var step = advance(row, {Next("result", k)}); {Keep(k, "step.s")} {Totals(i => $"result.a{i}[{k}] += step.a{i}; ")}")}}
                        {{(isPacked ? "result.s = next_;" : "")}}
                    }
                    return result;
                }

                """;
        }

        string Finishing()
        {
            var making = new CudaWriter(layouts, this) { ChecksRoom = counted.Any(c => c >= 0) };
            var made = finish(making, state, [.. totals.Select((isWide, i) => new Leaf($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))]);
            writers.Add(making);
            pointers.UnionWith(writes);
            return $$"""
                Carried finish(uint row, Carried before) {
                    var i = (int)row;
                    var s = (int)before.s;
                    {{Totals(i => $"var sum{i} = ({(totals[i] ? "long" : "int")})before.a{i}; ")}}
                {{Lines(making)}}    Carried result_;
                    {{Returned(made)}}
                    return result_;
                }

                """;
        }

        string Returned((Leaf State, IReadOnlyList<Leaf> Amounts) result) =>
            $"result_.s = (uint){result.State.Text}; " + Totals(i => $"result_.a{i} = ({TypeOf(i)}){result.Amounts[i].Text}; ");

        Begin();
        var maps = Advancing();
        Finish("", common + maps + Finishing() + arrive + Main(combine + "\n        " + Mine, store));
        return ReadsOf(writers, rows);
    }
}
