using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Canopy.Cpu;

/// <summary>
/// A finite machine that reads one byte of each row. The table has, for each byte, the state that follows each state. Shuffles move all states
/// on at once, so what a stretch of rows does to every state costs about the same as to one (Mytkowicz, Musuvathi, Schulte, ASPLOS 2014).
/// Up to 16 states are one register and one shuffle a row. Up to 64 are one permutation of a register of 64 bytes where the processor has
/// that, and else two or four registers, each with a shuffle for each sixteen states of the table. Once the state is known, a single shuffle also goes on by a
/// row sooner than a number comes from an array. With more than 16 states it does not, and the array is asked.
/// </summary>
sealed class Machine
{
    /// <summary>The most states there can be.</summary>
    public const int Most = 64;

    /// <summary>How many rows are gone over between two looks at whether all states have met.</summary>
    public const int Block = 1 << 12;

    readonly int states;

    /// <summary>With up to 16 states, what follows them after each byte.</summary>
    readonly Vector128<byte>[]? one;

    /// <summary>With more, what follows state s after byte b is at 64 * b + s.</summary>
    readonly byte[]? many;

    /// <summary>What is written for each state.</summary>
    public readonly byte[] Values = new byte[Most];

    public Machine(int states)
    {
        this.states = states;
        if (states <= 16) one = new Vector128<byte>[256];
        else many = new byte[256 * Most];
    }

    public void Set(int byteRead, int state, byte next)
    {
        if (one is not null) one[byteRead] = one[byteRead].WithElement(state, next);
        else many![Most * byteRead + state] = next;
    }

    /// <summary>For each byte, that no row is known that has it.</summary>
    public static int[] NoRows()
    {
        var rows = new int[256];
        Array.Fill(rows, -1);
        return rows;
    }

    /// <summary>Finds a row for each byte that rows have, another one than the first of all if there is one.</summary>
    public static void FindRows(byte[] bytes, int from, int to, int[] rows)
    {
        if (from == 0 && to > 0)
        {
            if (rows[bytes[0]] < 0) rows[bytes[0]] = 0;
            from = 1;
        }

        Span<byte> known = stackalloc byte[256];
        var count = 0;
        for (var i = 0; i < rows.Length; i++)
            if (rows[i] > 0) known[count++] = (byte)i;
        while (from < to)
        {
            var next = bytes.AsSpan(from, to - from).IndexOfAnyExcept(known[..count]);
            if (next < 0) return;
            from += next;
            rows[bytes[from]] = from;
            known[count++] = bytes[from++];
        }
    }

    /// <summary>
    /// Goes over rows from <paramref name="from"/> to <paramref name="to"/>. Once all states have become the same, what the state is before
    /// a row is written whatever it was at the first.
    /// </summary>
    /// <param name="start">The state at the first row, or -1 if that is not known.</param>
    /// <param name="ends">For each state that there can be at the first row, what it has become at the end.</param>
    /// <returns>The first row that was written, or <paramref name="to"/>.</returns>
    public int Run(byte[] bytes, byte[] before, byte[]? after, int from, int to, int start, byte[] ends)
    {
        Begin(ends, start);
        var written = to;
        for (var begin = from; begin < to; begin += Block)
        {
            var end = Math.Min(begin + Block, to);
            if (written == to && IsOne(ends)) written = begin;
            if (written < to) Array.Fill(ends, Write(bytes, before, after, begin, end, ends[0]));
            else Follow(bytes, begin, end, ends);
        }

        return written;
    }

    /// <summary>What states become where no row has been gone over: each stays, or all are the start if that is known.</summary>
    public void Begin(byte[] ends, int start)
    {
        for (var i = 0; i < Most; i++) ends[i] = (byte)(start >= 0 ? start : i < states ? i : 0);
    }

    /// <summary>Whether all states have become the same.</summary>
    public bool IsOne(byte[] at) => !at.AsSpan(1, states - 1).ContainsAnyExcept(at[0]);

