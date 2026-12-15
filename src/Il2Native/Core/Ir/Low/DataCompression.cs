#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>
/// The data segment travels compressed (section 5: packing data segments): string literals are UTF-16 with headers, and
/// the type tables repeat, so a plain LZ77 shrinks them to about a quarter. The format is a sequence of
/// (literal count, literal bytes, match length - 4, match distance) with every number an unsigned LEB128, ending with a
/// last literal run; the program's start code expands it into place (EmitDecoder). The back end packs its debug sections the same way.
/// </summary>
public static class DataCompression
{
    const int MinMatch = 4, Chain = 64;

    /// <summary>The packed form of d. The parse is greedy with one byte of lazy look-ahead, each match the longest (the nearest of equal
    /// length) among the last Chain earlier positions with the same four bytes. A step's decision is a function of its position alone (the
    /// positions before it are its candidates, whatever the parse did), so the work goes on every core: the candidate chains by part,
    /// linked across parts; then each segment parsed from its own start, and the one parse stitched from them on this thread:
    /// where it enters a segment at a position that segment's own parse stepped on, the rest of that segment's steps are its own; before
    /// that it steps itself. The output is the one parse from the start, as one thread makes it.</summary>
    public static byte[] Compress(byte[] d)
    {
        int n = d.Length;
        // (positions with four bytes ahead have a key; prev: the nearest earlier position with the same key, or -1)
        int m = n - MinMatch + 1;
        var prev = new int[Math.Max(m, 0)];
        int Key(int i) => d[i] | d[i + 1] << 8 | d[i + 2] << 16 | d[i + 3] << 24;
        static void Each(int count, Action<int> item) { if (count == 1) item(0); else Work.Each(count, item, per: 1); }
        int segs = Math.Max(1, Math.Min(Work.Workers * 4, n / SegmentBytes));
        int SegStart(int k) => (int)((long)n * k / segs);
        if (m > 0)
        {
            // (the chains by part, one part per worker: a part's first position of a key looks the key up in the parts before it, nearest first)
            int parts = Math.Max(1, Math.Min(Work.Workers, m / SegmentBytes));
            int PartStart(int k) => (int)((long)m * k / parts);
            var lasts = new Dictionary<int, int>[parts];
            var firsts = new List<int>[parts];
            Each(parts, k =>
            {
                int a = PartStart(k), b = PartStart(k + 1);
                var last = new Dictionary<int, int>();
                var first = new List<int>();
                for (int i = a; i < b; i++)
                {
                    int key = Key(i);
                    if (last.TryGetValue(key, out int p)) prev[i] = p;
                    else { prev[i] = -1; first.Add(i); }
                    last[key] = i;
                }
                lasts[k] = last; firsts[k] = first;
            });
            Each(parts, k =>
            {
                foreach (int i in firsts[k])
                {
                    int key = Key(i);
                    for (int e = k - 1; e >= 0; e--) if (lasts[e].TryGetValue(key, out int p)) { prev[i] = p; break; }
                }
            });
        }
        (int len, int dist) Find(int i)
        {
            if (i >= m) return (0, 0);
            int best = 0, bd = 0;
            var rest = d.AsSpan(i);
            for (int c = 0, j = prev[i]; j >= 0 && c < Chain; c++, j = prev[j])
            {
                int l = d.AsSpan(j, rest.Length).CommonPrefixLength(rest);
                if (l > best) { best = l; bd = i - j; }
            }
            return (best, bd);
        }
        static int Len(int v) { int k = 1; while (v >= 0x80) { v >>= 7; k++; } return k; }
        // one step from pos: the next step's position, and the match it makes (len 0: literals only)
        Step StepAt(int pos)
        {
            int at = pos;
            var (len, dist) = Find(pos);
            if (len >= MinMatch)
            {
                // lazy: a longer match one byte later is worth a literal
                var (l2, d2) = Find(pos + 1);
                if (l2 > len + 1) { at = pos + 1; len = l2; dist = d2; }
            }
            if (len >= MinMatch && Len(len - MinMatch) + Len(dist) < len) return new Step(pos, at + len, at, len, dist);
            return new Step(pos, at + 1, 0, 0, 0);
        }
        // (a segment keeps its matches and where its last step ends; the positions its steps start at are marked)
        var own = new List<Step>[segs];
        var ends = new int[segs];
        var started = new bool[n];
        Each(segs, k =>
        {
            int b = SegStart(k + 1), pos = SegStart(k);
            var l = new List<Step>();
            while (pos < b)
            {
                var st = StepAt(pos);
                if (st.Len > 0) l.Add(st);
                started[pos] = true;
                pos = st.Next;
            }
            own[k] = l; ends[k] = pos;
        });
        var o = new List<byte>(n / 3);
        void U(int v) { while (v >= 0x80) { o.Add((byte)(v | 0x80)); v >>= 7; } o.Add((byte)v); }
        int litStart = 0;
        void Take(in Step st)
        {
            if (st.Len == 0) return;
            U(st.At - litStart);
            for (int k = litStart; k < st.At; k++) o.Add(d[k]);
            U(st.Len - MinMatch); U(st.Dist);
            litStart = st.At + st.Len;
        }
        int cur = 0;
        for (int k = 0; k < segs; k++)
        {
            int b = SegStart(k + 1);
            while (cur < b && !started[cur]) { var st = StepAt(cur); Take(st); cur = st.Next; }
            if (cur >= b) continue;
            // (from cur on, the segment's steps are the parse's: its matches that start a step at cur or after; one before ends by cur)
            var l = own[k];
            int lo = 0, hi = l.Count;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (l[mid].Pos < cur) lo = mid + 1; else hi = mid; }
            for (int x = lo; x < l.Count; x++) Take(l[x]);
            cur = ends[k];
        }
        U(n - litStart);
        for (int k = litStart; k < n; k++) o.Add(d[k]);
        return [.. o];
    }

    const int SegmentBytes = 1 << 16;

    /// <summary>A parse step: where it starts, where the next starts, and its match (Len 0: none) at At.</summary>
    readonly record struct Step(int Pos, int Next, int At, int Len, int Dist);

    /// <summary>The expander, (src, dst, end): writes the bytes the compressed data at src stands for to dst..end.</summary>
    public static void EmitDecoder(LowBuilder e)
    {
        const int src = 0, dst = 1, end = 2;
        int n = e.AddLocal(VK.I32), off = e.AddLocal(VK.I32), sh = e.AddLocal(VK.I32), by = e.AddLocal(VK.I32);
        void Varint(int into)
        {
            e.I32(0); e.Set(into); e.I32(0); e.Set(sh);
            var l = e.Loop();
            e.Get(src); e.Load(LOp.I32Load8U); e.Set(by);
            e.Get(src); e.I32(1); e.Op(LOp.I32Add); e.Set(src);
            e.Get(into); e.Get(by); e.I32(0x7F); e.Op(LOp.I32And); e.Get(sh); e.Op(LOp.I32Shl); e.Op(LOp.I32Or); e.Set(into);
            e.Get(sh); e.I32(7); e.Op(LOp.I32Add); e.Set(sh);
            e.Get(by); e.I32(0x80); e.Op(LOp.I32And); e.BrIf(l);
            e.End();
        }
        var exit = e.Block();
        var top = e.Loop();
        Varint(n);
        e.Get(dst); e.Get(src); e.Get(n); e.Emit(LOp.MemoryCopy);
        e.Get(src); e.Get(n); e.Op(LOp.I32Add); e.Set(src);
        e.Get(dst); e.Get(n); e.Op(LOp.I32Add); e.Set(dst);
        e.Get(dst); e.Get(end); e.Op(LOp.I32GeU); e.BrIf(exit);
        Varint(n);
        Varint(off);
        e.Get(n); e.I32(MinMatch); e.Op(LOp.I32Add); e.Set(n);
        // byte by byte: a match may overlap what it copies
        var copy = e.Loop();
        e.Get(dst); e.Get(dst); e.Get(off); e.Op(LOp.I32Sub); e.Load(LOp.I32Load8U); e.Store(LOp.I32Store8);
        e.Get(dst); e.I32(1); e.Op(LOp.I32Add); e.Set(dst);
        e.Get(n); e.I32(1); e.Op(LOp.I32Sub); e.Tee(n); e.BrIf(copy);
        e.End();
        e.Br(top);
        e.End();
        e.End();
    }

}
