using Canopy.WebGpu;
using System.Runtime.InteropServices;

namespace CanopyTests;

public class KernelCacheTests
{
    /// <summary>
    /// The library asks for the size of what is kept and then, on the same thread, for so many bytes. Another thread or process may write
    /// the file anew in between, with another size: what was told of first is what is handed over.
    /// </summary>
    [Fact]
    public unsafe void Hands_over_what_it_told_the_size_of()
    {
        var folder = Directory.CreateTempSubdirectory("canopy-kept").FullName;
        try
        {
            using var cache = new KernelCache(folder);
            var descriptor = cache.Descriptor;
            var load = (delegate* unmanaged<nuint, byte*, nuint, byte*, void*, void*, nuint>)descriptor.Load.Callback;
            var store = (delegate* unmanaged<nuint, byte*, nuint, byte*, void*, void*, void>)descriptor.Store.Callback;
            var own = (nint)descriptor.Load.First;
            byte[] key = [1, 2, 3], before = [4, 5], after = [6, 7, 8, 9];

            nuint Load(byte[] into)
            {
                fixed (byte* k = key, v = into) return load((nuint)key.Length, k, (nuint)(into?.Length ?? 0), v, (void*)own, null);
            }

            void Store(byte[] value)
            {
                fixed (byte* k = key, v = value) store((nuint)key.Length, k, (nuint)value.Length, v, (void*)own, null);
            }

            nuint OnAnother(Func<nuint> work)
            {
                nuint result = 0;
                var thread = new Thread(() => result = work());
                thread.Start();
                thread.Join();
                return result;
            }

            Store(before);
            Assert.Equal((nuint)before.Length, Load([]));
            var got = new byte[before.Length];
            Assert.Equal((nuint)before.Length, OnAnother(() =>
            {
                Load([]);
                return Load(new byte[before.Length]);
            }));
            Store(after);
            Assert.Equal((nuint)before.Length, Load(got));
            Assert.Equal(before, got);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
