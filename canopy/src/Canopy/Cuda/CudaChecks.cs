using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Canopy.Cuda;

/// <summary>
/// Has kernels look at every address before they use it, and tell of the first that is outside of what the run has. The driver only says that
/// an address was wrong somewhere, and not even that if it belongs to something else. After it said so, the process cannot use the card again,
/// so kernels leave out whatever is wrong and go on. Those that then wait for what never comes are stopped after a second.
/// </summary>
sealed unsafe partial class CudaChecks : IDisposable
{
    /// <summary>What a kernel tells: that it does, which place in the kernels it was, the address, and its thread and block.</summary>
    const int Told = 5;

    /// <summary>
    /// What kernels get: where they tell, when the first did (or 0), and then where each region begins and ends. Those that there are not are
    /// empty.
    /// </summary>
    const int MostRegions = 8, Given = 2 + 2 * MostRegions;

    const int ReachableByAll = 1, OnTheCard = 2;

    static readonly string Look = $$"""
        .func (.param .b32 is_fine) check_(.param .b64 at, .param .b32 size, .param .b64 regions, .param .b32 place, .param .b64 shared_low, .param .b64 shared_high)
        {
            .reg .b64 %d<16>;
            .reg .b32 %r<8>;
            .reg .pred %p<6>;
            ld.param.b64 %d0, [at];
            ld.param.b32 %r0, [size];
            ld.param.b64 %d1, [regions];
            ld.param.b32 %r1, [place];
            ld.param.b64 %d4, [shared_low];
            ld.param.b64 %d14, [shared_high];
            mov.u32 %r7, 1;
            ld.volatile.global.b64 %d13, [%d1+8];
            setp.eq.u64 %p0, %d13, 0;
            @%p0 bra Look;
            mov.u64 %d12, %globaltimer;
            sub.u64 %d12, %d12, %d13;
            setp.lt.s64 %p0, %d12, 1000000000;
            @%p0 bra Look;
            trap;
        Look:
            cvt.u64.u32 %d2, %r0;
            add.u64 %d3, %d0, %d2;
            setp.eq.u64 %p0, %d14, 0;
            @%p0 bra Global;
            setp.ge.u64 %p1, %d0, %d4;
            setp.le.u64 %p2, %d3, %d14;
            and.pred %p1, %p1, %p2;
            @%p1 bra Fine;
            bra Wrong;
        Global:
            mov.u32 %r3, 0;
        Next:
            setp.ge.u32 %p3, %r3, {{MostRegions}};
            @%p3 bra Wrong;
            mul.wide.u32 %d5, %r3, 16;
            add.u64 %d6, %d1, %d5;
            ld.global.b64 %d7, [%d6+16];
            ld.global.b64 %d8, [%d6+24];
            add.u32 %r3, %r3, 1;
            setp.ge.u64 %p4, %d0, %d7;
            setp.le.u64 %p5, %d3, %d8;
            and.pred %p4, %p4, %p5;
            @%p4 bra Fine;
            bra Next;
        Wrong:
            mov.u32 %r7, 0;
            ld.global.b64 %d9, [%d1];
            mov.u64 %d10, 0;
            mov.u64 %d11, %globaltimer;
            atom.global.cas.b64 %d10, [%d1+8], %d10, %d11;
            setp.ne.u64 %p5, %d10, 0;
            @%p5 bra Fine;
            cvt.u64.u32 %d12, %r1;
            st.global.b64 [%d9+8], %d12;
            st.global.b64 [%d9+16], %d0;
            mov.u32 %r5, %tid.x;
            cvt.u64.u32 %d12, %r5;
            st.global.b64 [%d9+24], %d12;
            mov.u32 %r5, %ctaid.x;
            cvt.u64.u32 %d12, %r5;
            st.global.b64 [%d9+32], %d12;
            membar.sys;
            st.global.b64 [%d9], %d11;
            membar.sys;
        Fine:
            st.param.b32 [is_fine], %r7;
            ret;
        }

        """;

    readonly List<string> places = [];
    readonly ulong* told;
    readonly ulong regions;

    int runs;

    /// <summary>What the bytes of the memory are before the next run: large numbers, small ones, negative ones, or none.</summary>
    public byte NextRest() => (runs++ & 3) switch { 0 => 0x5a, 1 => 0xff, 2 => 0x01, _ => 0 };

    /// <summary>Needs the context that the kernels will run in.</summary>
    public CudaChecks()
    {
        void* host;
        ulong card;
        CudaSession.Check(Driver.AllocateOnHost(&host, Told * 8, ReachableByAll | OnTheCard));
        told = (ulong*)host;
        CudaSession.Check(Driver.Allocate(&card, Given * 8));
        regions = card;
    }

    /// <summary>
    /// What the next run may use. Returns where kernels find it, which belongs into <see cref="CudaState.Regions"/>.
    /// </summary>
    public ulong Allow(IReadOnlyList<(ulong Address, ulong Bytes)> allowed)
    {
        var given = stackalloc ulong[Given];
        new Span<ulong>(given, Given).Clear();
        new Span<ulong>(told, Told).Clear();
        given[0] = (ulong)told;
        for (var i = 0; i < allowed.Count; i++) (given[2 + 2 * i], given[3 + 2 * i]) = (allowed[i].Address, allowed[i].Address + allowed[i].Bytes);
        CudaSession.Check(Driver.CopyToDevice(regions, given, Given * 8));
        return regions;
    }

