// The shape of Roslyn's BitVector (definite assignment's set of variables): a struct holding the first 64 bits inline and the rest in a
// ulong[], copied by value, cloned, and set/unioned/intersected across the 64-bit boundary; ulong shifts by (i & 63), masks, popcount.
using System;
using System.Collections.Generic;

struct BitVector
{
    private ulong _bits0;
    private ulong[]? _bits;
    private int _capacity;

    public int Capacity => _capacity;

    public bool this[int index]
    {
        get
        {
            if (index < 0) throw new IndexOutOfRangeException();
            if (index >= _capacity) return false;
            int i = index >> 6;
            ulong word = i == 0 ? _bits0 : _bits![i - 1];
            return (word & (1UL << (index & 63))) != 0;
        }
        set
        {
            if (index < 0) throw new IndexOutOfRangeException();
            if (index >= _capacity) { if (!value) return; EnsureCapacity(index + 1); }
            int i = index >> 6;
            ulong mask = 1UL << (index & 63);
            if (i == 0) _bits0 = value ? _bits0 | mask : _bits0 & ~mask;
            else _bits![i - 1] = value ? _bits[i - 1] | mask : _bits[i - 1] & ~mask;
        }
    }

    public void EnsureCapacity(int capacity)
    {
        if (capacity <= _capacity) return;
        int words = (capacity + 63) >> 6;
        if (words > 1)
        {
            int need = words - 1;
            if (_bits == null) _bits = new ulong[need];
            else if (_bits.Length < need) Array.Resize(ref _bits, need);
        }
        _capacity = words << 6;
    }

    public BitVector Clone()
    {
        var r = this;
        if (_bits != null) r._bits = (ulong[])_bits.Clone();
        return r;
    }

    public bool UnionWith(in BitVector other)
    {
        bool changed = false;
        if (other._capacity > _capacity) EnsureCapacity(other._capacity);
        ulong n0 = _bits0 | other._bits0;
        if (n0 != _bits0) { _bits0 = n0; changed = true; }
        if (other._bits != null)
            for (int k = 0; k < other._bits.Length; k++)
            {
                ulong n = _bits![k] | other._bits[k];
                if (n != _bits[k]) { _bits[k] = n; changed = true; }
            }
        return changed;
    }

    public bool IntersectWith(in BitVector other)
    {
        bool changed = false;
        ulong n0 = _bits0 & other._bits0;
        if (n0 != _bits0) { _bits0 = n0; changed = true; }
        if (_bits != null)
            for (int k = 0; k < _bits.Length; k++)
            {
                ulong o = other._bits != null && k < other._bits.Length ? other._bits[k] : 0UL;
                ulong n = _bits[k] & o;
                if (n != _bits[k]) { _bits[k] = n; changed = true; }
            }
        return changed;
    }

    public void Invert()
    {
        _bits0 = ~_bits0;
        if (_bits != null) for (int k = 0; k < _bits.Length; k++) _bits[k] = ~_bits[k];
    }

    public int TrueCount()
    {
        int n = System.Numerics.BitOperations.PopCount(_bits0);
        if (_bits != null) foreach (var w in _bits) n += System.Numerics.BitOperations.PopCount(w);
        return n;
    }

    public override string ToString()
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < _capacity; i++) if (this[i]) sb.Append(i).Append(' ');
        return sb.ToString();
    }

    public static BitVector AllSet(int capacity)
    {
        var v = default(BitVector);
        v.EnsureCapacity(capacity);
        v._bits0 = ~0UL;
        if (v._bits != null) for (int k = 0; k < v._bits.Length; k++) v._bits[k] = ~0UL;
        return v;
    }
}

static class Program
{
    static void Main()
    {
        var a = default(BitVector);
        a[3] = true; a[63] = true; a[64] = true; a[100] = true; a[200] = true;
        Console.WriteLine(a.Capacity + ": " + a);
        var b = a;                    // a copy of the struct: it shares the array until a Clone
        b[100] = false; b[5] = true; b[130] = true;
        Console.WriteLine("a " + a);
        Console.WriteLine("b " + b);
        var c = a.Clone();
        c[100] = false; c[201] = true;
        Console.WriteLine("a " + a);
        Console.WriteLine("c " + c);
        var u = a.Clone();
        Console.WriteLine(u.UnionWith(c) + " " + u);
        Console.WriteLine(u.UnionWith(c) + " " + u.TrueCount());
        var x = AllSetOf(150);
        Console.WriteLine(x.TrueCount() + " " + x.Capacity);
        Console.WriteLine(x.IntersectWith(a) + " " + x);
        x.Invert();
        Console.WriteLine(x.TrueCount());
        var list = new List<BitVector> { a, b, c };
        var t0 = list[0].Clone();
        t0[7] = true;
        list[0] = t0;
        Console.WriteLine(list[0] + "| " + a);
        var arr = new BitVector[3];
        arr[1] = a.Clone();
        arr[1][64] = false;
        Console.WriteLine(arr[0].Capacity + " " + arr[1] + "| " + a[64]);
        for (int i = 0; i < 130; i += 13) { var t = default(BitVector); t[i] = true; Console.Write(t.Capacity + ":" + t.TrueCount() + " "); }
        Console.WriteLine();
        ulong w = 1;
        for (int s = 0; s <= 66; s += 11) Console.Write((w << (s & 63)) + " " + (~0UL >> (s & 63)) + " ");
        Console.WriteLine();
        Console.WriteLine((1UL << 63) + " " + ((1UL << 63) >> 63) + " " + (~0UL << 1) + " " + (0xFFFFUL << 56));
    }

    static BitVector AllSetOf(int n) => BitVector.AllSet(n);
}
