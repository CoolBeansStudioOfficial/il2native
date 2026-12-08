using System;
using Il2Native.Runtime;

// il2native: the System.Native functions the library calls that are the engine's (SPEC 10): the clock, the seeded
// randomness, the waits of the low-level monitor (over the threads proposal's atomics), and errno bookkeeping.
// Every other platform invoke is a build error when reached (Generated/Interop.Unavailable.g.cs).
internal static partial class Interop
{
    internal static unsafe partial class Sys
    {
        /// <summary>Monotonic time in ns (Stopwatch's frequency on Unix is 1e9).</summary>
        internal static partial long GetTimestamp() => Platform.MonotonicNs();

        /// <summary>Ticks (100 ns) since the Unix epoch.</summary>
        internal static partial long GetSystemTimeAsTicks() => (long)(Platform.NowMs() * 10000.0);

        /// <summary>Milliseconds of monotonic time (Environment.TickCount64).</summary>
        internal static partial long GetLowResolutionTimestamp() => Platform.MonotonicNs() / 1000000;

        /// <summary>The process's CPU time, from the host's cpu_time_ns (Environment.CpuUsage, AppDomain.MonitoringTotalProcessorTime): the
        /// user and kernel nanoseconds, the clock reading, and the utilisation since the reading in previousCpuInfo, as the native
        /// function reports it (busy time over elapsed time, in percent).</summary>
        internal static partial double GetCpuUtilization(ref ProcessCpuInformation previousCpuInfo)
        {
            ulong now = (ulong)Platform.MonotonicNs(), user = (ulong)Platform.CpuTimeNs(0), kernel = (ulong)Platform.CpuTimeNs(1);
            double utilization = 0;
            if (previousCpuInfo.lastRecordedCurrentTime != 0 && now > previousCpuInfo.lastRecordedCurrentTime)
            {
                ulong busy = user + kernel - previousCpuInfo.lastRecordedUserTime - previousCpuInfo.lastRecordedKernelTime;
                utilization = Math.Min(100.0, (double)busy * 100.0 / (now - previousCpuInfo.lastRecordedCurrentTime));
            }
            previousCpuInfo.lastRecordedCurrentTime = now;
            previousCpuInfo.lastRecordedUserTime = user;
            previousCpuInfo.lastRecordedKernelTime = kernel;
            return utilization;
        }

        static ulong s_random;
        static int s_randomLock;

        /// <summary>System.Random's seeds and the like: from the engine's seeded import (it makes them match across
        /// peers), stretched with splitmix64.</summary>
        /// <summary>Guid.NewGuid, RandomNumberGenerator and the like: the sandbox's randomness is the engine's (section
        /// 7.4), as secure as the engine's seed makes it.</summary>
        internal static unsafe partial int GetCryptographicallySecureRandomBytes(byte* buffer, int length)
        {
            GetNonCryptographicallySecureRandomBytes(buffer, length);
            return 0;
        }

        internal static unsafe partial void GetNonCryptographicallySecureRandomBytes(byte* buffer, int length)
        {
            while (Atomic.CompareExchange32(ref s_randomLock, 0, 1) != 0) { }
            if (s_random == 0) s_random = ((ulong)(uint)Platform.RandomSeed() << 1) | 1;
            ulong z = 0;
            for (int i = 0; i < length; i++)
            {
                if ((i & 7) == 0)
                {
                    z = s_random += 0x9E3779B97F4A7C15UL;
                    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                    z ^= z >> 31;
                }
                buffer[i] = (byte)(z >> ((i & 7) * 8));
            }
            Atomic.Store32(ref s_randomLock, 0);
        }

        internal static partial int SchedGetCpu() => -1;

