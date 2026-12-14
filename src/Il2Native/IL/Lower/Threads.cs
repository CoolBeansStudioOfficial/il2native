#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// Threads in the IL front end, ported from the operation-tree front end
// (RuntimeGen.FinishExports, RuntimeFns2.EmitThreadSupport and EmitCctorSupport, SharedCounts.EmitSharing):
//   - the threaded build: a program whose reach finds Threads.SpawnCore is compiled again with the runtime's thread
//     code in (Ir.Constants.Threads: Rt.ThreadMode 1, Rt.SingleThreaded 0), the restart below. A program that starts no
//     thread is compiled once, as before, byte for byte;
//   - __thread_entry(stack top, thread-local block, id, thread): a worker instance's start (SPEC 6, host/worker.mjs);
//   - [ThreadStatic] statics live in a block per thread (the main thread's in the statics, a worker's made by
//     Threads.TakeBlocks), at __tls_base; rt.release_thread_statics lets go of a thread's references when it ends;
//   - the runtime lock (reentrant, by thread id), the places' locks (rt.ref_lock, rt.load_retain, rt.store_ref) and
//     every place's lock at once (rt.bulk_enter);
//   - counts: every rt.retain and rt.release is atomic (a compare-and-swap loop, as the old front end's), every
//     reference loaded from memory with a count is read under its place's lock (rt.load_retain) and every reference
//     stored there exchanged under it (rt.store_ref). Correct first, for any object; the plain counts for
//     objects proven thread-local come with the escape analysis (6.2-6.5);
//   - Atomic.Wait32 and Notify are the instructions; Interlocked.MemoryBarrier is atomic.fence.
// IL2NATIVE_NO_THREADS=1: a module for an engine without threads (Thread.Start throws PlatformNotSupportedException,
// Rt.NoThreads), compiled once.
public sealed partial class IlCompiler
{
    public static bool NoThreads = Environment.GetEnvironmentVariable("IL2NATIVE_NO_THREADS") == "1";
    /// <summary>A module that runs no thread declares unshared memory (IL2NATIVE_UNSHARED_MEMORY=1; off by default until the hosts read
    /// the module's memory flag).</summary>
    internal static bool UnsharedMemory = Environment.GetEnvironmentVariable("IL2NATIVE_UNSHARED_MEMORY") == "1";
    static readonly bool s_traceThreads = Environment.GetEnvironmentVariable("IL2NATIVE_IL_THREADS_TRACE") == "1";
    /// <summary>This compile is the threaded build.</summary>
    internal static bool ThreadBuild => Ir.Constants.Threads;

    /// <summary>Thrown out of a round's solve when the program can start threads and the build is not the threaded one.</summary>
    sealed class ThreadsSeen : Exception { public bool Early; }
    bool _restarted;

    public byte[] Compile(MethodDesc entry)
    {
        // (a program that asks GC.GetGeneration: the allocator records each object's birth, Boundary/GenTable.cs. A program assembly that
        // refers to it starts the build with it on; any other way it comes to be reached (a library, a delegate, reflection) is seen by
        // the solve and the program is compiled again with it on)
        // (the same for AppDomain.FirstChanceException's handlers, Ir.Constants.FirstChance, and the frames' methods,
        // Ir.Constants.Frames: a program that refers to them starts with them on, any other way they are reached compiles it again)
        if (!_keepGenerations) { s_solveSaw.Clear(); s_threadedSolve = false; }
        for (int pass = 0; ; pass++)
        {
            byte[] bytes; List<string> early;
            try { (bytes, early) = CompilePass(entry); }
            catch (PredictionMissed) when (!_keepGenerations && pass == 0)
            {
                s_predicted = false;
                if (s_traceThreads) Console.Error.WriteLine($"features: {Seen.FirstChance} predicted and not reached by the first solve: compiled again without the guess");
                s_speculationOff = true;
                try { return CompilePass(entry).Bytes; }
                finally { s_speculationOff = false; }
            }
            // (a feature or the threads turned on when the reach marked its method (EarlyStop), and no solve found it reached: the
            // program is compiled again with no early stop, so that the module is the one the solve's stops make)
            if (_keepGenerations || pass > 0 || s_speculationOff || early.Count == 0 || Confirmed(early)) return bytes;
            if (s_traceThreads) Console.Error.WriteLine($"features: {string.Join(", ", early)} turned on at the mark and found by no solve: compiled again without early stops");
            s_speculationOff = true;
            try { return CompilePass(entry).Bytes; }
            finally { s_speculationOff = false; }
        }
    }

    static bool Confirmed(List<string> early)
    {
        foreach (var f in early) if (f == "threads" ? !s_threadedSolve : !s_solveSaw.Contains(f)) return false;
        return true;
    }

    /// <summary>The features a solve of this compile found reached (Seen's names), for the early stops' check.</summary>
    static readonly HashSet<string> s_solveSaw = [];
    /// <summary>The features (and "threads") turned on when the reach marked their method, in this top-level compile.</summary>
    static readonly List<string> s_early = [];
    static bool s_speculationOff;
    /// <summary>This top-level compile's single-threaded build found the threads and was compiled again as the threaded one
    /// (CompileCore): a feature restart after it is threaded from its start.</summary>
    static bool s_threadsKnown;

    /// <summary>The modules loaded when the top-level compile began, which RefersTo reads in a pass compiled again (Compile):
    /// the pass before loaded more, and a fresh compile would not have seen their references.</summary>
    static List<ModuleDesc>? s_refersModules;
    /// <summary>The first-chance feature is on as a guess no solve has confirmed yet.</summary>
    static bool s_predicted;
    sealed class PredictionMissed : Exception;

    (byte[] Bytes, List<string> Early) CompilePass(MethodDesc entry)
    {
        if (!_keepGenerations) s_predicted = false;
        if (!_keepGenerations && !s_speculationOff) s_refersModules = null;
        if (!_keepGenerations && !s_speculationOff && !s_noFeaturePrediction) s_refersModules = [.. _ctx.Modules];
        if (!_keepGenerations) { s_early.Clear(); s_threadsKnown = false; }
        if (!_keepGenerations)
        {
            Ir.Constants.Generations = AsksGeneration();
            Ir.Constants.FirstChance = RefersTo(("System", "AppDomain", "add_FirstChanceException"));
            // (a library the program's assemblies refer to, loaded or not yet, that refers to it: the build starts with it on as
            // a speculation a solve must confirm (s_early), else the program is compiled again without (Compile). The
            // self-compile reached it through System.Diagnostics.DiagnosticSource 88 s into its reach, and threw that reach away)
            if (!Ir.Constants.FirstChance && !s_speculationOff && !s_noFeaturePrediction
                && ClosureRefersTo(("System", "AppDomain", "add_FirstChanceException"), ("System", "AppContext", "add_FirstChanceException")))
            {
                Ir.Constants.FirstChance = true;
                s_early.Add(Seen.FirstChance);
                s_predicted = true;
                if (s_traceThreads) Console.Error.WriteLine($"features: {Seen.FirstChance} predicted from a library's references, on until a solve says otherwise");
            }
            Ir.Constants.Frames = RefersTo(FrameAskers);
            if (s_traceThreads) Console.Error.WriteLine($"features: generations {Ir.Constants.Generations}, first-chance {Ir.Constants.FirstChance}, frames {Ir.Constants.Frames} from the program's references");
        }
        if (!_keepGenerations) CanonShared = new CanonState(); // (a restart keeps what the compilation found)
        try
        {
            // (a restart can find another feature left out: compiled again with that one on too)
            for (bool restart = false; ; restart = true)
            {
                var bytes = CompileOnce(entry, restart);
                if (bytes != null) return (bytes, [.. s_early]);
            }
        }
        finally { if (!_keepGenerations) { Ir.Constants.Generations = false; Ir.Constants.FirstChance = false; Ir.Constants.Frames = false; } }
    }

    /// <summary>One attempt of Compile's loop: the module, or null when a feature the build left out was reached (then turned on).</summary>
    byte[]? CompileOnce(MethodDesc entry, bool restart)
    {
        try
        {
            if (!restart) return CompileCore(entry);
            // (the restart keeps what this attempt already was: a threaded build's restart for a feature is threaded from its
            // first round, not single-threaded again until its solve finds the threads a second time. That holds too when the
            // threaded build was this attempt's own restart (CompileCore) and the feature stopped it: a feature only adds to the
            // reach, so the single-threaded build with the feature on reaches the threads again (the self-compile: a third
            // restart, ~7 s of a reach thrown away))
            bool threaded = !_restarted && s_threadsKnown;
            var again = NewRestart(_restarted || threaded);
            bool wasThreads = Ir.Constants.Threads;
            if (threaded) Ir.Constants.Threads = true;
            try
            {
                var bytes = again.Compile(entry);
                Diagnostics.AddRange(again.Diagnostics);
                FinalTypes = again.FinalTypes; FinalEscape = again.FinalEscape; SourceMap = again.SourceMap;
                return bytes;
            }
            finally { if (threaded) Ir.Constants.Threads = wasThreads; }
        }
        catch (GenerationsSeen seen) when (!_keepGenerations)
        {
            if (seen.Early) s_early.Add(seen.Message);
            if (s_traceThreads) Console.Error.WriteLine($"features: {seen.Message} reached{(seen.Early ? " (marked by the reach)" : "")}, compiled again with it on");
            switch (seen.Message)
            {
                case Seen.Generations: Ir.Constants.Generations = true; break;
                case Seen.FirstChance: Ir.Constants.FirstChance = true; break;
                case Seen.Frames: Ir.Constants.Frames = true; break;
            }
            return null;
        }
    }

    /// <summary>Thrown out of a round's solve when a feature the build left out is reached (GC.GetGeneration and the births,
    /// AppDomain.FirstChanceException's handlers, the frames' methods); its message names the feature (Seen).</summary>
    sealed class GenerationsSeen(string feature) : Exception(feature) { public bool Early; }
    static class Seen { public const string Generations = "GC.GetGeneration", FirstChance = "AppDomain.FirstChanceException", Frames = "a frame's method"; }
    bool _keepGenerations;

