#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Plugins;
using Il2Native.Wasm;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;
using WOp = Il2Native.Wasm.Op;

namespace Il2Native.IL.Lower;

// The plugin pass (SPEC 11.1, Plugins/*.cs, docs/PLUGINS.md): where the compile runs the plugins and applies what they
// registered. Without a plugin none of this runs and the compile is the same, byte for byte.
public sealed partial class IlCompiler
{
    /// <summary>The plugins of this build (interface version 8), run once, before the compile, in order.</summary>
    public readonly List<Il2Native.IL.Plugins.IPlugin> Plugins = [];
    /// <summary>Modules besides the entry's that are the program's own (their methods' accesses and call sites are a
    /// plugin's to see).</summary>
    public readonly List<EcmaModule> ProgramModules = [];

    PluginState? _pluginState;
    /// <summary>What the plugins registered (null without plugins): applied to every import of a method
    /// (ProgramFacts.Rewrite), the exports, the imports suppressed, the sections.</summary>
    public PluginState? PluginResult
    {
        get => _pluginState;
        internal set { _pluginState = value; Facts.Rewrite = value == null || value.HookCount == 0 ? null : value.Rewrite; }
    }

    /// <summary>The plugin pass: the program reached and solved once (as the compile's first round does, with nothing
    /// lowered), each plugin run on that solution, and what they registered kept for the compile. The program-wide
    /// solve state (ProgramState) is put back afterwards, so the compile's own rounds start as they would have.</summary>
    /// <summary>A compiler of the plugin pass's analysis (no preinitialization: Emit.PreinitOff).</summary>
    bool _pluginAnalysis;

    void RunPlugins(MethodDesc entry)
    {
        IlCompiler Analysis()
        {
            var x = new IlCompiler(_ctx) { StackSize = StackSize, LiveCounter = LiveCounter, CountObjects = CountObjects, Lenient = Lenient, Checked = Checked, _pluginAnalysis = true };
            foreach (var p in _nativePaths) x.LoadNatives(p);
            return x;
        }
        var ps = Il2Native.IL.Memory.ProgramState.Of(_ctx);
        int solves = ps.Solves; bool dependents = ps.DependentsSeen;
        IlCompiler a;
        try
        {
            // (what the IR does not show, lowering adds: the static constructors that run when a type is first used, and
            // the objects they make. A first pass lowers the program to learn them, and the analysis the plugins read is
            // the second pass's reach and solve, started from what the first found: the same way each compile round
            // starts from the one before's. Only a build with plugins pays for the first pass.)
            var first = Analysis();
            first.Reach(entry);
            a = Analysis();
            first.SeedNext(a);
            a.ReachPhase(entry); a.SolvePhase();
        }
        finally { ps.Solves = solves; ps.DependentsSeen = dependents; }
        var state = new PluginState();
        var program = new List<EcmaModule>();
        if (entry.OwningType is MetadataType { Module: EcmaModule em }) program.Add(em);
        program.AddRange(ProgramModules.Where(m => !program.Contains(m)));
        using (var sources = new Sources(n => _ctx.PathOf(n)))
            foreach (var p in Plugins)
            {
                if (p.InterfaceVersion != Il2Native.IL.Plugins.PluginContext.InterfaceVersion)
                    throw new InvalidOperationException($"plugin {p.Name} is written against interface version {p.InterfaceVersion}; this compiler's is {Il2Native.IL.Plugins.PluginContext.InterfaceVersion} (the IL front end's)");
                p.Run(new Il2Native.IL.Plugins.PluginContext(a.Solution!, state, _ctx, entry, program, sources, p.Name));
            }
        PluginResult = state;
        foreach (var d in state.Diagnostics.Where(d => d.Severity != PluginSeverity.Error))
            Diagnostics.Add(new Diagnostic(d.Severity == PluginSeverity.Warning ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info, d.Id, d.Message) { File = d.Position?.File, Line = d.Position?.Line ?? 0, Column = d.Position?.Column ?? 0, Member = d.Method?.ToString() });
        var errors = state.Diagnostics.Where(d => d.Severity == PluginSeverity.Error).ToList();
        if (errors.Count > 0) throw new InvalidOperationException("plugin errors:\n" + string.Join("\n", errors));
    }

