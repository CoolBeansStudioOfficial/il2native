#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// Stack traces (SPEC 4.2) as the operation-tree front end made them (Compiler/Frames.cs, RuntimeGen.Emit), from IL
// metadata and the portable PDB:
//   - each compiled method is a frame named in .NET's StackTrace format ("NS.Type`1.Method[T](Int32 x, String& s)"),
//     except those .NET leaves out ([StackTraceHidden] on it or a type around it, a delegate's Invoke) and the
//     runtime's own (Il2Native.Runtime);
//   - every instruction has the file and line of the sequence point at or before its IL offset (hidden ones: none),
//     for the program's own assemblies (those with a PDB, not the core library: .NET shows no line for its library);
//   - after encoding, the il2native.frames section (which functions are frames, the library's frame names) and the
//     il2native.lines section (code offset to file and line) the host reads when a trace is taken (host/engine.mjs);
//   - a throw records the trace (Rt.OnThrow, through rt.throw_hook) and a catch that takes the exception cuts it at
//     its own frame (Rt.OnCatch).
public sealed partial class IlCompiler
{
    List<string> _files => Module.Files;
    readonly Dictionary<string, int> _fileIndex = new();
    List<SourcePos> _positions => Module.Positions;
    readonly Dictionary<(int, int), int> _posIndex = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<EcmaModule, MetadataReader?> _pdbs = new();
    readonly object _pdbLock = new();
    readonly List<MetadataReaderProvider> _pdbProviders = [];
    readonly Dictionary<MethodDesc, (int[] offsets, int[] pos)?> _seqPoints = new();
    LowFunction? _onCatch;

    MetadataReader? PdbOf(EcmaModule m)
    {
        if (_pdbs.TryGetValue(m, out var r)) return r;
        // (every module loaded is read before the jobs, ReadPdbs: a job only looks its module up)
        if (InJob) throw new InvalidOperationException("the PDB of " + m + ", a module loaded after the lowering jobs began, asked in a job");
        // (the engine's threads ask too (the frames' rule, GeneratorNeeds.cs): one reads a module's PDB)
        lock (_pdbLock) return _pdbs.TryGetValue(m, out r) ? r : ReadPdb(m);
    }

    MetadataReader? ReadPdb(EcmaModule m)
    {
        MetadataReader? r = null;
        // (the core library's lines are not shown, as .NET shows none for its own)
        if (m != _ctx.SystemModule)
        {
            var name = m.MetadataReader.GetString(m.MetadataReader.GetAssemblyDefinition().Name);
            if (_ctx is Types.IlContext ic && ic.PathOf(name) is { } path && File.Exists(Path.ChangeExtension(path, ".pdb")))
            {
                try
                {
                    var p = MetadataReaderProvider.FromPortablePdbStream(File.OpenRead(Path.ChangeExtension(path, ".pdb")));
                    _pdbProviders.Add(p);
                    r = p.GetMetadataReader();
                    // (a PDB of another build of the assembly beside it, as a directory of many tests can hold: its rows are
                    // not this assembly's methods, and reading them can fault; only the PDB the assembly names is read)
                    if (!PdbMatches(m, r)) r = null;
                }
                catch (BadImageFormatException) { r = null; }
            }
        }
        _pdbs[m] = r;
        return r;
    }

    /// <summary>The portable PDB is the one the assembly's CodeView debug entry names (its id: the GUID and the stamp), or
    /// the assembly names none. IL2NATIVE_NO_PDB_MATCH=1: any PDB beside the assembly is read, as before.</summary>
    static readonly bool s_noPdbMatch = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PDB_MATCH") == "1";
    static bool PdbMatches(EcmaModule m, MetadataReader pdb)
    {
        if (s_noPdbMatch) return true;
        try
        {
            if (!pdb.IsAssembly && pdb.DebugMetadataHeader is { } h)
            {
                var id = h.Id;
                foreach (var e in m.PEReader.ReadDebugDirectory())
                {
                    if (e.Type != System.Reflection.PortableExecutable.DebugDirectoryEntryType.CodeView) continue;
                    var cv = m.PEReader.ReadCodeViewDebugDirectoryData(e);
                    if (id.Length < 20) return false;
                    var guid = new Guid(id.AsSpan(0, 16));
                    uint stamp = BitConverter.ToUInt32(id.AsSpan(16, 4));
                    return cv.Guid == guid && e.Stamp == stamp;
                }
                return true;
            }
            return false;
        }
        catch (BadImageFormatException) { return false; }
    }

