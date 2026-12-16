#nullable enable
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.Wasm;

/// <summary>What the WASM back end is asked for besides the module.</summary>
public sealed class WasmOptions
{
    /// <summary>Run the encoder's optimizing passes.</summary>
    public bool Optimize = true;
    /// <summary>Check every body: the low module against the low stage's rules before it is translated, and the WASM
    /// functions as an engine would before and after the passes (a checked build, IL2NATIVE_VALIDATE=1).</summary>
    public bool ValidateAlways;
}

/// <summary>The WASM back end's output: the module's bytes (with its debug sections), its source map and the problems
/// the checks found (the build's errors).</summary>
public sealed class WasmOutput
{
    public byte[] Bytes = [];
    /// <summary>Source Map v3 of the module (columns are byte offsets in it).</summary>
    public string SourceMap = "";
    public List<string> ValidationProblems = [];
}

/// <summary>The WASM back end (SPEC 2): it reads only the IR's low stage and makes a module of it. What it does is
/// WASM's own: the functions' structured control flow (LowStructure.cs), the exception mechanism (try_table), the
/// values' locals and operand stack, instruction selection, the binary format with its debug sections and source map
/// (WasmDebugSections.cs). The encoder's passes run on the translated module as they did on the module lowering made.</summary>
public static class WasmBackEnd
{
    public static WasmOutput Compile(LowModule m, WasmOptions o)
    {
        var output = new WasmOutput();
        // (IL2NATIVE_TIMES=1: the back end's own steps, milliseconds since the last)
        var clock = System.Diagnostics.Stopwatch.StartNew();
        bool times = Environment.GetEnvironmentVariable("IL2NATIVE_TIMES") == "1";
        var cpu = times ? Environment.CpuUsage.TotalTime : default;
        void Step(string what) { if (times) { var now = Environment.CpuUsage.TotalTime; Console.Error.WriteLine($"      {clock.ElapsedMilliseconds,6} ms  back end: {what}  (cpu {(now - cpu).TotalMilliseconds:F0} ms)"); cpu = now; clock.Restart(); } }
        bool validate = o.ValidateAlways || m.ValidateAlways || Environment.GetEnvironmentVariable("IL2NATIVE_VALIDATE") == "1";
        // (the functions the low passes left unoptimised as dead (LowModule.MarkDead), marked again on the final bodies: one a
        // pass called since is live and translated; the others are not translated, and the encoder drops them as before)
        bool anyDead = false;
        foreach (var f in m.Functions) if (f.Dead) { anyDead = true; break; }
        // (ME-S1: the bodies whose kept scan is still theirs are not walked again: LowModule.MarkDeadAgain)
        if (anyDead) m.MarkDeadAgain();
        if (times)
        {
            int live = 0, dead = 0, forwarded = 0;
            foreach (var f in m.Functions)
                if (f.IsImport || f.Body == null) continue;
                else if (f.ForwardTo != null) forwarded++;
                else if (f.Dead) dead++;
                else live++;
            Console.Error.WriteLine($"      back end: functions with a body: {live} live, {dead} dead, {forwarded} forwarded");
        }
        if (validate)
        {
            var found = new string?[m.Functions.Count];
            var heavy = HeavyBodiesFirst(m);
            Work.Each(found.Length, k => { int i = heavy?[k] ?? k; var f = m.Functions[i]; if (!f.IsImport && !f.Dead && f.Body != null) found[i] = LowVerifier.Check(f, m); });
            int n = 0;
            foreach (var problem in found) if (problem != null && n++ < 60) output.ValidationProblems.Add("invalid low code (back end): " + problem);
            if (output.ValidationProblems.Count > 0) return output;
        }
        Step("verify");
        var t = LowTranslation.Run(m, o.Optimize);
        var w = t.Wasm;
        Step("translate");
        w.ValidateAlways = validate;
        var enc = w.Encode(o.Optimize);
        Step("encode");
        foreach (var (lf, wf) in t.Functions) lf.Index = wf.Index;
        output.Bytes = WasmDebugSections.With(enc, m, w, out output.SourceMap);
        Step("debug sections");
        output.ValidationProblems.AddRange(w.ValidationProblems);
        return output;
    }

    /// <summary>The low functions' order for a pooled step: the large bodies first (Work.HeavyFirst; a body's value count, of the live
    /// ones), null when none is large.</summary>
    internal static int[]? HeavyBodiesFirst(LowModule m) =>
        Work.HeavyFirst(m.Functions.Count, i => m.Functions[i] is { IsImport: false, Dead: false, Body: { } b } ? b.ValueCount : 0, HeavyBody);