    /// <summary>After a round's solve: a build that does not record the objects' births stops when GC.GetGeneration is reached;
    /// one without first-chance handlers when AppContext.add_FirstChanceException is; one without the frames' methods when
    /// Meta.FrameMethod is. A restart's compiler keeps the flags it is given and a flag only turns on, so the restarts end.</summary>
    void CheckGenerationsSeen()
    {
        if (Solution == null) return;
        if (Solution.AsksGeneration) s_solveSaw.Add(Seen.Generations);
        if (Solution.Reaches("System", "AppContext", "add_FirstChanceException")) s_solveSaw.Add(Seen.FirstChance);
        if (Solution.Reaches("Il2Native.Runtime", "Meta", "FrameMethod")) s_solveSaw.Add(Seen.Frames);
        // (a predicted feature (ClosureRefersTo) the first solve does not find reached: the guess was wrong, and the compile stops
        // here rather than after its lowering; Compile compiles again without the guess)
        if (s_predicted && !Solution.Reaches("System", "AppContext", "add_FirstChanceException")) throw new PredictionMissed();
        s_predicted = false;
        if (!Ir.Constants.Generations && Solution.AsksGeneration) throw new GenerationsSeen(Seen.Generations);
        if (!Ir.Constants.FirstChance && Solution.Reaches("System", "AppContext", "add_FirstChanceException")) throw new GenerationsSeen(Seen.FirstChance);
        if (!Ir.Constants.Frames && Solution.Reaches("Il2Native.Runtime", "Meta", "FrameMethod")) throw new GenerationsSeen(Seen.Frames);
    }

    /// <summary>The members whose use asks a stack frame for its method (Meta.FrameMethod).</summary>
    static readonly (string Ns, string Type, string Name)[] FrameAskers =
    [
        ("System.Diagnostics", "StackFrame", "GetMethod"), ("System", "Exception", "get_TargetSite"), ("System", "Exception", "get_Source"),
        ("System.Reflection", "MethodBase", "GetCurrentMethod"),
    ];

