#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Il2Native.IL.Reach;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// The methods of stack frames (StackFrame.GetMethod, Exception.TargetSite and Source, MethodBase.GetCurrentMethod: Boundary/Meta.cs
// FrameMethod and ThrowSiteMethod). A frame is known by its name as a trace writes it (DebugInfo.FrameName), so the table maps each
// name of the program's frames to the reflection record entry of its method: the method's definition, as CoreCLR's StackFrame.GetMethod
// gives it (a method of Holder<int> is Holder`1[T]'s), and for a frame named by an async method's state machine (its MoveNext writes
// the async method's name) the state machine's method. A throw in a method traces hide ([StackTraceHidden]: ThrowHelper's) notes that
// method in __throw_site, which Rt.OnThrow takes (Rt.TakeThrowSite) for Exception.TargetSite, as .NET's names the hidden thrower.
// Built only when the program can ask (Ir.Constants.Frames: Lower/Threads.cs), so other programs pay nothing.
public sealed partial class IlCompiler
{
    Blob? _frameMethodsTable, _throwSitesTable;
    LowGlobal? _throwSiteGlobal;
    readonly List<MethodDesc> _throwSites = [];
    readonly Dictionary<MethodDesc, int> _throwSiteNotes = new();
    /// <summary>The generic type definitions whose methods are frames' methods: their records are made on the definition itself.</summary>
    readonly HashSet<TypeDesc> _frameOwners = [];

    /// <summary>Rt.FrameMethods: [groups, names, (prefix, first, count) per group, (rest, entry) per name], made when it is lowered.</summary>
    internal Blob FrameMethodsTable => _frameMethodsTable ?? Stand("frame methods", () => new Blob { Bytes = new byte[8], Align = 4 }, () => _frameMethodsTable ??= WithRecords(DataBlob(new byte[8], 4))); // (in a job: at the join)
    /// <summary>Rt.ThrowSites: [count, the entry of each note's method].</summary>
    internal Blob ThrowSitesTable => _throwSitesTable ?? Stand("throw sites", () => new Blob { Bytes = new byte[4], Align = 4 }, () => _throwSitesTable ??= WithRecords(DataBlob(new byte[4], 4))); // (in a job: at the join)
    /// <summary>(the entries are of the member records, which are made once the types' records are: TypeInfo.Meta's table, MemberRecords.cs)</summary>
    Blob WithRecords(Blob table) { _ = TypeTable("meta"); return table; }
    /// <summary>The note of the last throw in a hidden method (1-based, 0 none); a thread's own (a global is the instance's).</summary>
    internal LowGlobal ThrowSiteGlobal
    {
        get
        {
            if (_throwSiteGlobal == null && InJob) return Stand("__throw_site", () => new LowGlobal("__throw_site", VK.I32, true, 0), () => ThrowSiteGlobal); // (at the join)
            if (_throwSiteGlobal == null) { _throwSiteGlobal = new LowGlobal("__throw_site", VK.I32, true, 0); Module.Globals.Add(_throwSiteGlobal); }
            return _throwSiteGlobal;
        }
    }

    /// <summary>The note a throw in this method leaves (0: none, the method is not hidden from traces or is the runtime's own).</summary>
    internal int ThrowSiteNote(MethodDesc m)
    {
        if (!Ir.Constants.Frames || m.GetTypicalMethodDefinition() is not EcmaMethod em) return 0;
        var def = (MethodDesc)em;
        if (_throwSiteNotes.TryGetValue(def, out int note)) return note;
        bool hidden = HiddenThrower(em);
        note = 0;
        // (in a job: a stand-in number, given at the join in the job's order (the caller marks its constant, I32Stand))
        if (hidden && InJob) return StandInt(("throw site", def), () => ThrowSiteNote(m));
        // (in a job the table is only read: a method not hidden notes 0, a function of the method, not kept, since the jobs run at once
        // and the table is no concurrent one)
        if (InJob) return 0;
        if (hidden) { _throwSites.Add(def); note = _throwSites.Count; }
        return _throwSiteNotes[def] = note;
    }