    /// <summary>A body this large (values, or instructions) starts first in a pooled step: f449 has a handful.</summary>
    internal const int HeavyBody = 4096;
}

/// <summary>The low module as a WASM module: each function, global, exception kind, data segment and section one to
/// one, the module's facts and hooks through the maps, and each body translated (LowStructure.cs).</summary>
internal sealed class LowTranslation
{
    public readonly LowModule Low;
    public readonly WasmModule Wasm = new();
    public readonly Dictionary<LowFunction, WasmFunction> Functions = [];
    readonly Dictionary<LowFunction, WasmFunction> _holders = [];
    readonly Dictionary<WasmFunction, LowFunction> _back = [];
    public readonly Dictionary<LowGlobal, WasmGlobal> Globals = [];
    public readonly Dictionary<LowTag, WasmTag> Tags = [];
    public readonly Dictionary<LowData, DataSegment> Data = [];
    readonly Dictionary<LowSig, FuncType> _types = [];

    LowTranslation(LowModule low) { Low = low; }

    public static ValType Val(VK k) => k switch
    {
        VK.I32 => ValType.I32,
        VK.I64 => ValType.I64,
        VK.F32 => ValType.F32,
        VK.F64 => ValType.F64,
        VK.V128 => ValType.V128,
        VK.Exn => ValType.ExnRef,
        _ => throw new InvalidOperationException("a value of kind " + k + " in the low stage"),
    };

    public FuncType Type(LowSig s)
    {
        // (asked from every worker that translates a body: an indirect call's type)
        lock (_types)
        {
            if (!_types.TryGetValue(s, out var t)) _types[s] = t = new FuncType(s.Params.Select(Val).ToArray(), s.Results.Select(Val).ToArray());
            return t;
        }
    }

    public WasmFunction Fn(LowFunction f) =>
        Functions.TryGetValue(f, out var w) ? w : throw new InvalidOperationException($"function {f.Name} is not the module's");

    public WasmGlobal Global(LowGlobal g) =>
        Globals.TryGetValue(g, out var w) ? w : throw new InvalidOperationException($"global {g.Name} is not the module's");

    public WasmTag Tag(LowTag t) =>
        Tags.TryGetValue(t, out var w) ? w : throw new InvalidOperationException($"exception kind {t.Name} is not the module's");

    public DataSegment Segment(LowData d) =>
        Data.TryGetValue(d, out var w) ? w : throw new InvalidOperationException("a data segment that is not the module's");

    /// <summary>An inline scope's function: the module's, or a holder of the frame's name of its own.</summary>
    WasmFunction Holder(LowFunction f)
    {
        if (Functions.TryGetValue(f, out var w)) return w;
        if (!_holders.TryGetValue(f, out w))
            _holders[f] = w = new WasmFunction(f.Name, Type(f.Sig)) { FrameName = f.FrameName, ProgramCode = f.ProgramCode, Family = f.Family, RefFamily = f.RefFamily };
        return w;
    }