    /// <summary>What the first kernel did that did something wrong in this run, or null.</summary>
    public string? Problem => told[0] == 0
        ? null
        : string.Create(CultureInfo.InvariantCulture, $"Thread {told[3]} of block {told[4]} used address {told[2]:x}, which is outside of what the run has, here:\n{places[(int)told[1]]}");

    /// <summary>The same kernels, which look first. Each is as <see cref="PtxWriter"/> writes it.</summary>
    public IReadOnlyList<string> Added(IReadOnlyList<string> kernels) => [.. kernels.Select(Added)];

    /// <summary>What a module begins with whose kernels look first.</summary>
    public static string Beginning => Look;

    // A kernel may have several entries, each with variables of its own.
    string Added(string kernel)
    {
        const string Entry = "\n.visible .entry ";
        var (result, from) = (new StringBuilder(), 0);
        for (var next = kernel.IndexOf(Entry, StringComparison.Ordinal); next >= 0; next = kernel.IndexOf(Entry, next + 1, StringComparison.Ordinal))
        {
            // What is before the first entry stays with it.
            if (from == 0 && !kernel[..next].Contains(".entry", StringComparison.Ordinal)) continue;
            result.Append(AddedToOne(kernel[from..(next + 1)]));
            from = next + 1;
        }

        return result.Append(AddedToOne(kernel[from..])).ToString();
    }

    string AddedToOne(string kernel)
    {
        const int LinesBefore = 24;
        var near = Variables().Matches(kernel).Select(m => (Name: m.Groups[1].Value, Size: m.Groups[2].Value)).ToList();
        var (lines, result, isIn, isAsked) = (kernel.Split('\n'), new StringBuilder(kernel.Length * 4), false, false);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (Access().Match(line) is { Success: true } used)
            {
                var (condition, space, bits, gets) = (used.Groups[1].Value, used.Groups[2].Value, used.Groups[3].Value, used.Groups[4].Value);
                var (address, offset) = (used.Groups[5].Value, used.Groups[6].Value);
                result.Append(CultureInfo.InvariantCulture, $$"""
                        add.s64 %look0, {{address}}, {{(offset == "" ? "0" : offset)}};
                        ld.param.u64 %look1, [state];
                        ld.global.b64 %look1, [%look1+{{8 * CudaState.Regions}}];
                        mov.u32 %fine, 1;
                        {{condition}}call (%fine), check_, (%look0, {{int.Parse(bits, CultureInfo.InvariantCulture) / 8}}, %look1, {{places.Count}}, {{(space == "shared" ? "%low, %high" : "0, 0")}});
                        setp.ne.u32 %is_fine, %fine, 0;

                    """);
                if (gets != "") result.Append(CultureInfo.InvariantCulture, $"    {condition}mov.{(gets[1] == 'd' ? "b64" : "b32")} {gets}, 0;\n");
                if (condition != "") result.Append(CultureInfo.InvariantCulture, $"    and.pred %is_fine, %is_fine, {condition.Trim()[1..]};\n");
                line = $"    @%is_fine {line.TrimStart()[condition.Length..]}";
                places.Add($"{lines.First(l => l.Contains(".entry", StringComparison.Ordinal))}\n{string.Join('\n', lines[Math.Max(0, i - LinesBefore)..(i + 1)])}");
            }

            else if (line.Contains('[') && (line.Contains(".global.", StringComparison.Ordinal) || line.Contains(".shared.", StringComparison.Ordinal)))
            {
                throw new NotSupportedException($"Nothing looks at the address of {line.Trim()}");
            }

            // Where a kernel's own variables are is the driver's choice, so the kernel asks, after it has declared them.
            if (isIn && !isAsked && line.TrimStart() is [not ('.' or '/'), ..])
            {
                isAsked = true;
                foreach (var (name, size) in near)
                {
                    result.Append(CultureInfo.InvariantCulture, $"    mov.u64 %look0, {name};\n    add.u64 %look1, %look0, {size};\n");
                    result.Append(name == near[0].Name ? "    mov.b64 %low, %look0;\n    mov.b64 %high, %look1;\n" : "    min.u64 %low, %low, %look0;\n    max.u64 %high, %high, %look1;\n");
                }
            }

            result.Append(line).Append('\n');
            if (isIn || line != "{") continue;
            isIn = true;
            result.Append("    .reg .b64 %look<2>;\n    .reg .b32 %fine;\n    .reg .pred %is_fine;\n    .reg .b64 %low, %high;\n");

        }

        return result.ToString();
    }

    public void Dispose()
    {
        _ = Driver.Free(regions);
        _ = Driver.FreeOnHost(told);
    }

    [GeneratedRegex(@"^\s*(@!?%p\d+ )?(?:ld|st|atom)\.(?:[a-z_]+\.)*?(global|shared)\.(?:[a-z]+\.)?[a-z](\d+) (?:(%\w+), )?\[(%d\d+)(?:\+(-?\d+))?\]")]
    private static partial Regex Access();

    [GeneratedRegex(@"\.shared \.align 8 \.b8 (\w+)\[(\d+)\]")]
    private static partial Regex Variables();
}
