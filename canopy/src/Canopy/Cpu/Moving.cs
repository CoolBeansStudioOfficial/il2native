using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Canopy.Cpu;

/// <summary>What only moves numbers, or adds them up.</summary>
static unsafe class Moving
{
    /// <summary>Copies the first entries of a column to a place in another one of the same kind.</summary>
    public static void Copy(Array from, Array to, int at, int rows, Workers workers)
    {
        if (from is long[] wide) workers.For(rows, (_, begin, end) => wide.AsSpan(begin, end - begin).CopyTo(((long[])to).AsSpan(at + begin)));
        else if (from is int[] narrow) workers.For(rows, (_, begin, end) => narrow.AsSpan(begin, end - begin).CopyTo(((int[])to).AsSpan(at + begin)));
        else Array.Copy(from, 0, to, at, rows);
    }

    /// <summary>Gives the first entries of a column one value.</summary>
    public static void Fill<T>(T[] to, T value, int rows, Workers workers) => workers.For(rows, (_, begin, end) => to.AsSpan(begin, end - begin).Fill(value));

    public static void AddTo(Span<long> numbers, long amount)
    {
        foreach (ref var several in MemoryMarshal.Cast<long, Vector<long>>(numbers)) several += new Vector<long>(amount);
        for (var i = numbers.Length / Vector<long>.Count * Vector<long>.Count; i < numbers.Length; i++) numbers[i] = unchecked(numbers[i] + amount);
    }

    public static void AddTo(Span<int> numbers, int amount)
    {
        foreach (ref var several in MemoryMarshal.Cast<int, Vector<int>>(numbers)) several += new Vector<int>(amount);
        for (var i = numbers.Length / Vector<int>.Count * Vector<int>.Count; i < numbers.Length; i++) numbers[i] = unchecked(numbers[i] + amount);
    }

    public static long Total(ReadOnlySpan<long> numbers)
    {
        var all = Vector<long>.Zero;
        foreach (var several in MemoryMarshal.Cast<long, Vector<long>>(numbers)) all += several;
        var total = Vector.Sum(all);
        for (var i = numbers.Length / Vector<long>.Count * Vector<long>.Count; i < numbers.Length; i++) total = unchecked(total + numbers[i]);
        return total;
    }

    /// <summary>The total before each number, from what comes before the first.</summary>
    /// <param name="isFar">
    /// Whether what is written is more than the last cache holds. Then it goes past the caches, a line at a time. Otherwise memory would send
    /// every line first, only to have all of it replaced.
    /// </param>
    public static void RunningTotal(ReadOnlySpan<long> amounts, Span<long> before, long total, bool isFar)
    {
        const int Line = 64;
        var i = 0;
        if (Avx512F.IsSupported)
            fixed (long* read = amounts, write = before)
            {
                for (; i < amounts.Length && (nuint)(write + i) % Line != 0; i++) (write[i], total) = (total, unchecked(total + read[i]));

                // In a vector, each number adds the one before it, then what the two before that have, and then what the four before that have.
                var (carried, last) = (Vector512.Create(total), Vector512.Create((long)Vector512<long>.Count - 1));
                for (; i <= amounts.Length - Vector512<long>.Count; i += Vector512<long>.Count)
                {
                    var sums = Vector512.Load(read + i);
                    sums += Avx512F.AlignRight64(sums, Vector512<long>.Zero, 7);
                    sums += Avx512F.AlignRight64(sums, Vector512<long>.Zero, 6);
                    sums += Avx512F.AlignRight64(sums, Vector512<long>.Zero, 4);
                    var totals = carried + Avx512F.AlignRight64(sums, Vector512<long>.Zero, 7);
                    if (isFar) Vector512.StoreAlignedNonTemporal(totals, write + i);
                    else totals.StoreAligned(write + i);
                    carried += Avx512F.PermuteVar8x64(sums, last);
                }

                total = carried.ToScalar();
                if (isFar) Sse.StoreFence();
            }

        for (; i < amounts.Length; i++) (before[i], total) = (total, unchecked(total + amounts[i]));
    }
}
