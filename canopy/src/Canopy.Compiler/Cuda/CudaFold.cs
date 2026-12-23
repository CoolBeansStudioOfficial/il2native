using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernels for the general form. A row is a map: from each state to the next one, with what it adds to each
/// total. The lanes of a warp combine theirs in registers, and each tile waits for what is carried to it from the one before.
/// So where every result has a place already, one pass over the rows is all there is. Where a total decides the places, a first
/// pass finds it.
/// </summary>
sealed partial class CudaKernels
{
    /// <summary>How many rows one lane takes.</summary>
    const int RowsInFold = 8;

    /// <summary>The most words of a map. Eight of them must fit in what a block shares.</summary>
    const int MostInMap = 512;

    /// <summary>The most states for which each has statements of its own.</summary>
    const int MostWrittenOut = 16;

    static int Rounded(int bytes, bool hasWide) => hasWide ? (bytes + 7) / 8 * 2 : bytes / 4;

    public override FoldShape? ShapeOf(int states, IReadOnlyList<bool> totals)
    {
        var hasWide = totals.Contains(true);
        var bytes = 4 + totals.Sum(isWide => isWide ? 8 : 4);
        var (map, start) = (Rounded(bytes * states, hasWide), Rounded(bytes, hasWide));
        return map > MostInMap ? null : new(256 * RowsInFold, map, start);
    }

    public override int KernelsInFold => 2;

    public override KernelReads AddFold(
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        var isTwice = counted.Any(c => c >= 0);
        string TypeOf(int i) => totals[i] ? "ulong" : "uint";
        string Totals(Func<int, string> text) => string.Concat(Enumerable.Range(0, totals.Count).Select(text));

        // What needs 64 bits comes first, so that nothing is lost between.
        string Fields(string length) => string.Concat(Enumerable.Range(0, totals.Count).OrderByDescending(i => totals[i]).Select(i => $"{TypeOf(i)} a{i}{length}; ")) + $"uint s{length}; ";
        string ForStates(Func<string, string> text) => states <= MostWrittenOut
            ? string.Concat(Enumerable.Range(0, states).Select(k => $"{{ {text($"{k}u")} }}\n        "))
            : $"for (uint k = 0u; k < {states}u; k++) {{ {text("k")} }}";
        var begin = recorder.Record(w => [start(w)]);
        var moving = recorder.Record(w => advance(w, w.Named("s", Primitive.I32)) is var (after, amounts) ? [after, .. amounts] : []);
        var making = recorder.Record(w =>
            finish(w, w.Named("s", Primitive.I32), [.. totals.Select((isWide, i) => w.Named($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))]) is var (after, amounts) ? [after, .. amounts] : []);

        // A map and what is carried, and how they combine. Doing one after another is associative.
        var common = $$"""
            struct Carried { {{Fields("")}}};
            struct Map { {{Fields($"[{states}]")}}};
            struct Tile { Map map; Carried so_far; };
            shared Map maps[8];
            shared Carried carried_in;
            Carried after(Carried before, Map map) {
                Carried result;
                result.s = map.s[before.s];
                {{Totals(i => $"result.a{i} = before.a{i} + map.a{i}[before.s]; ")}}
                return result;
            }
            Map both(Map first, Map second) {
                Map result;
                {{ForStates(k => $"var s = first.s[{k}]; result.s[{k}] = second.s[s]; {Totals(i => $"result.a{i}[{k}] = first.a{i}[{k}] + second.a{i}[s]; ")}")}}
                return result;
            }
            Map nothing() {
                Map result;
                {{ForStates(k => $"result.s[{k}] = {k};")}}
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

        string Advancing(bool isMoving)
        {
            return $$"""
                uint first_state() {
                    int i = 0;
                {{Lines(begin)}}    return (uint){{begin.Lines.Given[0].Text}};
                }
                Carried advance(uint row, uint state_) {
                    var i = (int)row;
                    var s = (int)state_;
                {{Lines(moving)}}    Carried result_;
                    {{Returned(moving.Lines.Given)}}
                    return result_;
                }
                Map rows_of(uint first, uint rows) {
                    var map = nothing();
                    for (uint row = first; row < min(first + {{RowsInFold}}u, rows); row++) {
                        {{ForStates(k => $"var step = advance(row, map.s[{k}]); map.s[{k}] = step.s; {Totals(i => $"map.a{i}[{k}] += step.a{i}; ")}")}}
                    }
                    return map;
                }

                """;
        }

        string Finishing()
        {
            pointers.UnionWith(writes);
            return $$"""
                Carried finish(uint row, Carried before) {
                    var i = (int)row;
                    var s = (int)before.s;
                    {{Totals(i => $"var sum{i} = ({(totals[i] ? "long" : "int")})before.a{i}; ")}}
                {{Lines(making)}}    Carried result_;
                    {{Returned(making.Lines.Given)}}
                    return result_;
                }

                """;
        }

        string Returned(IReadOnlyList<Spelled> result) =>
            $"result_.s = (uint){result[0].Text}; " + Totals(i => $"result_.a{i} = ({TypeOf(i)}){result[1 + i].Text}; ");

        // The first pass, if there is one: what is carried to each tile.
        Later(() =>
        {
            if (isTwice)
            {
                var advancing = Advancing(true);
                Finish("", common + advancing + arrive + Main(combine, ""));
            }
            else
            {
                kernels.Add("kernel(1) { }");
            }
        }, []);

        // The pass that makes the results. After a first one every tile knows where it begins, and none waits.
        return Later(() =>
        {
            var maps = Advancing(!isTwice);
            var results = Finishing();
            var known = $$"""
                var map = rows_of(row, rows);
                        for (uint far = 1u; far < 32u; far = far * 2u) {
                            var left = shuffle(map, lane - far);
                            if (lane >= far) { map = both(left, map); }
                        }
                        if (lane == 31u) { maps[warp] = map; }
                        var before = shuffle(map, lane - 1u);
                        if (lane == 0u) { before = nothing(); }
                        if (tid == 0u) {
                            if (tile == 0u) { Carried begin; begin.s = first_state(); carried_in = begin; }
                            else { carried_in = ((Tile*)at(1u))[tile - 1u].so_far; }
                        }
                        sync();
                """;
            Finish("", common + maps + results + (isTwice ? "" : arrive) + Main((isTwice ? known : combine) + "\n        " + Mine, store));
        }, [begin, moving, making], rows);
    }
}
