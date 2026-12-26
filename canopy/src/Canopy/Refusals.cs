namespace Canopy;

/// <summary>
/// What a chain of runs has found out about the memory and the rounds that a program needs on a device. It is carried by the options from
/// one run to the next, so a run is a function of its input and its options. All of it is in bytes.
/// </summary>
sealed record Tried
{
    public static Tried Nothing { get; } = new();

    /// <summary>The most that a run had which was too little, and what it knew to be needed. Zero if none lacked any.</summary>
    public long Had { get; init; }

    public long Needed { get; init; }

    /// <summary>How many runs in a row had too little.</summary>
    public int Lacks { get; init; }

    /// <summary>
    /// The least that the card has refused. A card cannot say how much memory it will give: it says no, and on some the device is lost
    /// with that.
    /// </summary>
    public long Refused { get; init; } = long.MaxValue;

    public int Refusals { get; init; }

    /// <summary>
    /// The largest piece that a card is asked for at once. A card may refuse one that is larger than a part of its memory and still give several
    /// that are smaller: Vulkan shows an AMD chip's own memory as a part of 256 MiB, and no single buffer may be larger.
    /// </summary>
    public long Piece { get; init; } = long.MaxValue;

    /// <summary>Pieces are not made smaller than this.</summary>
    const long LeastPiece = 1L << 26;

    /// <summary>What the outputs of a run took that finished. Zero if none has.</summary>
    public long Answer { get; init; }

    /// <summary>How many times as many rounds a loop is given as its input's size calls for.</summary>
    public int Rounds { get; init; } = 1;

    /// <summary>How many rounds each loop is given, if a run that finished has shown it. A round that has nothing to do takes time too.</summary>
    public IReadOnlyList<int> Taken { get; init; } = [];


    /// <summary>
    /// Whether it is time to look for what the card holds. One refusal may be only that the card was full for a moment, so a program that
    /// has not lacked memory asks the same again. The search begins after a lack, or after a second refusal.
    /// </summary>
    public bool IsSearching => Refused != long.MaxValue && (Lacks > 0 || Refusals > 1);

    /// <summary>
    /// The most that a run may ask of a card that refused some: half of what was refused, or, where that is no more than what is needed at
    /// least, halfway between the two. Null if nothing lies between them, so the card cannot hold the run.
    /// </summary>
    /// <param name="needed">What the run is known to need, whatever the runs before have found.</param>
    public long? MostToAsk(long needed)
    {
        var least = Math.Max(Math.Max(Had, Needed), needed);
        var between = Refused - least;
        return between <= least / 16 ? null : Refused / 2 > least ? Refused / 2 : least + between / 2;
    }

    /// <summary>After a run that had too little.</summary>
    public Tried Lacking(long had, long needed) => this with { Had = Math.Max(Had, had), Needed = Math.Max(Needed, needed), Lacks = Lacks + 1 };

    /// <summary>After a card that did not give what was asked for.</summary>
    /// <param name="piece">The largest piece of it.</param>
    public Tried Refusing(long asked, long piece) => this with
    {
        Refused = Math.Min(Refused, asked), Refusals = Refusals + 1, Piece = Math.Min(Piece, Math.Max(piece / 2, LeastPiece)),
    };
}