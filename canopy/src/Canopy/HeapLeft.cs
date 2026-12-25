namespace Canopy;

/// <summary>
/// What a card's heap holds when a run begins: whatever a run before has left there. No run may depend on it, so tests fill the heap on purpose.
/// </summary>
enum HeapLeft
{
    /// <summary>It is left as it is.</summary>
    AsItIs,

    /// <summary>Every bit is set.</summary>
    Ones,

    /// <summary>Every word is 1.</summary>
    One,

    /// <summary>Every word is another one, the same in every run.</summary>
    Random,
}

static class HeapFill
{
    /// <summary>Words that are filled at a time.</summary>
    public const int Words = 1 << 20;

    public static uint[] Of(HeapLeft left)
    {
        var words = new uint[Words];
        if (left != HeapLeft.Random) Array.Fill(words, left == HeapLeft.Ones ? uint.MaxValue : 1u);
        else
            for (var (i, x) = (0, 0x9E3779B9u); i < words.Length; i++, x = x * 1664525u + 1013904223u) words[i] = x ^ (x >> 16);
        return words;
    }
}
