#nullable enable
using System.Collections.Generic;
using System.Text;
using Il2Native.IL;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.Wasm;

/// <summary>What the WASM back end is asked for besides the module.</summary>
public sealed class WasmOptions
{
    /// <summary>Run the encoder's optimizing passes.</summary>
    public bool Optimize = true;
    /// <summary>Check every body: the low module against the low stage's rules before it is translated, and the WASM
    /// functions as an engine would before and after the passes (a checked build, IL2NATIVE_VALIDATE=1).</summary>
    public bool ValidateAlways;
    /// <summary>Largest wasm32 linear memory, in 64 KiB pages. Zero leaves the profile default.</summary>
    public int MaxMemoryPages;
    public WasmFeatures? Features;
    internal string HostAbi = "js";
}

/// <summary>The WASM back end's output: the module's bytes (with its debug sections), its source map and the problems
/// the checks found (the build's errors).</summary>
public sealed class WasmOutput
{
    public byte[] Bytes = [];
    /// <summary>Source Map v3 of the module (columns are byte offsets in it).</summary>
    public string SourceMap = "";
    public List<string> ValidationProblems = [];
    public readonly List<Diagnostic> Diagnostics = [];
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
        if (WasmFeatureContract.Resolve(o.HostAbi, o.Features, out var contract) is { } badPolicy)
        {
            output.Diagnostics.Add(badPolicy);
            return output;
        }
        if (WasmMemoryLimits.CheckMaximum(o.MaxMemoryPages) is { } invalid)
        {
            output.Diagnostics.Add(invalid);
            return output;
        }
        var (minimum, maximum) = WasmMemoryLimits.Resolve(m.RequiredMemoryBytes, o.MaxMemoryPages);
        if (minimum > maximum)
        {
            output.Diagnostics.Add(new(DiagnosticSeverity.Error, WasmMemoryLimits.DiagnosticId,
                FormattableString.Invariant($"program layout needs {minimum} memory pages, exceeding the selected maximum of {maximum}")));
            return output;
        }
        bool validate = o.ValidateAlways || m.ValidateAlways || Environment.GetEnvironmentVariable("IL2NATIVE_VALIDATE") == "1";
        if (validate)
        {
            int n = 0;
            foreach (var f in m.Functions)
            {
                if (f.IsImport || f.Body == null) continue;
                if (LowVerifier.Check(f, m) is { } problem && n++ < 60) output.ValidationProblems.Add("invalid low code (back end): " + problem);
            }
            if (output.ValidationProblems.Count > 0) return output;
        }
        var t = LowTranslation.Run(m);
        var w = t.Wasm;
        w.MemoryMinPages = checked((int)minimum);
        w.MemoryMaxPages = maximum;
        WasmArtifactSections.Write(w, m, output.Diagnostics);
        w.ValidateAlways = validate;
        var enc = w.Encode(o.Optimize, contract);
        if (contract.Validate(enc.Features) is { } forbidden)
        {
            output.Diagnostics.Add(forbidden);
            return output;
        }
        output.Bytes = WasmDebugSections.With(enc, m, w, out output.SourceMap);
        output.ValidationProblems.AddRange(w.ValidationProblems);
        return output;
    }
}

/// <summary>The low module as a WASM module: each function, global, exception kind, data segment and section one to
/// one, the module's facts and hooks through the maps, and each body translated (LowStructure.cs).</summary>
internal sealed class LowTranslation
{
    public readonly LowModule Low;
    public readonly WasmModule Wasm = new();
    public readonly Dictionary<LowFunction, WasmFunction> Functions = [];
    readonly Dictionary<LowFunction, WasmFunction> _holders = [];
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
        if (!_types.TryGetValue(s, out var t)) _types[s] = t = new FuncType(s.Params.Select(Val).ToArray(), s.Results.Select(Val).ToArray());
        return t;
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

