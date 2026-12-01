// live: 0
// Objects published by Interlocked.CompareExchange into the fields of an immortal root object (a type's object and its lazily made cache are such): every thread sees the one object each slot
// holds, none is freed while a slot or a thread holds it, and all are freed in the end.
using System;
using System.Threading;

sealed class Info { public int V; }
sealed class Cache { public int Flags; public int Cached; public object? Extra; public Info? Info; }
sealed class Root
{
    Cache? c0;
    Cache? c1;
    Cache? c2;
    Cache? c3;
    Cache? c4;
    Cache? c5;
    Cache? c6;
    Cache? c7;
    Cache? c8;
    Cache? c9;
    Cache? c10;
    Cache? c11;
    Cache? c12;
    Cache? c13;
    Cache? c14;
    Cache? c15;
    Cache? c16;
    Cache? c17;
    Cache? c18;
    Cache? c19;
    Cache? c20;
    Cache? c21;
    Cache? c22;
    Cache? c23;
    Cache? c24;
    Cache? c25;
    Cache? c26;
    Cache? c27;
    Cache? c28;
    Cache? c29;
    Cache? c30;
    Cache? c31;
    Cache? c32;
    Cache? c33;
    Cache? c34;
    Cache? c35;
    Cache? c36;
    Cache? c37;
    Cache? c38;
    Cache? c39;
    Cache? c40;
    Cache? c41;
    Cache? c42;
    Cache? c43;
    Cache? c44;
    Cache? c45;
    Cache? c46;
    Cache? c47;
    Cache? c48;
    Cache? c49;
    Cache? c50;
    Cache? c51;
    Cache? c52;
    Cache? c53;
    Cache? c54;
    Cache? c55;
    Cache? c56;
    Cache? c57;
    Cache? c58;
    Cache? c59;
    Cache? c60;
    Cache? c61;
    Cache? c62;
    Cache? c63;
    public Cache Get(int i)
    {
        switch (i)
        {
            case 0: return Volatile.Read(ref c0) ?? Interlocked.CompareExchange(ref c0, new Cache(), null) ?? c0!;
            case 1: return Volatile.Read(ref c1) ?? Interlocked.CompareExchange(ref c1, new Cache(), null) ?? c1!;
            case 2: return Volatile.Read(ref c2) ?? Interlocked.CompareExchange(ref c2, new Cache(), null) ?? c2!;
            case 3: return Volatile.Read(ref c3) ?? Interlocked.CompareExchange(ref c3, new Cache(), null) ?? c3!;
            case 4: return Volatile.Read(ref c4) ?? Interlocked.CompareExchange(ref c4, new Cache(), null) ?? c4!;
            case 5: return Volatile.Read(ref c5) ?? Interlocked.CompareExchange(ref c5, new Cache(), null) ?? c5!;
            case 6: return Volatile.Read(ref c6) ?? Interlocked.CompareExchange(ref c6, new Cache(), null) ?? c6!;
            case 7: return Volatile.Read(ref c7) ?? Interlocked.CompareExchange(ref c7, new Cache(), null) ?? c7!;
            case 8: return Volatile.Read(ref c8) ?? Interlocked.CompareExchange(ref c8, new Cache(), null) ?? c8!;
            case 9: return Volatile.Read(ref c9) ?? Interlocked.CompareExchange(ref c9, new Cache(), null) ?? c9!;
            case 10: return Volatile.Read(ref c10) ?? Interlocked.CompareExchange(ref c10, new Cache(), null) ?? c10!;
            case 11: return Volatile.Read(ref c11) ?? Interlocked.CompareExchange(ref c11, new Cache(), null) ?? c11!;
            case 12: return Volatile.Read(ref c12) ?? Interlocked.CompareExchange(ref c12, new Cache(), null) ?? c12!;
            case 13: return Volatile.Read(ref c13) ?? Interlocked.CompareExchange(ref c13, new Cache(), null) ?? c13!;
            case 14: return Volatile.Read(ref c14) ?? Interlocked.CompareExchange(ref c14, new Cache(), null) ?? c14!;
            case 15: return Volatile.Read(ref c15) ?? Interlocked.CompareExchange(ref c15, new Cache(), null) ?? c15!;
            case 16: return Volatile.Read(ref c16) ?? Interlocked.CompareExchange(ref c16, new Cache(), null) ?? c16!;
            case 17: return Volatile.Read(ref c17) ?? Interlocked.CompareExchange(ref c17, new Cache(), null) ?? c17!;
            case 18: return Volatile.Read(ref c18) ?? Interlocked.CompareExchange(ref c18, new Cache(), null) ?? c18!;
            case 19: return Volatile.Read(ref c19) ?? Interlocked.CompareExchange(ref c19, new Cache(), null) ?? c19!;
            case 20: return Volatile.Read(ref c20) ?? Interlocked.CompareExchange(ref c20, new Cache(), null) ?? c20!;
            case 21: return Volatile.Read(ref c21) ?? Interlocked.CompareExchange(ref c21, new Cache(), null) ?? c21!;
            case 22: return Volatile.Read(ref c22) ?? Interlocked.CompareExchange(ref c22, new Cache(), null) ?? c22!;
            case 23: return Volatile.Read(ref c23) ?? Interlocked.CompareExchange(ref c23, new Cache(), null) ?? c23!;
            case 24: return Volatile.Read(ref c24) ?? Interlocked.CompareExchange(ref c24, new Cache(), null) ?? c24!;
            case 25: return Volatile.Read(ref c25) ?? Interlocked.CompareExchange(ref c25, new Cache(), null) ?? c25!;
            case 26: return Volatile.Read(ref c26) ?? Interlocked.CompareExchange(ref c26, new Cache(), null) ?? c26!;
            case 27: return Volatile.Read(ref c27) ?? Interlocked.CompareExchange(ref c27, new Cache(), null) ?? c27!;
            case 28: return Volatile.Read(ref c28) ?? Interlocked.CompareExchange(ref c28, new Cache(), null) ?? c28!;
            case 29: return Volatile.Read(ref c29) ?? Interlocked.CompareExchange(ref c29, new Cache(), null) ?? c29!;
            case 30: return Volatile.Read(ref c30) ?? Interlocked.CompareExchange(ref c30, new Cache(), null) ?? c30!;
            case 31: return Volatile.Read(ref c31) ?? Interlocked.CompareExchange(ref c31, new Cache(), null) ?? c31!;
            case 32: return Volatile.Read(ref c32) ?? Interlocked.CompareExchange(ref c32, new Cache(), null) ?? c32!;
            case 33: return Volatile.Read(ref c33) ?? Interlocked.CompareExchange(ref c33, new Cache(), null) ?? c33!;
            case 34: return Volatile.Read(ref c34) ?? Interlocked.CompareExchange(ref c34, new Cache(), null) ?? c34!;
            case 35: return Volatile.Read(ref c35) ?? Interlocked.CompareExchange(ref c35, new Cache(), null) ?? c35!;
            case 36: return Volatile.Read(ref c36) ?? Interlocked.CompareExchange(ref c36, new Cache(), null) ?? c36!;
            case 37: return Volatile.Read(ref c37) ?? Interlocked.CompareExchange(ref c37, new Cache(), null) ?? c37!;
            case 38: return Volatile.Read(ref c38) ?? Interlocked.CompareExchange(ref c38, new Cache(), null) ?? c38!;
            case 39: return Volatile.Read(ref c39) ?? Interlocked.CompareExchange(ref c39, new Cache(), null) ?? c39!;
            case 40: return Volatile.Read(ref c40) ?? Interlocked.CompareExchange(ref c40, new Cache(), null) ?? c40!;
            case 41: return Volatile.Read(ref c41) ?? Interlocked.CompareExchange(ref c41, new Cache(), null) ?? c41!;
            case 42: return Volatile.Read(ref c42) ?? Interlocked.CompareExchange(ref c42, new Cache(), null) ?? c42!;
            case 43: return Volatile.Read(ref c43) ?? Interlocked.CompareExchange(ref c43, new Cache(), null) ?? c43!;
            case 44: return Volatile.Read(ref c44) ?? Interlocked.CompareExchange(ref c44, new Cache(), null) ?? c44!;
            case 45: return Volatile.Read(ref c45) ?? Interlocked.CompareExchange(ref c45, new Cache(), null) ?? c45!;
            case 46: return Volatile.Read(ref c46) ?? Interlocked.CompareExchange(ref c46, new Cache(), null) ?? c46!;
            case 47: return Volatile.Read(ref c47) ?? Interlocked.CompareExchange(ref c47, new Cache(), null) ?? c47!;
            case 48: return Volatile.Read(ref c48) ?? Interlocked.CompareExchange(ref c48, new Cache(), null) ?? c48!;
            case 49: return Volatile.Read(ref c49) ?? Interlocked.CompareExchange(ref c49, new Cache(), null) ?? c49!;
            case 50: return Volatile.Read(ref c50) ?? Interlocked.CompareExchange(ref c50, new Cache(), null) ?? c50!;
            case 51: return Volatile.Read(ref c51) ?? Interlocked.CompareExchange(ref c51, new Cache(), null) ?? c51!;
            case 52: return Volatile.Read(ref c52) ?? Interlocked.CompareExchange(ref c52, new Cache(), null) ?? c52!;
            case 53: return Volatile.Read(ref c53) ?? Interlocked.CompareExchange(ref c53, new Cache(), null) ?? c53!;
            case 54: return Volatile.Read(ref c54) ?? Interlocked.CompareExchange(ref c54, new Cache(), null) ?? c54!;
            case 55: return Volatile.Read(ref c55) ?? Interlocked.CompareExchange(ref c55, new Cache(), null) ?? c55!;
            case 56: return Volatile.Read(ref c56) ?? Interlocked.CompareExchange(ref c56, new Cache(), null) ?? c56!;
            case 57: return Volatile.Read(ref c57) ?? Interlocked.CompareExchange(ref c57, new Cache(), null) ?? c57!;
            case 58: return Volatile.Read(ref c58) ?? Interlocked.CompareExchange(ref c58, new Cache(), null) ?? c58!;
            case 59: return Volatile.Read(ref c59) ?? Interlocked.CompareExchange(ref c59, new Cache(), null) ?? c59!;
            case 60: return Volatile.Read(ref c60) ?? Interlocked.CompareExchange(ref c60, new Cache(), null) ?? c60!;
            case 61: return Volatile.Read(ref c61) ?? Interlocked.CompareExchange(ref c61, new Cache(), null) ?? c61!;
            case 62: return Volatile.Read(ref c62) ?? Interlocked.CompareExchange(ref c62, new Cache(), null) ?? c62!;
            case 63: return Volatile.Read(ref c63) ?? Interlocked.CompareExchange(ref c63, new Cache(), null) ?? c63!;
        }
        throw new ArgumentOutOfRangeException();
    }
    public void SetFlag(int i, int flag, bool value)
    {
        Cache c = Get(i);
        int old = c.Flags;
        int next = value ? (old | flag) : old;
        if (Interlocked.CompareExchange(ref c.Flags, next, old) == old)
        {
            int oc = c.Cached;
            Interlocked.CompareExchange(ref c.Cached, oc | flag, oc);
        }
    }
    public bool Flag(int i, int flag)
    {
        Cache c = Get(i);
        if ((c.Cached & flag) != 0) return (c.Flags & flag) != 0;
        SetFlag(i, flag, (flag & 5) != 0);
        return (Get(i).Flags & flag) != 0;
    }
}

static class Program
{
    static void Main()
    {
        const int Slots = 64, Threads = 8;
        var root = new Root();
        var go = new ManualResetEventSlim();
        long wrong = 0;
        var threads = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            int id = t;
            threads[t] = new Thread(() =>
            {
                go.Wait();
                for (int i = 0; i < Slots; i++)
                {
                    int s = (i + id * 7) % Slots;
                    for (int f = 1; f <= 16; f <<= 1)
                        if (root.Flag(s, f) != ((f & 5) != 0)) Interlocked.Increment(ref wrong);
                    var c = root.Get(s);
                    Interlocked.CompareExchange(ref c.Info, new Info { V = id }, null);
                    if (c.Info == null) Interlocked.Increment(ref wrong);
                }
            });
            threads[t].Start();
        }
        go.Set();
        foreach (var t in threads) t.Join();
        int same = 0;
        for (int i = 0; i < Slots; i++) if (ReferenceEquals(root.Get(i), root.Get(i)) && root.Get(i).Info != null) same++;
        Console.WriteLine("wrong " + wrong + " published " + same);
    }
}