    /// <summary>The PDB of every module loaded, read before the jobs (PreCreate): a job asks PdbOf of its methods' modules (IsProgramMethod,
    /// PositionOf), all of them loaded by the scan.</summary>
    void ReadPdbs()
    {
        if (_ctx is Types.IlContext ic) foreach (var mod in ic.Modules.ToList()) PdbOf(mod);
    }

    /// <summary>Whether a method's module is the program's own (it has a PDB): its frames are named in the name section
    /// and its lines shown.</summary>
    bool IsProgramMethod(MethodDesc m) => m.GetTypicalMethodDefinition() is EcmaMethod em && PdbOf(em.Module) != null;

    // (the stand-ins' closures in methods of their own: a closure over a method's parameters is made at its entry, on every call)
    int PositionStandIn(MethodDesc m, int ilOffset) => StandInt(("position", m, ilOffset), () => PositionOf(m, ilOffset));
    int ScopeStandIn(Il2Native.IL.Ir.InlineFrame f, MethodDesc bodyMethod) => StandInt(("scope", f, bodyMethod), () => InlineScopeOf(f, bodyMethod));

    /// <summary>The position (an index into the line table) of an IL offset of a method, or -1.</summary>
    internal int PositionOf(MethodDesc m, int ilOffset)
    {
        // (in a job: a method whose lines PreCreate did not read (an inlined callee that is no job's) gets a stand-in position, the line
        // read and numbered at the join)
        if (InJob && !_seqPoints.ContainsKey(m)) return PositionStandIn(m, ilOffset);
        if (!_seqPoints.TryGetValue(m, out var sp))
        {
            AssertNotInJob("positions");
            sp = null;
            if (m.GetTypicalMethodDefinition() is EcmaMethod em && PdbOf(em.Module) is { } pdb)
            {
                var offs = new List<int>(); var pos = new List<int>();
                try
                {
                    var info = pdb.GetMethodDebugInformation(em.Handle.ToDebugInformationHandle());
                    foreach (var s in info.GetSequencePoints())
                    {
                        offs.Add(s.Offset);
                        if (s.IsHidden) { pos.Add(-1); continue; }
                        var file = pdb.GetString(pdb.GetDocument(s.Document).Name);
                        if (!_fileIndex.TryGetValue(file, out int fi)) { fi = _files.Count; _files.Add(file); _fileIndex[file] = fi; }
                        if (!_posIndex.TryGetValue((fi, s.StartLine), out int pi)) { pi = _positions.Count; _positions.Add(new SourcePos(fi, s.StartLine)); _posIndex[(fi, s.StartLine)] = pi; }
                        pos.Add(pi);
                    }
                }
                catch (BadImageFormatException) { }
                if (offs.Count > 0) sp = (offs.ToArray(), pos.ToArray());
            }
            _seqPoints[m] = sp;
        }
        if (sp is not { } t) return -1;
        int i = Array.BinarySearch(t.offsets, ilOffset);
        if (i < 0) i = ~i - 1;
        return i < 0 ? -1 : t.pos[i];
    }

    /// <summary>The position of an operation at an IL offset of an inline frame's method (Node.Inl), or of the body's: a
    /// hidden frame's code is its caller's (InlineScopeOf), so its operations take the position of the call that was
    /// inlined, in the method around it, as .NET's trace shows the caller's line there (InlineScopeOf has filled
    /// _frameHolders for the frame and its parents).</summary>
    internal int NodePosition(Il2Native.IL.Ir.InlineFrame? f, MethodDesc bodyMethod, int ilOffset)
    {
        // (a hidden frame: InlineScopeOf gave it no holder; asked of the method itself, which a job reads without the holders' table)
        while (f != null && IsHiddenFrame(f.Method))
        {
            ilOffset = f.CallILOffset;
            f = f.Parent;
            if (ilOffset < 0) return -1;
        }
        return PositionOf(f?.Method ?? bodyMethod, ilOffset);
    }

    readonly Dictionary<(Il2Native.IL.Ir.InlineFrame, MethodDesc), int> _inlineScopes = new();
    readonly Dictionary<MethodDesc, LowFunction?> _frameHolders = new();