    public static LowTranslation Run(LowModule m, bool optimize)
    {
        var t = new LowTranslation(m);
        var w = t.Wasm;
        w.MemoryModule = m.MemoryModule; w.MemoryName = m.MemoryName;
        w.MemoryMinPages = m.MemoryMinPages; w.MemoryMaxPages = m.MemoryMaxPages; w.MemoryShared = m.MemoryShared;
        // (the function table and the stack pointer under the names WASM's dynamic-linking ABI gives them, as a side
        // module and a host look for them)
        w.TableExport = m.ExportTable ? "__indirect_function_table" : null;
        w.UsesThreads = m.UsesThreads;
        w.CountFastPaths = m.CountFastPaths;
        w.TypeIdMap = m.TypeIdMap;
        w.PosShown = m.PosShown;
        foreach (var g in m.Globals)
        {
            var wg = g.Role == LowGlobalRole.StackPointer
                ? new WasmGlobal("__stack_pointer", Val(g.Kind), g.Mutable, g.Init) { Export = "__stack_pointer" }
                : new WasmGlobal(g.Name, Val(g.Kind), g.Mutable, g.Init) { Export = g.Export };
            t.Globals[g] = wg;
            w.Globals.Add(wg);
        }
        foreach (var tag in m.Tags)
        {
            var wt = new WasmTag(tag.Name, new FuncType(tag.Sig.Params.Select(Val).ToArray(), [])) { Export = tag.Export };
            t.Tags[tag] = wt;
            w.Tags.Add(wt);
        }
        foreach (var d in m.Data)
        {
            var seg = new DataSegment { Bytes = [.. d.Bytes], Index = d.Index };
            t.Data[d] = seg;
            w.Data.Add(seg);
        }
        foreach (var s in m.Sections) w.CustomSections.Add(new CustomSection(s.Name, s.Data));
        foreach (var f in m.Functions)
        {
            var wf = new WasmFunction(f.Name, t.Type(f.Sig))
            {
                ImportModule = f.ImportModule, ImportName = f.ImportName,
                Exports = [.. f.Exports],
                Order = f.Order,
                InTable = f.InTable, TableIndex = f.TableIndex, TableRoot = f.TableRoot,
                IsObjectAlloc = f.IsObjectAlloc,
                FrameName = f.FrameName, Family = f.Family, RefFamily = f.RefFamily, ProgramCode = f.ProgramCode, LendsLines = f.LendsLines,
                FrameSlots = f.FrameSlots == null ? null : [.. f.FrameSlots],
                NoFramePromotion = f.NoFramePromotion,
                InlineHint = f.InlineHint, NoInline = f.NoInline,
                StableStatics = f.StableStatics == null ? null : new Dictionary<object, object?>(f.StableStatics),
                FieldStoreSet = f.FieldStoreSet, NoFieldHoist = f.NoFieldHoist,
            };
            t.Functions[f] = wf;
            t._back[wf] = f;
            w.Functions.Add(wf);
        }
        foreach (var f in m.Functions) if (f.ForwardTo != null) t.Fn(f).ForwardTo = t.Fn(f.ForwardTo);
        foreach (var f in m.Table) w.Table.Add(t.Fn(f));
        for (int i = 1; i < m.InlineScopes.Count; i++)
        {
            var (parent, fn, pos) = m.InlineScopes[i];
            w.InlineScopes.Add((parent, t.Holder(fn), pos));
        }
        if (m.StackPointer != null) w.StackPointer = t.Global(m.StackPointer);
        if (m.StackLo != null) w.StackLo = t.Global(m.StackLo);
        if (m.AfterOptimize is { } after) w.AfterOptimize = fns => after(fns.Where(t._back.ContainsKey).Select(f => t._back[f]));

        // the bodies, each from its own low body into its own function, on every core (threads of a large stack: the
        // structuring recurses along the dominator tree)
        var heavy = WasmBackEnd.HeavyBodiesFirst(m);
        Work.Each(m.Functions.Count, k =>
        {
            var f = m.Functions[heavy?[k] ?? k];
            if (f.IsImport) return;
            var wf = t.Fn(f);
            if (f.Dead) wf.Body.Add(new Instr { Op = Op.Unreachable, Pos = -1 });
            else if (f.Body != null) LowStructure.Translate(t, f, wf);
            else if (f.ForwardTo != null) Forwarder(wf, t.Fn(f.ForwardTo));
            else wf.Body.Add(new Instr { Op = Op.Unreachable, Pos = -1 });
            // (the body's peephole pass and its may-throw facts at once, while its instructions are in the cache: WasmModule.Tidy)
            if (optimize) WasmModule.Tidy(wf);
        });
        return t;
    }

    /// <summary>The body of a function whose every call is a call of another and that has none of its own: it passes its
    /// arguments on.</summary>
    static void Forwarder(WasmFunction f, WasmFunction to)
    {
        for (int i = 0; i < f.Type.Params.Length; i++) f.Body.Add(new Instr { Op = Op.LocalGet, Imm = i, Pos = -1 });
        f.Body.Add(new Instr { Op = Op.Call, Ref = to, Pos = -1 });
    }
}

/// <summary>The WASM back end as the compiler's target (wasm32: pointers of 4 bytes).</summary>
public sealed class WasmTarget : IBackEnd
{
    public string Target => "wasm32";
    public int PointerSize => 4;
    /// <summary>V8 refuses a br_table of more targets (kV8MaxWasmFunctionBrTableSize): the module always loads.</summary>
    public int MaxBranchTableTargets => 65520;
    public Internal.TypeSystem.TargetDetails TypeSystemTarget { get; } = new(Internal.TypeSystem.TargetArchitecture.Wasm32, Internal.TypeSystem.TargetOS.Browser, Internal.TypeSystem.TargetAbi.Unknown);
    public IReadOnlyList<string> HostGlues => ["js"];
    public IHostGlue? HostGlue(string name) => name switch { "js" => new HostGlueJs(), _ => null };
    public NativeLibraryFiles FindNativeLibraries(string dir) => NativeLibraries.Find(dir);
    public BackEndOutput Compile(LowModule module, BackEndOptions options)
    {
        var o = WasmBackEnd.Compile(module, new WasmOptions { Optimize = options.Optimize });
        return new BackEndOutput { Bytes = o.Bytes, SourceMap = o.SourceMap, Problems = o.ValidationProblems };
    }
}
