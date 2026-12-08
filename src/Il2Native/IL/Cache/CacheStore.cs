#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Il2Native.IL.Cache;

/// <summary>The cached queries (docs/design/SHIFT-1.md 3.2): a method's import (piece 2) and its lowered body (piece 3).</summary>
public enum QueryKind : byte { Import = 1, Lowered = 3 }

/// <summary>What a store did in one compile (IL2NATIVE_CACHE_STATS=1 prints it).</summary>
public sealed class CacheStats
{
    /// <summary>Uncacheable: computations a codec refused (CacheUnsupportedException), counted by the caller.</summary>
    /// <summary>DamagedValues: values whose own checksum failed when read (each a miss).</summary>
    /// <summary>BaseSegmentsLoaded: of SegmentsLoaded, those from a read-only base.</summary>
    public long Hits, Misses, Puts, Duplicates, Uncacheable, BytesRead, BytesWritten, SegmentsLoaded, BaseSegmentsLoaded, SegmentsIgnored, SegmentsWritten, SegmentsDropped, DamagedValues;
    public override string ToString() =>
        $"cache: {Hits} hits, {Misses} misses, {Puts} puts ({Duplicates} already there), {Uncacheable} uncacheable; read {BytesRead} bytes from {SegmentsLoaded} segments ({BaseSegmentsLoaded} of a read-only base, {SegmentsIgnored} ignored, {DamagedValues} damaged values), wrote {BytesWritten} bytes in {SegmentsWritten} segments, dropped {SegmentsDropped} old segments";
}

/// <summary>The persistent store (docs/design/SHIFT-1.md 3.3, 4.5): byte keys to byte values, per query kind and tier.
///
/// Layout: <c>&lt;root&gt;/&lt;ConfigKey.ConfigDirName&gt;/&lt;fw|prog&gt;-&lt;tier hash&gt;/*.seg</c>. A compile reads every
/// segment's key index of a tier's directory the first time it asks that tier (lazily); a value is read from its file
/// only on a hit, and checked against its own checksum (a damaged value is a miss). At Dispose a compile writes what
/// it added as one new segment per tier: written to a temporary file and renamed, so concurrent compiles (test shards)
/// never see a partial segment, and two compiles never write one file. A segment whose header, trailer or index
/// checksum is wrong (a crash in the middle of a write that a rename did not cover, a disk error) is ignored whole.
/// When the store passes its cap, whole segments are deleted, oldest first. Memory: the keys of the tiers asked, not
/// the values.
///
/// Segment: header ("IL2WSEG2", tier, tier hash), the values back to back, the index (per record: query kind, key,
/// value offset, value length, value checksum), then the trailer: index offset (u64), record count (u32), checksum of
/// the header and the index (u64), "IL2WEND2".</summary>
public sealed class CacheStore : IDisposable
{
    static ReadOnlySpan<byte> HeadMagic => "IL2WSEG2"u8;
    static ReadOnlySpan<byte> TailMagic => "IL2WEND2"u8;
    const int TrailerSize = 8 + 4 + 8 + 8;

    readonly string _root, _configDir;
    /// <summary>The read-only bases' configuration directories, in lookup order after the overlay (_configDir).</summary>
    readonly string[] _baseConfigDirs;
    readonly ConfigKey _config;
    readonly CacheSettings _settings;
    readonly TierData?[] _tiers = new TierData?[2];
    readonly object _lock = new();
    bool _disposed;

    sealed class TierData
    {
        public readonly Dictionary<EntryKey, Location> Index = new();
        public readonly List<(QueryKind Q, byte[] Key, byte[] Value)> Pending = [];
        public readonly List<FileStream> Files = [];
    }

    /// <summary>Where a value is: in this compile's memory (put now), or at an offset of a segment's file.</summary>
    readonly record struct Location(byte[]? Value, FileStream? File, long Offset, int Length, ulong Sum);

    /// <summary>A query kind and key, compared by content.</summary>
    readonly struct EntryKey : IEquatable<EntryKey>
    {
        readonly ReadOnlyMemory<byte> _bytes;   // kind byte, then the key
        readonly int _hash;
        public EntryKey(ReadOnlyMemory<byte> bytes) { _bytes = bytes; _hash = (int)Checksum.Of(bytes.Span); }
        public static EntryKey Make(QueryKind q, ReadOnlySpan<byte> key)
        {
            var b = new byte[key.Length + 1];
            b[0] = (byte)q; key.CopyTo(b.AsSpan(1));
            return new EntryKey(b);
        }
        public bool Equals(EntryKey o) => _hash == o._hash && _bytes.Span.SequenceEqual(o._bytes.Span);
        public override bool Equals(object? o) => o is EntryKey k && Equals(k);
        public override int GetHashCode() => _hash;
    }