    /// <summary>The back end's scope (LowModule.InlineScopes) of an IR inline frame (Node.Inl): the callee's frame name
    /// on a stand-in function (it is no function of the module), the call's position in the method around it. A
    /// hidden frame (DebugInfo.IsHiddenFrame) has no scope of its own: its code is its caller's, as a trace shows it.</summary>
    internal int InlineScopeOf(Il2Native.IL.Ir.InlineFrame? f, MethodDesc bodyMethod)
    {
        if (f == null) return 0;
        if (_inlineScopes.TryGetValue((f, bodyMethod), out int s)) return s;
        // (in a job: a stand-in scope, the scope (its parents', its holder, its call's position) made at the join in the job's order)
        if (InJob) return ScopeStandIn(f, bodyMethod);
        int parent = InlineScopeOf(f.Parent, bodyMethod);
        if (!_frameHolders.TryGetValue(f.Method, out var holder))
        {
            holder = null;
            if (!IsHiddenFrame(f.Method)) { holder = new LowFunction("inline frame " + f.Method, new LowSig([], [])); SetFrame(holder, f.Method); }
            _frameHolders[f.Method] = holder;
        }
        s = holder == null ? parent : Module.InlineScope(parent, holder, f.CallILOffset >= 0 ? PositionOf(f.Parent?.Method ?? bodyMethod, f.CallILOffset) : -1);
        return _inlineScopes[(f, bodyMethod)] = s;
    }

    /// <summary>A method's function: its frame name (null: no frame of a trace) and whether it is the program's.</summary>
    internal void SetFrame(LowFunction f, MethodDesc m)
    {
        if (IsHiddenFrame(m)) return;
        f.FrameName = FrameName(m);
        f.ProgramCode = IsProgramMethod(m);
    }

    static bool HasHidden(EcmaMethod m) => m.HasCustomAttribute("System.Diagnostics", "StackTraceHiddenAttribute");