    /// <summary>Whether a program assembly (not the core library) refers to one of these members.</summary>
    bool RefersTo(params (string Ns, string Type, string Name)[] members)
    {
        foreach (var m in s_refersModules ?? (IEnumerable<ModuleDesc>)_ctx.Modules)
        {
            if (m is not Internal.TypeSystem.Ecma.EcmaModule em || ReferenceEquals(em, _ctx.SystemModule)) continue;
            var md = em.MetadataReader;
            foreach (var h in md.MemberReferences)
            {
                var mr = md.GetMemberReference(h);
                if (mr.Parent.Kind != System.Reflection.Metadata.HandleKind.TypeReference) continue;
                var tr = md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)mr.Parent);
                foreach (var (ns, type, name) in members)
                    if (md.StringComparer.Equals(mr.Name, name) && md.StringComparer.Equals(tr.Name, type) && md.StringComparer.Equals(tr.Namespace, ns)) return true;
            }
        }
        return false;
    }

    /// <summary>Off unless IL2NATIVE_FEATURE_PREDICTION=1: since the reach stopped reaching the self-compile's first-chance path
    /// (9bfdcf3) the guess only cost it a whole reach; kept for programs that reach a feature late through a library.</summary>
    static readonly bool s_noFeaturePrediction = Environment.GetEnvironmentVariable("IL2NATIVE_FEATURE_PREDICTION") != "1";

    /// <summary>Whether an assembly of the program's reference closure (the loaded modules and every assembly they refer to,
    /// transitively, read from its file without loading it into the context), not the core library, refers to one of these.</summary>
    bool ClosureRefersTo(params (string Ns, string Type, string Name)[] members)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var work = new Queue<System.Reflection.Metadata.MetadataReader>();
        var readers = new List<System.Reflection.PortableExecutable.PEReader>();
        string coreName = _ctx.SystemModule is Internal.TypeSystem.Ecma.EcmaModule cm ? cm.MetadataReader.GetString(cm.MetadataReader.GetAssemblyDefinition().Name) : "System.Private.CoreLib";
        seen.Add(coreName);
        try
        {
            foreach (var m in _ctx.Modules)
                if (m is Internal.TypeSystem.Ecma.EcmaModule em && !ReferenceEquals(em, _ctx.SystemModule)
                    && seen.Add(em.MetadataReader.IsAssembly ? em.MetadataReader.GetString(em.MetadataReader.GetAssemblyDefinition().Name) : em.ToString()!))
                    work.Enqueue(em.MetadataReader);
            while (work.Count > 0)
            {
                var md = work.Dequeue();
                foreach (var h in md.MemberReferences)
                {
                    var mr = md.GetMemberReference(h);
                    if (mr.Parent.Kind != System.Reflection.Metadata.HandleKind.TypeReference) continue;
                    var tr = md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)mr.Parent);
                    foreach (var (ns, type, name) in members)
                        if (md.StringComparer.Equals(mr.Name, name) && md.StringComparer.Equals(tr.Name, type) && md.StringComparer.Equals(tr.Namespace, ns)) return true;
                }
                foreach (var ah in md.AssemblyReferences)
                {
                    var an = md.GetString(md.GetAssemblyReference(ah).Name);
                    if (!seen.Add(an) || _ctx.PathOf(an) is not { } path || !System.IO.File.Exists(path)) continue;
                    var pe = new System.Reflection.PortableExecutable.PEReader(System.IO.File.OpenRead(path));
                    readers.Add(pe);
                    if (pe.HasMetadata) work.Enqueue(System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe));
                }
            }
            return false;
        }
        finally { foreach (var r in readers) r.Dispose(); }
    }

    /// <summary>A compiler for the same program, set up as this one is, to compile it again (the flags it keeps are the statics').</summary>
    IlCompiler NewRestart(bool restarted)
    {
        var again = new IlCompiler(_ctx) { BackEnd = BackEnd, StackSize = StackSize, MaxPages = MaxPages, LiveCounter = LiveCounter, CountObjects = CountObjects, Lenient = Lenient, Checked = Checked, KeepEscape = KeepEscape, StateExports = StateExports, _restarted = restarted, _keepGenerations = true, CanonShared = CanonShared };
        // (what the set-up gave this compiler: the exports and the program's module, the kept metadata, the libraries)
        again.ExportModules.AddRange(ExportModules); again.ProgramModule = ProgramModule; again.KeepMetadata.AddRange(KeepMetadata); CarryOverLibraries(again);
        again.Plugins.AddRange(Plugins);
        foreach (var p in _nativePaths) again.LoadNatives(p);
        return again;
    }

    /// <summary>Whether a program assembly (not the core library) refers to System.GC.GetGeneration.</summary>
    bool AsksGeneration()
    {
        foreach (var m in s_refersModules ?? (IEnumerable<ModuleDesc>)_ctx.Modules)
        {
            if (m is not Internal.TypeSystem.Ecma.EcmaModule em || ReferenceEquals(em, _ctx.SystemModule)) continue;
            var md = em.MetadataReader;
            foreach (var h in md.MemberReferences)
            {
                var mr = md.GetMemberReference(h);
                if (!md.StringComparer.Equals(mr.Name, "GetGeneration")) continue;
                if (mr.Parent.Kind == System.Reflection.Metadata.HandleKind.TypeReference)
                {
                    var tr = md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)mr.Parent);
                    if (md.StringComparer.Equals(tr.Name, "GC") && md.StringComparer.Equals(tr.Namespace, "System")) return true;
                }
            }
        }
        return false;
    }

    byte[] CompileCore(MethodDesc entry)
    {
        if (_round != 0 || _restarted) return CompileOnce(entry);
        Ir.Constants.Threads = false;
        try { return CompileOnce(entry); }
        catch (ThreadsSeen seen)
        {
            if (seen.Early) s_early.Add("threads");
            s_threadsKnown = true;
            if (s_traceThreads) Console.Error.WriteLine($"threads: Threads.SpawnCore reached{(seen.Early ? " (marked by the reach)" : "")}, compiled again as the threaded build");
            Ir.Constants.Threads = true;
            try
            {
                var again = NewRestart(true);
                var bytes = again.Compile(entry);
                Diagnostics.AddRange(again.Diagnostics);
                FinalTypes = again.FinalTypes; FinalEscape = again.FinalEscape; SourceMap = again.SourceMap;
                return bytes;
            }
            finally { Ir.Constants.Threads = false; }
        }
    }

    /// <summary>A solve of this top-level compile found the program threaded (CheckThreadsSeen).</summary>
    static bool s_threadedSolve;

    /// <summary>The compile is stopped when the reach marks the method that makes it compiled again (Threads.SpawnCore in the
    /// single-threaded build's first compile, GC.GetGeneration, AppContext.add_FirstChanceException and Meta.FrameMethod when their
    /// feature is off), not at the solve after the whole reach and lowering's reach (the self-compile: two minutes of a reach
    /// thrown away). Compile checks that a solve found each such one reached, else compiles again with no early stop.</summary>
    Action<Il2Native.IL.Reach.Dataflow.DepNode>? EarlyStop()
    {
        if (s_speculationOff) return null;
        bool threads = _round == 0 && !_restarted && !ThreadBuild && !NoThreads;
        return n =>
        {
            if (n is not Il2Native.IL.Reach.Dataflow.MethodNode { Method: var m } || m.OwningType is not MetadataType t) return;
            string name = m.GetName(), tn = t.GetName(), ns = t.GetNamespace();
            if (threads && name == "SpawnCore" && tn == "Threads" && ns == "Il2Native.Runtime") throw new ThreadsSeen { Early = true };
            if (!Ir.Constants.Generations && name == "GetGeneration" && tn == "GC" && ns == "System") throw new GenerationsSeen(Seen.Generations) { Early = true };
            if (!Ir.Constants.FirstChance && name == "add_FirstChanceException" && tn == "AppContext" && ns == "System") throw new GenerationsSeen(Seen.FirstChance) { Early = true };
            if (!Ir.Constants.Frames && name == "FrameMethod" && tn == "Meta" && ns == "Il2Native.Runtime") throw new GenerationsSeen(Seen.Frames) { Early = true };
        };
    }

    /// <summary>After a round's solve: the single-threaded build stops when the program can start a thread.</summary>
    void CheckThreadsSeen()
    {
        if (Solution != null && Solution.Threaded) s_threadedSolve = true;
        if (Solution != null && Solution.Threaded && !ThreadBuild) throw new ThreadsSeen();
    }

    /// <summary>A runtime method of Il2Native.Runtime by its type and name.</summary>
    internal LowFunction CoreFn(string type, string name) => FunctionFor(CoreMethod("Il2Native.Runtime", type, name));

    // ------------------------------------------------------------------ globals

    LowGlobal? _threadId, _tlsBase;
    /// <summary>The current thread's managed id (1 for the main thread; a worker's from __thread_entry).</summary>
    internal LowGlobal ThreadIdGlobal { get { if (_threadId == null && InJob) return Stand("__thread_id", () => new LowGlobal("__thread_id", VK.I32, true, 1), () => ThreadIdGlobal); if (_threadId == null) { _threadId = new LowGlobal("__thread_id", VK.I32, true, 1); Module.Globals.Add(_threadId); } return _threadId; } }
    /// <summary>The current thread's block of thread statics.</summary>
    internal LowGlobal TlsBaseGlobal { get { if (_tlsBase == null && InJob) return Stand("__tls_base", () => new LowGlobal("__tls_base", VK.I32, true, 0), () => TlsBaseGlobal); if (_tlsBase == null) { _tlsBase = new LowGlobal("__tls_base", VK.I32, true, 0); Module.Globals.Add(_tlsBase); } return _tlsBase; } }

    // ------------------------------------------------------------------ thread statics

    readonly Dictionary<(TypeDesc, int), int> _tlsBlockAt = new();
    readonly List<(TypeDesc t, int size, int align)> _tlsBlocks = [];
    readonly HashSet<FieldDesc> _tlsFieldSet = [];
    readonly List<FieldDesc> _tlsFields = [];
    readonly Dictionary<FieldDesc, int> _tlsIntrinsicAt = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<FieldDesc, bool> _intrinsicStatic = new();   // (read by wave threads too)
    int[]? _tlsOffsets;
    /// <summary>Each thread-local block's key: laid out in key order (TlsOffsets), not in the order lowering asked (ME-C.1).</summary>
    readonly List<string> _tlsBlockKeys = [];

    bool IsIntrinsicStatic(FieldDesc f)
    {
        if (_intrinsicStatic.TryGetValue(f, out bool b)) return b;
        b = f.IsStatic && f.GetTypicalFieldDefinition() is Internal.TypeSystem.Ecma.EcmaField ef && ef.HasCustomAttribute("Il2Native.Runtime", "IntrinsicAttribute");
        if (b && Kinds.Counted(f.FieldType)) throw new NotSupportedException($"an [Intrinsic] static of a counted type: {f}");
        return _intrinsicStatic[f] = b;
    }
    int _tlsSize;
    IAddress? _tlsMain;

    /// <summary>The address of a static field: in the threaded build a [ThreadStatic] one is the current thread's, at
    /// __tls_base; any other is its place in the statics.</summary>
    internal void EmitStaticAddr(LowBuilder e, FieldDesc f)
    {
        if (!ThreadBuild || f.HasRva || f.IsLiteral) { e.I32Addr(StaticAddress(f)); return; }
        if (!f.IsThreadStatic)
        {
            // (a runtime static marked [Intrinsic]: the arena machinery's scratch state, each thread's own in a program
            // with threads, Runtime.cs's IntrinsicAttribute; in a block of its own in the thread's block)
            if (!IsIntrinsicStatic(f)) { e.I32Addr(StaticAddress(f)); return; }
            // (the block made now, or at the join in a job; the address reads its index by key after the layout)
            if (!_tlsIntrinsicAt.ContainsKey(f)) Later(() => TlsIntrinsicBlock(f));
            e.GGet(TlsBaseGlobal); e.I32Addr(new LateAddr(() => TlsOffsets()[_tlsIntrinsicAt[f]])); e.Op(LOp.I32Add);
            return;
        }
        var key = (f.OwningType, f.HasGCStaticBase ? 3 : 2);
        Later(() => { TlsBlockFor(key.OwningType, key.Item2); if (_tlsFieldSet.Add(f)) _tlsFields.Add(f); }); // (in a job: at the join)
        int off = f.Offset.AsInt;
        e.GGet(TlsBaseGlobal); e.I32Addr(new LateAddr(() => TlsOffsets()[_tlsBlockAt[key]] + off)); e.Op(LOp.I32Add);
    }

    /// <summary>The thread-local block of an [Intrinsic] runtime static (made when first asked, before the layout; not in a job).</summary>
    void TlsIntrinsicBlock(FieldDesc f)
    {
        if (_tlsIntrinsicAt.ContainsKey(f)) return;
        if (_tlsOffsets != null) throw new InvalidOperationException($"the thread static {f} reached after the thread-local block was laid out");
        _tlsIntrinsicAt[f] = _tlsBlocks.Count;
        _tlsBlocks.Add((f.OwningType, Math.Max(4, Kinds.SizeOf(f.FieldType)), 8));
        _tlsBlockKeys.Add("field " + f);
    }

    /// <summary>The index of a type's block of thread statics among the thread-local blocks (made when first asked, before the layout).</summary>
    internal int TlsBlockFor(TypeDesc owner, int kind)
    {
        AssertNotInJob("thread-local block"); // (a job's ask is Later: EmitStaticAddr)
        NoteStaticOwner(owner);
        if (!_tlsBlockAt.TryGetValue((owner, kind), out int idx))
        {
            if (_tlsOffsets != null) throw new InvalidOperationException($"a thread static of {owner} reached after the thread-local block was laid out");
            var dt = (DefType)owner;
            int size = kind == 2 ? dt.ThreadNonGcStaticFieldSize.AsInt : dt.ThreadGcStaticFieldSize.AsInt;
            int align = kind == 2 ? Math.Max(8, dt.ThreadNonGcStaticFieldAlignment.AsInt) : 8;
            idx = _tlsBlocks.Count;
            _tlsBlockAt[(owner, kind)] = idx;
            _tlsBlocks.Add((owner, size, align));
            _tlsBlockKeys.Add(owner + "|" + kind);
        }
        return idx;
    }

    /// <summary>The program's instances of a shared template's definition that have thread statics: their blocks are made and their fields noted (threaded build) before the layout,
    /// for shared code that reaches them (rt.program_thread_statics).</summary>
    internal void NoteProgramThreadStatics(TypeDesc t)
    {
        if (!ThreadBuild) return;
        TlsBlockFor(t, 3);
        foreach (var f in ((MetadataType)t).GetFields())
            if (f.IsStatic && f.IsThreadStatic && !f.IsLiteral && _tlsFieldSet.Add(f)) _tlsFields.Add(f);
    }

    /// <summary>Each thread-local block's offset in a thread's block (laid out once, when first asked: after lowering).</summary>
    int[] TlsOffsets()
    {
        if (_tlsOffsets != null) return _tlsOffsets;
        _tlsOffsets = new int[_tlsBlocks.Count];
        int at = 0;
        foreach (int i in KeyOrder(_tlsBlockKeys))
        {
            var (_, size, align) = _tlsBlocks[i];
            at = (at + align - 1) / align * align;
            _tlsOffsets[i] = at;
            at += Math.Max(size, 0);
        }
        at = (at + 15) & ~15;
        if (_anyFilter) { _ehTlsOff = at; at += EhRecordsSize; } // (this thread's exception records stack, Filters.cs)
        _tlsSize = (at + 15) & ~15;
        return _tlsOffsets;
    }

    int _ehTlsOff;
    int TlsSize { get { TlsOffsets(); return _tlsSize; } }

    /// <summary>Layout's start: the main thread's block of thread statics among the statics.</summary>
    void PrepareThreadLayout()
    {
        if (!ThreadBuild) return;
        _tlsMain = NamedStatic("rt.tls.main", Math.Max(16, TlsSize), 16);
    }

    /// <summary>init: the main thread's block.</summary>
    void EmitThreadInit(LowBuilder e)
    {
        if (!ThreadBuild) return;
        e.I32Addr(_tlsMain!); e.GSet(TlsBaseGlobal);
    }

    LowFunction? _releaseThreadStatics;
    LowFunction ReleaseThreadStaticsFn => _releaseThreadStatics ?? StandFn("rt.release_thread_statics", "rt.release_thread_statics", new LowSig([], []), () => _releaseThreadStatics ??= Module.AddFunction("rt.release_thread_statics", new LowSig([], []))); // (in a job: at the join)

    // ------------------------------------------------------------------ intrinsics

    /// <summary>The threaded build's own lowering of the runtime's thread intrinsics (the single-threaded build's are in
    /// IlCompiler.TryIntrinsic).</summary>
    bool TryThreadIntrinsic(LowBuilder e, string key)
    {
        if (!ThreadBuild) return false;
        switch (key)
        {
            case "Rt.ThreadId": e.GGet(ThreadIdGlobal); return true;
            case "Rt.TlsBase": e.GGet(TlsBaseGlobal); return true;
            case "Rt.TlsSize": e.I32Addr(new LateAddr(() => TlsSize)); return true;
            case "Rt.RuntimeLock": e.Call(LockEnter); return true;
            case "Rt.RuntimeUnlock": e.Call(LockExit); return true;
            case "Rt.RuntimeLockHeld": e.I32Addr(LockOwner); e.Load(LOp.I32AtomicLoad); e.GGet(ThreadIdGlobal); e.Op(LOp.I32Eq); return true;
            case "Rt.RefLock": e.Call(RefLockFn); return true;
            // (GroupLocks' store region takes a place's word itself: the same hash and table as rt.ref_lock's)
            case "Rt.PlaceLockWord": EmitPlaceWord(e); return true;
            case "Rt.RefUnlock": e.Call(RefUnlockFn); return true;
            case "Rt.BulkEnter": e.Call(BulkEnterFn); return true;
            case "Rt.BulkExit": e.Call(BulkExitFn); return true;
            case "Rt.ReleaseThreadStatics": e.Call(ReleaseThreadStaticsFn); return true;
            case "Rt.StateWanted": e.I32(WantsState ? 1 : 0); return true;
            case "Rt.StateSafePoint": if (WantsState) { StateFns(); e.Call(SafePointFn!); } return true;
            case "Rt.StateWorkerEnter": if (WantsState) { StateFns(); e.Call(WorkerEnter!); } return true;
            case "Rt.StateWorkerExit": if (WantsState) { StateFns(); e.Call(WorkerExit!); } return true;
            case "Atomic.Wait32": e.Load(LOp.AtomicWait32); return true;
            case "Atomic.Notify": e.Load(LOp.AtomicNotify); return true;
            // (every count is atomic: a hand-off marks nothing)
            case "Rt.Share": e.Drop(); return true;
            // (an object is destroyed when its count reaches zero, on every thread: no epoch to hold)
            case "Rt.HoldEpoch": case "Rt.ReleaseEpoch": return true;
        }
        return false;
    }

    // ------------------------------------------------------------------ the runtime lock and the places' locks

    IAddress LockOwner => NamedStatic("rt.lock.owner", 4, 4);
    IAddress LockDepth => NamedStatic("rt.lock.depth", 4, 4);
    IAddress LockWaiters => NamedStatic("rt.lock.waiters", 4, 4);
    /// <summary>The places' locks: a table of lines (1024; IL2NATIVE_PLACE_LOCKS=n, a power of two, for
    /// measurement: 64 is the old table), a lock word on each line of its own, found by a multiplicative hash of the place's
    /// address (the top bits of addr * 0x9E3779B1), so an object's neighbouring fields and addresses 256 bytes apart do not
    /// share one. A word is 0 free, 1 held, 2 held with a thread asleep on it (the holder notifies one at its unlock).</summary>
    static readonly int s_placeLines = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_PLACE_LOCKS"), out int pl) && pl >= 1 && (pl & (pl - 1)) == 0 ? pl : 1024;
    static readonly int s_placeBits = System.Numerics.BitOperations.Log2((uint)s_placeLines);
    static readonly int RefLockBytes = s_placeLines * 64;
    IAddress RefLocks => NamedStatic("rt.ref.locks", RefLockBytes, 64);
    /// <summary>A place lock's spins before it sleeps on the word.</summary>
    const int PlaceSpins = 128;

    LowFunction? _lockEnter, _lockExit, _refLock, _refUnlock, _bulkEnter, _bulkExit, _loadRetain, _storeRef;

    /// <summary>The runtime lock (allocator's slow paths, groups, marks): reentrant, owned by a thread id. A short spin,
    /// then a wait for the owner's leaving (the main thread, which may not block, spins on).</summary>
    LowFunction LockEnter
    {
        get
        {
            if (_lockEnter != null) return _lockEnter;
            if (InJob) return StandFn("rt.lock_enter", "rt.lock_enter", new LowSig([], []), () => LockEnter); // (in a job: at the join)
            _lockEnter = Module.AddFunction("rt.lock_enter", new LowSig([], []));
            var e = new LowBuilder(_lockEnter);
            int cur = e.AddLocal(VK.I32), n = e.AddLocal(VK.I32);
            var tid = ThreadIdGlobal;
            e.I32Addr(LockOwner); e.Load(LOp.I32AtomicLoad); e.GGet(tid); e.Op(LOp.I32Eq);
            e.If(); e.I32Addr(LockDepth); e.I32Addr(LockDepth); e.Load(LOp.I32Load); e.I32(1); e.Op(LOp.I32Add); e.Store(LOp.I32Store); e.Return(); e.End();
            var brk = e.Block(); var top = e.Loop();
            e.I32Addr(LockOwner); e.I32(0); e.GGet(tid); e.Load(LOp.I32AtomicRmwCmpxchg); e.Op(LOp.I32Eqz); e.BrIf(brk);
            e.I32(0); e.Set(n);
            {
                var spin = e.Loop();
                e.I32Addr(LockOwner); e.Load(LOp.I32AtomicLoad); e.Tee(cur); e.Op(LOp.I32Eqz); e.BrIf(top);
                e.Get(n); e.I32(1); e.Op(LOp.I32Add); e.Tee(n); e.I32(200); e.Op(LOp.I32LtS); e.BrIf(spin);
                e.End();
            }
            e.GGet(tid); e.I32(1); e.Op(LOp.I32Ne);
            e.If();
            e.I32Addr(LockWaiters); e.I32(1); e.Load(LOp.I32AtomicRmwAdd); e.Drop();
            e.I32Addr(LockOwner); e.Get(cur); e.I64(1000000); e.Load(LOp.AtomicWait32); e.Drop();
            e.I32Addr(LockWaiters); e.I32(1); e.Load(LOp.I32AtomicRmwSub); e.Drop();
            e.End();
            e.Br(top); e.End(); e.End();
            e.I32Addr(LockDepth); e.I32(1); e.Store(LOp.I32Store);
            return _lockEnter;
        }
    }

    LowFunction LockExit
    {
        get
        {
            if (_lockExit != null) return _lockExit;
            if (InJob) return StandFn("rt.lock_exit", "rt.lock_exit", new LowSig([], []), () => LockExit); // (in a job: at the join)
            _lockExit = Module.AddFunction("rt.lock_exit", new LowSig([], []));
            var e = new LowBuilder(_lockExit);
            e.I32Addr(LockDepth); e.I32Addr(LockDepth); e.Load(LOp.I32Load); e.I32(1); e.Op(LOp.I32Sub); e.Store(LOp.I32Store);
            e.I32Addr(LockDepth); e.Load(LOp.I32Load); e.Op(LOp.I32Eqz);
            e.If();
            e.I32Addr(LockOwner); e.I32(0); e.Store(LOp.I32AtomicStore);
            e.I32Addr(LockWaiters); e.Load(LOp.I32AtomicLoad);
            e.If(); e.I32Addr(LockOwner); e.I32(1); e.Load(LOp.AtomicNotify); e.Drop(); e.End();
            // (the group destructions this thread left for when it gives the lock back: Rt.RunDeferredDestroys; not
            // before the thread has its block of thread statics, where the list is)
            if (TryCoreMethod("Il2Native.Runtime", "Rt", "RunDeferredDestroys") is { } rdd && Groups.Any)
            { e.GGet(TlsBaseGlobal); e.If(); e.Call(FunctionFor(rdd)); e.End(); }
            e.End();
            return _lockExit;
        }
    }

    /// <summary>(address on the stack) -> the address of its place's lock word (the hash of RefLocks).</summary>
    void EmitPlaceWord(LowBuilder e)
    {
        if (s_placeLines == 1) { e.Drop(); e.I32Addr(RefLocks); return; }
        e.I32(unchecked((int)0x9E3779B1u)); e.Op(LOp.I32Mul); e.I32(32 - s_placeBits); e.Op(LOp.I32ShrU); e.I32(6); e.Op(LOp.I32Shl);
        e.I32Addr(RefLocks); e.Op(LOp.I32Add);
    }

    /// <summary>(place address) -> its lock's word, taken: one compare-and-swap, and on a held word rt.place_lock_wait
    /// (held for a few instructions, never across a call into the program).</summary>
    void EmitRefLock(LowBuilder e, int addrLocal, int lockLocal)
    {
        e.Get(addrLocal); EmitPlaceWord(e); e.Set(lockLocal);
        e.Get(lockLocal); e.I32(0); e.I32(1); e.Load(LOp.I32AtomicRmwCmpxchg);
        e.If(); e.Get(lockLocal); e.Call(PlaceLockWaitFn); e.End();
    }

    /// <summary>The lock word given back: exchanged for 0, and one sleeper woken when it said 2.</summary>
    void EmitRefUnlock(LowBuilder e, int lockLocal)
    {
        e.Get(lockLocal); e.I32(0); e.Load(LOp.I32AtomicRmwXchg); e.I32(2); e.Op(LOp.I32Eq);
        e.If(); e.Get(lockLocal); e.I32(1); e.Load(LOp.AtomicNotify); e.Drop(); e.End();
    }

    LowFunction? _placeLockWait;
    /// <summary>(lock word) a held place lock taken: PlaceSpins reads for it to be free, then (a worker) the word set to 2 and
    /// a sleep on it until the holder's unlock wakes this thread, as a futex mutex (Drepper's third). The main thread spins
    /// on (it may not block in a browser). The sleep is bounded (a millisecond) because a store's region (GroupLocks'
    /// RegionExit) gives the word back by a plain store of 0, which wakes nobody.</summary>
    LowFunction PlaceLockWaitFn
    {
        get
        {
            if (_placeLockWait != null) return _placeLockWait;
            if (InJob) return StandFn("rt.place_lock_wait", "rt.place_lock_wait", new LowSig([VK.I32], []), () => PlaceLockWaitFn); // (in a job: at the join)
            _placeLockWait = Module.AddFunction("rt.place_lock_wait", new LowSig([VK.I32], []));
            var e = new LowBuilder(_placeLockWait);
            int n = e.AddLocal(VK.I32);
            var got = e.Block();
            {
                var spin = e.Loop();
                e.Get(0); e.Load(LOp.I32AtomicLoad); e.Op(LOp.I32Eqz);
                e.If(); e.Get(0); e.I32(0); e.I32(1); e.Load(LOp.I32AtomicRmwCmpxchg); e.Op(LOp.I32Eqz); e.BrIf(got); e.End();
                e.Get(n); e.I32(1); e.Op(LOp.I32Add); e.Tee(n); e.I32(PlaceSpins); e.Op(LOp.I32LtS); e.BrIf(spin);
                e.GGet(ThreadIdGlobal); e.I32(1); e.Op(LOp.I32Eq); e.BrIf(spin);
                e.End();
            }
            {
                var sleep = e.Loop();
                e.Get(0); e.I32(2); e.Load(LOp.I32AtomicRmwXchg); e.Op(LOp.I32Eqz); e.BrIf(got);
                e.Get(0); e.I32(2); e.I64(1000000); e.Load(LOp.AtomicWait32); e.Drop();
                e.Br(sleep);
                e.End();
            }
            e.End();
            return _placeLockWait;
        }
    }

    LowFunction RefLockFn
    {
        get
        {
            if (_refLock != null) return _refLock;
            if (InJob) return StandFn("rt.ref_lock", "rt.ref_lock", new LowSig([VK.I32], [VK.I32]), () => RefLockFn); // (in a job: at the join)
            _refLock = Module.AddFunction("rt.ref_lock", new LowSig([VK.I32], [VK.I32]));
            var e = new LowBuilder(_refLock);
            int s = e.AddLocal(VK.I32);
            EmitRefLock(e, 0, s); e.Get(s);
            return _refLock;
        }
    }

    LowFunction RefUnlockFn
    {
        get
        {
            if (_refUnlock != null) return _refUnlock;
            if (InJob) return StandFn("rt.ref_unlock", "rt.ref_unlock", new LowSig([VK.I32], []), () => RefUnlockFn); // (in a job: at the join)
            _refUnlock = Module.AddFunction("rt.ref_unlock", new LowSig([VK.I32], []));
            EmitRefUnlock(new LowBuilder(_refUnlock), 0);
            return _refUnlock;
        }
    }

    /// <summary>Every place's lock, after the runtime lock (taken first, as everywhere): while they are held no
    /// reference anywhere is stored over, so a range of them can be read and counted, or taken out, as it is.</summary>
    LowFunction BulkEnterFn
    {
        get
        {
            if (_bulkEnter != null) return _bulkEnter;
            if (InJob) return StandFn("rt.bulk_enter", "rt.bulk_enter", new LowSig([], []), () => BulkEnterFn); // (in a job: at the join)
            _bulkEnter = Module.AddFunction("rt.bulk_enter", new LowSig([], []));
            var e = new LowBuilder(_bulkEnter);
            int p = e.AddLocal(VK.I32), end = e.AddLocal(VK.I32);
            e.Call(LockEnter);
            e.I32Addr(RefLocks); e.Tee(p); e.I32(RefLockBytes); e.Op(LOp.I32Add); e.Set(end);
            var done = e.Block(); var next = e.Loop();
            e.Get(p); e.Get(end); e.Op(LOp.I32GeU); e.BrIf(done);
            e.Get(p); e.I32(0); e.I32(1); e.Load(LOp.I32AtomicRmwCmpxchg);
            e.If(); e.Get(p); e.Call(PlaceLockWaitFn); e.End();
            e.Get(p); e.I32(64); e.Op(LOp.I32Add); e.Set(p);
            e.Br(next); e.End(); e.End();
            return _bulkEnter;
        }
    }

    LowFunction BulkExitFn
    {
        get
        {
            if (_bulkExit != null) return _bulkExit;
            if (InJob) return StandFn("rt.bulk_exit", "rt.bulk_exit", new LowSig([], []), () => BulkExitFn); // (in a job: at the join)
            _bulkExit = Module.AddFunction("rt.bulk_exit", new LowSig([], []));
            var e = new LowBuilder(_bulkExit);
            int p = e.AddLocal(VK.I32), end = e.AddLocal(VK.I32);
            e.I32Addr(RefLocks); e.Tee(p); e.I32(RefLockBytes); e.Op(LOp.I32Add); e.Set(end);
            var done = e.Block(); var next = e.Loop();
            e.Get(p); e.Get(end); e.Op(LOp.I32GeU); e.BrIf(done);
            EmitRefUnlock(e, p);
            e.Get(p); e.I32(64); e.Op(LOp.I32Add); e.Set(p);
            e.Br(next); e.End(); e.End();
            e.Call(LockExit);
            return _bulkExit;
        }
    }

    /// <summary>(address) -> the reference there, counted: read and counted under the place's lock, so that a store
    /// over it (rt.store_ref) leaves it counted until this count is taken (the threaded build).</summary>
    internal LowFunction LoadRetainFn
    {
        get
        {
            if (_loadRetain != null) return _loadRetain;
            if (InJob) return StandFn("rt.load_retain", "rt.load_retain", new LowSig([VK.I32], [VK.I32]), () => LoadRetainFn); // (in a job: at the join)
            _loadRetain = Module.AddFunction("rt.load_retain", new LowSig([VK.I32], [VK.I32]));
            var e = new LowBuilder(_loadRetain);
            int s = e.AddLocal(VK.I32), p = e.AddLocal(VK.I32), r = e.AddLocal(VK.I32);
            bool groups = Groups.Any && TryCoreMethod("Il2Native.Runtime", "Rt", "LoadRetainSlow") != null;
            EmitRefLock(e, 0, s);
            e.Get(0); e.Load(LOp.I32Load); e.Tee(p);
            e.If();
            // (a compare-and-swap: the object may change between a plain one and a group's member meanwhile, see
            // rt.retain; a member with outside references takes one more with no other lock)
            var counted = e.Block(); var again = e.Loop();
            e.Get(p); e.Load(LOp.I32AtomicLoad); e.Tee(r); e.I32(0); e.Op(LOp.I32GtS);
            e.If();
            e.Get(p); e.Get(r); e.Get(r); e.I32(1); e.Op(LOp.I32Add); e.Load(LOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(LOp.I32Eq); e.BrIf(counted);
            e.Br(again);
            e.End();
            if (groups)
            {
                e.Get(r); e.I32(-2); e.Op(LOp.I32LtS);
                e.If();
                e.Get(p); e.Get(r); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Load(LOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(LOp.I32Eq); e.BrIf(counted);
                e.Br(again);
                e.End();
                // (a member's first outside reference: under its group's lock, which is taken before a place's lock,
                // never after: let go, Rt.LoadRetainSlow reads again under it)
                e.Get(r); e.I32(-2); e.Op(LOp.I32Eq);
                e.If();
                EmitRefUnlock(e, s);
                e.Get(0); e.Call(CoreFn("Rt", "LoadRetainSlow")); e.Return();
                e.End();
            }
            e.End(); e.End();
            e.End();
            EmitRefUnlock(e, s);
            e.Get(p);
            return _loadRetain;
        }
    }

    /// <summary>(address, value) -> the old value: the value stored under the place's lock (its count is the caller's:
    /// handed in; the old value's is handed out).</summary>
    internal LowFunction StoreRefFn
    {
        get
        {
            if (_storeRef != null) return _storeRef;
            if (InJob) return StandFn("rt.store_ref", "rt.store_ref", new LowSig([VK.I32, VK.I32], [VK.I32]), () => StoreRefFn); // (in a job: at the join)
            _storeRef = Module.AddFunction("rt.store_ref", new LowSig([VK.I32, VK.I32], [VK.I32]));
            var e = new LowBuilder(_storeRef);
            int s = e.AddLocal(VK.I32), old = e.AddLocal(VK.I32);
            EmitRefLock(e, 0, s);
            e.Get(0); e.Load(LOp.I32Load); e.Set(old); e.Get(0); e.Get(1); e.Store(LOp.I32Store);
            EmitRefUnlock(e, s);
            e.Get(old);
            return _storeRef;
        }
    }

    readonly Dictionary<(TypeDesc, int), LowFunction> _structLocked = new();

    /// <summary>(dst, src): a struct with references stored into memory another thread may read (the threaded build):
    /// each reference exchanged under its place's lock (rt.store_ref: counted first unless the value is moved in, the
    /// old one released), the bytes between them copied. A plain copy of the whole struct raced with another thread's
    /// store into the same place: both released the one old value (FunctionLowering.Threads.cs).</summary>
    internal LowFunction StructStoreLockedFn(TypeDesc t, bool moved) => StructLockedFn(t, moved ? 1 : 0);
    /// <summary>(dst, src): a struct with references read from memory another thread may store into, into a copy of
    /// its own: the bytes copied, then each reference read again under its place's lock, counted (rt.load_retain).</summary>
    internal LowFunction StructLoadLockedFn(TypeDesc t) => StructLockedFn(t, 2);

    LowFunction StructLockedFn(TypeDesc t, int kind)
    {
        if (_structLocked.TryGetValue((t, kind), out var f)) return f;
        if (InJob) return JobFn(_structLocked, "struct locked", (t, kind), (kind == 2 ? "rt.load_struct_locked " : kind == 1 ? "rt.store_struct_moved " : "rt.store_struct_locked ") + t, new LowSig([VK.I32, VK.I32], []), () => StructLockedFn(t, kind));
        f = Module.AddFunction((kind == 2 ? "rt.load_struct_locked " : kind == 1 ? "rt.store_struct_moved " : "rt.store_struct_locked ") + t, new LowSig([VK.I32, VK.I32], []));
        _structLocked[(t, kind)] = f;
        var e = new LowBuilder(f);
        int size = ((DefType)t).InstanceFieldSize.AsInt;
        var leaves = ReferenceLeaves(t).Select(l => l.Off).OrderBy(o => o).ToList();
        if (kind == 2)
        {
            e.Get(0); e.Get(1); e.I32(size); e.Emit(LOp.MemoryCopy);
            foreach (int off in leaves) { e.Get(0); e.Get(1); if (off != 0) { e.I32(off); e.Op(LOp.I32Add); } e.Call(LoadRetainFn); e.Store(LOp.I32Store, off); }
            return f;
        }
        int at = 0;
        void Gap(int to) { if (to > at) { e.Get(0); if (at != 0) { e.I32(at); e.Op(LOp.I32Add); } e.Get(1); if (at != 0) { e.I32(at); e.Op(LOp.I32Add); } e.I32(to - at); e.Emit(LOp.MemoryCopy); } }
        foreach (int off in leaves)
        {
            Gap(off);
            e.Get(0); if (off != 0) { e.I32(off); e.Op(LOp.I32Add); }
            e.Get(1); e.Load(LOp.I32Load, off); if (kind == 0) e.Call(Rt.Retain);
            e.Call(StoreRefFn); e.Call(Rt.Release);
            at = off + 4;
        }
        Gap(size);
        return f;
    }

    /// <summary>Groups.cs's rt.copy_assign_linked and rt.clear_linked in the threaded build: each reference stored as a
    /// store through its address in a store's region (Rt.StoreLockAtIf; the exchange Rt.RegionExchange inside one,
    /// rt.store_ref outside), then only the bytes between the references copied or zeroed (a copy over a reference
    /// would undo another thread's store meanwhile).</summary>
    void EmitLinkedStructThreaded(LowBuilder e, TypeDesc st, bool copy)
    {
        int v = e.AddLocal(VK.I32), old = e.AddLocal(VK.I32), took = e.AddLocal(VK.I32);
        int size = ((DefType)st).InstanceFieldSize.AsInt;
        var leaves = ReferenceLeaves(st).Select(l => l.Off).OrderBy(o => o).ToList();
        int at = 0;
        void Gap(int to)
        {
            if (to <= at) return;
            e.Get(0); if (at != 0) { e.I32(at); e.Op(LOp.I32Add); }
            if (copy) { e.Get(1); if (at != 0) { e.I32(at); e.Op(LOp.I32Add); } e.I32(to - at); e.Emit(LOp.MemoryCopy); }
            else { e.I32(0); e.I32(to - at); e.Emit(LOp.MemoryFill); }
        }
        foreach (int off in leaves)
        {
            Gap(off);
            void Slot() { e.Get(0); if (off != 0) { e.I32(off); e.Op(LOp.I32Add); } }
            Slot(); e.Call(CoreFn("Rt", "StoreLockAtIf")); e.Set(took);
            if (copy) { e.Get(1); e.Load(LOp.I32Load, off); e.Call(Rt.Retain); } else e.I32(0);
            Slot(); e.Call(LinkAtFn); e.Set(v);
            e.Get(took); e.I32(1); e.Op(LOp.I32Eq);
            e.If(VK.I32); Slot(); e.Get(v); e.Call(CoreFn("Rt", "RegionExchange"));
            e.Else(); Slot(); e.Get(v); e.Call(StoreRefFn); e.End();
            e.Set(old);
            e.Get(old); Slot(); e.Call(UnlinkAtFn);
            e.Get(took); e.Call(CoreFn("Rt", "StoreUnlockIf"));
            at = off + 4;
        }
        Gap(size);
    }

    // ------------------------------------------------------------------ static constructors (Statics.cs)

    /// <summary>Thread ids rt.cctor_enter notes waits for (beyond them a wait is not followed: a deadlock among
    /// initializers of threads made later than the 4096th is not seen).</summary>
    const int CctorWaitThreads = 4096;
    LowFunction? _cctorEnter, _cctorExit;

    /// <summary>(state word) -> 1 when this thread is to run the initializer (it claimed the word), 2 when it failed
    /// before, 0 when it is done, or is this thread's own (running further up its stack), or waiting would close a
    /// cycle. A thread that waits for another's initializer notes which (rt.cctor.waits, a word per thread id), and
    /// before it waits follows the owners: the owner of the one it waits for, what that owner waits for, and so on.
    /// Back at itself, waiting would never end: it goes on without waiting, the other type's statics as they are so
    /// far, as .NET does (and as one thread does for its own initializers).</summary>
    LowFunction CctorEnterFn
    {
        get
        {
            if (_cctorEnter != null) return _cctorEnter;
            if (InJob) return StandFn("rt.cctor_enter", "rt.cctor_enter", new LowSig([VK.I32], [VK.I32]), () => CctorEnterFn); // (in a job: at the join)
            _cctorEnter = Module.AddFunction("rt.cctor_enter", new LowSig([VK.I32], [VK.I32]));
            var e = new LowBuilder(_cctorEnter);
            var tid = ThreadIdGlobal;
            int s = e.AddLocal(VK.I32), o = e.AddLocal(VK.I32), k = e.AddLocal(VK.I32), w = e.AddLocal(VK.I32), noted = e.AddLocal(VK.I32);
            var waits = NamedStatic("rt.cctor.waits", CctorWaitThreads * 4, 4);
            void Slot(int t) { e.I32Addr(waits); e.Get(t); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); }
            void Me() { e.I32Addr(waits); e.GGet(tid); e.I32(2); e.Op(LOp.I32Shl); e.Op(LOp.I32Add); }
            void Unnote() { e.Get(noted); e.If(); Me(); e.I32(0); e.Store(LOp.I32AtomicStore); e.End(); }
            var top = e.Loop();
            e.Get(0); e.Load(LOp.I32AtomicLoad); e.Tee(s); e.I32(-2); e.Op(LOp.I32Eq);
            e.If(); Unnote(); e.I32(2); e.Return(); e.End();
            e.Get(s); e.I32(0); e.Op(LOp.I32LtS);
            e.Get(s); e.GGet(tid); e.Op(LOp.I32Eq); e.Op(LOp.I32Or);
            e.If(); Unnote(); e.I32(0); e.Return(); e.End();
            e.Get(s); e.Op(LOp.I32Eqz);
            e.If();
            e.Get(0); e.I32(0); e.GGet(tid); e.Load(LOp.I32AtomicRmwCmpxchg); e.Op(LOp.I32Eqz);
            e.If(); Unnote(); e.I32(1); e.Return(); e.End();
            e.Else();
            // another thread (s) runs it: note the wait, then follow the owners
            e.GGet(tid); e.I32(CctorWaitThreads); e.Op(LOp.I32LtU);
            e.If(); Me(); e.Get(0); e.Store(LOp.I32AtomicStore); e.I32(1); e.Set(noted); e.End();
            e.Get(s); e.Set(o); e.I32(0); e.Set(k);
            {
                var chainDone = e.Block(); var chain = e.Loop();
                e.Get(o); e.GGet(tid); e.Op(LOp.I32Eq);
                e.If(); Unnote(); e.I32(0); e.Return(); e.End();
                e.Get(o); e.I32(1); e.Op(LOp.I32LtS); e.Get(o); e.I32(CctorWaitThreads); e.Op(LOp.I32GeU); e.Op(LOp.I32Or);
                e.Get(k); e.I32(64); e.Op(LOp.I32GeU); e.Op(LOp.I32Or); e.BrIf(chainDone);
                Slot(o); e.Load(LOp.I32AtomicLoad); e.Tee(w); e.Op(LOp.I32Eqz); e.BrIf(chainDone);
                e.Get(w); e.Load(LOp.I32AtomicLoad); e.Set(o);
                e.Get(k); e.I32(1); e.Op(LOp.I32Add); e.Set(k);
                e.Br(chain); e.End(); e.End();
            }
            // (workers sleep on the word, the main thread spins: it may not block)
            e.GGet(tid); e.I32(1); e.Op(LOp.I32Ne);
            e.If(); e.Get(0); e.Get(s); e.I64(1000000); e.Load(LOp.AtomicWait32); e.Drop(); e.End();
            e.End();
            e.Br(top);
            e.End();
            e.I32(0);
            return _cctorEnter;
        }
    }

    /// <summary>(state word): the initializer ran: done, and the threads that wait for it woken.</summary>
    LowFunction CctorExitFn
    {
        get
        {
            if (_cctorExit != null) return _cctorExit;
            if (InJob) return StandFn("rt.cctor_exit", "rt.cctor_exit", new LowSig([VK.I32], []), () => CctorExitFn); // (in a job: at the join)
            _cctorExit = Module.AddFunction("rt.cctor_exit", new LowSig([VK.I32], []));
            var e = new LowBuilder(_cctorExit);
            e.Get(0); e.I32(-1); e.Store(LOp.I32AtomicStore);
            e.Get(0); e.I32(-1); e.Load(LOp.AtomicNotify); e.Drop();
            return _cctorExit;
        }
    }

    // ------------------------------------------------------------------ the generated parts

    /// <summary>Finish's end, the threaded build: the worker's start and the parking exports (SPEC 12.2).</summary>
    void EmitThreadEntry()
    {
        // (a module that runs no thread, IL2NATIVE_NO_THREADS or the build without threads: unshared memory, so a host
        // needs no cross-origin isolation and Web APIs take views instead of copies. Its Atomic.Wait32 is lowered to
        // "timed out" (IlCompiler.TryIntrinsic) and EventLoop.Wait32 sleeps through the host, so no memory.atomic.wait,
        // which traps on unshared memory, runs; the other atomic instructions are valid on it. Behind
        // IL2NATIVE_UNSHARED_MEMORY=1 until every host reads the module's memory flag, then on by default)
        if (!ThreadBuild) { if (UnsharedMemory) Module.MemoryShared = false; return; }
        void Export(string name, string method)
        {
            var target = FunctionFor(CoreMethod("Il2Native.Runtime", "Threads", method));
            var w = Module.AddFunction("export " + name, target.Sig);
            w.Exports.Add(name);
            var we = new LowBuilder(w);
            for (int i = 0; i < target.Sig.Params.Length; i++) we.Get(i);
            we.Call(target);
        }
        Export("il2native_park", "ParkAll");
        Export("il2native_resume", "ResumeAll");
        Export("il2native_parked_count", "ParkedCount");
        Export("il2native_live_workers", "LiveCount");
        // (what the counts and the lock call, asked for here, with the program, not when they are written late)
        if (Groups.Any)
            foreach (var name in new[] { "ArenaRetainSlow", "ArenaReleaseSlow", "RunDeferredDestroys" })
                if (TryCoreMethod("Il2Native.Runtime", "Rt", name) is { } m) FunctionFor(m);
        _ = LockExit;
        if (Solution != null) _ = Solution.ThreadEscape; // (IL2NATIVE_IL_THREADS_TRACE=1 reports it)
        var run = FunctionFor(CoreMethod("Il2Native.Runtime", "Threads", "Run"));
        var f = Module.AddFunction("__thread_entry", new LowSig([VK.I32, VK.I32, VK.I32, VK.I32], []));
        f.Exports.Add("__thread_entry");
        var e = new LowBuilder(f);
        e.Get(0); e.GSet(StackPointer);
        e.Get(1); e.GSet(TlsBaseGlobal);
        e.Get(2); e.GSet(ThreadIdGlobal);
        var caught = e.Block(VK.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        e.Get(3); e.Call(run);
        // (the thread's stack and thread-local block are not used any more: Threads can reuse them)
        e.Get(1); e.I32Addr(new LateAddr(() => TlsSize)); e.Op(LOp.I32Add); e.I32(1); e.Store(LOp.I32AtomicStore); if (WantsState) { StateFns(); e.Call(WorkerExit!); }
        e.Return();
        e.End();
        e.Unreachable();
        e.End();
        int ex = e.AddLocal(VK.I32);
        e.Set(ex);
        if (TryCoreMethod("Il2Native.Runtime", "Rt", "ReportUnhandled") is { } report) { e.Get(ex); e.Call(FunctionFor(report)); }
        e.Get(1); e.I32Addr(new LateAddr(() => TlsSize)); e.Op(LOp.I32Add); e.I32(1); e.Store(LOp.I32AtomicStore); if (WantsState) { StateFns(); e.Call(WorkerExit!); }
    }

    /// <summary>GenerateLate's end, the threaded build: the counts made atomic (after the groups' rewrite, whose member
    /// counts they keep, with the group's lock: Rt.ArenaRetainSlow, ArenaReleaseSlow), and the release of a thread's
    /// thread statics.</summary>
    void EmitThreadsLate()
    {
        if (!ThreadBuild) { CheckNoWaits(); return; }
        AtomicCounts();
        if (_releaseThreadStatics != null)
        {
            var e = new LowBuilder(_releaseThreadStatics);
            // (in key order, not the order lowering met them)
            foreach (var f in _tlsFields.OrderBy(f => f.ToString(), StringComparer.Ordinal))
            {
                var k = Kinds.Of(f.FieldType);
                if (k == VK.Ref)
                {
                    int i = _tlsBlockAt[(f.OwningType, 3)], off = f.Offset.AsInt;
                    var at = new LateAddr(() => TlsOffsets()[i] + off);
                    int old = e.AddLocal(VK.I32);
                    e.GGet(TlsBaseGlobal); e.I32Addr(at); e.Op(LOp.I32Add); e.Load(LOp.I32Load); e.Set(old);
                    e.GGet(TlsBaseGlobal); e.I32Addr(at); e.Op(LOp.I32Add); e.I32(0); e.Store(LOp.I32Store);
                    e.Get(old); e.Call(Rt.Release);
                }
                else if (k == VK.Struct && Kinds.Counted(f.FieldType))
                {
                    int i = _tlsBlockAt[(f.OwningType, 3)], off = f.Offset.AsInt;
                    e.GGet(TlsBaseGlobal); e.I32Addr(new LateAddr(() => TlsOffsets()[i] + off)); e.Op(LOp.I32Add); e.Call(Rt.ReleaseStruct(f.FieldType));
                }
            }
            // (the blocks a thread made for made instances of shared canonical code, DynTypes.ReleaseThreadBlocks)
            if (_releaseDynThread != null) e.Call(_releaseDynThread);
        }
    }

    /// <summary>A module with unshared memory runs no memory.atomic.wait (it traps there): the build without threads lowers
    /// Atomic.Wait32 to "timed out" and its event loop sleeps through the host. Checked here, at the end of generation, so a
    /// later change that brings one in fails the compile instead of a page. (il2native.safepoint, made for the state exports,
    /// waits only while a park is requested, which a module with no worker never waits for: host/state.mjs's park.)</summary>
    void CheckNoWaits()
    {
        if (Module.MemoryShared) return;
        foreach (var f in Module.Functions)
        {
            if (f.IsImport || f.Name == "il2native.safepoint") continue;
            foreach (var ins in f.Body?.Nodes() ?? [])
                if (ins.Op == Opc.Lo && ins.L is LOp.AtomicWait32 or LOp.AtomicWait64)
                    throw new InvalidOperationException($"memory.atomic.wait in {f.Name} of a module with unshared memory (IL2NATIVE_UNSHARED_MEMORY): it would trap");
        }
    }

    /// <summary>rt.retain and rt.release as compare-and-swap loops (RuntimeFns2.EmitThreadSupport): the count is
    /// exchanged for the new one, so a count that changes its meaning meanwhile (an object joining a group, Rt.ArenaJoin)
    /// is seen; the release that takes the last reference destroys the object, at once. Immortal (-1) and dead (0) stay.
    /// A group's member (below -1) counts in its word with no lock while it keeps outside references; its first and
    /// its last go under its group's lock (Rt.ArenaRetainSlow, ArenaReleaseSlow: 0 when it was no member by then).</summary>
    void AtomicCounts()
    {
        bool groups = Groups.Any && TryCoreMethod("Il2Native.Runtime", "Rt", "ArenaRetainSlow") != null;
        var retainSlow = groups ? ArenaRt("ArenaRetainSlow") : null;
        var releaseSlow = groups ? ArenaRt("ArenaReleaseSlow") : null;
        // (the part protocol's count words, -(outside + 2): a part is held by objects no other thread reaches, which is what
        // lets a pair or list be taken in a threaded build (Memory/Groups.cs PartsThreadLocal), so its first and last
        // outside references take no lock: PartRetainSlow and PartReleaseSlow, plainly)
        if (Parts)
        {
            retainSlow = PartSlow("rt.retain_slow_part", PartRetainSlowFn, retainSlow);
            releaseSlow = PartSlow("rt.release_slow_part", PartReleaseSlowFn, releaseSlow);
        }
        // (the shared counts keep their loop bodies: straight bodies without a loop measured no gain on the tree scene)
        EmitRetain(Rt.Retain, true, retainSlow); EmitRelease(Rt.Release, true, releaseSlow);
        // (the same for objects no other thread can reach, Memory/Threads.cs: the word read and written plainly; a group's
        // member's first and last outside references still under its group's lock, which other members' threads share)
        // (a body with no loop, as the unthreaded build's rt.retain and rt.release are, so that V8 inlines it into the caller;
        // what is not a plain count goes to the loops, as before)
        if (_retainAdd != null) EmitRetainAdd(_retainAdd);
        if (_releaseSub != null) EmitReleaseSub(_releaseSub);
        if (_retainPlain != null)
        {
            var slow = Module.AddFunction("rt.retain_plain_slow", new LowSig([VK.I32], [VK.I32]));
            EmitRetain(slow, false, retainSlow);
            EmitRetainPlain(_retainPlain, slow);
        }
        if (_releasePlain != null)
        {
            var slow = Module.AddFunction("rt.release_plain_slow", new LowSig([VK.I32], []));
            EmitRelease(slow, false, releaseSlow);
            EmitReleasePlain(_releasePlain, slow);
        }
    }

    /// <summary>A slow path of the threaded counts that tells a part from a group's member (Rt.PartUOff of its type): the
    /// part's own, else `other` (a group's, whose answer 0 means no member by then), else 1 (nothing more to do).</summary>
    LowFunction PartSlow(string name, LowFunction part, LowFunction? other)
    {
        var f = Module.AddFunction(name, new LowSig([VK.I32], [VK.I32]));
        var e = new LowBuilder(f);
        e.Get(0); e.Load(LOp.I32Load, 4); e.Call(PartUOffFn);
        e.If(VK.I32);
        e.Get(0); e.Call(part); e.I32(1);
        e.Else();
        if (other != null) { e.Get(0); e.Call(other); } else e.I32(1);
        e.End();
        return f;
    }

    /// <summary>The count word exchanged for value (on the stack after the word's address and the old value r): a
    /// compare-and-swap that branches to done when it took, or (plain) a store that always takes.</summary>
    static void Exchange(LowBuilder e, bool atomic, int r, Action value, Label done)
    {
        if (atomic) { e.Get(0); e.Get(r); value(); e.Load(LOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(LOp.I32Eq); e.BrIf(done); }
        else { e.Get(0); value(); e.Store(LOp.I32Store); e.Br(done); }
    }

    /// <summary>The part-or-member branch of the plain counts' slow case as a function of its own: the plain bodies stay as small as the
    /// unthreaded rt.retain and rt.release, which the engine puts into its callers (a program with a part pair somewhere paid the
    /// dispatch's code in every count: churn 0.131 against 0.118 ms with no parts).</summary>
    LowFunction PartDispatch(string name, LowFunction part, LowFunction slow, bool retain)
    {
        if (_partDispatch.TryGetValue(name, out var f)) return f;
        f = Module.AddFunction(name, new LowSig([VK.I32], []));
        var e = new LowBuilder(f);
        IfPart(e, 0, () => { e.Get(0); e.Call(part); }, () => { e.Get(0); e.Call(slow); if (retain) e.Drop(); });
        return _partDispatch[name] = f;
    }
    readonly Dictionary<string, LowFunction> _partDispatch = new();

    /// <summary>rt.retain_plain without a loop: a plain object's count plus one, a member's outside count one more, anything
    /// else (a member with no outside reference: the group's lock) by the loop's function.</summary>
    void EmitRetainPlain(LowFunction f, LowFunction slow)
    {
        f.ResetBody();
        var e = new LowBuilder(f);
        int r = e.AddLocal(VK.I32);
        WatchEvent(e, 1);
        CheckedCount(e, false);
        e.Get(0); e.If();
        e.Get(0); e.Load(LOp.I32Load); e.Tee(r); e.I32(0); e.Op(LOp.I32GtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Add); e.Store(LOp.I32Store);
        e.Else();
        e.Get(r); e.I32(-2); e.Op(LOp.I32LtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Store(LOp.I32Store);
        e.Else();
        e.Get(r); e.I32(-2); e.Op(LOp.I32Eq);
        e.If();
        if (Parts) { e.Get(0); e.Call(PartDispatch("rt.retain_dispatch", PartRetainSlowFn, slow, true)); }
        else { e.Get(0); e.Call(slow); e.Drop(); }
        e.End();
        e.End();
        e.End();
        e.End();
        e.Get(0);
    }

    /// <summary>rt.release_plain without a loop (see EmitRetainPlain).</summary>
    void EmitReleasePlain(LowFunction f, LowFunction slow)
    {
        f.ResetBody();
        var e = new LowBuilder(f);
        int r = e.AddLocal(VK.I32);
        WatchEvent(e, 2);
        CheckedCount(e, true);
        e.Get(0); e.If();
        e.Get(0); e.Load(LOp.I32Load); e.Tee(r); e.I32(0); e.Op(LOp.I32GtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Store(LOp.I32Store);
        e.Get(r); e.I32(1); e.Op(LOp.I32Eq);
        e.If(); e.Get(0); e.Call(Rt.Destroy); e.End();
        e.Else();
        e.Get(r); e.I32(-3); e.Op(LOp.I32LtS);
        e.If();
        e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Add); e.Store(LOp.I32Store);
        e.Else();
        e.Get(r); e.I32(-1); e.Op(LOp.I32LtS);
        e.If();
        if (Parts) { e.Get(0); e.Call(PartDispatch("rt.release_dispatch", PartReleaseSlowFn, slow, false)); }
        else { e.Get(0); e.Call(slow); }
        e.End();
        e.End();
        e.End();
        e.End();
    }

    void EmitRetain(LowFunction f, bool atomic, LowFunction? slow)
    {
        f.ResetBody();
        var e = new LowBuilder(f);
        int r = e.AddLocal(VK.I32);
        WatchEvent(e, 1);
        CheckedCount(e, false);
        e.Get(0); e.If();
        var done = e.Block(); var top = e.Loop();
        e.Get(0); e.Load(atomic ? LOp.I32AtomicLoad : LOp.I32Load); e.Tee(r); e.I32(0); e.Op(LOp.I32GtS);
        e.If();
        Exchange(e, atomic, r, () => { e.Get(r); e.I32(1); e.Op(LOp.I32Add); }, done);
        e.Br(top);
        e.End();
        if (slow != null)
        {
            e.Get(r); e.I32(-1); e.Op(LOp.I32GeS); e.BrIf(done);
            e.Get(r); e.I32(-2); e.Op(LOp.I32LtS);
            e.If();
            Exchange(e, atomic, r, () => { e.Get(r); e.I32(1); e.Op(LOp.I32Sub); }, done);
            e.Br(top);
            e.End();
            e.Get(0); e.Call(slow); e.BrIf(done);
            e.Br(top);
        }
        e.End(); e.End();
        e.End();
        e.Get(0);
    }

    void EmitRelease(LowFunction f, bool atomic, LowFunction? slow)
    {
        f.ResetBody();
        var e = new LowBuilder(f);
        int r = e.AddLocal(VK.I32);
        WatchEvent(e, 2);
        CheckedCount(e, true);
        e.Get(0); e.If();
        var done = e.Block(); var top = e.Loop();
        e.Get(0); e.Load(atomic ? LOp.I32AtomicLoad : LOp.I32Load); e.Tee(r); e.I32(0); e.Op(LOp.I32GtS);
        e.If();
        if (atomic) { e.Get(0); e.Get(r); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Load(LOp.I32AtomicRmwCmpxchg); e.Get(r); e.Op(LOp.I32Ne); e.BrIf(top); }
        else { e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Store(LOp.I32Store); }
        e.Get(r); e.I32(1); e.Op(LOp.I32Eq);
        e.If(); e.Get(0); e.Call(Rt.Destroy); e.End();
        e.Br(done);
        e.End();
        if (slow != null)
        {
            e.Get(r); e.I32(-1); e.Op(LOp.I32GeS); e.BrIf(done);
            e.Get(r); e.I32(-3); e.Op(LOp.I32LtS);
            e.If();
            Exchange(e, atomic, r, () => { e.Get(r); e.I32(1); e.Op(LOp.I32Add); }, done);
            e.Br(top);
            e.End();
            e.Get(0); e.Call(slow); e.BrIf(done);
            e.Br(top);
        }
        e.End(); e.End();
        e.End();
    }

    LowFunction? _retainAdd, _releaseSub;
    /// <summary>The loop-free atomic counts of objects that are never a group's member or a part
    /// (FunctionLowering.CountWithoutLoop): named as counts (Rc.IsRetain/IsRelease read "count Retain "/"count Release ") so
    /// the module's count passes treat them as rt.retain and rt.release.</summary>
    internal LowFunction RetainAdd => _retainAdd ?? StandFn("count Retain loop-free", "count Retain loop-free", new LowSig([VK.I32], [VK.I32]), () => _retainAdd ??= Module.AddFunction("count Retain loop-free", new LowSig([VK.I32], [VK.I32]))); // (in a job: at the join)
    internal LowFunction ReleaseSub => _releaseSub ?? StandFn("count Release loop-free", "count Release loop-free", new LowSig([VK.I32], []), () => _releaseSub ??= Module.AddFunction("count Release loop-free", new LowSig([VK.I32], []))); // (in a job: at the join)

    /// <summary>Piece counts' fact, which lowering asks this round's compiler for (FunctionLowering.CountWithoutLoop;
    /// no static holds it, so no compilation keeps another's compiler alive): the value's exact types when the type sets know
    /// them, else its static type's cone, hold no cycle-capable, part or part-list type.</summary>
    internal bool CountWithoutLoopAt(MethodDesc m, Il2Native.IL.Ir.FNode v)
    {
        // (an empty set is no evidence, t649's lesson: a shared canonical method's values have none; then the static type's cone)
        if (Solution?.ExactTypes(m, v) is { } exact && exact.Any())
        {
            foreach (var t in exact) if (!CountsWithoutLoop(t)) return false;
            return true;
        }
        return v.Type is { } st && ConeCountsWithoutLoop(st);
    }

    /// <summary>An object of this exact type is never a cycle group's member, a part or a part list: its count word is a
    /// positive count, 0 or -1 only.</summary>
    internal bool CountsWithoutLoop(TypeDesc t)
    {
        if (_loopFree.TryGetValue(t, out bool r)) return r;
        r = !SharedForm(t) && Groups.SccOf(t) == 0 && !Groups.CycleTypes.Contains(t) && !Groups.PartTypes.Any(p => p.Type == t) && !Groups.PartListTypes.Any(p => p.ListType == t);
        return _loopFree[t] = r;
    }
    // (concurrent: a pure function of the type, asked from any worker)
    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, bool> _loopFree = new();

    /// <summary>No cycle-capable or part type is a value of this static type (unknown exact types: the cone).</summary>
    internal bool ConeCountsWithoutLoop(TypeDesc st)
    {
        if (_coneLoopFree.TryGetValue(st, out bool r)) return r;
        r = !SharedForm(st) && !Groups.CycleTypes.Any(c => c.CanCastTo(st)) && !Groups.PartTypes.Any(p => p.Type.CanCastTo(st)) && !Groups.PartListTypes.Any(p => p.ListType.CanCastTo(st));
        return _coneLoopFree[st] = r;
    }
    readonly System.Collections.Concurrent.ConcurrentDictionary<TypeDesc, bool> _coneLoopFree = new();

    /// <summary>A type of shared generic code (a canonical form, __Canon or the universal canon in it): the objects a value of it
    /// holds at run time are of the instances made for it (by the program, reflection or MakeGenericType), whose counts the
    /// group sets name by their own types, not by the shared form; so it is never taken for one that counts without a loop.</summary>
    static bool SharedForm(TypeDesc t) => t.IsCanonicalSubtype(CanonicalFormKind.Any);

    /// <summary>rt.retain_add: a positive count plus one by one atomic add; null, 0 (dead) and -1 (immortal) left. A positive
    /// count cannot fall to 0 between the read and the add: the caller holds one of its references.</summary>
    void EmitRetainAdd(LowFunction f)
    {
        var e = new LowBuilder(f);
        int r = e.AddLocal(VK.I32);
        WatchEvent(e, 1);
        CheckedCount(e, false);
        e.Get(0); e.If();
        e.Get(0); e.Load(LOp.I32AtomicLoad); e.Tee(r); e.I32(0); e.Op(LOp.I32GtS);
        e.If(); e.Get(0); e.I32(1); e.Load(LOp.I32AtomicRmwAdd); e.Drop(); e.End();
        e.End();
        e.Get(0);
    }

    /// <summary>rt.release_sub: a positive count less one by one atomic sub, the object destroyed by the release that took
    /// it from 1; null, 0 and -1 left.</summary>
    void EmitReleaseSub(LowFunction f)
    {
        var e = new LowBuilder(f);
        WatchEvent(e, 2);
        CheckedCount(e, true);
        e.Get(0); e.If();
        e.Get(0); e.Load(LOp.I32AtomicLoad); e.I32(0); e.Op(LOp.I32GtS);
        e.If();
        e.Get(0); e.I32(1); e.Load(LOp.I32AtomicRmwSub); e.I32(1); e.Op(LOp.I32Eq);
        e.If(); e.Get(0); e.Call(Rt.Destroy); e.End();
        e.End();
        e.End();
    }

    LowFunction? _retainPlain, _releasePlain;
    /// <summary>rt.retain_plain and rt.release_plain: the counts of objects no other thread can reach (the threaded
    /// build; Memory/Threads.cs); bodies written with rt.retain's (AtomicCounts).</summary>
    internal LowFunction RetainPlain => _retainPlain ?? StandFn("rt.retain_plain", "rt.retain_plain", new LowSig([VK.I32], [VK.I32]), () => _retainPlain ??= Module.AddFunction("rt.retain_plain", new LowSig([VK.I32], [VK.I32]))); // (in a job: at the join)
    internal LowFunction ReleasePlain => _releasePlain ?? StandFn("rt.release_plain", "rt.release_plain", new LowSig([VK.I32], []), () => _releasePlain ??= Module.AddFunction("rt.release_plain", new LowSig([VK.I32], []))); // (in a job: at the join)

    /// <summary>The release of what a slot holds (its type set, or its declared type's cone): rt.release_plain where no
    /// object of those types can be reached by another thread, else rt.release (always rt.release without threads).</summary>
    internal LowFunction ReleaseOfHeldField(FieldDesc f) =>
        ThreadBuild && Solution is { } sol && !sol.ThreadEscape.MayShareField(f, f.FieldType, counts: true) ? ReleasePlain : Rt.Release;

    internal LowFunction ReleaseOfHeldElements(TypeDesc elementType) =>
        ThreadBuild && Solution is { } sol && !sol.ThreadEscape.MayShareElements(elementType, false, elementType, counts: true) ? ReleasePlain : Rt.Release;

    /// <summary>Objects of this declared type may be reached by another thread.</summary>
    internal bool SharesType(TypeDesc? t) => ThreadBuild && (Solution is not { } sol || sol.ThreadEscape.MayShare(null, t));

    /// <summary>What the slot a store at this site replaces may be reached by another thread (by the slot's type set).</summary>
    internal bool SharesSlot(Il2Native.IL.Ir.FNode site, TypeDesc t)
    {
        if (!ThreadBuild) return false;
        if (Solution is not { } sol) return true;
        return site.Op switch
        {
            Il2Native.IL.Ir.Opc.StFld or Il2Native.IL.Ir.Opc.StSFld when site.X is FieldDesc f => sol.ThreadEscape.MayShareField(f, t, counts: true),
            Il2Native.IL.Ir.Opc.StElem when site.A[0].Type is ArrayType at => sol.ThreadEscape.MayShareElements(at.ElementType, true, t, counts: true),
            _ => sol.ThreadEscape.MayShare(null, t),
        };
    }
}