    public static LowTranslation Run(LowModule m)
    {
        var t = new LowTranslation(m);
        var w = t.Wasm;
        w.MemoryShared = m.MemoryShared;
        // (the function table and the stack pointer under the names WASM's dynamic-linking ABI gives them, as a side
        // module and a host look for them)
        w.TableExport = m.ExportTable ? "__indirect_function_table" : null;
        w.UsesThreads = m.UsesThreads;
        w.CountFastPaths = m.CountFastPaths;
        w.TypeIds = m.TypeIds;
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
        foreach (var s in m.Sections) w.CustomSections.Add(new CustomSection(s.Name, s.Data.AsMemory()));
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

        // the bodies (on a thread of a large stack: the structuring recurses along the dominator tree)
        Exception? failure = null;
        var th = new Thread(() =>
        {
            try
            {
                foreach (var f in m.Functions)
                {
                    if (f.IsImport) continue;
                    var wf = t.Fn(f);
                    if (f.Body != null) LowStructure.Translate(t, f, wf);
                    else if (f.ForwardTo != null) Forwarder(wf, t.Fn(f.ForwardTo));
                    else wf.Body.Add(new Instr { Op = Op.Unreachable, Pos = -1 });
                }
            }
            catch (Exception e) { failure = e; }
        }, 1 << 30);
        th.Start();
        th.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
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

// These are binary-format and profile choices, not requirements of the program's storage model.
internal static class WasmMemoryLimits
{
    internal const string DiagnosticId = "IL2N0006";
    internal const int DefaultMinimum = 256, DefaultMaximum = 16384;
    const int PageBytes = 65536, Wasm32Maximum = 65536;

    internal static Diagnostic? CheckMaximum(int maximum) => maximum == 0 || maximum is >= DefaultMinimum and <= Wasm32Maximum ? null :
        new(DiagnosticSeverity.Error, DiagnosticId, FormattableString.Invariant(
            $"wasm32 maximum memory must be between {DefaultMinimum} and {Wasm32Maximum} pages for this profile (got {maximum})"));

    internal static (long Minimum, int Maximum) Resolve(long requiredBytes, int maximum)
    {
        long pages = requiredBytes / PageBytes + (requiredBytes % PageBytes == 0 ? 0 : 1);
        return (Math.Max(DefaultMinimum, pages), maximum == 0 ? DefaultMaximum : maximum);
    }
}

/// <summary>The WASM back end as the compiler's target (wasm32: pointers of 4 bytes).</summary>
public sealed class WasmTarget(string hostAbi = "js", int maxMemoryPages = 0, WasmFeatures? features = null) : IBackEnd
{
    static IHostGlue? HostGlue(string name) => name switch { "js" => new HostGlueJs(), _ => null };

    public BackEndConfiguration Configure()
    {
        var layout = new TargetDetails(TargetArchitecture.Wasm32, TargetOS.Browser, TargetAbi.Unknown);
        var glue = HostGlue(hostAbi);
        // V8's kV8MaxWasmFunctionBrTableSize bounds the branch-table capability.
        return new(layout, new(layout.PointerSize, 65520, glue?.Description),
            glue == null ? new(DiagnosticSeverity.Error, "IL2N0005", $"no web binding backend '{hostAbi}' (there is: js)") :
            WasmMemoryLimits.CheckMaximum(maxMemoryPages) ?? WasmFeatureContract.Resolve(hostAbi, features, out _));
    }
    public NativeLibraryFiles FindNativeLibraries(string dir) => NativeLibraries.Find(dir);
    public BackEndOutput Compile(LowModule module, BackEndOptions options)
    {
        var o = WasmBackEnd.Compile(module, new WasmOptions { Optimize = options.Optimize, MaxMemoryPages = maxMemoryPages, HostAbi = hostAbi, Features = features });
        if (o.Bytes.Length == 0)
            return new() { Problems = o.ValidationProblems, Diagnostics = o.Diagnostics };
        var bytes = options.SourceMapUrl is { } location && o.ValidationProblems.Count == 0 ?
            WithCustomSection(o.Bytes, "sourceMappingURL", Encoding.UTF8.GetBytes(location)) : o.Bytes;
        var result = new BackEndOutput { Bytes = bytes, SourceMap = o.SourceMap, Problems = o.ValidationProblems, Diagnostics = o.Diagnostics, Files = module.Linkage.Assets };
        if (result.Problems.Count == 0 && module.HostBindings is { } bindings)
        {
            if (HostGlue(hostAbi) is not { } glue || glue.Description != bindings.Target)
                throw new InvalidOperationException("The low module's host ABI does not match the selected target.");
            result.GeneratedFiles = [(bindings.Target.FileName, glue.Generate(bindings.Bindings, bindings.Layout))];
        }
        return result;
    }

    /// <summary>A module with one more custom section at its end.</summary>
    static byte[] WithCustomSection(byte[] module, string name, byte[] data)
    {
        var body = new List<byte>();
        Leb(body, (uint)Encoding.UTF8.GetByteCount(name)); body.AddRange(Encoding.UTF8.GetBytes(name)); body.AddRange(data);
        var all = new List<byte>(module) { 0 };
        Leb(all, (uint)body.Count); all.AddRange(body);
        return [.. all];
        static void Leb(List<byte> b, uint v) { do { byte x = (byte)(v & 0x7f); v >>= 7; if (v != 0) x |= 0x80; b.Add(x); } while (v != 0); }
    }
}