    static bool IsHiddenFrame(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return true;
        if (m.OwningType.IsDelegate && m.GetName() == "Invoke") return true;
        if (HasHidden(em)) return true;
        for (var t = (MetadataType?)em.OwningType; t != null; t = t.ContainingType)
        {
            if (t is EcmaType et && et.HasCustomAttribute("System.Diagnostics", "StackTraceHiddenAttribute")) return true;
            if (t.ContainingType == null && t.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>"Namespace.Type`1.Method[T](Int32 x, String&amp; s)" from the method's definition. A method of an async method's or an
    /// iterator's state machine is named by the method the C# compiler made it from, as .NET's trace names it (StackTrace.ToString,
    /// TryResolveStateMachineMethod): "Program.Later(Int32 x)" for an async method's MoveNext, "Program.Numbers(Int32 n)+MoveNext()"
    /// for an iterator's.</summary>
    static string FrameName(MethodDesc m)
    {
        var def = (EcmaMethod)m.GetTypicalMethodDefinition();
        if (StateMachineOrigin(def) is { } sm) return MethodFrameName(sm.Origin) + (sm.Iterator ? "+" + def.GetName() + "()" : "");
        return MethodFrameName(def);
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EcmaType, Tuple<EcmaMethod?, bool, bool>> s_stateMachines = new();

    /// <summary>For a method of a compiler-generated state machine (a type that implements IAsyncStateMachine or IEnumerator,
    /// nested in the type of the method it was made from): that method (the one whose AsyncStateMachine, IteratorStateMachine or
    /// AsyncIteratorStateMachine attribute names the type) and whether it is an iterator; null for any other method.</summary>
    internal static (EcmaMethod Origin, bool Iterator, bool Async)? StateMachineOrigin(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod def || def.OwningType is not EcmaType owner) return null;
        var r = s_stateMachines.GetValue(owner, static owner =>
        {
            if (owner.ContainingType is not EcmaType parent || !owner.HasCustomAttribute("System.Runtime.CompilerServices", "CompilerGeneratedAttribute")) return new(null, false, false);
            bool isAsync = false, isEnumerator = false;
            foreach (var i in owner.ExplicitlyImplementedInterfaces)
                if (i is MetadataType mi)
                {
                    if (mi.GetName() == "IAsyncStateMachine" && mi.GetNamespace() == "System.Runtime.CompilerServices") isAsync = true;
                    else if (mi.GetName() == "IEnumerator" && mi.GetNamespace() == "System.Collections") isEnumerator = true;
                }
            if (!isAsync && !isEnumerator) return new(null, false, false);
            foreach (var cm in parent.GetMethods())
            {
                if (cm is not EcmaMethod cem) continue;
                bool found = false, iterator = false;
                foreach (var (name, it) in StateMachineAttributes)
                    if (cem.GetDecodedCustomAttribute("System.Runtime.CompilerServices", name) is { } a && a.FixedArguments.Length == 1
                        && a.FixedArguments[0].Value is TypeDesc smt && smt.GetTypeDefinition() == owner)
                    { found = true; iterator |= it; }
                if (found) return new(cem, iterator, isAsync);
            }
            return new(null, false, false);
        });
        return r.Item1 is { } origin ? (origin, r.Item2, r.Item3) : null;
    }

    static readonly (string Name, bool Iterator)[] StateMachineAttributes =
        [("AsyncStateMachineAttribute", false), ("IteratorStateMachineAttribute", true), ("AsyncIteratorStateMachineAttribute", true)];

    /// <summary>Whether the method is one of an async method's state machine (.NET's trace writes no "End of stack trace" line after its frame).</summary>
    internal static bool IsAsyncStateMachineMethod(MethodDesc m) => StateMachineOrigin(m) is { Async: true };

    static string MethodFrameName(EcmaMethod def)
    {
        var sb = new StringBuilder();
        AppendTypeFull(sb, (MetadataType)def.OwningType);
        sb.Append('.').Append(def.GetName());
        if (def.Instantiation.Length > 0) sb.Append('[').Append(string.Join(",", Enumerable.Range(0, def.Instantiation.Length).Select(i => ((GenericParameterDesc)def.Instantiation[i]).Name))).Append(']');
        sb.Append('(');
        var sig = def.Signature;
        var names = new string?[sig.Length];
        var md = def.MetadataReader;
        foreach (var ph in md.GetMethodDefinition(def.Handle).GetParameters())
        {
            var p = md.GetParameter(ph);
            if (p.SequenceNumber >= 1 && p.SequenceNumber <= sig.Length) names[p.SequenceNumber - 1] = md.GetString(p.Name);
        }
        for (int i = 0; i < sig.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(ShortTypeName(sig[i], def));
            // (a parameter with no Param row has no name, and .NET writes no space for it: StackTrace.ToString, ParameterInfo.Name null)
            if (names[i] != null) sb.Append(" ").Append(names[i]);
        }
        sb.Append(')');
        return sb.ToString();
    }

    static void AppendTypeFull(StringBuilder sb, MetadataType t)
    {
        if (t.ContainingType != null) { AppendTypeFull(sb, t.ContainingType); sb.Append('.'); }
        else if (t.GetNamespace().Length > 0) sb.Append(t.GetNamespace()).Append('.');
        sb.Append(t.GetName());
    }

    static string ShortTypeName(TypeDesc t, MethodDesc def) => t switch
    {
        ArrayType a => ShortTypeName(a.ElementType, def) + "[" + new string(',', a.Rank - 1) + "]",
        PointerType p => ShortTypeName(p.ParameterType, def) + "*",
        ByRefType r => ShortTypeName(r.ParameterType, def) + "&",
        SignatureMethodVariable v when v.Index < def.Instantiation.Length => ((GenericParameterDesc)def.Instantiation[v.Index]).Name,
        SignatureTypeVariable v when v.Index < def.OwningType.Instantiation.Length => ((GenericParameterDesc)def.OwningType.Instantiation[v.Index]).Name,
        GenericParameterDesc g => g.Name,
        MetadataType n => ((MetadataType)n.GetTypeDefinition()).GetName(),
        _ => t.ToString()!,
    };

    /// <summary>(ex): a catch took the exception: its trace ends at this frame.</summary>
    /// <summary>(ex): a catch in an async method's MoveNext took the exception (Rt.OnAsyncCatch: its trace ends at an async frame).</summary>
    internal LowFunction OnAsyncCatchFn => _onAsyncCatch ?? StandFn("on async catch", "rt.on_async_catch", new LowSig([VK.I32], []),
        () => _onAsyncCatch ??= TryCoreMethod("Il2Native.Runtime", "Rt", "OnAsyncCatch") is { } oc ? FunctionFor(oc) : OnCatchFn);
    LowFunction? _onAsyncCatch;
    internal LowFunction OnCatchFn => _onCatch ?? StandFn("on catch", "rt.on_catch", new LowSig([VK.I32], []),
        () => _onCatch ??= TryCoreMethod("Il2Native.Runtime", "Rt", "OnCatch") is { } oc ? FunctionFor(oc) : Module.AddFunction("rt.on_catch", new LowSig([VK.I32], [])));

    /// <summary>The PDB readers let go after their last reader: the compile's reports (FlowEmit: the warnings' positions, Diagnostics.Locate,
    /// read the PDBs after the module is emitted). The readers go with their providers: a reader of a disposed provider reads freed memory.</summary>
    internal void DisposePdbs() { foreach (var p in _pdbProviders) p.Dispose(); _pdbProviders.Clear(); _pdbs.Clear(); }
}
