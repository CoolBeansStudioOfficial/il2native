using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Canopy.Cpu;

/// <summary>
/// What one core knows while states go up a tree, where the states of children may be combined in any order and grouping.
/// A row's word holds how many children are still to come and their state so far. A core collects what it has for one row
/// before it changes the word, so many cores can work on the children of one row without waiting for each other.
/// </summary>
/// <param name="words">A word for each row. The low bits are the state.</param>
/// <param name="combined">The state of two states together.</param>
[EditorBrowsable(EditorBrowsableState.Never)]
public ref struct Rising(int[] words, ReadOnlySpan<byte> combined, bool isShared)
{
    /// <summary>How many bits of a word are for the state.</summary>
    public const int Bits = 3;

    /// <summary>What the rest of a word can count, without the bit for solved rows.</summary>
    public const int MostRows = int.MaxValue >> Bits;

    const int States = 1 << Bits, Places = 64;

    /// <summary>A row that has been solved has this bit, so nobody takes it for one without children.</summary>
    const int Solved = int.MinValue;

    readonly int[] words = words;
    readonly ReadOnlySpan<byte> combined = combined;
    readonly bool isShared = isShared;

    /// <summary>The rows that something is collected for, and what: how many children, and their state.</summary>
    readonly (int Row, int Word)[] held = NewPlaces();

    int next = -1;
    int drained;

    /// <summary>After so many rows that nothing was held for, a core decides whether to hold anything: only if every fifth row or more found something.</summary>
    const int Sampled = 256;

    int found, missed;
    bool isDirect;

    static (int, int)[] NewPlaces()
    {
        var places = new (int, int)[Places];
        Array.Fill(places, (-1, 0));
        return places;
    }

    /// <summary>A row whose children are all solved, or -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Take()
    {
        var row = next;
        next = -1;
        return row;
    }

    /// <summary>Hands the state of a child to its parent.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Give(int parent, int state)
    {
        // Where few rows that follow each other have one parent, it is gone on with at once, while it is near.
        if (isDirect)
        {
            Pass(parent, States | state);
            return;
        }

        ref var place = ref held[parent & (Places - 1)];
        if (place.Row == parent)
        {
            found++;
            place.Word = (place.Word & -States) + States | combined[(place.Word & (States - 1)) << Bits | state];
            return;
        }

        if (++missed == Sampled) isDirect = found < Sampled / 4;
        if (place.Row >= 0) Pass(place.Row, place.Word);
        place = (parent, States | state);
        drained = 0;
    }

    /// <summary>Passes on something of what was collected. Returns false if there is nothing left.</summary>
    public bool Drain()
    {
        for (; drained < Places; drained++)
        {
            ref var place = ref held[drained];
            if (place.Row < 0) continue;
            var (row, word) = place;
            place.Row = -1;
            Pass(row, word);
            return true;
        }

        return false;
    }

    void Pass(int row, int word)
    {
        ref var target = ref words[row];
        while (true)
        {
            var before = isShared ? Volatile.Read(ref target) : target;
            var after = (before & -States) - (word & -States) | combined[(before & (States - 1)) << Bits | word & (States - 1)];
            if (after < States) after |= Solved;
            if (!isShared) target = after;
            else if (Interlocked.CompareExchange(ref target, after, before) != before) continue;
            if (after < 0) next = row;
            return;
        }
    }

    /// <summary>Counts the children of rows, a part of them at a time.</summary>
    internal static void Count(int[] link, int[] words, int from, int to, bool isShared)
    {
        // Children of one row are often next to each other.
        for (var i = from; i < to;)
        {
            var parent = link[i];
            var first = i++;
            while (i < to && link[i] == parent) i++;
            if (parent < 0) continue;
            if (isShared) Interlocked.Add(ref words[parent], (i - first) << Bits);
            else words[parent] += (i - first) << Bits;
        }
    }
}
