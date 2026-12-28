namespace Canopy.WebGpu;

/// <summary>Where things are in the state buffer, in words. After these come row counts, columns and the list of used places.</summary>
static class GpuState
{
    /// <summary>0 while all is well, or <see cref="NoRoom"/>, <see cref="Broken"/> or <see cref="NoRounds"/>.</summary>
    public const int Failure = 0;

    /// <summary>
    /// Not zero once the loop being run has ended, so that the rounds left do nothing. It is 1 until each preparation of a round has
    /// given its kernels nothing to do, and then more.
    /// </summary>
    public const int Ended = 1;

    public const int Used = 2;
    public const int Most = 3;
    public const int Room = 4;

    /// <summary>
    /// How many columns have a place, and where the list of them begins, in the order of their places. For each it has where the state
    /// says it, where it begins and how many words it has. One thread goes through the list, and waits for memory whenever it must see a
    /// number before it reads the next. So it reads and moves several entries at once.
    /// </summary>
    public const int Placed = 5;
    public const int Places = 8;

    /// <summary>How many words the list has for each.</summary>
    public const int WordsPerPlace = 3;

    /// <summary>How many words after the list may be read and written, because it is moved in blocks.</summary>
    public const int AfterPlaces = 16;

    /// <summary>The words that were missing, or which promise was broken.</summary>
    public const int Detail = 6;

    /// <summary>Whether the outputs fit in the result.</summary>
    public const int Published = 7;

    /// <summary>
    /// Which groups of rows a kernel that is run in parts takes: from the first of these to before the second. A preparation says
    /// all of them unless it says otherwise.
    /// </summary>
    public const int PartFirst = 9, PartEnd = 10;

    /// <summary>How many of the words in use nobody needs: room for rows of which it is not known yet how many there are.</summary>
    public const int Spare = 11;

    /// <summary>Where row counts begin. The generator's <c>WgslKernels</c> has the same number.</summary>
    public const int FirstCount = 16;

    public const uint NoRoom = 1;
    public const uint Broken = 2;
    public const uint NoRounds = 3;
}