    CacheStore(IReadOnlyList<string> bases, string root, ConfigKey config, CacheSettings settings)
    {
        _root = root; _config = config; _settings = settings;
        _configDir = Path.Combine(root, config.ConfigDirName);
        var full = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var baseDirs = new List<string>();
        foreach (var b in bases)
            if (!string.IsNullOrEmpty(b) && !string.Equals(Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar), full, StringComparison.Ordinal))
                baseDirs.Add(Path.Combine(b, config.ConfigDirName));
        _baseConfigDirs = baseDirs.ToArray();
    }

    /// <summary>The store for a configuration; null when caching is off (IL2NATIVE_CACHE=off, the default for now).
    /// <paramref name="dir"/>: the store's root, written and read (null: IL2NATIVE_CACHE_DIR, else
    /// <see cref="CacheSettings.DefaultOverlay"/>). No read-only base: see <see cref="OpenDefault"/>.</summary>
    public static CacheStore? Open(string? dir, ConfigKey config) => Open(dir, config, CacheSettings.FromEnvironment());

    public static CacheStore? Open(string? dir, ConfigKey config, CacheSettings settings) => Open([], dir, config, settings);

    /// <summary>The store a compile uses: the shipped read-only cache beside the framework as the base
    /// (<see cref="CacheSettings.DefaultBases"/>), under the user's writable overlay (IL2NATIVE_CACHE_DIR, else
    /// <see cref="CacheSettings.DefaultOverlay"/>). Nothing is ever written beside the framework.</summary>
    public static CacheStore? OpenDefault(string? frameworkDir, ConfigKey config, CacheSettings settings) =>
        Open(CacheSettings.DefaultBases(frameworkDir), settings.Dir, config, settings);

    /// <summary>A store over read-only bases (design-lead-1, shift-1-store 222710): a lookup tries the writable root
    /// (the overlay) first, then each base in order; Put and the size cap touch only the overlay. A base that does not
    /// exist or cannot be read is skipped silently. <paramref name="writableRoot"/> null: IL2NATIVE_CACHE_DIR, else
    /// <see cref="CacheSettings.DefaultOverlay"/>.</summary>
    public static CacheStore? Open(IReadOnlyList<string> readOnlyBases, string? writableRoot, ConfigKey config) =>
        Open(readOnlyBases, writableRoot, config, CacheSettings.FromEnvironment());

    public static CacheStore? Open(IReadOnlyList<string> readOnlyBases, string? writableRoot, ConfigKey config, CacheSettings settings)
    {
        if (settings.Mode == CacheMode.Off) return null;
        var root = writableRoot ?? settings.Dir ?? CacheSettings.DefaultOverlay();
        var s = new CacheStore(readOnlyBases, root, config, settings);
        try
        {
            Directory.CreateDirectory(s._configDir);
            var cfg = Path.Combine(s._configDir, "config.txt");
            if (!File.Exists(cfg)) WriteAtomically(cfg, System.Text.Encoding.UTF8.GetBytes($"compiler {config.CompilerMvid:N}\n{config.Switches}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"warning: the compile cache at {root} cannot be used ({e.Message}); compiling without it");
            return null;
        }
        return s;
    }

    public CacheMode Mode => _settings.Mode;
    /// <summary>The switches this store was opened with (the compile's, taken once at its start).</summary>
    public CacheSettings Settings => _settings;
    public CacheStats Stats { get; } = new();

    string TierDir(Tier t) => TierDir(_configDir, t);
    string TierDir(string configDir, Tier t) => Path.Combine(configDir, (t == Tier.Framework ? "fw-" : "prog-") + _config.TierHash(t));

    TierData Load(Tier t)
    {
        if (_tiers[(int)t] is { } d) return d;
        d = new TierData();
        // (the overlay, then each base: on a repeated key the first wins, and every writer of one key wrote the same
        // bytes, since the value is a function of the key; within a directory, ordinal name order, the same index
        // whatever order the directory lists)
        for (int di = 0; di <= _baseConfigDirs.Length; di++)
        {
            bool isBase = di > 0;
            var dir = TierDir(isBase ? _baseConfigDirs[di - 1] : _configDir, t);
            string[] segFiles;
            try { segFiles = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.seg") : []; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { segFiles = []; }   // (a base that cannot be read: skipped)
            Array.Sort(segFiles, StringComparer.Ordinal);
            foreach (var f in segFiles)
            {
                FileStream fs;
                try { fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1, FileOptions.RandomAccess); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Stats.SegmentsIgnored++; continue; }   // (dropped by another compile's cap meanwhile)
                long read;
                try { read = ReadIndex(fs, t, _config.TierHash(t), d.Index); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { read = -1; }
                if (read < 0) { fs.Dispose(); Stats.SegmentsIgnored++; continue; }
                d.Files.Add(fs);
                Stats.SegmentsLoaded++;
                if (isBase) Stats.BaseSegmentsLoaded++;
                Stats.BytesRead += read;
            }
        }
        return _tiers[(int)t] = d;
    }

    /// <summary>Adds a segment's index to the tier's: the bytes read, or -1 (and nothing added) when the segment is
    /// torn, damaged or not this tier's. The values stay in the file.</summary>
    static long ReadIndex(FileStream fs, Tier t, string tierHash, Dictionary<EntryKey, Location> index)
    {
        long len = fs.Length;
        if (len < HeadMagic.Length + TrailerSize) return -1;
        Span<byte> trailer = stackalloc byte[TrailerSize];
        if (RandomAccess.Read(fs.SafeFileHandle, trailer, len - TrailerSize) != TrailerSize || !trailer.EndsWith(TailMagic)) return -1;
        long indexAt = (long)BinaryPrimitives.ReadUInt64LittleEndian(trailer);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(trailer[8..]);
        ulong sum = BinaryPrimitives.ReadUInt64LittleEndian(trailer[12..]);
        if (indexAt < HeadMagic.Length || indexAt > len - TrailerSize || len - TrailerSize - indexAt > int.MaxValue) return -1;
        // (the header is short, magic, tier and the tier hash: read from the file's start, under the index's checksum)
        int headLen = (int)Math.Min(indexAt, 512);
        var head = new byte[headLen];
        var idx = new byte[len - TrailerSize - indexAt];
        if (RandomAccess.Read(fs.SafeFileHandle, head, 0) != headLen || RandomAccess.Read(fs.SafeFileHandle, idx, indexAt) != idx.Length) return -1;
        var found = new List<(EntryKey, Location)>((int)Math.Min(count, 1u << 20));
        try
        {
            var hr = new CacheReader(head);
            if (!hr.Raw(HeadMagic.Length).SequenceEqual(HeadMagic) || hr.Byte() != (byte)t || hr.String() != tierHash) return -1;
            int headEnd = hr.Position;
            if (Checksum.Of(head.AsSpan(0, headEnd), idx) != sum) return -1;
            var r = new CacheReader(idx);
            for (uint i = 0; i < count; i++)
            {
                byte q = r.Byte();
                var key = r.Bytes();
                ulong off = r.U64();
                int vlen = r.Count();
                ulong vsum = r.Fixed64();
                if (off < (ulong)headEnd || off + (ulong)vlen > (ulong)indexAt) return -1;
                var kb = new byte[key.Length + 1]; kb[0] = q; key.CopyTo(kb.AsSpan(1));
                found.Add((new EntryKey(kb), new Location(null, fs, (long)off, vlen, vsum)));
            }
            r.ExpectEnd();
        }
        catch (CacheFormatException) { return -1; }
        foreach (var (k, v) in found) index.TryAdd(k, v);
        return headLen + idx.Length + TrailerSize;
    }

    public bool TryGet(QueryKind q, Tier tier, ReadOnlySpan<byte> key, out ReadOnlyMemory<byte> value)
    {
        var k = EntryKey.Make(q, key);
        lock (_lock)
        {
            var d = Load(tier);
            if (d.Index.TryGetValue(k, out var loc))
            {
                if (loc.Value != null) { value = loc.Value; Stats.Hits++; return true; }
                var b = new byte[loc.Length];
                bool ok;
                try { ok = RandomAccess.Read(loc.File!.SafeFileHandle, b, loc.Offset) == b.Length && Checksum.Of(b) == loc.Sum; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { ok = false; }
                if (ok) { Stats.BytesRead += b.Length; value = b; Stats.Hits++; return true; }
                // (damaged since it was written: a miss; the value computed again replaces it)
                d.Index.Remove(k);
                Stats.DamagedValues++;
            }
            value = default;
            Stats.Misses++;
            return false;
        }
    }

    /// <summary>Kept in memory (and visible to TryGet) at once; written to a new segment at Dispose. A key the store
    /// already has is not written again.</summary>
    public void Put(QueryKind q, Tier tier, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var kb = key.ToArray(); var vb = value.ToArray();
        var k = EntryKey.Make(q, key);
        lock (_lock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(CacheStore));
            var d = Load(tier);
            if (!d.Index.TryAdd(k, new Location(vb, null, 0, vb.Length, 0))) { Stats.Duplicates++; return; }
            d.Pending.Add((q, kb, vb));
            Stats.Puts++;
        }
    }

    /// <summary>Writes this compile's new entries (one segment per tier), then applies the size cap.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var d in _tiers) if (d != null) { foreach (var fs in d.Files) fs.Dispose(); d.Files.Clear(); }
            var written = new HashSet<string>(StringComparer.Ordinal);
            for (int t = 0; t < 2; t++)
            {
                if (_tiers[t] is not { Pending.Count: > 0 } d) continue;
                try { written.Add(WriteSegment((Tier)t, d.Pending)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"warning: the compile cache could not be written ({e.Message})");
                }
            }
            try { ApplyCap(written); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (_settings.Stats) Console.Error.WriteLine(Stats);
        }
    }

    string WriteSegment(Tier t, List<(QueryKind Q, byte[] Key, byte[] Value)> entries)
    {
        var w = new CacheWriter(1 << 16);
        w.Raw(HeadMagic);
        w.Byte((byte)t);
        w.String(_config.TierHash(t));
        int headEnd = w.Length;
        var offsets = new long[entries.Count];
        for (int i = 0; i < entries.Count; i++) { offsets[i] = w.Length; w.Raw(entries[i].Value); }
        int indexAt = w.Length;
        for (int i = 0; i < entries.Count; i++)
        {
            var (q, k, v) = entries[i];
            w.Byte((byte)q); w.Bytes(k); w.U64((ulong)offsets[i]); w.Count(v.Length); w.Fixed64(Checksum.Of(v));
        }
        var sum = Checksum.Of(w.Written[..headEnd], w.Written[indexAt..]);
        w.Fixed64((ulong)indexAt);
        w.Fixed32((uint)entries.Count);
        w.Fixed64(sum);
        w.Raw(TailMagic);
        var dir = TierDir(t);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}-{Guid.NewGuid():N}"[..48] + ".seg");
        WriteAtomically(path, w.Written);
        Stats.SegmentsWritten++;
        Stats.BytesWritten += w.Length;
        return path;
    }

    static void WriteAtomically(string path, ReadOnlySpan<byte> bytes)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: false);
        }
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Over the cap: deletes whole segments of the store (every configuration's), oldest first, never one this
    /// compile just wrote; and temporary files a crashed writer left over an hour ago.</summary>
    void ApplyCap(HashSet<string> keep)
    {
        if (!Directory.Exists(_root)) return;
        var segs = new List<FileInfo>();
        long total = 0;
        foreach (var f in new DirectoryInfo(_root).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            if (f.Name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                if (f.LastWriteTimeUtc < DateTime.UtcNow.AddHours(-1)) TryDelete(f);
                continue;
            }
            if (!f.Name.EndsWith(".seg", StringComparison.Ordinal)) continue;
            segs.Add(f); total += f.Length;
        }
        if (total <= _settings.CapBytes) return;
        // (oldest first, then by name: the names are distinct, so the order is total)
        segs.Sort(static (a, b) => a.LastWriteTimeUtc != b.LastWriteTimeUtc ? a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc) : string.CompareOrdinal(a.FullName, b.FullName));
        foreach (var f in segs)
        {
            if (total <= _settings.CapBytes) break;
            if (keep.Contains(f.FullName)) continue;
            if (TryDelete(f)) { total -= f.Length; Stats.SegmentsDropped++; }
        }
    }

    static bool TryDelete(FileInfo f)
    {
        try { f.Delete(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}

/// <summary>A fast 64-bit checksum (not cryptographic): a torn or damaged segment fails it.</summary>
static class Checksum
{
    /// <summary>The checksum of a pair of spans (the header and the index of a segment).</summary>
    public static ulong Of(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => Of(b) ^ ulong.RotateLeft(Of(a), 17) * 0x9E3779B185EBCA87UL;

    public static ulong Of(ReadOnlySpan<byte> s)
    {
        const ulong P1 = 0x9E3779B185EBCA87UL, P2 = 0xC2B2AE3D27D4EB4FUL;
        ulong h = 0x27D4EB2F165667C5UL ^ (ulong)s.Length * P1;
        var words = MemoryMarshal.Cast<byte, ulong>(s);
        foreach (var w0 in words)
        {
            ulong w = BitConverter.IsLittleEndian ? w0 : BinaryPrimitives.ReverseEndianness(w0);
            h ^= ulong.RotateLeft(w * P2, 31) * P1;
            h = ulong.RotateLeft(h, 27) * P1 + 0x85EBCA77C2B2AE63UL;
        }
        for (int i = words.Length * 8; i < s.Length; i++) h = ulong.RotateLeft(h ^ s[i] * 0x165667B19E3779F9UL, 11) * P1;
        h ^= h >> 33; h *= P2; h ^= h >> 29; h *= 0x165667B19E3779F9UL; h ^= h >> 32;
        return h;
    }
}
