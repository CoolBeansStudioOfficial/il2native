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

    /// <summary>
    /// What was found and not yet handed over. The library asks for the size first, then, on the same thread, for that many bytes. Threads
    /// that ask for the same kernel each keep what they were told of, because the file may be written anew in between, with another size.
    /// </summary>
    readonly ConcurrentDictionary<(string Name, int Thread), byte[]> found = new();

    readonly Lock trying = new();
    int tryingThread;
    long largest;

    /// <summary>The most bytes that the library would have had kept at once by what a thread does. Nothing of that is kept.</summary>
    public long Try(Action act)
    {
        lock (trying)
        {
            largest = 0;
            Volatile.Write(ref tryingThread, Environment.CurrentManagedThreadId);
            try
            {
                act();
                return largest;
            }
            finally
            {
                Volatile.Write(ref tryingThread, 0);
            }
        }
    }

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

    /// <summary>Gives the size of what is kept, and copies it if there is so much room.</summary>
    [UnmanagedCallersOnly]
    static nuint Load(nuint keySize, byte* key, nuint size, byte* value, void* own, void* _)
    {
        try
        {
            var cache = (KernelCache)GCHandle.FromIntPtr((nint)own).Target!;
            var name = KernelFiles.NameOf(new(key, (int)keySize));
            var asker = (name, Environment.CurrentManagedThreadId);
            if (!cache.found.TryRemove(asker, out var content))
            {
                if (KernelFiles.Read(Path.Combine(cache.folder, name)) is not { } read) return 0;
                content = read;
            }

            if ((nuint)content.Length == size) content.CopyTo(new Span<byte>(value, content.Length));
            else cache.found[asker] = content;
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
            if (Volatile.Read(ref cache.tryingThread) == Environment.CurrentManagedThreadId)
            {
                cache.largest = Math.Max(cache.largest, (long)size);
                return;
            }

            KernelFiles.Write(Path.Combine(cache.folder, KernelFiles.NameOf(new(key, (int)keySize))), new(value, (int)size));
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // Then the next start makes it again.
        }
    }

    /// <summary>What Canopy itself keeps beside the library's kernels.</summary>
    public byte[]? Recall(string name)
    {
        try
        {
            return KernelFiles.Read(Path.Combine(folder, name));
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Remember(string name, byte[] value)
    {
        try
        {
            KernelFiles.Write(Path.Combine(folder, name), value);
        }
        catch (Exception problem) when (problem is IOException or UnauthorizedAccessException)
        {
            // Then the next start finds it again.
        }
    }

    public void Dispose() => own.Free();
}
