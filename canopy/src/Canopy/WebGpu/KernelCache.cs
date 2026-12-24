using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Canopy.WebGpu;

/// <summary>
/// Keeps what the library made of kernels in a folder, so that the next start does not have to make it again. The library decides
/// what a kernel is known by, which includes itself, the card and the driver. Several processes may use the same folder. What cannot be
/// read, written or trusted is as if it were not there.
/// </summary>
sealed unsafe class KernelCache : IDisposable
{
    readonly string folder;
    readonly GCHandle own;

    /// <summary>What was found and not yet handed over. The library asks for the size first.</summary>
    readonly ConcurrentDictionary<string, byte[]> found = new();

    public KernelCache(string folder)
    {
        this.folder = folder;
        Directory.CreateDirectory(folder);
        own = GCHandle.Alloc(this);
    }

    /// <summary>What a device is asked for with.</summary>
    public Native.CacheDescriptor Descriptor => new()
    {
        Chain = new() { Type = Native.CacheDescriptor.Type },
        Load = new() { Callback = (nint)(delegate* unmanaged<nuint, byte*, nuint, byte*, void*, void*, nuint>)&Load, First = (void*)GCHandle.ToIntPtr(own) },
        Store = new() { Callback = (nint)(delegate* unmanaged<nuint, byte*, nuint, byte*, void*, void*, void>)&Store, First = (void*)GCHandle.ToIntPtr(own) },
    };

    /// <summary>A file has the hash of what it is known by for a name, and begins with that of its content.</summary>
    static string NameOf(ReadOnlySpan<byte> key) => Convert.ToHexString(SHA256.HashData(key));

    /// <summary>Gives the size of what is kept, and copies it if there is so much room.</summary>
    [UnmanagedCallersOnly]
    static nuint Load(nuint keySize, byte* key, nuint size, byte* value, void* own, void* _)
    {
        try
        {
            var cache = (KernelCache)GCHandle.FromIntPtr((nint)own).Target!;
            var name = NameOf(new(key, (int)keySize));
            if (!cache.found.TryRemove(name, out var content))
            {
                var path = Path.Combine(cache.folder, name);
                if (!File.Exists(path)) return 0;
                var all = File.ReadAllBytes(path);
                if (all.Length <= SHA256.HashSizeInBytes || !SHA256.HashData(all.AsSpan(SHA256.HashSizeInBytes)).AsSpan().SequenceEqual(all.AsSpan(0, SHA256.HashSizeInBytes))) return 0;
                content = all[SHA256.HashSizeInBytes..];
            }

            if ((nuint)content.Length == size) content.CopyTo(new Span<byte>(value, content.Length));
            else cache.found[name] = content;
            return (nuint)content.Length;
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    static void Store(nuint keySize, byte* key, nuint size, byte* value, void* own, void* _)
    {
        try
        {
            var cache = (KernelCache)GCHandle.FromIntPtr((nint)own).Target!;
            var content = new ReadOnlySpan<byte>(value, (int)size);

            // Whoever reads at the same time finds the whole file or none.
            var path = Path.Combine(cache.folder, NameOf(new(key, (int)keySize)));
            var written = $"{path}.{Guid.NewGuid():N}";
            using (var file = File.Create(written))
            {
                file.Write(SHA256.HashData(content));
                file.Write(content);
            }

            File.Move(written, path, overwrite: true);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // Then the next start makes it again.
        }
    }

    public void Dispose() => own.Free();
}
