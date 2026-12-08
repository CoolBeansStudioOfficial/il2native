// il2native: the platform layer of the WASM target (SPEC section 2, and its definition at the top of the SPEC): the bottom
// of the runtime, through which everything target-specific at run time goes. On WASM it is host imports (these) and WASM
// instructions (memory growth, atomics and waits: the low IR's operations behind Mem and Atomic). Nothing above it knows
// the target: the runtime and the libraries call Platform, and no [Import] is declared anywhere else (the `platform`
// check). Another target supplies its own Platform, with the same members, over its operating system.
using System;

namespace Il2Native.Runtime
{
    /// <summary>The platform: threads, the console, time, randomness and the stack (section 7.4); the outside world in
    /// the nested classes (Platform.*.cs). The host supplies these.</summary>
    public static unsafe partial class Platform
    {
        /// <summary>Starts a worker instance that calls __thread_entry(stackTop, tls, id, arg); 0 when started.</summary>
        [Import("il2native", "thread_spawn")] public static extern int ThreadSpawn(int stackTop, int tls, int id, int arg, int background);
        /// <summary>Cores the pool may use (navigator.hardwareConcurrency on the web).</summary>
        [Import("il2native", "processor_count")] public static extern int ProcessorCount();
        /// <summary>1 when the module's main thread may block in a wait (a Node process, a Web Worker); 0 when it is an
        /// engine's thread that must not (a browser page's main thread): it then spins.</summary>
        [Import("il2native", "main_can_block")] public static extern int MainCanBlock();
        /// <summary>Console output: UTF-16 text at (ptr, length in chars).</summary>
        [Import("il2native", "write")] public static extern void Write(int ptr, int len);
        /// <summary>Console output: UTF-8 bytes at (ptr, length in bytes), which the host decodes as UTF8Encoding does
        /// with its replacement fallback (each maximal ill-formed subpart one U+FFFD; WHATWG's decoder is the same).</summary>
        [Import("il2native", "write_utf8")] public static extern void WriteUtf8(int ptr, int len);
        /// <summary>An exception escaped an export: type name, message, stack trace (UTF-16 ptr/len pairs). [DeclaredEffects]: the
        /// host reads the three strings and writes no memory (without it every lock, through the finalizer thread's block check,
        /// was a call the memory solver could not see through).</summary>
        [DeclaredEffects]
        [Import("il2native", "report_exception")] public static extern void ReportException(int typePtr, int typeLen, int msgPtr, int msgLen, int stackPtr, int stackLen);
        /// <summary>Wall-clock time, milliseconds since the Unix epoch.</summary>
        [Import("il2native", "now_ms")] public static extern double NowMs();
        /// <summary>Monotonic time in nanoseconds.</summary>
        [Import("il2native", "monotonic_ns")] public static extern long MonotonicNs();
        /// <summary>The process's CPU time in nanoseconds: user time (0) or kernel time (1). A host with no CPU clock answers the
        /// monotonic time since its start as user time, and zero as kernel time.</summary>
        [Import("il2native", "cpu_time_ns")] public static extern long CpuTimeNs(int kernel);
        /// <summary>Sleeps the calling thread for at least this many milliseconds (the one sleep every host gives a module: the run loop of a build
        /// with one thread waits for its next timer with it, EventLoop.cs).</summary>
        [Import("il2native", "sleep_ms")] public static extern void SleepMs(int ms);
        /// <summary>
        /// Writes the C# stack trace of the calling thread (.NET format, one "   at ..." line per visible frame, newest first)
        /// into the buffer as UTF-16 and returns its length in chars (at most capacity).
        /// </summary>
        [Import("il2native", "capture_stack")] public static extern int CaptureStack(int bufPtr, int capacityChars);
        /// <summary>The number of visible C# frames on the calling thread's stack ([DeclaredEffects]: it reads the host's stack
        /// and writes no memory).</summary>
        [DeclaredEffects]
        [Import("il2native", "stack_depth")] public static extern int StackDepth();
        /// <summary>A seed for System.Random's default constructor (the engine makes it match across peers).</summary>
        [Import("il2native", "random_seed")] public static extern int RandomSeed();
        /// <summary>Local time zone offset from UTC in minutes, at the given UTC time.</summary>
        [Import("il2native", "utc_offset_minutes")] public static extern int UtcOffsetMinutes(double utcMs);
    }
}