        /// <summary>getenv over the host's environment block (Interop.Env.cs), as musl's does: the name as the marshaller
        /// passes it (UTF-8, ended by its first zero char, a lone surrogate as U+FFFD), null when it is empty or holds '=',
        /// else the value of the first entry "name=value", or null. Environment.GetEnvironmentVariable calls this until a
        /// variable is set (upstream's Unix code), so reading one variable does not parse the whole block. The block is read
        /// once and kept, as environ is.</summary>
        internal static unsafe partial byte* GetEnv(string name)
        {
            byte* block = (byte*)s_envBlock;
            if (block == null)
            {
                int n = Platform.Env.Block(null, 0);
                byte* data = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(n + 2));
                if (n > 0) Platform.Env.Block(data, n);
                data[n] = 0; data[n + 1] = 0;
                block = (byte*)System.Threading.Interlocked.CompareExchange(ref s_envBlock, (nint)data, 0);
                if (block == null) block = data;
                else System.Runtime.InteropServices.NativeMemory.Free(data);
            }
            int len = name.IndexOf('\0');
            if (len < 0) len = name.Length;
            if (len == 0 || name.AsSpan(0, len).Contains('=')) return null;
            // each entry ends with a zero byte; the block ends with an empty entry
            for (byte* e = block; *e != 0; )
            {
                byte* v = MatchName(e, name, len);
                if (v != null) return v;
                while (*e != 0) e++;
                e++;
            }
            return null;
        }

        static nint s_envBlock;

        /// <summary>The value of entry e when its name is name[0..len] in UTF-8, else null.</summary>
        static unsafe byte* MatchName(byte* e, string name, int len)
        {
            for (int i = 0; i < len; i++)
            {
                uint c = name[i];
                if (char.IsHighSurrogate((char)c) && i + 1 < len && char.IsLowSurrogate(name[i + 1]))
                {
                    c = 0x10000 + ((c - 0xD800) << 10) + (name[i + 1] - 0xDC00u);
                    i++;
                }
                else if (char.IsSurrogate((char)c)) c = 0xFFFD;
                if (c < 0x80) { if (*e++ != c) return null; }
                else if (c < 0x800)
                {
                    if (*e++ != (byte)(0xC0 | (c >> 6)) || *e++ != (byte)(0x80 | (c & 0x3F))) return null;
                }
                else if (c < 0x10000)
                {
                    if (*e++ != (byte)(0xE0 | (c >> 12)) || *e++ != (byte)(0x80 | ((c >> 6) & 0x3F)) || *e++ != (byte)(0x80 | (c & 0x3F))) return null;
                }
                else if (*e++ != (byte)(0xF0 | (c >> 18)) || *e++ != (byte)(0x80 | ((c >> 12) & 0x3F)) || *e++ != (byte)(0x80 | ((c >> 6) & 0x3F)) || *e++ != (byte)(0x80 | (c & 0x3F))) return null;
            }
            return *e == (byte)'=' ? e + 1 : null;
        }

        // errno is the browser runtime's: Emscripten's numbers, System.Native's conversions, musl's messages
        // (Natives/Errno.g.cs); the last error the boundary sets is such a number, as the stock libraries'
        // generated marshalling would have read it from errno
        internal static partial Error ConvertErrorPlatformToPal(int platformErrno) => (Error)Il2Native.Runtime.Natives.Errno.PlatformToPal(platformErrno);

        internal static partial int ConvertErrorPalToPlatform(Error error) => Il2Native.Runtime.Natives.Errno.PalToPlatform((int)error);

        private static unsafe partial byte* StrErrorR(int platformErrno, byte* buffer, int bufferSize) => Il2Native.Runtime.Natives.SystemNative.SystemNative_StrErrorR(platformErrno, buffer, bufferSize);

        /// <summary>errno, the thread's own (Marshal.GetLastSystemError and SetLastSystemError are these).</summary>
        [ThreadStatic] static int t_errno;
        internal static partial int GetErrNo() => t_errno;
        internal static partial void SetErrNo(int errorCode) => t_errno = errorCode;

        // ---------------- native memory (NativeMemory, Marshal.AllocHGlobal): blocks of the module's heap ----------------
        // header before the block: [-8] bytes taken from the heap, [-4] offset of the block from what was taken
        // ([DeclaredEffects]: Take and Calloc write only the fresh block's header and bytes)
        [DeclaredEffects]
        static void* Take(nuint size, nuint alignment)
        {
            if (alignment < 8) alignment = 8;
            long total = (long)size + (long)alignment + 8;
            if (total > 0x7FFF0000L) throw new OutOfMemoryException();
            int b = Rt.Alloc((int)total);
            int p = (b + 8 + (int)alignment - 1) & ~((int)alignment - 1);
            Mem.StoreI32(p - 8, (int)total);
            Mem.StoreI32(p - 4, p - b);
            return (void*)p;
        }

        static nuint Usable(void* ptr) => (nuint)(Mem.LoadI32((int)ptr - 8) - Mem.LoadI32((int)ptr - 4));

        internal static partial void* Malloc(nuint size) => Take(size, 8);