    /// <summary>Writes the state before each row and, if there is room for it, after each, given the one before the first of them. Gives the one after the last.</summary>
    public byte Write(byte[] bytes, byte[] before, byte[]? after, int from, int to, byte state)
    {
        for (var begin = from; begin < to; begin += Block)
        {
            var end = Math.Min(begin + Block, to);
            state = Write(bytes, before, begin, end, state);
            if (after is null) continue;

            // What it is after a row is what it is before the next.
            before.AsSpan(begin + 1, end - begin - 1).CopyTo(after.AsSpan(begin));
            after[end - 1] = Values[state];
        }

        return state;
    }

    unsafe byte Write(byte[] bytes, byte[] before, int from, int to, byte state)
    {
        fixed (byte* read = bytes, write = before, values = Values)
        {
            if (one is not null)
                fixed (Vector128<byte>* next = one) return Written(new(next), new((Vector128<byte>*)values), read, write, from, to, state);
            fixed (byte* next = many) return LookedUp(next, values, read, write, from, to, state);
        }
    }

    // What follows a state after a byte, for as many states as a table has parts of 16.

    readonly unsafe struct One(Vector128<byte>* next)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> After(byte read, Vector128<byte> at) => Vector128.ShuffleNative(next[read], at);
    }

    readonly unsafe struct Two(byte* next)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> After(byte read, Vector128<byte> at) => Of(next + Most * read, at);
    }

    readonly unsafe struct Four(byte* next)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector128<byte> After(byte read, Vector128<byte> at) =>
            Ssse3.IsSupported
                ? (Part(next + Most * read, at) | Part(next + Most * read + 16, at - Vector128.Create((byte)16)))
                    | (Part(next + Most * read + 32, at - Vector128.Create((byte)32)) | Part(next + Most * read + 48, at - Vector128.Create((byte)48)))
                : Vector128.ConditionalSelect(Vector128.LessThan(at, Vector128.Create((byte)32)), Of(next + Most * read, at), Of(next + Most * read + 32, at));

        /// <summary>What 16 entries of a table have for numbers below 16, and zero for others: a shuffle gives that where the highest bit of a number is set.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Part(byte* table, Vector128<byte> at) => Ssse3.Shuffle(Vector128.Load(table), Sse2.AddSaturate(at, Vector128.Create((byte)0x70)));
    }

    /// <summary>What two parts of a table have for numbers below 32. Each gives zero for the numbers of the other.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe Vector128<byte> Of(byte* table, Vector128<byte> at)
    {
        var (first, second) = (Vector128.Load(table), Vector128.Load(table + 16));
        if (Ssse3.IsSupported) return Ssse3.Shuffle(first, at + Vector128.Create((byte)0x70)) | Ssse3.Shuffle(second, at - Vector128.Create((byte)16));
        var low = at & Vector128.Create((byte)15);
        return Vector128.ConditionalSelect(Vector128.Equals(at & Vector128.Create((byte)16), Vector128<byte>.Zero), Vector128.Shuffle(first, low), Vector128.Shuffle(second, low));
    }

    /// <summary>
    /// The same for more states. Two shuffles and what puts them together take 1.0 to 1.25 ns a row on a Ryzen 7 7800X3D, and the array 0.82; on a Core Ultra 9 285H both take
    /// 0.75 (2026-12-28).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static unsafe byte LookedUp(byte* next, byte* values, byte* read, byte* write, int from, int to, nint state)
    {
        var i = from;
        for (; i + 8 <= to; i += 8)
        {
            // Eight are read and written at once. One at a time, 20 M rows took 110 ms in some runs on a Core Ultra 9 285H and 16 in others, with no other difference than where the arrays were.
            var given = Unsafe.ReadUnaligned<ulong>(read + i);
            ulong made = values[state];
            state = next[Most * (nint)(byte)given + state];
            made |= (ulong)values[state] << 8;
            state = next[Most * (nint)(byte)(given >> 8) + state];
            made |= (ulong)values[state] << 16;
            state = next[Most * (nint)(byte)(given >> 16) + state];
            made |= (ulong)values[state] << 24;
            state = next[Most * (nint)(byte)(given >> 24) + state];
            made |= (ulong)values[state] << 32;
            state = next[Most * (nint)(byte)(given >> 32) + state];
            made |= (ulong)values[state] << 40;
            state = next[Most * (nint)(byte)(given >> 40) + state];
            made |= (ulong)values[state] << 48;
            state = next[Most * (nint)(byte)(given >> 48) + state];
            made |= (ulong)values[state] << 56;
            state = next[Most * (nint)(given >> 56) + state];
            Unsafe.WriteUnaligned(write + i, made);
        }

        for (; i < to; i++)
        {
            write[i] = values[state];
            state = next[Most * read[i] + state];
        }

        return (byte)state;
    }

    /// <summary>
    /// The state is in a register, in each of its bytes, and not in one that says where in memory the next is: a shuffle takes one cycle, and a number from
    /// memory four or five.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static unsafe byte Written(One table, One values, byte* read, byte* write, int from, int to, byte state)
    {
        var i = from;
        var at = Vector128.Create(state);
        if (Sse2.IsSupported)
            for (; i + 8 <= to; i += 8)
            {
                var given = Unsafe.ReadUnaligned<ulong>(read + i);
                var a0 = at;
                var a1 = table.After((byte)given, a0);
                var a2 = table.After((byte)(given >> 8), a1);
                var a3 = table.After((byte)(given >> 16), a2);
                var a4 = table.After((byte)(given >> 24), a3);
                var a5 = table.After((byte)(given >> 32), a4);
                var a6 = table.After((byte)(given >> 40), a5);
                var a7 = table.After((byte)(given >> 48), a6);
                at = table.After((byte)(given >> 56), a7);
                var low = Sse2.UnpackLow(Sse2.UnpackLow(a0, a1).AsUInt16(), Sse2.UnpackLow(a2, a3).AsUInt16()).AsUInt32();
                var high = Sse2.UnpackLow(Sse2.UnpackLow(a4, a5).AsUInt16(), Sse2.UnpackLow(a6, a7).AsUInt16()).AsUInt32();
                Unsafe.WriteUnaligned(write + i, values.After(0, Sse2.UnpackLow(low, high).AsByte()).AsUInt64().ToScalar());
            }

        for (; i < to; i++)
        {
            write[i] = values.After(0, at).ToScalar();
            at = table.After(read[i], at);
        }

        return at.ToScalar();
    }

    /// <summary>Moves every state on over rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public unsafe void Follow(byte[] bytes, int from, int to, byte[] ends)
    {
        fixed (byte* at = ends)
        {
            if (one is not null)
            {
                var register = Vector128.Load(at);
                for (var i = from; i < to; i++) register = Vector128.ShuffleNative(one[bytes[i]], register);
                register.Store(at);
                return;
            }

            fixed (byte* next = many)
            {
                if (Avx512Vbmi.IsSupported)
                {
                    var register = Vector512.Load(at);
                    for (var i = from; i < to; i++) register = Avx512Vbmi.PermuteVar64x8(Vector512.Load(next + Most * bytes[i]), register);
                    register.Store(at);
                }
                else if (states <= 32)
                {
                    var table = new Two(next);
                    var (a, b) = (Vector128.Load(at), Vector128.Load(at + 16));
                    for (var i = from; i < to; i++) (a, b) = (table.After(bytes[i], a), table.After(bytes[i], b));
                    a.Store(at);
                    b.Store(at + 16);
                }
                else
                {
                    var table = new Four(next);
                    var (a, b, c, d) = (Vector128.Load(at), Vector128.Load(at + 16), Vector128.Load(at + 32), Vector128.Load(at + 48));
                    for (var i = from; i < to; i++) (a, b, c, d) = (table.After(bytes[i], a), table.After(bytes[i], b), table.After(bytes[i], c), table.After(bytes[i], d));
                    a.Store(at);
                    b.Store(at + 16);
                    c.Store(at + 32);
                    d.Store(at + 48);
                }
            }
        }
    }
}