    /// <summary>The reach phase's roots the plugins add: their sources' exports, the methods they export or clone.</summary>
    void RootPluginExports()
    {
        if (_pluginState is not { } s) return;
        foreach (var m in s.Modules) foreach (var (_, x) in ExportMethods(m)) _solver!.Root(x);
        foreach (var (_, x) in s.Exports) _solver!.Root(x);
        foreach (var (x, _, _) in s.Clones) _solver!.Root(x);
    }

    /// <summary>The lowering's exports the plugins add.</summary>
    void ExportPluginParts()
    {
        if (_pluginState is not { } s) return;
        foreach (var m in s.Modules) RootExports(m);
        foreach (var (name, x) in s.Exports) Export(name, x);
        for (int i = 0; i < s.Clones.Count; i++) CloneExport(s.Clones[i].Export, s.Clones[i].Method, 1 << i);
    }

    IAddress SuppressedWord => NamedStatic("il2native.plugin.suppressed", 4, 4);

    /// <summary>A clone with imports suppressed (PluginContext.CloneWithSuppressedImports): the export sets its bit in
    /// the suppression word, calls the method, and puts the word back, when it returns and when it throws (then the
    /// exception is reported as an export's is, and the failure value returned).</summary>
    void CloneExport(string name, MethodDesc m, int bit)
    {
        var inner = FunctionFor(m);
        var t = inner.Type;
        var f = Module.AddFunction("clone " + name, t);
        f.Exports.Add(name);
        var e = new Emitter(f);
        int old = e.AddLocal(ValType.I32);
        var word = SuppressedWord;
        e.I32Addr(word); e.Load(WOp.I32Load); e.Set(old);
        e.I32Addr(word); e.Get(old); e.I32(bit); e.Op(WOp.I32Or); e.Store(WOp.I32Store);
        int[] results = t.Results.Select(r => e.AddLocal(r)).ToArray();
        var caught = e.Block(ValType.I32);
        e.TryTable(null, (0, ExceptionTag, caught));
        for (int i = 0; i < t.Params.Length; i++) e.Get(i);
        e.Call(inner);
        for (int i = results.Length - 1; i >= 0; i--) e.Set(results[i]);
        e.I32Addr(word); e.Get(old); e.Store(WOp.I32Store);
        foreach (var r in results) e.Get(r);
        e.Op(WOp.Return);
        e.End();
        e.Op(WOp.Unreachable);
        e.End();
        int ex = e.AddLocal(ValType.I32);
        e.Set(ex);
        e.I32Addr(word); e.Get(old); e.Store(WOp.I32Store);
        if (TryCoreMethod("Il2Native.Runtime", "Rt", "ReportUnhandled") is { } report) { e.Get(ex); e.Call(FunctionFor(report)); }
        e.Get(ex); e.Call(Rt.Release);
        foreach (var r in t.Results)
            switch (r)
            {
                case ValType.I64: e.I64(0); break;
                case ValType.F32: e.Emit(WOp.F32Const, 0); break;
                case ValType.F64: e.F64(0); break;
                default: e.I32(0); break;
            }
    }

    /// <summary>An import a clone suppresses: a function in front of it that returns the default (zero) while one of
    /// its clones' bits is set in the suppression word, and calls the import otherwise.</summary>
    WasmFunction SuppressibleImport(MethodDesc m, WasmFunction import)
    {
        if (_pluginState is not { } s || !s.SuppressBits.TryGetValue(m, out int bits)) return import;
        var t = import.Type;
        var f = Module.AddFunction("suppressible " + m, t);
        var e = new Emitter(f);
        e.I32Addr(SuppressedWord); e.Load(WOp.I32Load); e.I32(bits); e.Op(WOp.I32And);
        e.If();
        foreach (var r in t.Results)
            switch (r)
            {
                case ValType.I64: e.I64(0); break;
                case ValType.F32: e.Emit(WOp.F32Const, 0); break;
                case ValType.F64: e.F64(0); break;
                default: e.I32(0); break;
            }
        e.Op(WOp.Return);
        e.End();
        for (int i = 0; i < t.Params.Length; i++) e.Get(i);
        e.Call(import);
        return f;
    }

    /// <summary>The plugins' custom sections, after the module's own.</summary>
    void AddPluginSections()
    {
        if (_pluginState is not { } s) return;
        foreach (var (name, data) in s.Sections) Module.CustomSections.Add(new CustomSection(name, data));
    }
}
