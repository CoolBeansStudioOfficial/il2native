using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Canopy.Cpu;

/// <summary>
/// A finite machine that reads one byte of each row. The table has, for each byte, the state that follows each state. Shuffles move all states
/// on at once, so what a stretch of rows does to every state costs about the same as to one (Mytkowicz, Musuvathi, Schulte, ASPLOS 2014).
/// Up to 16 states are one register and one shuffle a row. Up to 64 are one permutation of a register of 64 bytes where the processor has
/// that, and else two or four registers, each with a shuffle for each sixteen states of the table. Where one core looks a state up in an array
/// and waits for it before the next row, a shuffle only waits for itself.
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

    /// <summary>Numbers below 256, as bytes.</summary>
    public static void Narrow(int[] numbers, byte[] bytes, int from, int to)
    {
        var i = from;
        for (; i + 32 <= to; i += 32)
            Vector256.Narrow(
                Vector256.Narrow(Vector256.Create(numbers, i).AsUInt32(), Vector256.Create(numbers, i + 8).AsUInt32()),
                Vector256.Narrow(Vector256.Create(numbers, i + 16).AsUInt32(), Vector256.Create(numbers, i + 24).AsUInt32())).CopyTo(bytes, i);
        for (; i < to; i++) bytes[i] = (byte)numbers[i];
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
        // The identity: each place says what the state of its number becomes.
        for (var i = 0; i < Most; i++) ends[i] = (byte)(start >= 0 ? start : i < states ? i : 0);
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

    /// <summary>Whether all states have become the same.</summary>
    bool IsOne(byte[] at) => !at.AsSpan(1, states - 1).ContainsAnyExcept(at[0]);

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

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    unsafe byte Write(byte[] bytes, byte[] before, int from, int to, byte state)
    {
        var i = from;
        if (one is null)
        {
            var at = (int)state;
            fixed (byte* read = bytes, write = before, next = many, values = Values)
            {
                for (; i < to; i++)
                {
                    write[i] = values[at];
                    at = next[Most * read[i] + at];
                }
            }

            return (byte)at;
        }

        var all = Vector128.Create(state);
        var lookup = Vector128.Create(Values.AsSpan(0, 16));
        if (Sse2.IsSupported)
        {
            fixed (byte* read = bytes, write = before)
            fixed (Vector128<byte>* next = one)
            {
                for (; i + 8 <= to; i += 8)
                {
                    var a0 = all;
                    var a1 = Vector128.ShuffleNative(next[read[i]], a0);
                    var a2 = Vector128.ShuffleNative(next[read[i + 1]], a1);
                    var a3 = Vector128.ShuffleNative(next[read[i + 2]], a2);
                    var a4 = Vector128.ShuffleNative(next[read[i + 3]], a3);
                    var a5 = Vector128.ShuffleNative(next[read[i + 4]], a4);
                    var a6 = Vector128.ShuffleNative(next[read[i + 5]], a5);
                    var a7 = Vector128.ShuffleNative(next[read[i + 6]], a6);
                    all = Vector128.ShuffleNative(next[read[i + 7]], a7);
                    var low = Sse2.UnpackLow(Sse2.UnpackLow(a0, a1).AsUInt16(), Sse2.UnpackLow(a2, a3).AsUInt16()).AsUInt32();
                    var high = Sse2.UnpackLow(Sse2.UnpackLow(a4, a5).AsUInt16(), Sse2.UnpackLow(a6, a7).AsUInt16()).AsUInt32();
                    var eight = Vector128.ShuffleNative(lookup, Sse2.UnpackLow(low, high).AsByte());
                    Unsafe.WriteUnaligned(write + i, eight.AsUInt64().ToScalar());
                }
            }
        }

        for (; i < to; i++)
        {
            before[i] = lookup.GetElement(all.ToScalar());
            all = Vector128.ShuffleNative(one[bytes[i]], all);
        }

        return all.ToScalar();
    }

    /// <summary>Moves every state on over rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    unsafe void Follow(byte[] bytes, int from, int to, byte[] ends)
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
                    var (low, high) = (Vector128.Load(at), Vector128.Load(at + 16));
                    for (var i = from; i < to; i++)
                    {
                        var table = next + Most * bytes[i];
                        var (first, second) = (Vector128.Load(table), Vector128.Load(table + 16));
                        low = Of(first, second, low);
                        high = Of(first, second, high);
                    }

                    low.Store(at);
                    high.Store(at + 16);
                }
                else
                {
                    var (a, b, c, d) = (Vector128.Load(at), Vector128.Load(at + 16), Vector128.Load(at + 32), Vector128.Load(at + 48));
                    for (var i = from; i < to; i++)
                    {
                        var table = next + Most * bytes[i];
                        var (first, second, third, fourth) = (Vector128.Load(table), Vector128.Load(table + 16), Vector128.Load(table + 32), Vector128.Load(table + 48));
                        a = Of(first, second, a) | Of(third, fourth, a - Vector128.Create((byte)32));
                        b = Of(first, second, b) | Of(third, fourth, b - Vector128.Create((byte)32));
                        c = Of(first, second, c) | Of(third, fourth, c - Vector128.Create((byte)32));
                        d = Of(first, second, d) | Of(third, fourth, d - Vector128.Create((byte)32));
                    }

                    a.Store(at);
                    b.Store(at + 16);
                    c.Store(at + 32);
                    d.Store(at + 48);
                }
            }
        }

        // A shuffle gives zero for a number that its table does not have, so the parts of a table are joined.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<byte> Of(Vector128<byte> first, Vector128<byte> second, Vector128<byte> at) =>
            Vector128.Shuffle(first, at) | Vector128.Shuffle(second, at - Vector128.Create((byte)16));
    }
}