    /// <summary>Whether a throw in the method leaves a note (ThrowSiteNote): the method or a type around it is hidden from traces, and it is
    /// not the runtime's own. One rule, two users: lowering's notes and the scan's declaration of the note's record (Dependencies.cs ShapeNeedsByNode).</summary>
    static bool HiddenThrower(EcmaMethod em)
    {
        bool hidden = HasHidden(em);
        for (var t = (MetadataType?)em.OwningType; t != null; t = t.ContainingType)
        {
            if (t is EcmaType et && et.HasCustomAttribute("System.Diagnostics", "StackTraceHiddenAttribute")) hidden = true;
            if (t.ContainingType == null && t.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)) return false;
        }
        return hidden;
    }

    /// <summary>The definition a throw node notes (ThrowSiteNote of the node's method: an inlined callee's or the body's), or null: none.</summary>
    internal static MethodDesc? ThrowSiteMethod<T>(T n, MethodDesc bodyMethod) where T : IIrNode<T>
        => Ir.Constants.Frames && n.Op == Opc.Throw && (n.Inl?.Method ?? bodyMethod).GetTypicalMethodDefinition() is EcmaMethod em && HiddenThrower(em) ? em : null;

    /// <summary>Whether a method's frames name it (a function's or an inlined call's): the program's (it has a PDB), not hidden. One rule, two
    /// users: the frames lowering lists (FrameDefs) and the scan's declaration of their records (GeneratorNeeds.cs MethodGeneratorNeeds).</summary>
    internal bool IsFrameMethod(MethodDesc m) => !IsHiddenFrame(m) && IsProgramMethod(m);

    /// <summary>The definitions of the methods that are frames of a trace (a function's or an inlined call's), each once.</summary>
    List<MethodDesc> FrameDefs()
    {
        var r = new List<MethodDesc>();
        var seen = new HashSet<MethodDesc>();
        void Add(MethodDesc m) { if (IsFrameMethod(m) && seen.Add(m.GetTypicalMethodDefinition())) r.Add(m.GetTypicalMethodDefinition()); }
        foreach (var m in _functions.Keys.ToList()) Add(m);
        foreach (var (m, _) in _variantFns.Keys.ToList()) Add(m);
        foreach (var (m, holder) in _frameHolders) if (holder != null) Add(m);
        return r;
    }

    /// <summary>The frames' definitions by frame name; on a clash, the state machine's method (its MoveNext writes the async method's name).</summary>
    SortedDictionary<string, MethodDesc> FrameMethodDefs()
    {
        var r = new SortedDictionary<string, MethodDesc>(StringComparer.Ordinal);
        foreach (var def in FrameDefs())
        {
            var name = FrameName(def);
            if (r.TryGetValue(name, out var had) && (StateMachineOrigin(had) != null || StateMachineOrigin(def) == null)) continue;
            r[name] = def;
        }
        return r;
    }

    /// <summary>The query of a frame's method (or a hidden thrower's): the method itself, exactly (MemberQuery.Exact; not its overloads, which
    /// a query by name would reflect, each invocable and each more frames), in its definition's type; null for a type initializer or an owner
    /// that is no metadata type. One rule, two users: lowering's records (FrameMethodQueries) and the scan's (GeneratorNeeds.cs FrameRecordNeeds).</summary>
    internal static MemberQuery? FrameQuery(MethodDesc def)
    {
        if (def.OwningType is not MetadataType owner || def.IsStaticConstructor) return null;
        int access = IsPublic(def) ? QPublic : QNonPublic;
        return def.IsConstructor ? new MemberQuery(owner, QKind.Ctor, ".ctor", QInstance | access, def.Signature.Length, def)
            : new MemberQuery(owner, QKind.Method, def.GetName(), (def.Signature.IsStatic ? QStatic : QInstance) | access, -1, def);
    }

    /// <summary>The queries the frames' methods and the hidden throwers make: each method exactly (FrameQuery).</summary>
    void FrameMethodQueries(List<MemberQuery> queries)
    {
        var defs = new List<MethodDesc>();
        if (_frameMethodsTable != null) defs.AddRange(FrameDefs());
        if (_throwSitesTable != null) defs.AddRange(_throwSites);
        foreach (var def in defs)
        {
            if (FrameQuery(def) is not { Target: { } owner } q) continue;
            if (owner.IsGenericDefinition) _frameOwners.Add(owner);
            Reflectable(owner); NoteTypeOf(owner);
            queries.Add(q);
        }
    }

    /// <summary>The entry of a method's record (a constructor's + 1, as Meta.MethodOfEntry reads it); null when it has none.</summary>
    IAddress? EntryAddress(MethodDesc def)
    {
        if (def.IsConstructor) return _ctorEntryOf.TryGetValue(def, out var c) ? new LateAddr(() => c() + 1) : null;
        return _entryOf.TryGetValue(def, out var a) ? new LateAddr(a) : null;
    }

    /// <summary>The two tables, once the records are made.</summary>
    void EmitFrameTables()
    {
        if (_frameMethodsTable != null)
        {
            var entries = new List<(string Prefix, string Tail, IAddress Entry)>();
            foreach (var (name, def) in FrameMethodDefs())
            {
                if (EntryAddress(def) is not { } at) continue;
                int paren = name.IndexOf('('), dot = paren > 0 ? name.LastIndexOf('.', paren - 1) : -1;
                entries.Add((name[..(dot + 1)], name[(dot + 1)..], at));
            }
            var names = new List<byte>();
            var nameAt = new Dictionary<string, int>(StringComparer.Ordinal);
            int Name(string s)
            {
                if (nameAt.TryGetValue(s, out int at)) return at;
                at = names.Count;
                var utf8 = Encoding.UTF8.GetBytes(s);
                names.AddRange(BitConverter.GetBytes(s.Length)); names.AddRange(BitConverter.GetBytes(utf8.Length)); names.AddRange(utf8);
                while (names.Count % 4 != 0) names.Add(0);
                return nameAt[s] = at;
            }
            var groups = entries.GroupBy(e => e.Prefix, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.OrderBy(e => e.Tail, StringComparer.Ordinal).ToList()).ToList();
            var w = new List<int> { groups.Count, 0 };
            int first = 0;
            foreach (var g in groups) { w.Add(Name(g[0].Prefix)); w.Add(first); w.Add(g.Count); first += g.Count; }
            var relocs = new List<(int, IAddress)>();
            foreach (var g in groups)
                foreach (var (_, rest, at) in g) { w.Add(Name(rest)); relocs.Add((w.Count * 4, at)); w.Add(0); }
            relocs.Add((4, DataBlob([.. names], 4)));
            _frameMethodsTable.Bytes = [.. w.SelectMany(BitConverter.GetBytes)];
            _frameMethodsTable.Relocs = relocs;
        }
        if (_throwSitesTable != null)
        {
            var w = new List<int> { _throwSites.Count };
            var relocs = new List<(int, IAddress)>();
            foreach (var def in _throwSites) { if (EntryAddress(def) is { } at) relocs.Add((w.Count * 4, at)); w.Add(0); }
            _throwSitesTable.Bytes = [.. w.SelectMany(BitConverter.GetBytes)];
            _throwSitesTable.Relocs = relocs;
        }
    }
}
