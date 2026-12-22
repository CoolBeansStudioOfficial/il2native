using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Canopy.Parallel;

namespace Canopy.Cpu;

/// <summary>Computes some rows of the columns that one step writes.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate void CpuKernel(CpuColumns columns, int from, int to, CpuRows made);

/// <summary>Rows that one kernel makes, when their number is known only at the end.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CpuRows
{
    const int First = 64;

    readonly string kinds;
    readonly Arrays? arrays;

    internal CpuRows(string kinds, Arrays? arrays = null)
    {
        (this.kinds, this.arrays) = (kinds, arrays);
        Columns = [.. kinds.Select(kind => kind == 'w' ? (Array)new long[First] : new int[First])];
    }

    /// <summary>For facts that spread: what is still to go on with.</summary>
    public CpuSpread Spread { get; internal init; } = null!;

    /// <summary>For climbing a tree: how many rows to go up before leaving the rest for later.</summary>
    public int Furthest { get; internal init; } = int.MaxValue;

    /// <summary>
    /// For a tree where every row comes after its parent, or every row before it: which way to go over the rows once. If not
    /// all are like that, zero.
    /// </summary>
    public int Direction { get; internal init; }

    /// <summary>For climbing a tree: whether rows were left.</summary>
    public bool IsLeft { get; set; }

    /// <summary>Whether other cores change the same places.</summary>
    public bool IsShared { get; internal init; }

    /// <summary>For the general form: the rows of each result, and the bytes of each that writes some.</summary>
    public CpuRows[] Results { get; internal init; } = [];

    public CpuBytes[] Written { get; internal init; } = [];

    /// <summary>For the general form: what is carried to the first row and, afterwards, what the last row leaves.</summary>
    public long[] Carried { get; internal init; } = [];

    internal Array[] Columns { get; }

    /// <summary>How many rows there are.</summary>
    public int Count { get; set; }

    /// <summary>How many rows there is room for.</summary>
    public int Size { get; private set; } = First;

    public int[] Narrow(int column) => (int[])Columns[column];

    public long[] Wide(int column) => (long[])Columns[column];

    /// <summary>Makes room for more rows, and keeps those there are.</summary>
    public void Grow()
    {
        var larger = checked(2 * Size);
        for (var i = 0; i < Columns.Length; i++)
        {
            Array column = kinds[i] == 'w' ? arrays?.Rent<long>(larger) ?? new long[larger] : arrays?.Rent<int>(larger) ?? new int[larger];
            Array.Copy(Columns[i], column, Size);
            arrays?.Return(Columns[i]);
            Columns[i] = column;
        }

        Size = larger;
    }
}

/// <summary>The columns of a run, by number.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CpuColumns
{
    readonly Array?[] columns;
    readonly int[] counts;

    /// <summary>The facts that the current repeat produces, by number.</summary>
    internal Dictionary<int, Grown> Grown { get; } = [];

    /// <summary>What decides which facts of the current repeat are next, if anything does.</summary>
    internal BestFirst? Choice { get; set; }

    /// <summary>How many rows each <see cref="Parallel.Chain"/> has, by its heads.</summary>
    internal Dictionary<int, int> Chained { get; } = [];

    /// <summary>Adds a word to the hash of a key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Hash(uint hash, int word) => (hash ^ (uint)word) * 0x9E3779B1u;

    /// <summary>Where the list of a hash begins, among a power of two of them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Slot(uint hash, int length) => (int)((hash ^ (hash >> 15)) & (uint)(length - 1));

    /// <summary>The bucket of a hash among any number of them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Bucket(uint hash, int buckets) => (int)((hash ^ (hash >> 15)) % (uint)Math.Max(buckets, 1));

    /// <summary>As many numbers as a vector has, from bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<int> Widen(byte[] column, int row)
    {
        if (Vector<int>.Count == 8)
        {
            var words = Vector128.WidenLower(Vector128.CreateScalarUnsafe(BinaryPrimitives.ReadUInt64LittleEndian(column.AsSpan(row, 8))).AsByte());
            return Vector256.Create(Vector128.WidenLower(words), Vector128.WidenUpper(words)).AsInt32().AsVector();
        }

        Span<int> all = stackalloc int[Vector<int>.Count];
        for (var i = 0; i < all.Length; i++) all[i] = column[row + i];
        return new(all);
    }

    /// <summary>Makes a word at least as large as another.</summary>
    public static void Raise(ref int place, uint word, bool isShared)
    {
        if (!isShared) place = (int)word;
        else for (var held = Volatile.Read(ref place); word > (uint)held && Interlocked.CompareExchange(ref place, (int)word, held) is var now && now != held;) held = now;
    }

    /// <summary>Makes a word at most as large as another.</summary>
    public static void Lower(ref int place, uint word, bool isShared)
    {
        if (!isShared) place = (int)word;
        else for (var held = Volatile.Read(ref place); word < (uint)held && Interlocked.CompareExchange(ref place, (int)word, held) is var now && now != held;) held = now;
    }

    /// <summary>Whether a row is one of the few that are picked as if at random.</summary>
    public static bool IsSampled(int row)
    {
        var mixed = (uint)row;
        mixed = (mixed ^ (mixed >> 16)) * 0x85EBCA6Bu;
        mixed = (mixed ^ (mixed >> 13)) * 0xC2B2AE35u;
        return ((mixed ^ (mixed >> 16)) & 31) == 0;
    }

    /// <summary>A number that is negative until another core has written it, or if that takes too long, or without a row.</summary>
    public static int Await(int[] column, int row)
    {
        if (row < 0) return -1;
        var spin = new SpinWait();
        for (var i = 0; i < 256 && Volatile.Read(ref column[row]) < 0; i++) spin.SpinOnce();
        return Volatile.Read(ref column[row]);
    }

    internal CpuColumns(int count, int[] counts) => (columns, this.counts) = (new Array?[count], counts);

    internal Array? this[int column]
    {
        get => columns[column];
        set => columns[column] = value;
    }

    /// <summary>How many rows a table has.</summary>
    public int Rows(int count) => counts[count];

    /// <summary>Whether a set that is still growing has a member, by the words of its key and of the member.</summary>
    public bool Has(int fact, params ReadOnlySpan<int> words) => Grown.TryGetValue(fact, out var table) && table.Has(words);

    public int[] Narrow(int column) => (int[])columns[column]!;

    public long[] Wide(int column) => (long[])columns[column]!;

    public byte[] Bytes(int column) => (byte[])columns[column]!;

    /// <summary>What to go on with once everything that is so from the start is marked, as each core found it.</summary>
    internal IReadOnlyList<CpuSpread> Frontier { get; set; } = [];

    /// <summary>Whether a row has its bit. One that does not exist has none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasBit(int[] bits, int row) => (uint)(row >> 5) < (uint)bits.Length && (Volatile.Read(ref bits[row >> 5]) >> row & 1) != 0;

    /// <summary>
    /// A value of a row that may not exist, because rules may compute what they later drop. Such a value is zero.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T At<T>(T[] column, int row) where T : struct => (uint)row < (uint)column.Length ? column[row] : default;
}
