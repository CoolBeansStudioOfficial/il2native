using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Canopy.Cpu;

/// <summary>
/// A finite machine that reads one byte of each row. The table has, for each byte, the state that follows each of 16 states. One shuffle of
/// a register moves all of them on at once, so what a stretch of rows does to every state costs the same as to one (Mytkowicz, Musuvathi,
/// Schulte, ASPLOS 2014). Where one core looks a state up in an array and waits for it before the next row, a shuffle only waits for itself.
/// </summary>
static class Machine
{
    /// <summary>How many rows are gone over between two looks at whether all states have met.</summary>
    const int Block = 1 << 12;

    /// <summary>
    /// Goes over rows from <paramref name="from"/> to <paramref name="to"/> with a register that says for each state at the first of them what it
    /// has become. Once all have become the same, what the state is before a row is written whatever it was at the first.
    /// </summary>
    /// <param name="values">What is written for each state.</param>
    /// <param name="states">How many there are.</param>
    /// <param name="at">The register, which is all of one state if that is known.</param>
    /// <returns>The first row that was written, or <paramref name="to"/>.</returns>
    public static int Run(byte[] bytes, Vector128<byte>[] table, Vector128<byte> values, int states, byte[] before, int from, int to, ref Vector128<byte> at)
    {
        var written = to;
        for (var begin = from; begin < to; begin += Block)
        {
            var end = Math.Min(begin + Block, to);
            if (written == to && IsOne(at, states)) written = begin;
            at = written < to ? Write(bytes, table, values, before, begin, end, at) : Follow(bytes, table, begin, end, at);
        }

        return written;
    }

    /// <summary>Writes the state before each row, given the one before the first of them in every place of the register.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static unsafe Vector128<byte> Write(byte[] bytes, Vector128<byte>[] table, Vector128<byte> values, byte[] before, int from, int to, Vector128<byte> at)
    {
        var i = from;
        if (Sse2.IsSupported)
        {
            fixed (byte* read = bytes, write = before)
            fixed (Vector128<byte>* next = table)
            {
                for (; i + 8 <= to; i += 8)
                {
                    var a0 = at;
                    var a1 = Vector128.ShuffleNative(next[read[i]], a0);
                    var a2 = Vector128.ShuffleNative(next[read[i + 1]], a1);
                    var a3 = Vector128.ShuffleNative(next[read[i + 2]], a2);
                    var a4 = Vector128.ShuffleNative(next[read[i + 3]], a3);
                    var a5 = Vector128.ShuffleNative(next[read[i + 4]], a4);
                    var a6 = Vector128.ShuffleNative(next[read[i + 5]], a5);
                    var a7 = Vector128.ShuffleNative(next[read[i + 6]], a6);
                    at = Vector128.ShuffleNative(next[read[i + 7]], a7);
                    var low = Sse2.UnpackLow(Sse2.UnpackLow(a0, a1).AsUInt16(), Sse2.UnpackLow(a2, a3).AsUInt16()).AsUInt32();
                    var high = Sse2.UnpackLow(Sse2.UnpackLow(a4, a5).AsUInt16(), Sse2.UnpackLow(a6, a7).AsUInt16()).AsUInt32();
                    var eight = Vector128.ShuffleNative(values, Sse2.UnpackLow(low, high).AsByte());
                    Unsafe.WriteUnaligned(write + i, eight.AsUInt64().ToScalar());
                }
            }
        }

        for (; i < to; i++)
        {
            before[i] = values.GetElement(at.ToScalar());
            at = Vector128.ShuffleNative(table[bytes[i]], at);
        }

        return at;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    static Vector128<byte> Follow(byte[] bytes, Vector128<byte>[] table, int from, int to, Vector128<byte> at)
    {
        for (var i = from; i < to; i++) at = Vector128.ShuffleNative(table[bytes[i]], at);
        return at;
    }

    /// <summary>Whether all states have become the same.</summary>
    static bool IsOne(Vector128<byte> at, int states)
    {
        var first = Vector128.Create(at.ToScalar());
        var same = Vector128.Equals(at, first).ExtractMostSignificantBits();
        var all = (1u << states) - 1;
        return (same & all) == all;
    }
}
