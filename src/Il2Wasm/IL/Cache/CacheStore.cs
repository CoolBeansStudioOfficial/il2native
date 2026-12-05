#nullable enable
using System;

namespace Il2Wasm.IL.Cache;

/// <summary>The cached queries (docs/design/SHIFT-1.md 3.2): a method's import (piece 2) and its lowered body (piece 3).</summary>
public enum QueryKind : byte { Import = 1, Lowered = 3 }

/// <summary>What a store did in one compile (IL2WASM_CACHE_STATS=1 prints it).</summary>
public sealed class CacheStats
{
    public long Hits, Misses, Puts, BytesRead, BytesWritten, SegmentsLoaded, SegmentsIgnored, SegmentsDropped;
    public override string ToString() =>
        $"cache: {Hits} hits, {Misses} misses, {Puts} puts; {BytesRead} bytes read from {SegmentsLoaded} segments ({SegmentsIgnored} ignored), {BytesWritten} written, {SegmentsDropped} segments dropped";
}

/// <summary>The persistent store (docs/design/SHIFT-1.md 3.3, 4.5). STUB: the milestone's signature; the
/// implementation follows on work/shift-1-store.</summary>
public sealed class CacheStore : IDisposable
{
    CacheStore() { }

    /// <summary>The store for a configuration; null when caching is off (IL2WASM_CACHE=off, the default for now).
    /// <paramref name="dir"/>: the store's root (null: <see cref="CacheSettings.DefaultDir"/>).</summary>
    public static CacheStore? Open(string? dir, ConfigKey config) => Open(dir, config, CacheSettings.FromEnvironment());

    public static CacheStore? Open(string? dir, ConfigKey config, CacheSettings settings) => null;

    public bool TryGet(QueryKind q, Tier tier, ReadOnlySpan<byte> key, out ReadOnlyMemory<byte> value) { value = default; return false; }

    /// <summary>Kept in memory (and visible to TryGet) at once; written to a new segment at Dispose.</summary>
    public void Put(QueryKind q, Tier tier, ReadOnlySpan<byte> key, ReadOnlySpan<byte> value) { }

    public CacheStats Stats { get; } = new();

    /// <summary>Writes this compile's new entries (one segment per tier), then applies the size cap.</summary>
    public void Dispose() { }
}