        [DeclaredEffects]
        internal static partial void* Calloc(nuint num, nuint size)
        {
            nuint n = num * size;
            void* p = Take(n, 8);
            Mem.Fill((int)p, 0, (int)n);
            return p;
        }

        internal static partial void Free(void* ptr)
        {
            if (ptr == null) return;
            int p = (int)ptr;
            Rt.Free(p - Mem.LoadI32(p - 4), Mem.LoadI32(p - 8));
        }

        internal static partial void* Realloc(void* ptr, nuint new_size) => AlignedRealloc(ptr, 8, new_size);

        internal static partial void* AlignedAlloc(nuint alignment, nuint size) => Take(size, alignment);

        internal static partial void AlignedFree(void* ptr) => Free(ptr);

        internal static partial void* AlignedRealloc(void* ptr, nuint alignment, nuint new_size)
        {
            void* q = Take(new_size, alignment);
            if (ptr != null)
            {
                nuint keep = Usable(ptr);
                Mem.Copy((int)q, (int)ptr, (int)(keep < new_size ? keep : new_size));
                Free(ptr);
            }
            return q;
        }

        // ---------------- descriptors (files: Interop.Files.cs, over the host's file system) ----------------
        internal static partial int FLock(IntPtr fd, LockOperations operation) => 0;

        internal static partial int FLock(Microsoft.Win32.SafeHandles.SafeFileHandle fd, LockOperations operation) => 0;

        /// <summary>No file system: no file can be hidden.</summary>
        private static partial int LChflagsCanSetHiddenFlag() => 0;

        private static partial int CanGetHiddenFlag() => 0;


        // ---------------- the low-level monitor: [0] lock (0 free, 1 held), [4] signal sequence ----------------
        internal static partial IntPtr LowLevelMonitor_Create()
        {
            int m = Rt.Alloc(8);
            Mem.StoreI32(m, 0);
            Mem.StoreI32(m + 4, 0);
            return m;
        }

        internal static partial void LowLevelMonitor_Destroy(IntPtr monitor) => Rt.Free((int)monitor, 8);

        internal static partial void LowLevelMonitor_Acquire(IntPtr monitor)
        {
            ref int l = ref Mem.RefI32((int)monitor);
            while (Atomic.CompareExchange32(ref l, 0, 1) != 0)
            {
                // (an engine's thread never blocks, section 4.5: it spins; a lock's wait is no safe point)
                Threads.BlockHolding(ref l, 1, 1000000);
            }
        }

        internal static partial void LowLevelMonitor_Release(IntPtr monitor)
        {
            ref int l = ref Mem.RefI32((int)monitor);
            Atomic.Store32(ref l, 0);
            Atomic.Notify(ref l, 1);
        }

        internal static partial void LowLevelMonitor_Wait(IntPtr monitor) => LowLevelMonitor_TimedWait(monitor, -1);

        internal static partial bool LowLevelMonitor_TimedWait(IntPtr monitor, int timeoutMilliseconds)
        {
            ref int seq = ref Mem.RefI32((int)monitor + 4);
            int s = Atomic.Load32(ref seq);
            LowLevelMonitor_Release(monitor);
            long end = timeoutMilliseconds < 0 ? long.MaxValue : Platform.MonotonicNs() + (long)timeoutMilliseconds * 1000000;
            bool signaled = false;
            while (true)
            {
                if (Atomic.Load32(ref seq) != s) { signaled = true; break; }
                long left = end - Platform.MonotonicNs();
                if (left <= 0) break;
                // (as Monitor.Wait: one thread and nothing that can run means no signal can ever come; reported, not spun)
                if (timeoutMilliseconds < 0 && Rt.SingleThreaded() && !Rt.NoEndlessWaitReport() && Il2Native.Runtime.EventLoop.NothingCanRun()) Il2Native.Runtime.FinalizerThread.WaitNeverEnds();
                Threads.SafePoint();
                Threads.Block(ref seq, s, left > 10000000 ? 10000000 : left);
            }
            LowLevelMonitor_Acquire(monitor);
            return signaled;
        }

        internal static partial void LowLevelMonitor_Signal_Release(IntPtr monitor)
        {
            ref int seq = ref Mem.RefI32((int)monitor + 4);
            Atomic.Add32(ref seq, 1);
            Atomic.Notify(ref seq, 1);
            LowLevelMonitor_Release(monitor);
        }
    }
}
